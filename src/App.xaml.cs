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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Cfg = Settings.Load();

        // 应急开关：MacDesk.exe --restore 只把任务栏和桌面图标恢复原状然后退出。
        if (e.Args.Contains("--restore")) { SystemTweaks.RestoreTaskbar(); SystemTweaks.ShowDesktopIcons(true); Shutdown(); return; }

        // MacDesk.exe --quit：通知正在运行的那一个正常退出（会恢复任务栏）。
        var quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "MacDesk.QuitSignal");
        if (e.Args.Contains("--quit")) { quitSignal.Set(); Shutdown(); return; }

        mutex = new Mutex(true, "MacDesk.SingleInstance", out bool first);
        if (!first) { mutex = null; Shutdown(); return; }
        new Thread(() => { quitSignal.WaitOne(); Dispatcher.BeginInvoke(Quit); }) { IsBackground = true }.Start();

        DispatcherUnhandledException += (_, a) => { Log(a.Exception); a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { Log(a.ExceptionObject as Exception); try { SystemTweaks.RestoreTaskbar(); SystemTweaks.ShowDesktopIcons(true); } catch { } };
        SessionEnding += (_, _) => Cleanup();

        Wallpaper.Init();
        Theme.Init();
        if (Cfg.Pinned == null) { Cfg.Pinned = AppCatalog.DefaultPinned(); Cfg.Save(); }
        AppCatalog.LoadAsync();
        Tracker = new AppTracker();

        // 先让 Windows 任务栏让出位置，再注册我们自己的栏。
        if (Cfg.HideTaskbar) SystemTweaks.HideTaskbar();

        Bar = new MenuBarWindow();
        Bar.Show();
        Dock = new DockWindow();
        Dock.ShowDock();
        Pad = new LaunchpadWindow();
        Desk = new DesktopWindow();
        Tracker.Start();
        Desk.Apply();
        Tracker.Refreshed += Desk.CheckZOrder;

        // 任务栏收起有个过程，稍后再确认一次工作区占位。
        var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        settle.Tick += (_, _) => { settle.Stop(); Bar.Reposition(); Dock.Reconfigure(); Desk.Reposition(); };
        settle.Start();
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(() => { Bar.Reposition(); Dock.Reconfigure(); Desk.Reposition(); });

        if (SystemTweaks.AutoStart) SystemTweaks.AutoStart = true;   // exe 换了位置时，让自启动项跟过来
        Updater.StartAutoCheck();

        if (Cfg.FirstRun) { Cfg.FirstRun = false; Cfg.Save(); ShowSettings(); }
    }

    /// <summary>设置窗口里任何一项变化后调用。</summary>
    public static void ApplySettings(bool themeChosen = false)
    {
        Cfg.Save();
        Theme.Apply(themeChosen);
        if (Cfg.HideTaskbar && Cfg.TaskbarOrigState == null) SystemTweaks.HideTaskbar();
        else if (!Cfg.HideTaskbar && Cfg.TaskbarOrigState != null) SystemTweaks.RestoreTaskbar();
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
        Info($"MacDesk {Updater.Current}\n\n把 Windows 11 桌面变成 macOS 风格：\n顶部菜单栏、底部程序坞、启动台、桌面图标分类。\n\n退出 MacDesk 后，任务栏和桌面图标会自动恢复。", "关于 MacDesk");

    // 本程序平时不在前台，普通消息框可能被别的窗口压住，所以用 DefaultDesktopOnly 让它出现在最前面。
    public static void Info(string text, string title) =>
        MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.OK, MessageBoxOptions.DefaultDesktopOnly);

    public static bool Ask(string text, string title) =>
        MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes, MessageBoxOptions.DefaultDesktopOnly) == MessageBoxResult.Yes;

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

    /// <summary>有全屏应用（视频、游戏）时让出屏幕。</summary>
    public static void OnFullscreen(bool on)
    {
        if (on && Pad.IsVisible) return;   // 启动台自己就是全屏的
        Bar.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        Dock.SetSuppressed(on);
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
