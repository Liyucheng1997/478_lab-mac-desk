using System.Runtime.InteropServices;
using System.Windows;

namespace MacDesk;

/// <summary>
/// 电脑状态：处理器、内存、显卡、磁盘、网络。和任务管理器读同一套系统计数器，数字对得上。
/// 后台线程每两秒读一次；历史只在界面线程上用。不读温度：查询独显会让它一直醒着，笔记本费电。
/// </summary>
internal static class SysStats
{
    public const int Every = 2, Keep = 60;   // 秒；保留多少次

    /// <summary>读不到的是 NaN。</summary>
    public record Gpu(string Name, bool Integrated, double Load, double Vram);
    public record Snap(double Cpu, double Ghz, int Processes, double MemUsed, double MemTotal, List<Gpu> Gpus, double Disk, double Read, double Write, double Down, double Up)
    {
        public double Mem => MemUsed / MemTotal * 100;
        public double GpuLoad => Gpus.Count == 0 ? double.NaN : Gpus.Max(g => g.Load);
    }

    public static readonly List<Snap> History = new();
    public static Snap? Now => History.Count > 0 ? History[^1] : null;
    public static event Action? Updated;

    static CancellationTokenSource? run;

    public static void Start(int delay = 0)
    {
        if (run != null) return;
        run = new();
        var token = run.Token;
        new Thread(() => Loop(token, delay)) { IsBackground = true, Name = "Stats" }.Start();
    }

    /// <summary>不显示的时候完全不读。历史清空，免得曲线把中间没读的一段接在一起。</summary>
    public static void Stop() { run?.Cancel(); run = null; History.Clear(); }

    static void Loop(CancellationToken token, int delay)
    {
        if (token.WaitHandle.WaitOne(delay)) return;
        try
        {
            using var reader = new Reader();
            int wait = 500;   // 速率要读两次才有，第一次早点补上
            while (!token.WaitHandle.WaitOne(wait))
            {
                wait = Every * 1000;
                var s = reader.Next();
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (token.IsCancellationRequested) return;
                    History.Add(s);
                    if (History.Count > Keep) History.RemoveAt(0);
                    Updated?.Invoke();
                });
            }
        }
        catch (Exception ex) { App.Log(ex); }
    }

    // ---------- 读取 ----------

    internal sealed class Reader : IDisposable
    {
        readonly IntPtr query, cpu, perf, freq, idle, read, write, gpu, vram;
        readonly List<(string luid, string name, double vram)> adapters = new();
        readonly HashSet<string> seen = new();
        (long at, ulong down, ulong up) net;

        public Reader()
        {
            PdhOpenQueryW(null, IntPtr.Zero, out query);
            cpu = Add(@"\Processor Information(_Total)\% Processor Utility");
            perf = Add(@"\Processor Information(_Total)\% Processor Performance");
            freq = Add(@"\Processor Information(_Total)\Processor Frequency");
            idle = Add(@"\PhysicalDisk(*)\% Idle Time");
            read = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            write = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            gpu = Add(@"\GPU Engine(*)\Utilization Percentage");
            vram = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
            PdhCollectQueryData(query);
            net = Network();
        }

        public void Dispose() => PdhCloseQuery(query);

        IntPtr Add(string path) => PdhAddEnglishCounterW(query, path, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;

        public Snap Next()
        {
            PdhCollectQueryData(query);
            var p = new PERFINFO { cb = (uint)Marshal.SizeOf<PERFINFO>() };
            K32GetPerformanceInfo(ref p, p.cb);
            double page = (double)p.PageSize, total = (double)p.PhysicalTotal * page, free = (double)p.PhysicalAvailable * page;

            var disks = Many(idle).Where(d => d.name != "_Total").Select(d => 100 - d.value).ToList();   // 各块盘里最忙的那块，平均值会把它稀释掉
            var was = net;
            net = Network();
            double sec = Math.Max(0.001, (net.at - was.at) / 1000.0);
            double Rate(ulong now, ulong old) => now >= old ? (now - old) / sec : 0;   // 网卡断开重连后会从零数起

            return new Snap(Percent(One(cpu)), One(freq) * One(perf) / 100 / 1000, (int)p.ProcessCount, total - free, total, Gpus(),
                disks.Count == 0 ? double.NaN : Percent(disks.Max()), One(read), One(write), Rate(net.down, was.down), Rate(net.up, was.up));
        }

        static double Percent(double v) => double.IsNaN(v) ? v : Math.Clamp(v, 0, 100);

        /// <summary>同一个引擎上各进程的占用加起来，再取最忙的引擎——任务管理器也是这么算的。</summary>
        List<Gpu> Gpus()
        {
            var engines = new Dictionary<(string luid, string engine), double>();
            foreach (var (name, value) in Many(gpu))   // pid_1234_luid_0x00000000_0x0000D3F5_phys_0_eng_0_engtype_3D
            {
                int at = name.IndexOf("luid_", StringComparison.Ordinal), phys = name.IndexOf("_phys_", StringComparison.Ordinal);
                if (at < 0 || phys < at) continue;
                var key = (name[(at + 5)..phys].ToUpperInvariant(), name[phys..]);
                engines[key] = engines.GetValueOrDefault(key) + value;
            }
            if (engines.Keys.Any(k => !seen.Contains(k.luid)))   // 第一次，或者换了驱动、插拔了显卡
            {
                foreach (var k in engines.Keys) seen.Add(k.luid);
                adapters.Clear();
                adapters.AddRange(Adapters());
            }
            var memory = Many(vram);
            return adapters.Select(a => new Gpu(a.name, a.vram < 1L << 30,
                Percent(engines.Where(e => e.Key.luid == a.luid).Select(e => e.Value).DefaultIfEmpty(0).Max()),
                memory.Where(m => m.name.Contains(a.luid, StringComparison.OrdinalIgnoreCase)).Sum(m => m.value))).ToList();
        }

        static double One(IntPtr counter) =>
            counter != IntPtr.Zero && PdhGetFormattedCounterValue(counter, 0x8200 /* DOUBLE | NOCAP100 */, IntPtr.Zero, out var v) == 0 && v.status is 0 or 1 ? v.value : double.NaN;

        static unsafe List<(string name, double value)> Many(IntPtr counter)
        {
            var list = new List<(string, double)>();
            uint size = 0;
            if (counter == IntPtr.Zero || PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out _, null) != 0x800007D2 /* PDH_MORE_DATA */) return list;
            var buffer = new byte[size];
            fixed (byte* p = buffer)
            {
                if (PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out uint count, p) != 0) return list;
                for (var i = (ITEM*)p; count-- > 0; i++) if (i->v.status is 0 or 1) list.Add((new string(i->name), i->v.value));
            }
            return list;
        }

        /// <summary>只算真实网卡：虚拟网卡（VPN、WSL）的流量最后还是走真实网卡，加起来就重复了。</summary>
        static unsafe (long at, ulong down, ulong up) Network()
        {
            ulong down = 0, up = 0;
            if (GetIfTable2(out byte* table) == 0)
            {
                byte* row = table + 8;
                for (uint n = *(uint*)table; n > 0; n--, row += 1352 /* sizeof(MIB_IF_ROW2) */)
                {
                    if ((row[1152] & 3) != 1) continue;   // 是硬件，而且不是叠在上面的过滤驱动
                    down += *(ulong*)(row + 1208);
                    up += *(ulong*)(row + 1280);
                }
                FreeMibTable(table);
            }
            return (Environment.TickCount64, down, up);
        }

        /// <summary>显卡的名字和显存。计数器里只有编号（LUID），要靠 DXGI 对上名字。</summary>
        static unsafe List<(string luid, string name, double vram)> Adapters()
        {
            var list = new List<(string, string, double)>();
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out var factory) != 0) return list;
            byte* d = stackalloc byte[312];   // DXGI_ADAPTER_DESC1
            for (uint i = 0; ; i++)
            {
                IntPtr a;
                if (((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)(*(void***)factory)[12])(factory, i, &a) != 0) break;   // EnumAdapters1
                if (((delegate* unmanaged<IntPtr, byte*, int>)(*(void***)a)[10])(a, d) == 0 && (*(uint*)(d + 304) & 2) == 0 /* 软件渲染 */)
                    list.Add(($"0x{*(uint*)(d + 300):X8}_0x{*(uint*)(d + 296):X8}".ToUpperInvariant(), new string((char*)d), *(ulong*)(d + 272)));
                Marshal.Release(a);
            }
            Marshal.Release(factory);
            return list.OrderByDescending(x => x.Item3).ToList();
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct VALUE { public uint status; public double value; }
    [StructLayout(LayoutKind.Sequential)] unsafe struct ITEM { public char* name; public VALUE v; }
    [StructLayout(LayoutKind.Sequential)]
    struct PERFINFO
    {
        public uint cb; public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out VALUE value);
    [DllImport("pdh.dll")] static extern unsafe uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, byte* items);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("kernel32.dll")] static extern bool K32GetPerformanceInfo(ref PERFINFO info, uint size);
    [DllImport("iphlpapi.dll")] static extern unsafe int GetIfTable2(out byte* table);
    [DllImport("iphlpapi.dll")] static extern unsafe void FreeMibTable(byte* table);
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
}

/// <summary>正在运行的程序各占多少处理器和内存。同一个程序的多个进程合在一起。只在后台线程用。</summary>
internal sealed class ProcessUsage
{
    /// <param name="Key">和 AppTracker 一样：AUMID 或 exe 全路径（小写）；系统进程读不到路径，用进程名。</param>
    public record Group(string Key, string Exe, string? Aumid, string Image, double Cpu, double Memory, List<int> Pids);

    readonly Dictionary<(int pid, long born), (string exe, string? aumid)> known = new();
    Dictionary<(int pid, long born), long> times = new();
    long at;

    public unsafe List<Group> Read()
    {
        uint size = 1 << 20;
        byte[] buffer;
        int status;
        do { buffer = new byte[size]; fixed (byte* p = buffer) status = NtQuerySystemInformation(5 /* SystemProcessInformation */, p, size, out uint need); size *= 2; }
        while (status == unchecked((int)0xC0000004) /* STATUS_INFO_LENGTH_MISMATCH */ && size < 1 << 28);
        if (status != 0) return [];

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double span = at == 0 ? 0 : System.Diagnostics.Stopwatch.GetElapsedTime(at, now).Ticks * (double)Environment.ProcessorCount;
        at = now;
        var fresh = new Dictionary<(int, long), long>();
        var apps = new Dictionary<string, Group>();
        fixed (byte* start = buffer)
        {
            for (byte* p = start; ; p += *(uint*)p)
            {
                int pid = (int)*(long*)(p + 80);
                if (pid != 0)   // 0 是「系统空闲」
                {
                    var id = (pid, *(long*)(p + 32));
                    long used = *(long*)(p + 40) + *(long*)(p + 48);
                    fresh[id] = used;
                    if (!known.TryGetValue(id, out var info)) known[id] = info = ShellUtil.ProcessInfo((uint)pid);
                    string image = new((char*)*(byte**)(p + 64), 0, *(ushort*)(p + 56) / 2);
                    string key = (info.aumid ?? (info.exe.Length > 0 ? info.exe : image)).ToLowerInvariant();
                    double cpu = span > 0 ? Math.Max(0, used - times.GetValueOrDefault(id, used)) / span * 100 : double.NaN;
                    var app = apps.GetValueOrDefault(key) ?? new Group(key, info.exe, info.aumid, image, 0, 0, []);
                    app.Pids.Add(pid);
                    apps[key] = app with { Cpu = app.Cpu + cpu, Memory = app.Memory + *(long*)(p + 8) };   // 专用工作集，和任务管理器的「内存」一致
                }
                if (*(uint*)p == 0) break;
            }
        }
        times = fresh;
        foreach (var gone in known.Keys.Where(k => !fresh.ContainsKey(k)).ToList()) known.Remove(gone);
        return apps.Values.ToList();
    }

    /// <summary>强制结束一个程序的所有进程。返回还剩几个没结束掉。</summary>
    public static int Kill(Group app)
    {
        int left = 0;
        foreach (int pid in app.Pids)
        {
            var (exe, aumid) = ShellUtil.ProcessInfo((uint)pid);
            if ((aumid ?? exe).ToLowerInvariant() != app.Key) continue;   // 已经自己退出，编号可能给了别的程序
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.Kill(); if (!p.WaitForExit(2000)) left++; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Exception ex) { App.Log(ex); left++; }
        }
        return left;
    }

    [DllImport("ntdll.dll")] static extern unsafe int NtQuerySystemInformation(int kind, byte* buffer, uint size, out uint need);
}
