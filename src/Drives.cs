using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDesk;

/// <summary>插在电脑上、可以拔下来的硬盘和 U 盘：列出、安全推出。都只在后台线程用。</summary>
internal static unsafe class Drives
{
    public record Volume(string Letter, string Label, double Free, double Total);

    /// <summary>一个可以拔下来的设备。硬盘盒里有几块盘、一块盘分了几个区时，它们只能一起推出。</summary>
    /// <param name="Device">设备编号，推出时用。</param>
    public record Disk(uint Device, string Id, string Model, List<Volume> Volumes)
    {
        public string Name => Volumes.Select(v => v.Label).FirstOrDefault(l => l.Length > 0) ?? (Model.Length > 0 ? Model : "移动硬盘");
        public string Letters => string.Join("、", Volumes.Select(v => v.Letter));
    }

    // ---------- 列出 ----------

    public static List<Disk> List()
    {
        var byNumber = new Dictionary<uint, List<string>>();
        foreach (var d in DriveInfo.GetDrives())
            if (d.DriveType is DriveType.Fixed or DriveType.Removable && NumberOf(@"\\.\" + d.Name[..2]) is { } n)
                (byNumber.TryGetValue(n, out var l) ? l : byNumber[n] = new()).Add(d.Name[..2]);
        if (byNumber.Count == 0) return [];

        string system = Environment.SystemDirectory[..2];
        var found = new Dictionary<uint, Disk>();
        foreach (var (path, dev) in DiskInterfaces())
        {
            if (NumberOf(path) is not { } n || !byNumber.TryGetValue(n, out var letters) || letters.Contains(system)) continue;
            // 1 = 不会被拔掉（内置硬盘）；2、3 = 可以拔
            if (Policy(dev) is not (2 or 3)) continue;
            uint target = Target(dev);
            if (!found.TryGetValue(target, out var disk)) found[target] = disk = new Disk(target, IdOf(target), Text(dev, 13 /* FRIENDLYNAME */), new());
            foreach (var l in letters) disk.Volumes.Add(Describe(l));
        }
        foreach (var d in found.Values) d.Volumes.Sort((a, b) => string.CompareOrdinal(a.Letter, b.Letter));
        return found.Values.OrderBy(d => d.Letters, StringComparer.Ordinal).ToList();
    }

    static Volume Describe(string letter)
    {
        try { var i = new DriveInfo(letter); return new(letter, i.VolumeLabel, i.TotalFreeSpace, i.TotalSize); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(letter, "", 0, 0); }   // 加密还没解锁，或刚拔掉
    }

    /// <summary>
    /// 要推出的是整个设备：USB 硬盘要推出它上面那一级（USB 设备），硬盘那一级推出后设备还亮着。
    /// 上一级如果是不能拔的控制器，就只推出硬盘自己。
    /// </summary>
    static uint Target(uint disk) => CM_Get_Parent(out uint parent, disk, 0) == 0 && Policy(parent) is 2 or 3 ? parent : disk;

    static uint? NumberOf(string path)
    {
        IntPtr h = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) return null;
        try { uint* r = stackalloc uint[3]; return DeviceIoControl(h, 0x2D1080 /* STORAGE_GET_DEVICE_NUMBER */, null, 0, r, 12, out _, IntPtr.Zero) && r[0] == 7 ? r[1] : null; }
        finally { Native.CloseHandle(h); }
    }

    static List<(string path, uint dev)> DiskInterfaces()
    {
        var list = new List<(string, uint)>();
        var kind = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        IntPtr set = SetupDiGetClassDevsW(ref kind, null, IntPtr.Zero, 0x12 /* PRESENT | DEVICEINTERFACE */);
        if (set == new IntPtr(-1)) return list;
        try
        {
            var face = new INTERFACE { Size = sizeof(INTERFACE) };
            byte* detail = stackalloc byte[2048];
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref kind, i, ref face); i++)
            {
                *(int*)detail = 8;
                var info = new DEVINFO { Size = sizeof(DEVINFO) };
                if (SetupDiGetDeviceInterfaceDetailW(set, ref face, detail, 2048, out _, ref info)) list.Add((new string((char*)(detail + 4)), info.Inst));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    static uint Policy(uint dev) { uint v = 0, n = 4; return CM_Get_DevNode_Registry_PropertyW(dev, 0x20 /* REMOVAL_POLICY */, out _, &v, ref n, 0) == 0 ? v : 0; }

    static string Text(uint dev, uint property)
    {
        char* s = stackalloc char[256];
        uint n = 512;
        if (CM_Get_DevNode_Registry_PropertyW(dev, property, out _, s, ref n, 0) != 0) return "";
        return new string(s).Replace(" SCSI Disk Device", "").Replace(" USB Device", "").Trim();
    }

    static string IdOf(uint dev) { var sb = new StringBuilder(400); return CM_Get_Device_IDW(dev, sb, sb.Capacity, 0) == 0 ? sb.ToString() : ""; }

    // ---------- 推出 ----------

    /// <summary>
    /// 请 Windows 安全推出：它会先问所有登记过的程序同不同意，再写完缓存、停用设备。
    /// 有程序占着就不成功，什么也不会改变。
    /// </summary>
    public static bool Eject(Disk disk)
    {
        if (CM_Locate_DevNodeW(out uint dev, disk.Id, 0) != 0) return true;   // 已经不在了
        var by = new StringBuilder(512);
        if (CM_Request_Device_EjectW(dev, out int veto, by, by.Capacity, 0) != 0 || veto != 0) return false;
        for (int i = 0; i < 25 && Present(disk); i++) Thread.Sleep(200);   // 盘符消失比返回稍晚一点
        return !Present(disk);
    }

    /// <summary>盘符还在不在。</summary>
    public static bool Present(Disk disk) => disk.Volumes.Any(v => Directory.Exists(v.Letter + "\\"));

    [StructLayout(LayoutKind.Sequential)] struct INTERFACE { public int Size; public Guid Class; public uint Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct DEVINFO { public int Size; public Guid Class; public uint Inst; public IntPtr Reserved; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr sec, uint how, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] static extern bool DeviceIoControl(IntPtr h, uint code, void* i, uint isz, void* o, uint osz, out uint got, IntPtr ov);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevsW(ref Guid kind, string? e, IntPtr wnd, uint flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr dev, ref Guid kind, uint i, ref INTERFACE face);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref INTERFACE face, byte* detail, uint size, out uint need, ref DEVINFO info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out uint parent, uint dev, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_IDW(uint dev, StringBuilder id, int size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint dev, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_Registry_PropertyW(uint dev, uint property, out uint type, void* buffer, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Request_Device_EjectW(uint dev, out int veto, StringBuilder name, int size, uint flags);
}

/// <summary>
/// 哪些程序正在用某个盘。
/// 逐个查别的程序打开的文件时，有的查询会一直等到那个程序的读写结束才返回，取消不了；
/// 所以放在单独的小进程里做（MacDesk.exe --who-uses E:），查完整个进程退出，不会拖住菜单栏。
/// </summary>
internal static unsafe class DriveUsers
{
    public const string Arg = "--who-uses";

    /// <summary>用着这些盘的进程。查不出来时返回空的。</summary>
    public static HashSet<int> Find(IEnumerable<string> letters)
    {
        var pids = new HashSet<int>();
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{Arg} {string.Join(' ', letters)}") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(12000)) { p.Kill(); p.WaitForExit(1000); }
            if (read.Wait(1000)) foreach (var s in read.Result.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(s, out int pid)) pids.Add(pid);
            pids.Remove(p.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or AggregateException) { App.Log(ex); }
        pids.Remove(Environment.ProcessId);
        pids.Remove(0);
        pids.Remove(4);
        return pids;
    }

    /// <summary>小进程的入口：每查到一个就输出一行进程编号。</summary>
    public static void Report(string[] letters)
    {
        using var output = Console.OpenStandardOutput();
        var said = new HashSet<int>();
        void Say(int pid) { lock (said) { if (!said.Add(pid)) return; output.Write(Encoding.ASCII.GetBytes(pid + "\n")); output.Flush(); } }
        try
        {
            // 直接问系统「谁开着这个文件夹」：快，连管理员程序都能查到，但一次只能问一个路径。问根目录和第一层文件夹
            foreach (var l in letters)
            {
                ByPath(l + "\\", Say);
                try { foreach (var dir in new DirectoryInfo(l + "\\").EnumerateDirectories().Take(200)) ByPath(dir.FullName, Say); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            ByImage(letters, Say);
            ByHandle(letters, Say);
        }
        catch (Exception ex) { App.Log(ex); }
        TerminateProcess(new IntPtr(-1), 0);   // 可能有卡住的查询，不等它们
    }

    static void ByPath(string path, Action<int> say)
    {
        IntPtr h = Drives.CreateFileW(path, 0x80 /* READ_ATTRIBUTES */, 7, IntPtr.Zero, 3, 0x02000000 /* BACKUP_SEMANTICS */, IntPtr.Zero);
        if (h == new IntPtr(-1)) return;
        long* io = stackalloc long[2];
        const int Size = 8 + 8 * 1000;
        byte* b = stackalloc byte[Size];
        if (NtQueryInformationFile(h, io, b, Size, 47 /* FileProcessIdsUsingFileInformation */) == 0)
            for (int i = 0, n = *(int*)b; i < n; i++) say((int)((long*)(b + 8))[i]);
        Native.CloseHandle(h);
    }

    /// <summary>从这个盘上启动的程序（比如放在 U 盘里的绿色软件）。</summary>
    static void ByImage(string[] letters, Action<int> say)
    {
        foreach (var p in Process.GetProcesses())
            using (p) if (letters.Any(l => ShellUtil.ProcessInfo((uint)p.Id).exe.StartsWith(l + "\\", StringComparison.OrdinalIgnoreCase))) say(p.Id);
    }

    /// <summary>逐个看各程序打开的文件。</summary>
    static void ByHandle(string[] letters, Action<int> say)
    {
        // 「文件」这一类的编号每个 Windows 版本不一样：自己先打开一个文件，看它是哪一类
        IntPtr sample = Drives.CreateFileW(Environment.ProcessPath!, 0x80, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        byte[] buffer;
        int status;
        uint size = 1 << 24;
        do { buffer = GC.AllocateUninitializedArray<byte>((int)size, true); fixed (byte* p = buffer) status = NtQuerySystemInformation(64 /* SystemExtendedHandleInformation */, p, size, out _); size *= 2; }
        while (status == unchecked((int)0xC0000004) && size <= 1 << 29);
        if (status != 0) return;

        fixed (byte* p = buffer)
        {
            long count = *(long*)p;
            var all = (HANDLEINFO*)(p + 16);
            int me = Environment.ProcessId, type = -1;
            for (long i = 0; i < count; i++) if (all[i].Pid == me && all[i].Handle == sample) { type = all[i].Type; break; }
            if (type < 0) return;

            var byPid = new Dictionary<int, List<IntPtr>>();
            for (long i = 0; i < count; i++)
                if (all[i].Type == type && (int)all[i].Pid is var pid && pid != me && pid > 4) (byPid.TryGetValue(pid, out var l) ? l : byPid[pid] = new()).Add(all[i].Handle);

            Parallel.ForEach(byPid, new ParallelOptions { MaxDegreeOfParallelism = 4 }, pair =>
            {
                IntPtr process = Native.OpenProcess(0x40 /* DUP_HANDLE */, false, (uint)pair.Key);
                if (process == IntPtr.Zero) return;   // 管理员程序、系统服务
                var probe = new Probe();
                foreach (var handle in pair.Value)
                {
                    if (!DuplicateHandle(process, handle, new IntPtr(-1), out IntPtr mine, 0, false, 2 /* SAME_ACCESS */)) continue;
                    string? path = probe.PathOf(mine, 150, out bool stuck);
                    if (stuck) { probe = new Probe(); continue; }
                    if (path != null && letters.Any(l => path.StartsWith(@"\\?\" + l, StringComparison.OrdinalIgnoreCase))) { say(pair.Key); break; }
                }
                probe.Dispose();
                Native.CloseHandle(process);
            });
        }
    }

    /// <summary>在另一个线程里查文件路径，查太久就丢下它不管。</summary>
    sealed class Probe : IDisposable
    {
        readonly SemaphoreSlim go = new(0), ready = new(0);
        IntPtr handle;
        string? path;
        bool quit;

        public Probe() => new Thread(Run) { IsBackground = true }.Start();

        public string? PathOf(IntPtr h, int wait, out bool stuck)
        {
            handle = h; path = null;
            go.Release();
            stuck = !ready.Wait(wait);
            return stuck ? null : path;
        }

        void Run()
        {
            char* s = stackalloc char[1024];
            while (true)
            {
                go.Wait();
                if (quit) return;
                if (GetFileType(handle) == 1 /* 磁盘文件 */ && GetFinalPathNameByHandleW(handle, s, 1024, 0) is > 0 and < 1024) path = new string(s);
                Native.CloseHandle(handle);
                ready.Release();
            }
        }

        public void Dispose() { quit = true; go.Release(); }
    }

    [StructLayout(LayoutKind.Sequential)] struct HANDLEINFO { public IntPtr Object; public long Pid; public IntPtr Handle; public uint Access; public ushort Trace, Type; public uint Attributes, Reserved; }

    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int kind, byte* buffer, uint size, out uint need);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationFile(IntPtr h, long* io, byte* buffer, int size, int kind);
    [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr from, IntPtr h, IntPtr to, out IntPtr mine, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint GetFinalPathNameByHandleW(IntPtr h, char* path, uint size, uint flags);
}
