using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDesk.Boot;

/// <summary>
/// 开机先导：登录时由计划任务最先启动，再由它拉起 MacDesk.exe。
///
/// 刚登录时整台电脑都在抢资源，.NET 程序光加载就可能要十秒，这段时间露出来的是 Windows 桌面。
/// 这个小程序几乎不用加载什么，它做两件事：任务栏和桌面图标一出现就藏起来；
/// 把 MacDesk 上次保存的界面画面（菜单栏、程序坞、桌面分组）先摆上，配一个倒计时提示，等 MacDesk 准备好就淡出退场。
/// MacDesk 没起来的话，把任务栏和图标还回去。
/// </summary>
static unsafe class Program
{
    static readonly long began = Stopwatch.GetTimestamp();
    static readonly StringBuilder log = new();
    static readonly List<Layer> layers = new();

    static int Main(string[] args)
    {
        if (args.Length == 0) return 1;
        string? test = Environment.GetEnvironmentVariable("MACDESK_DIR");
        string dir = test is { Length: > 0 } ? test : Path.Combine(Environment.GetEnvironmentVariable("APPDATA") ?? "", "MacDesk");
        string tag = test is { Length: > 0 } ? "." + test.ToLowerInvariant().Replace('\\', '/') : "";   // 和 Settings.DebugTag 一致

        // 已经在运行就没有事做
        nint running = OpenMutexW(0x00100000 /* SYNCHRONIZE */, false, "MacDesk.SingleInstance" + tag);
        if (running != 0) { CloseHandle(running); return 0; }

        SetProcessDpiAwarenessContext(-4);
        Mark("先导启动");
        nint ready = CreateEventW(0, true, false, "MacDesk.Ready" + tag);

        // 创建进程要等杀毒软件扫完几十 MB 的主程序，放到另一个线程，别耽误画面
        nint process = 0;
        bool failed = false;
        new Thread(() => { process = Launch(args[0]); failed = process == 0; Mark(failed ? "主程序启动失败" : "主程序进程建好"); }) { IsBackground = true }.Start();

        bool hideTaskbar = true, hideIcons = true;
        try
        {
            string cfg = File.ReadAllText(Path.Combine(dir, "settings.json"));
            hideTaskbar = !cfg.Contains("\"HideTaskbar\": false");
            hideIcons = !cfg.Contains("\"DesktopBoxes\": false");
        }
        catch { }

        // 每种分辨率各有一份画面；没有当前这种的或者坏了也没关系，照样负责藏任务栏
        string screen = $"{GetSystemMetrics(0)}x{GetSystemMetrics(1)}";
        try { LoadLayers(Path.Combine(dir, $"boot-{screen}.bin")); foreach (var l in layers) l.Show(); Mark($"画面显示 {screen} {layers.Count} 层"); }
        catch (Exception e) { Mark($"没有可用的画面 {screen} {e.GetType().Name}"); }

        Hint? hint = null;
        try
        {
            int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
            double scale = GetDpiForSystem() / 96.0;
            // 程序坞的画面四周留了 34 的投影边；没有程序坞就放在靠近屏幕底部的地方
            int above = layers.FirstOrDefault(l => l.Top && l.Y > sh / 2) is { } dock ? dock.Y + (int)(34 * scale) : sh - (int)(70 * scale);
            hint = new Hint(sw, above - (int)(22 * scale), scale, Hint.Estimate(Path.Combine(dir, "boot.log")));
            hint.Paint(Elapsed, false, 1);
            hint.Show();
        }
        catch (Exception e) { Mark("提示没画出来 " + e.GetType().Name); }

        bool took = Hold(ready, () => process, () => failed, hideTaskbar, hideIcons, hint);
        if (took)
        {
            Mark("交接");
            foreach (var l in layers) Win.LetClicksThrough(l.Hwnd);
            hint?.LetClicksThrough();
            for (int a = 5; a >= 0; a--) { foreach (var l in layers) l.Paint((byte)(a * 51)); hint?.Paint(Elapsed, true, 1); Thread.Sleep(22); }
            if (hint != null)
            {
                hint.KeepPlace();
                Thread.Sleep(1100);
                for (int a = 9; a >= 0; a--) { hint.Paint(Elapsed, true, a / 10.0); Thread.Sleep(18); }
            }
        }
        else
        {
            Mark("主程序没有就绪，恢复原样");
            if (hideTaskbar) ShowWindow(FindWindowW("Shell_TrayWnd", null), 8);
            if (hideIcons && Icons() is not 0 and var icons) ShowWindow(icons, 8);
        }
        foreach (var l in layers) Win.Destroy(l.Hwnd);
        hint?.Close();
        WriteLog(dir);
        return 0;
    }

    /// <summary>守着，直到 MacDesk 说准备好了。它退出了或者等太久返回 false。</summary>
    static bool Hold(nint ready, Func<nint> process, Func<bool> failed, bool hideTaskbar, bool hideIcons, Hint? hint)
    {
        bool sawTray = false, sawIcons = false;
        for (int i = 0; ; i++)
        {
            if (WaitForSingleObject(ready, 8) == 0) return true;
            while (PeekMessageW(out var m, 0, 0, 0, 1)) { TranslateMessage(m); DispatchMessageW(m); }
            if (hideTaskbar && FindWindowW("Shell_TrayWnd", null) is not 0 and var tray && IsWindowVisible(tray))
            {
                ShowWindowAsync(tray, 0);
                if (!sawTray) { sawTray = true; Mark("藏起任务栏"); }
            }
            if (hideIcons && Icons() is not 0 and var icons && IsWindowVisible(icons))
            {
                ShowWindowAsync(icons, 0);
                if (!sawIcons) { sawIcons = true; Mark("藏起桌面图标"); }
            }
            if (Win.Clicked) { Win.Clicked = false; hint?.Nudge(); }
            if (i % 3 == 0) hint?.Paint(Elapsed, false, 1);
            if (i % 12 == 0) { foreach (var l in layers) l.KeepPlace(); hint?.KeepPlace(); }
            if (failed() || process() is not 0 and var p && WaitForSingleObject(p, 0) == 0 || Stopwatch.GetElapsedTime(began).TotalSeconds > 90) return false;
        }
    }

    static double Elapsed => Stopwatch.GetElapsedTime(began).TotalMilliseconds;

    static nint Icons()
    {
        nint view = FindWindowExW(FindWindowW("Progman", null), 0, "SHELLDLL_DefView", null);
        for (nint w = 0; view == 0 && (w = FindWindowExW(0, w, "WorkerW", null)) != 0;) view = FindWindowExW(w, 0, "SHELLDLL_DefView", null);
        return view == 0 ? 0 : FindWindowExW(view, 0, "SysListView32", null);
    }

    static nint Launch(string exe)
    {
        var si = new STARTUPINFO { cb = sizeof(STARTUPINFO) };
        fixed (char* cmd = $"\"{exe}\" --booted\0")
        {
            if (!CreateProcessW(exe, cmd, 0, 0, false, 0, 0, null, &si, out var pi)) return 0;
            CloseHandle(pi.Thread);
            return pi.Process;
        }
    }

    static void Mark(string what) { lock (log) log.Append(log.Length > 0 ? " | " : "").Append(what).Append(' ').Append((int)Stopwatch.GetElapsedTime(began).TotalMilliseconds); }

    static void WriteLog(string dir)
    {
        try
        {
            string file = Path.Combine(dir, "boot.log");
            var old = File.Exists(file) ? File.ReadAllLines(file) : [];
            lock (log) File.WriteAllLines(file, old.TakeLast(19).Append($"[{DateTime.Now - Stopwatch.GetElapsedTime(began):yyyy-MM-dd HH:mm:ss.f}] {log} (毫秒)"));
        }
        catch { }
    }

    // ---------- 画面 ----------

    /// <summary>格式见 MacDesk 的 Snapshot.cs：文件头 MDB1、屏幕宽高、层数，每层是位置、大小和压缩过的预乘 BGRA。</summary>
    static void LoadLayers(string file)
    {
        using var r = new BinaryReader(new MemoryStream(File.ReadAllBytes(file)));
        if (r.ReadUInt32() != 0x3142444D) throw new InvalidDataException();
        if (r.ReadInt32() != GetSystemMetrics(0) || r.ReadInt32() != GetSystemMetrics(1)) throw new InvalidDataException();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            bool top = r.ReadInt32() == 1;
            int x = r.ReadInt32(), y = r.ReadInt32(), w = r.ReadInt32(), h = r.ReadInt32();
            var data = r.ReadBytes(r.ReadInt32());
            if (w <= 0 || h <= 0 || w > 16384 || h > 16384) throw new InvalidDataException();
            var layer = new Layer(top, x, y, w, h);
            using var z = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
            z.ReadExactly(new Span<byte>((void*)layer.Bits, w * h * 4));
            layers.Add(layer);
        }
    }

    /// <summary>一块画面。top：置顶（菜单栏、程序坞）；否则压在最底下，正好在桌面上面。</summary>
    sealed class Layer
    {
        public readonly nint Hwnd, Bits;
        readonly nint dc;
        readonly bool top;
        readonly int x, y, w, h;

        public Layer(bool top, int x, int y, int w, int h)
        {
            (this.top, this.x, this.y, this.w, this.h) = (top, x, y, w, h);
            Hwnd = Win.Create(top, x, y, w, h);
            dc = Win.Canvas(w, h, out Bits);
        }

        public bool Top => top;
        public int Y => y;
        public void Show() { Paint(255); Win.Show(Hwnd); KeepPlace(); }
        public void Paint(byte alpha) => Win.Push(Hwnd, dc, x, y, w, h, alpha);
        public void KeepPlace() { if (top) Win.Raise(Hwnd); else Win.Sink(Hwnd); }
    }

    // ---------- 系统接口 ----------

    struct POINT { public int X, Y; }
    struct MSG { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public POINT At; public uint Pad; }
    struct STARTUPINFO { public int cb; public nint R, Desktop, Title; public int X, Y, W, H, Cx, Cy, Fill, Flags; public short Show, R2; public nint R3, In, Out, Err; }
    struct PROCESS_INFORMATION { public nint Process, Thread; public int Pid, Tid; }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern nint OpenMutexW(uint access, bool inherit, string name);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern nint CreateEventW(nint sa, bool manual, bool initial, string name);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool CreateProcessW(string exe, char* cmd, nint pa, nint ta, bool inherit, uint flags, nint env, string? dir, STARTUPINFO* si, out PROCESS_INFORMATION pi);
    [DllImport("user32")] static extern bool SetProcessDpiAwarenessContext(nint c);
    [DllImport("user32")] static extern int GetSystemMetrics(int i);
    [DllImport("user32")] static extern uint GetDpiForSystem();
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowW(string cls, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindowExW(nint parent, nint after, string cls, string? title);
    [DllImport("user32")] static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] static extern bool ShowWindow(nint h, int cmd);
    [DllImport("user32")] static extern bool ShowWindowAsync(nint h, int cmd);
    [DllImport("user32")] static extern bool PeekMessageW(out MSG m, nint h, uint min, uint max, uint remove);
    [DllImport("user32")] static extern bool TranslateMessage(in MSG m);
    [DllImport("user32")] static extern nint DispatchMessageW(in MSG m);
}
