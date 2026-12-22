using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>跟踪「会出现在任务栏上的窗口」以及当前前台应用。</summary>
public class AppTracker
{
    public record Win(IntPtr Hwnd, string Key, string Exe, string? Aumid, string Title);

    public List<Win> Windows { get; private set; } = new();
    /// <summary>最近一个不属于本程序的前台窗口；桌面在前台时为 null。</summary>
    public Win? ForegroundWin { get; private set; }
    public event Action? Changed;
    /// <summary>每次检查完都触发（切换前台窗口时立即，其余约 0.8 秒一次）。</summary>
    public event Action? Refreshed;

    readonly Dictionary<IntPtr, (string key, string exe, string? aumid)> cache = new();
    readonly Dictionary<string, string> nameCache = new();
    readonly uint ownPid = (uint)Environment.ProcessId;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(800) };
    Native.WinEventProc? hookProc;
    IntPtr hook;
    string signature = "";

    static readonly HashSet<string> ShellClasses = new() { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    public void Start()
    {
        hookProc = (_, _, _, _, _, _, _) => Refresh();
        hook = Native.SetWinEventHook(3 /* EVENT_SYSTEM_FOREGROUND */, 3, IntPtr.Zero, hookProc, 0, 0, 0);
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        AppCatalog.Loaded += () => { nameCache.Clear(); signature = ""; Refresh(); };
        Refresh();
    }

    public void Stop() { timer.Stop(); if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook); }

    public void Refresh()
    {
        var list = new List<Win>();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            long ex = Native.ExStyle(h);
            bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (!appWindow && ((ex & Native.WS_EX_NOACTIVATE) != 0 || Native.GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero)) return true;
            string title = Native.WindowText(h);
            if (title.Length == 0) return true;
            string cls = Native.ClassName(h);
            if (ShellClasses.Contains(cls)) return true;
            if (Native.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;

            if (!cache.TryGetValue(h, out var info))
            {
                Native.GetWindowThreadProcessId(h, out uint pid);
                if (cls == "ApplicationFrameWindow")
                {
                    // UWP 应用的外框属于 ApplicationFrameHost，真正的进程在里面的 CoreWindow。
                    IntPtr core = Native.FindWindowExW(h, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                    if (core != IntPtr.Zero) Native.GetWindowThreadProcessId(core, out pid);
                }
                if (pid == ownPid) return true;
                var (exe, aumid) = ShellUtil.ProcessInfo(pid);
                if (exe.Length == 0 && aumid == null) return true;
                info = ((aumid ?? exe).ToLowerInvariant(), exe, aumid);
                if (cls != "ApplicationFrameWindow" || aumid != null) cache[h] = info;
            }
            list.Add(new Win(h, info.key, info.exe, info.aumid, title));
            return true;
        }, IntPtr.Zero);

        foreach (var dead in cache.Keys.Where(k => !Native.IsWindow(k)).ToList()) cache.Remove(dead);
        Windows = list;

        IntPtr fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(fg, out uint fpid);
            if (fpid != ownPid)
            {
                IntPtr root = Native.GetAncestor(fg, 3 /* GA_ROOTOWNER */);
                var w = list.FirstOrDefault(x => x.Hwnd == fg) ?? list.FirstOrDefault(x => x.Hwnd == root);
                string cls = Native.ClassName(fg);
                if (w != null) ForegroundWin = w;
                else if (cls is "Progman" or "WorkerW") ForegroundWin = null;
            }
        }
        if (ForegroundWin != null && !list.Any(x => x.Hwnd == ForegroundWin.Hwnd)) ForegroundWin = null;

        string sig = string.Join(",", list.Select(w => w.Hwnd + ":" + w.Key)) + "#" + ForegroundWin?.Hwnd + "#" + ForegroundWin?.Title;
        if (sig != signature) { signature = sig; Changed?.Invoke(); }
        Refreshed?.Invoke();
    }

    public string NameFor(Win w) => NameFor(w.Key, w.Exe);

    public string NameFor(string key, string exe)
    {
        if (nameCache.TryGetValue(key, out var n)) return n;
        string name;
        if (key == ShellUtil.ExplorerPath.ToLowerInvariant()) name = "访达";
        else if (AppCatalog.NameForKey(key) is string cat) name = cat;
        else
        {
            name = "";
            try { name = FileVersionInfo.GetVersionInfo(exe).FileDescription ?? ""; } catch { }
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(exe);
        }
        return nameCache[key] = name;
    }
}
