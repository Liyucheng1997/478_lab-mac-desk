using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 安全推出移动硬盘：先直接请 Windows 推出；有程序占着，就请它们正常退出再推一次，最后告诉用户能不能拔。
/// 从不强制结束程序——没保存的文件比推出硬盘重要。
/// </summary>
internal static class Ejector
{
    /// <param name="Pids">占着硬盘的进程；同一个程序的合在一起。</param>
    public record User(string Exe, List<int> Pids)
    {
        public string Key => Exe.ToLowerInvariant();
        public string Image => System.IO.Path.GetFileName(Exe);
        public bool IsExplorer => Exe.Equals(ShellUtil.ExplorerPath, StringComparison.OrdinalIgnoreCase);
        public bool IsBot => Image.Equals("MyAIBot.exe", StringComparison.OrdinalIgnoreCase);
        public bool IsPlayer => Image.Equals("听音.exe", StringComparison.OrdinalIgnoreCase);
        /// <summary>Windows 自带的程序，大多是没有窗口的服务，请不走。</summary>
        public bool IsWindows => Exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);
        /// <summary>资源管理器和「我的 AI Bot」（1.20.1 起）会在推出时自己松手，不用退出。</summary>
        public bool LetsGo => IsExplorer || IsBot;
    }

    // ---------- 现在插着哪些 ----------

    public static List<Drives.Disk> Now { get; private set; } = [];
    /// <summary>插拔了硬盘，或者开始 / 结束推出。在界面线程上触发。</summary>
    public static event Action? Changed;
    /// <summary>正在推出的设备。</summary>
    public static string? Busy { get; private set; }
    /// <summary>正在做的那一步，给面板显示。</summary>
    public static string Step { get; private set; } = "";

    static DispatcherTimer? soon;
    static bool reading, again;

    /// <summary>有设备变化时系统会连着发好几个消息，等安静下来再读一次。</summary>
    public static void RefreshSoon(int delay = 400)
    {
        if (soon == null) { soon = new DispatcherTimer(); soon.Tick += (_, _) => { soon.Stop(); Refresh(); }; }
        soon.Stop();
        soon.Interval = TimeSpan.FromMilliseconds(delay);
        soon.Start();
    }

    static async void Refresh()
    {
        if (reading) { again = true; return; }
        reading = true;
        try { Now = await Task.Run(Drives.List); Changed?.Invoke(); }
        catch (Exception ex) { App.Log(ex); }
        finally { reading = false; }
        if (again) { again = false; RefreshSoon(); }
    }

    /// <summary>哪些程序在用这个盘。</summary>
    public static List<User> UsersOf(Drives.Disk disk) => Group(DriveUsers.Find(disk.Volumes.Select(v => v.Letter)));

    static List<User> Group(IEnumerable<int> pids) => pids.Select(p => (pid: p, ShellUtil.ProcessInfo((uint)p).exe))
        .GroupBy(x => x.exe, StringComparer.OrdinalIgnoreCase).Select(g => new User(g.Key, g.Select(x => x.pid).ToList())).ToList();

    public static string NameOf(User u) => u.Exe.Length > 0 ? App.Tracker.NameFor(u.Key, u.Exe) : "一个系统程序";

    // ---------- 推出 ----------

    public static async void Start(Drives.Disk disk)
    {
        if (Busy != null) return;
        Busy = disk.Id;
        var ui = Dispatcher.CurrentDispatcher;
        var closed = new List<User>();   // 被我们请退出的，重试时接着记
        try
        {
            while (true)
            {
                Say(ui, "正在推出…");
                var left = await Task.Run(() => Work(disk, closed, s => Say(ui, s)));
                if (left == null) break;
                Say(ui, "没有推出");
                string who = string.Join("、", left.Select(u => $"“{NameOf(u)}”").Distinct());
                bool retry = who.Length > 0
                    ? App.Ask($"“{disk.Name}”还在使用中", $"{who}还占着它，现在先别拔。\n\n可能有文件没保存，或者它在等你确认。处理好以后点“重试”。", "重试")
                    : App.Ask($"“{disk.Name}”没有推出", "没有查到是哪个程序占着它，现在先别拔。\n\n可以等一会儿再重试，或者关机后再拔。", "重试");
                if (!retry) return;
            }
            closed.RemoveAll(u => u.Pids.Any(p => Alive(p, u)));   // 只关了文件、没有退出的不算
            var back = closed.Where(u => u.IsPlayer || u.IsBot).ToList();
            foreach (var u in back) Reopen(u);
            var names = closed.Except(back).Select(u => $"“{NameOf(u)}”").Distinct().ToList();
            Done(ui);
            App.Info("可以拔下来了", $"“{disk.Name}”已经安全推出。" + (names.Count > 0 ? $"\n\n为了推出它，退出了{string.Join("、", names)}。" : ""));
        }
        catch (Exception ex) { App.Log(ex); }
        finally { Done(ui); }
    }

    static void Say(Dispatcher ui, string step) => ui.BeginInvoke(() => { if (Busy == null) return; Step = step; Changed?.Invoke(); });

    static void Done(Dispatcher ui)
    {
        if (Busy == null) return;
        Busy = null;
        Step = "";
        Changed?.Invoke();
        RefreshSoon(100);
    }

    /// <summary>推出成功返回 null，否则返回还占着它的程序。</summary>
    internal static List<User>? Work(Drives.Disk disk, List<User> closed, Action<string> say)
    {
        List<User> blockers = [];
        for (int round = 0; round < 3; round++)
        {
            var since = DateTime.UtcNow;
            if (Drives.Eject(disk)) return null;
            blockers = Blockers(disk, since);

            bool asked = false;
            foreach (var u in blockers)
            {
                if (u.IsExplorer) { LeaveFolders(disk); asked = true; continue; }
                say($"正在退出“{System.IO.Path.GetFileNameWithoutExtension(u.Image)}”…");
                if (!Ask(u)) continue;
                asked = true;
                if (closed.All(c => c.Key != u.Key)) closed.Add(u);
            }
            // 没有谁能请走：可能只是杀毒软件、索引正好在读，稍等再试
            bool gone = true;
            if (asked) gone = WaitGone(blockers.Where(u => !u.IsExplorer), 8000); else Thread.Sleep(1200);
            say("正在推出…");
            if (!gone) return Drives.Eject(disk) ? null : blockers;   // 多半在等用户保存，再催也没用
        }
        return Drives.Eject(disk) ? null : blockers;
    }

    /// <summary>
    /// 是谁不让推出。Windows 每次被拦都会在系统日志里记下是哪个进程，最准，管理员程序也有；
    /// 日志里没有时再自己查。
    /// </summary>
    static List<User> Blockers(Drives.Disk disk, DateTime since)
    {
        var pids = new HashSet<int>();
        for (int i = 0; i < 5; i++)
        {
            Thread.Sleep(150);   // 日志比返回稍晚一点
            foreach (int p in Vetoers(since)) pids.Add(p);
            if (pids.Count > 0 && i > 0) break;
        }
        var found = Group(pids.Where(p => p != Environment.ProcessId));
        return found.Count > 0 ? found : UsersOf(disk).Where(u => !u.LetsGo).ToList();
    }

    static List<int> Vetoers(DateTime since)
    {
        var pids = new List<int>();
        try
        {
            string when = since.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
            using var log = new EventLogReader(new EventLogQuery("System", PathType.LogName, $"*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] and EventID=225 and TimeCreated[@SystemTime>='{when}']]]"));
            while (log.ReadEvent() is { } e)
                using (e) if (e.Properties.Count > 0 && Convert.ToInt64(e.Properties[0].Value) is > 4 and < int.MaxValue and var pid) pids.Add((int)pid);
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidCastException or FormatException) { App.Log(ex); }
        return pids;
    }

    // ---------- 请程序退出 ----------

    /// <summary>请它正常退出。没有办法请（没有窗口的后台程序）时返回 false。</summary>
    static bool Ask(User u)
    {
        if (u.IsBot && AiBot.Quit()) return true;
        if (u.IsPlayer)   // 它关窗口可能只是缩到托盘，要用命令行请
        {
            try { Process.Start(new ProcessStartInfo(u.Exe, "--quit") { UseShellExecute = true })?.Dispose(); return true; }
            catch (Exception ex) { App.Log(ex); }
        }
        // 占着文件的可能是子进程（浏览器、Electron 应用），窗口在上级进程里；只往上找同一个程序，不牵连别的窗口
        var family = new HashSet<int>(u.Pids);
        foreach (int pid in u.Pids)
            for (int p = Parent(pid), i = 0; p > 4 && i < 6 && ShellUtil.ProcessInfo((uint)p).exe.Equals(u.Exe, StringComparison.OrdinalIgnoreCase); p = Parent(p), i++) family.Add(p);
        bool any = false;
        Native.EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (family.Contains((int)pid) && Native.IsWindowVisible(h) && Native.GetWindow(h, 4 /* GW_OWNER */) == IntPtr.Zero) any |= Native.PostMessageW(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
        return any;
    }

    static bool Alive(int pid, User u) => ShellUtil.ProcessInfo((uint)pid).exe is { Length: > 0 } exe && exe.Equals(u.Exe, StringComparison.OrdinalIgnoreCase);

    static bool WaitGone(IEnumerable<User> users, int limit)
    {
        var clock = Stopwatch.StartNew();
        foreach (var u in users)
            foreach (int pid in u.Pids)
                while (clock.ElapsedMilliseconds < limit && Alive(pid, u)) Thread.Sleep(100);
        Thread.Sleep(200);
        return clock.ElapsedMilliseconds < limit;
    }

    /// <summary>正在看这个盘的资源管理器窗口退回「此电脑」。不关窗口：同一个窗口里可能还开着别的标签页。</summary>
    static void LeaveFolders(Drives.Disk disk)
    {
        var t = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                foreach (dynamic w in shell.Windows())
                {
                    try
                    {
                        string at = w.Document.Folder.Self.Path;
                        if (disk.Volumes.Any(v => at.StartsWith(v.Letter, StringComparison.OrdinalIgnoreCase))) w.Navigate("shell:MyComputerFolder");
                    }
                    catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }   // 不是文件夹窗口
                }
            }
            catch (Exception ex) { App.Log(ex); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(4000);
    }

    /// <summary>硬盘已经推出，把自己的软件重新打开。听音最小化启动（1.6.1 起支持），不挡着正在用的窗口。</summary>
    static void Reopen(User u)
    {
        try { Process.Start(new ProcessStartInfo(u.Exe, u.IsPlayer ? "--background" : "") { UseShellExecute = true, WorkingDirectory = System.IO.Path.GetDirectoryName(u.Exe) })?.Dispose(); }
        catch (Exception ex) { App.Log(ex); }
    }

    static unsafe int Parent(int pid)
    {
        IntPtr h = Native.OpenProcess(0x1000, false, (uint)pid);
        if (h == IntPtr.Zero) return 0;
        long* info = stackalloc long[6];
        int ok = NtQueryInformationProcess(h, 0, info, 48, out _);
        Native.CloseHandle(h);
        return ok == 0 ? (int)info[5] : 0;
    }

    [DllImport("ntdll.dll")] static extern unsafe int NtQueryInformationProcess(IntPtr h, int kind, long* info, int size, out int need);
}
