using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacDesk;

public partial class App : Application
{
    public static Settings Cfg = new();
    public static AppTracker Tracker = null!;
    public static MenuBarWindow Bar = null!;
    public static DockWindow Dock = null!;
    public static LaunchpadWindow Pad = null!;
    public static DesktopWindow Desk = null!;

    static Mutex? mutex;
    static SettingsWindow? settingsWindow;
    static bool cleaned;

    /// <summary>这次是开机时由先导程序拉起的。</summary>
    public static bool Booted { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is [DriveUsers.Arg, ..]) { DriveUsers.Report(e.Args[1..]); return; }   // 查完就结束的小进程，不启动界面
        StartupLog.Mark("运行时");
        base.OnStartup(e);
        Cfg = Settings.Load();
        Booted = e.Args.Contains("--booted");

        // 应急开关：MacDesk.exe --restore 只把任务栏和桌面图标恢复原状然后退出。
        if (e.Args.Contains("--restore")) { SystemTweaks.RestoreTaskbar(); SystemTweaks.ShowDesktopIcons(true); Shutdown(); return; }

        // MacDesk.exe --quit：通知正在运行的那一个正常退出（会恢复任务栏）。
        var quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "MacDesk.QuitSignal" + Settings.DebugTag);
        if (e.Args.Contains("--quit")) { quitSignal.Set(); Shutdown(); return; }

        mutex = new Mutex(true, "MacDesk.SingleInstance" + Settings.DebugTag, out bool first);
        if (!first) { mutex = null; Shutdown(); return; }
        new Thread(() => { quitSignal.WaitOne(); Dispatcher.BeginInvoke(Quit); }) { IsBackground = true }.Start();

        DispatcherUnhandledException += (_, a) => { Log(a.Exception); a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { Log(a.ExceptionObject as Exception); try { SystemTweaks.RestoreTaskbar(); SystemTweaks.ShowDesktopIcons(true); } catch { } };
        SessionEnding += (_, _) => Cleanup();

        Wallpaper.Init();
        StartupLog.Mark("壁纸");
        Theme.Init();
        if (Cfg.Pinned == null) { Cfg.Pinned = AppCatalog.DefaultPinned(); Cfg.Save(); }
        Tracker = new AppTracker();

        // 先让 Windows 任务栏让出位置，再注册我们自己的栏。
        bool shellReady = SystemTweaks.ShellReady;
        if (Cfg.HideTaskbar && shellReady) SystemTweaks.HideTaskbar();

        Bar = new MenuBarWindow();
        Bar.Show();
        StartupLog.Mark("菜单栏");
        Dock = new DockWindow();
        Dock.ShowDock();
        StartupLog.Mark("程序坞");
        Pad = new LaunchpadWindow();
        Desk = new DesktopWindow();
        Tracker.Start();
        Desk.Apply();
        StartupLog.Mark("桌面分组");
        IconFactory.WhenIdle(() => { StartupLog.Mark("图标全部就绪"); StartupLog.Write(); Dispatcher.BeginInvoke(Snapshot.HandOver, DispatcherPriority.ContextIdle); });
        Snapshot.Start();
        Tracker.Refreshed += Desk.CheckZOrder;
        Tracker.Refreshed += CheckFullscreen;

        // 任务栏收起有个过程，稍后再确认一次工作区占位。
        var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        settle.Tick += (_, _) => { settle.Stop(); Bar.Reposition(); Dock.Reconfigure(); Desk.Reposition(); };
        settle.Start();
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(() => { Bar.Reposition(); Dock.Reconfigure(); Desk.Reposition(); });

        if (shellReady) AppCatalog.LoadAsync(); else WaitForShell();
        AutoStart.MaintainAsync();
        Updater.StartAutoCheck();

        if (Cfg.FirstRun) { Cfg.FirstRun = false; Cfg.Save(); ShowSettings(); }
    }

    /// <summary>
    /// 开机自启动时我们和资源管理器同时启动，界面先显示出来，要靠资源管理器配合的部分在这里补上：
    /// 任务栏和桌面图标一出现就藏起来，重新占位，再补一遍当时可能没取到的图标、应用清单和动态壁纸。
    /// </summary>
    static void WaitForShell()
    {
        StartupLog.Mark("等待资源管理器");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? ready = null;
        var later = new Queue<int>([2, 6, 15, 30]);   // 资源管理器就绪后第几秒再补一遍
        var t = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(60) };
        t.Tick += (_, _) =>
        {
            if (cleaned) { t.Stop(); return; }   // 正在退出，已经恢复原样，别再藏回去
            if (Cfg.DesktopBoxes) SystemTweaks.ShowDesktopIcons(false);
            if (ready == null)
            {
                if (!SystemTweaks.ShellReady)
                {
                    if (clock.Elapsed.TotalMinutes > 3) { t.Stop(); AppCatalog.LoadAsync(); }   // 用了别的外壳程序，没有任务栏
                    return;
                }
                ready = clock.Elapsed;
                if (Cfg.HideTaskbar) SystemTweaks.HideTaskbar();
                Bar.Reposition(true);
                Dock.Reconfigure(true);
                Desk.ShellStarted();
                AppCatalog.LoadAsync();
                StartupLog.Mark("资源管理器就绪");
                StartupLog.Write();
                return;
            }
            SystemTweaks.KeepHidden();   // 资源管理器初始化时会反复把任务栏显示出来，平时一秒查一次太慢，会闪
            if ((clock.Elapsed - ready.Value).TotalSeconds < later.Peek()) return;
            int at = later.Dequeue();
            Wallpaper.ReloadSoon();
            if (at is 6 or 30) { Dock.ReloadIcons(); Desk.ReloadIcons(); AppCatalog.LoadAsync(); }
            if (later.Count == 0) t.Stop();
        };
        t.Start();
    }

    /// <summary>设置窗口里任何一项变化后调用。</summary>
    public static void ApplySettings(bool themeChosen = false)
    {
        Cfg.Save();
        Theme.Apply(themeChosen);
        if (Cfg.HideTaskbar && Cfg.TaskbarOrigState == null) SystemTweaks.HideTaskbar();
        else if (!Cfg.HideTaskbar && Cfg.TaskbarOrigState != null) SystemTweaks.RestoreTaskbar();
        Bar.ApplyStats();
        Dock.Reconfigure();
        Desk.Apply();
    }

    public static void ShowSettings()
    {
        if (settingsWindow == null)
        {
            settingsWindow = new SettingsWindow();
            settingsWindow.Closed += (_, _) => settingsWindow = null;
            settingsWindow.Show();
        }
        // 本程序平时不在前台，直接 Activate 可能被别的窗口压住；先置顶再放开。
        settingsWindow.Topmost = true;
        settingsWindow.Activate();
        settingsWindow.Topmost = false;
    }

    public static void ShowAbout() =>
        Info("MacDesk", $"版本 {Updater.Current}\n\n把 Windows 11 桌面变成 macOS 风格：菜单栏、程序坞、启动台、桌面图标分类。\n\n退出后，任务栏和桌面图标会自动恢复。");

    public static void Info(string heading, string text) => MacDialog.Show(heading, text);

    public static bool Ask(string heading, string text, string ok, string cancel = "取消", string? notes = null, bool danger = false) =>
        MacDialog.Show(heading, text, ok, cancel, notes, danger);

    /// <summary>更新完成后：恢复桌面、放开单实例锁，然后启动新版本。</summary>
    public static void RestartInto(string exe)
    {
        Cleanup();
        try { mutex?.ReleaseMutex(); } catch { }
        mutex?.Dispose();
        mutex = null;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true }); } catch (Exception ex) { Log(ex); }
        Current.Shutdown();
    }

    static bool yielding;

    /// <summary>
    /// 有全屏应用（视频、游戏）时让出屏幕。
    /// 系统的「全屏应用」通知不可靠：显卡浮层、录屏工具那种铺满屏幕的透明窗口也会触发，
    /// 菜单栏会突然消失、打开的菜单跟着关掉。所以收到通知只当作「该检查一下了」，由这里自己判断。
    /// </summary>
    public static void CheckFullscreen()
    {
        if (Bar == null || Dock == null) return;
        bool on = IsFullscreenApp(Native.GetForegroundWindow());
        if (on == yielding) return;
        yielding = on;
        Bar.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        Bar.ApplyStats();   // 玩游戏、看视频时不读电脑状态
        Dock.SetSuppressed(on);
    }

    static readonly HashSet<string> shellHosts = new(StringComparer.OrdinalIgnoreCase)
        { "explorer", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "ShellHost", "ScreenClippingHost", "SnippingTool", "LockApp", "TextInputHost" };

    static bool IsFullscreenApp(IntPtr h)
    {
        if (h == IntPtr.Zero || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
        Native.GetWindowThreadProcessId(h, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;
        if ((Native.ExStyle(h) & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT)) != 0) return false;   // 浮层
        if (!Native.GetWindowRect(h, out var r) || r.Left > 0 || r.Top > 0 || r.Right < Native.ScreenW || r.Bottom < Native.ScreenH) return false;
        // 开始菜单、搜索、截图、任务视图都是铺满屏幕的系统窗口，不算
        return !shellHosts.Contains(System.IO.Path.GetFileNameWithoutExtension(ShellUtil.ProcessInfo(pid).exe));
    }

    static DateTime lastExplorerRestart;
    public static void OnExplorerRestarted()
    {
        if ((DateTime.Now - lastExplorerRestart).TotalSeconds < 3) return;   // 两个窗口都会收到，只处理一次
        lastExplorerRestart = DateTime.Now;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (Cfg.HideTaskbar) SystemTweaks.HideTaskbar();
            Bar.Reposition(true);
            Dock.Reconfigure(true);
        };
        t.Start();
    }

    static void Cleanup()
    {
        if (cleaned) return;
        cleaned = true;
        try { Tracker?.Stop(); } catch { }
        try { Dock?.Unregister(); Bar?.Unregister(); } catch { }
        try { SystemTweaks.ShowDesktopIcons(true); } catch { }
        try { if (Cfg.TaskbarOrigState != null) SystemTweaks.RestoreTaskbar(); } catch { }
    }

    public static void Quit()
    {
        Cleanup();
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (mutex != null) Cleanup();
        base.OnExit(e);
    }

    public static void Log(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Settings.Dir);
            File.AppendAllText(Path.Combine(Settings.Dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
