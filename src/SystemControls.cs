using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace MacDesk;

/// <summary>无线电开关（Wi-Fi、蓝牙）。直接按虚表调用 Windows.Devices.Radios，不引入 WinRT 投影。只在后台线程用。</summary>
internal static class Radios
{
    public enum Kind { Wifi = 1, Bluetooth = 3 }

    static readonly Guid IID_RadioStatics = new("5FB6A12E-67CB-46AE-AAE9-65919F86EFF4");

    /// <summary>找到这一类的第一个无线电并对它做一件事；没有这个设备时返回 none。</summary>
    static T With<T>(Kind kind, Func<IntPtr, T> use, T none)
    {
        IntPtr statics = IntPtr.Zero, op = IntPtr.Zero, list = IntPtr.Zero;
        try
        {
            statics = WinRt.Factory("Windows.Devices.Radios.Radio", IID_RadioStatics);
            op = WinRt.Ptr(statics, 6);                    // GetRadiosAsync
            if (!WinRt.Wait(op)) return none;
            list = WinRt.Ptr(op, 8);                       // GetResults
            for (int i = 0, n = WinRt.Int(list, 7); i < n; i++)
            {
                IntPtr radio = WinRt.Ptr(list, 6, i);
                try { if (WinRt.Int(radio, 11) == (int)kind) return use(radio); }
                finally { Marshal.Release(radio); }
            }
            return none;
        }
        catch (Exception ex) { App.Log(ex); return none; }
        finally
        {
            if (list != IntPtr.Zero) Marshal.Release(list);
            if (op != IntPtr.Zero) Marshal.Release(op);
            if (statics != IntPtr.Zero) Marshal.Release(statics);
        }
    }

    /// <summary>开着为 true，关着为 false，没有这个设备为 null。</summary>
    public static bool? Get(Kind kind) => With<bool?>(kind, r => WinRt.Int(r, 9) == 1, null);

    public static bool Set(Kind kind, bool on) => With(kind, r =>
    {
        IntPtr op = WinRt.Ptr(r, 6, on ? 1 : 2);   // SetStateAsync
        try { return WinRt.Wait(op) && WinRt.Int(op, 8) == 1 /* Allowed */; }
        finally { Marshal.Release(op); }
    }, false);
}

/// <summary>Wi-Fi 网络：列出、连接、断开（wlanapi）。只在后台线程用。</summary>
internal static class Wlan
{
    public record Net(string Ssid, byte[] Raw, string Profile, int Signal, bool Secured, int Auth, int Cipher, bool Connected)
    {
        /// <summary>企业网络要用户名、证书，交给 Windows 的设置去连。</summary>
        public bool Enterprise => Secured && Auth is not (4 or 7 or 9 or 10);
        /// <summary>不需要输密码就能连。</summary>
        public bool Ready => Profile.Length > 0 || !Secured || Auth == 10;
    }
    public enum State { Ok, NoAdapter, NoPermission }

    [StructLayout(LayoutKind.Sequential)]
    struct CONNECT { public int Mode; [MarshalAs(UnmanagedType.LPWStr)] public string Profile; public IntPtr Ssid, Bssids; public int BssType, Flags; }

    [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(int version, IntPtr r, out int negotiated, out IntPtr h);
    [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr h, IntPtr r);
    [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr p);
    [DllImport("wlanapi.dll")] static extern int WlanEnumInterfaces(IntPtr h, IntPtr r, out IntPtr list);
    [DllImport("wlanapi.dll")] static extern int WlanScan(IntPtr h, in Guid i, IntPtr ssid, IntPtr ie, IntPtr r);
    [DllImport("wlanapi.dll")] static extern int WlanGetAvailableNetworkList(IntPtr h, in Guid i, int flags, IntPtr r, out IntPtr list);
    [DllImport("wlanapi.dll")] static extern int WlanConnect(IntPtr h, in Guid i, in CONNECT p, IntPtr r);
    [DllImport("wlanapi.dll")] static extern int WlanDisconnect(IntPtr h, in Guid i, IntPtr r);
    [DllImport("wlanapi.dll")] static extern int WlanQueryInterface(IntPtr h, in Guid i, int op, IntPtr r, out int size, out IntPtr data, IntPtr type);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanSetProfile(IntPtr h, in Guid i, int flags, string xml, string? security, bool overwrite, IntPtr r, out int reason);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] static extern int WlanDeleteProfile(IntPtr h, in Guid i, string name, IntPtr r);

    /// <summary>打开服务并取第一块无线网卡；没有时返回 none。</summary>
    static T With<T>(Func<IntPtr, Guid, T> use, T none)
    {
        if (WlanOpenHandle(2, IntPtr.Zero, out _, out var h) != 0) return none;
        try
        {
            if (WlanEnumInterfaces(h, IntPtr.Zero, out var list) != 0) return none;
            int n = Marshal.ReadInt32(list);
            Guid id = n > 0 ? Marshal.PtrToStructure<Guid>(list + 8) : default;
            WlanFreeMemory(list);
            return n > 0 ? use(h, id) : none;
        }
        finally { WlanCloseHandle(h, IntPtr.Zero); }
    }

    public static void Scan() => With((h, i) => WlanScan(h, i, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero), 0);

    /// <summary>附近的网络：已连接的在最前，其次是保存过的，再按信号强弱。</summary>
    public static (State state, List<Net> nets) List() => With((h, i) =>
    {
        int hr = WlanGetAvailableNetworkList(h, i, 0, IntPtr.Zero, out var list);
        // Windows 11 把附近的 Wi-Fi 当作位置信息，关掉定位后这里会被拒绝
        if (hr != 0) return (hr == 5 ? State.NoPermission : State.Ok, new List<Net>());
        var all = new List<Net>();
        for (int k = 0, n = Marshal.ReadInt32(list); k < n; k++)
        {
            IntPtr p = list + 8 + k * 628;   // WLAN_AVAILABLE_NETWORK
            var raw = new byte[Math.Clamp(Marshal.ReadInt32(p + 512), 0, 32)];
            Marshal.Copy(p + 516, raw, 0, raw.Length);
            string ssid = Encoding.UTF8.GetString(raw);
            if (ssid.Trim('\0', ' ').Length == 0) continue;   // 隐藏的网络
            all.Add(new Net(ssid, raw, Marshal.PtrToStringUni(p) ?? "", Marshal.ReadInt32(p + 604), Marshal.ReadInt32(p + 608) != 0,
                Marshal.ReadInt32(p + 612), Marshal.ReadInt32(p + 616), (Marshal.ReadInt32(p + 620) & 1) != 0));
        }
        WlanFreeMemory(list);
        // 同一个网络会出现两条：保存过的配置一条，搜到的信号一条
        var merged = all.GroupBy(x => x.Ssid).Select(g => g.OrderByDescending(x => x.Connected).ThenByDescending(x => x.Profile.Length > 0).First() with { Signal = g.Max(x => x.Signal) });
        return (State.Ok, merged.OrderByDescending(x => x.Connected).ThenByDescending(x => x.Profile.Length > 0).ThenByDescending(x => x.Signal).ToList());
    }, (State.NoAdapter, new List<Net>()));

    static bool IsConnectedTo(IntPtr h, Guid i, byte[] ssid)
    {
        if (WlanQueryInterface(h, i, 7 /* 当前连接 */, IntPtr.Zero, out _, out var data, IntPtr.Zero) != 0) return false;
        try
        {
            var now = new byte[Math.Clamp(Marshal.ReadInt32(data + 520), 0, 32)];
            Marshal.Copy(data + 524, now, 0, now.Length);
            return Marshal.ReadInt32(data) == 1 && now.AsSpan().SequenceEqual(ssid);
        }
        finally { WlanFreeMemory(data); }
    }

    /// <summary>连接并等结果。成功返回 null，否则返回给用户看的原因。</summary>
    public static string? Connect(Net net, string? password) => With((h, i) =>
    {
        string profile = net.Profile;
        bool added = false;
        if (profile.Length == 0 || password != null)
        {
            profile = net.Ssid;
            int hr = SaveProfile(h, i, ProfileXml(net, password));
            if (hr != 0) return "密码格式不对，至少要 8 位。";
            added = net.Profile.Length == 0;
        }
        var p = new CONNECT { Profile = profile, BssType = 1 };
        if (WlanConnect(h, i, p, IntPtr.Zero) != 0) return Fail("连接没有成功，请再试一次。");
        for (int t = 0; t < 60; t++)
        {
            Thread.Sleep(250);
            if (IsConnectedTo(h, i, net.Raw)) return null;
        }
        return Fail(password != null ? "连不上，请检查密码。" : "连不上，可能信号太弱。");

        string Fail(string why) { if (added) WlanDeleteProfile(h, i, profile, IntPtr.Zero); return why; }   // 错误的密码不留着
    }, "没有找到无线网卡。");

    public static void Disconnect() => With((h, i) => WlanDisconnect(h, i, IntPtr.Zero), 0);

    static int SaveProfile(IntPtr h, Guid i, string xml)
    {
        int hr = WlanSetProfile(h, i, 0, xml, null, true, IntPtr.Zero, out _);
        return hr == 5 ? WlanSetProfile(h, i, 2 /* 只给当前用户 */, xml, null, true, IntPtr.Zero, out _) : hr;
    }

    static string ProfileXml(Net net, string? password)
    {
        string auth = net.Auth switch { 4 => "WPAPSK", 7 => "WPA2PSK", 9 => "WPA3SAE", 10 => "OWE", _ => "open" };
        string cipher = auth == "open" ? "none" : net.Cipher == 2 ? "TKIP" : "AES";
        string key = password == null ? "" : $"<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{SecurityElement.Escape(password)}</keyMaterial></sharedKey>";
        return $"""
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
              <name>{SecurityElement.Escape(net.Ssid)}</name>
              <SSIDConfig><SSID><hex>{Convert.ToHexString(net.Raw)}</hex></SSID></SSIDConfig>
              <connectionType>ESS</connectionType><connectionMode>auto</connectionMode>
              <MSM><security><authEncryption><authentication>{auth}</authentication><encryption>{cipher}</encryption><useOneX>false</useOneX></authEncryption>{key}</security></MSM>
            </WLANProfile>
            """;
    }
}

/// <summary>默认扬声器的音量。</summary>
internal static class Volume
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator { void EnumAudioEndpoints(); void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { void Activate(in Guid iid, int context, IntPtr p, out IAudioEndpointVolume volume); }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(); void UnregisterControlChangeNotify(); void GetChannelCount(); void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar(float v, in Guid context);
        void GetMasterVolumeLevel();
        void GetMasterVolumeLevelScalar(out float v);
        void SetChannelVolumeLevel(); void SetChannelVolumeLevelScalar(); void GetChannelVolumeLevel(); void GetChannelVolumeLevelScalar();
        void SetMute(int mute, in Guid context);
        void GetMute(out int mute);
    }

    static T With<T>(Func<IAudioEndpointVolume, T> use, T none)
    {
        try
        {
            var devices = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;
            devices.GetDefaultAudioEndpoint(0 /* 播放 */, 1, out var device);
            device.Activate(typeof(IAudioEndpointVolume).GUID, 23, IntPtr.Zero, out var volume);
            return use(volume);
        }
        catch (COMException) { return none; }   // 没有插任何播放设备
    }

    /// <summary>音量 0–1 和是否静音；没有播放设备时为 null。</summary>
    public static (double level, bool muted)? Get() => With<(double, bool)?>(v => { v.GetMasterVolumeLevelScalar(out float f); v.GetMute(out int m); return (f, m != 0); }, null);
    public static void Set(double level) => With(v => { v.SetMasterVolumeLevelScalar((float)Math.Clamp(level, 0, 1), Guid.Empty); if (level > 0) v.SetMute(0, Guid.Empty); return 0; }, 0);
    public static void Mute(bool on) => With(v => { v.SetMute(on ? 1 : 0, Guid.Empty); return 0; }, 0);
}

/// <summary>屏幕亮度：笔记本自带屏走系统驱动，外接显示器走 DDC/CI（每次几十毫秒，所以只在后台线程用）。</summary>
internal static unsafe class Brightness
{
    /// <param name="Index">第几个显示器；-1 表示笔记本自带屏</param>
    public record Screen(string Name, int Index, double Level);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFileW(string name, uint access, int share, IntPtr sa, int mode, int flags, IntPtr template);
    [DllImport("kernel32.dll")] static extern bool DeviceIoControl(IntPtr h, uint code, void* input, int inputSize, void* output, int outputSize, out int got, IntPtr overlapped);
    delegate bool MonitorProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr l);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr m, out int count);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr m, int count, byte* list);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitor(IntPtr m);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr m, out int min, out int now, out int max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr m, int value);
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(int flags, out int paths, out int modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(int flags, ref int paths, byte* pathList, ref int modes, byte* modeList, IntPtr topology);

    /// <summary>自带屏有没有在用（合上盖子只用外接显示器时，驱动照样能调它的亮度，但没有意义）。</summary>
    static bool InternalActive()
    {
        if (GetDisplayConfigBufferSizes(2 /* 正在用的 */, out int n, out int m) != 0) return false;
        var paths = new byte[Math.Max(n, 1) * 72];
        var modes = new byte[Math.Max(m, 1) * 64];
        fixed (byte* p = paths, q = modes)
        {
            if (QueryDisplayConfig(2, ref n, p, ref m, q, IntPtr.Zero) != 0) return false;
            for (int i = 0; i < n; i++) if (*(uint*)(p + i * 72 + 36) is 0x80000000 or 6 or 11 or 13) return true;   // 内置、LVDS、eDP、UDI 内置
        }
        return false;
    }

    static T Panel<T>(Func<IntPtr, T> use, T none)
    {
        IntPtr h = CreateFileW(@"\\.\LCD", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) return none;
        try { return use(h); } finally { Native.CloseHandle(h); }
    }

    static void EachMonitor(Action<int, IntPtr> use)
    {
        int index = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (m, _, _, _) =>
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(m, out int n) || n == 0) return true;
            var list = new byte[n * 264];
            fixed (byte* p = list)
            {
                if (!GetPhysicalMonitorsFromHMONITOR(m, n, p)) return true;
                for (int i = 0; i < n; i++)
                {
                    IntPtr h = *(IntPtr*)(p + i * 264);
                    use(index++, h);
                    DestroyPhysicalMonitor(h);
                }
            }
            return true;
        }, IntPtr.Zero);
    }

    public static List<Screen> List()
    {
        var found = new List<Screen>();
        if (InternalActive())
        {
            int now = Panel(h => { byte* b = stackalloc byte[3]; return DeviceIoControl(h, 0x230498, null, 0, b, 3, out int got, IntPtr.Zero) && got == 3 ? (b[0] == 1 ? b[1] : b[2]) : -1; }, -1);
            if (now >= 0) found.Add(new Screen("自带屏幕", -1, now / 100.0));
        }
        EachMonitor((i, h) => { if (GetMonitorBrightness(h, out int lo, out int now, out int hi) && hi > lo) found.Add(new Screen("显示器", i, (double)(now - lo) / (hi - lo))); });
        int extern_ = found.Count(s => s.Index >= 0), k = 0;
        return extern_ < 2 ? found : found.Select(s => s.Index < 0 ? s : s with { Name = $"显示器 {++k}" }).ToList();
    }

    public static void Set(Screen screen, double level)
    {
        if (screen.Index < 0)
        {
            byte v = (byte)Math.Clamp(Math.Round(level * 100), 0, 100);
            Panel(h => { byte* b = stackalloc byte[3] { 3, v, v }; return DeviceIoControl(h, 0x23049C, b, 3, null, 0, out _, IntPtr.Zero); }, false);
        }
        else EachMonitor((i, h) => { if (i == screen.Index && GetMonitorBrightness(h, out int lo, out _, out int hi)) SetMonitorBrightness(h, lo + (int)Math.Round((hi - lo) * Math.Clamp(level, 0, 1))); });
    }
}

/// <summary>电池状态和电源模式。模式就是 Windows「电源和电池」设置里的那一项，两边改了互相看得到。</summary>
internal static class Power
{
    public enum Mode { Saver, Balanced, Performance }

    /// <param name="Left">在充电是充满还要多久，用电池是还能用多久；系统没给出来时为 null。</param>
    /// <param name="Saver">Windows 的节能模式正开着。</param>
    /// <param name="OnAc">接通电源时的模式；是厂商自定义的模式或读不到时为 null。</param>
    public record struct State(int Percent, bool Ac, bool Charging, TimeSpan? Left, bool Saver, Mode? OnAc, Mode? OnBattery);

    static readonly Guid[] Ids = [new("961cc777-2547-4f9d-8174-7d86181b8a7a"), Guid.Empty, new("ded574b5-45a0-4f42-8737-46345c09c238")];   // 顺序同 Mode

    [StructLayout(LayoutKind.Sequential)]
    struct BATTERY { public byte Ac, Present, Charging, Discharging, S1, S2, S3, Tag; public uint Max, Remaining; public int Rate; public uint Estimated, Alert1, Alert2; }

    [DllImport("powrprof.dll")] static extern int CallNtPowerInformation(int level, IntPtr input, int inSize, out BATTERY output, int outSize);
    [DllImport("powrprof.dll")] static extern int PowerGetUserConfiguredACPowerMode(out Guid mode);
    [DllImport("powrprof.dll")] static extern int PowerGetUserConfiguredDCPowerMode(out Guid mode);
    [DllImport("powrprof.dll")] static extern int PowerSetUserConfiguredACPowerMode(in Guid mode);
    [DllImport("powrprof.dll")] static extern int PowerSetUserConfiguredDCPowerMode(in Guid mode);

    public static State Read()
    {
        Native.GetSystemPowerStatus(out var p);
        bool ac = p.ACLineStatus == 1, charging = (p.BatteryFlag & 8) != 0 && p.BatteryFlag != 255;
        TimeSpan? left = !ac && p.BatteryLifeTime > 0 ? TimeSpan.FromSeconds(p.BatteryLifeTime) : null;
        if (charging && CallNtPowerInformation(5 /* SystemBatteryState */, IntPtr.Zero, 0, out var b, Marshal.SizeOf<BATTERY>()) == 0 && b.Rate > 0 && b.Max > b.Remaining)
        {
            double hours = (b.Max - b.Remaining) / (double)b.Rate;
            if (hours < 12) left = TimeSpan.FromHours(hours);   // 刚插上时功率还没上来，算出来的没有意义
        }
        return new State(Math.Min((int)p.BatteryLifePercent, 100), ac, charging, left, p.SystemStatusFlag == 1, Get(true), Get(false));
    }

    static Mode? Get(bool ac)
    {
        try
        {
            if ((ac ? PowerGetUserConfiguredACPowerMode(out var id) : PowerGetUserConfiguredDCPowerMode(out id)) != 0) return null;
            int i = Array.IndexOf(Ids, id);
            return i < 0 ? null : (Mode)i;
        }
        catch (EntryPointNotFoundException) { return null; }   // 较早的 Windows 11 没有这个接口
    }

    public static bool Set(bool ac, Mode mode)
    {
        ref readonly Guid id = ref Ids[(int)mode];
        return (ac ? PowerSetUserConfiguredACPowerMode(in id) : PowerSetUserConfiguredDCPowerMode(in id)) == 0;
    }
}
