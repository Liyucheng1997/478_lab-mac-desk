using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>屏幕顶部的 macOS 风格菜单栏。</summary>
public partial class MenuBarWindow : Window
{
    public const double BarHeight = 30;

    IntPtr hwnd;
    AppBarReg? reg;
    readonly List<Border> menuItems = new();
    Border? hoverOpened;   // 最近一次是靠滑过打开（而不是点击）的标题
    TextBlock appText = null!, clockText = null!, batteryText = null!, wifiIcon = null!, peekIcon = null!;
    FrameworkElement batteryItem = null!;
    Border batteryFill = null!, statsItem = null!, driveItem = null!;
    readonly List<(TextBlock text, Func<SysStats.Snap, double> read)> meters = new();
    static readonly CultureInfo Zh = new("zh-CN");

    AppTracker.Win? Target => App.Tracker.ForegroundWin;

    public MenuBarWindow()
    {
        InitializeComponent();
        Left = 0; Top = 0; Width = Native.ScreenW / Native.Scale; Height = BarHeight;
        Build();

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW);
            HwndSource.FromHwnd(hwnd)!.AddHook(AppBarReg.Hook);
            HwndSource.FromHwnd(hwnd)!.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool _) => { if (msg == 0x219 /* WM_DEVICECHANGE */) Ejector.RefreshSoon(); return IntPtr.Zero; });
            reg = new AppBarReg(hwnd, Native.ABE_TOP, (int)Math.Round(BarHeight * Native.Scale));
            reg.Register();
        };
        Theme.Changed += RefreshGlass;   // 壁纸变化也会触发
        RefreshGlass();
        Deactivated += (_, _) => MacMenu.OwnerDeactivated();
        MacMenu.StateChanged += OnMenuState;
        App.Tracker.Changed += UpdateAppName;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateStatus();
        timer.Start();
        UpdateStatus();
        SysStats.Updated += UpdateMeters;
        ApplyStats(App.Booted ? 4000 : 0);   // 开机时让界面先出来
        Ejector.Changed += UpdateDrives;
        Ejector.RefreshSoon(App.Booted ? 4000 : 300);
    }

    public void Reposition(bool reregister = false)
    {
        Left = 0; Top = 0; Width = Native.ScreenW / Native.Scale; Height = BarHeight;
        RefreshGlass();
        if (reg == null) return;
        reg.Thickness = (int)Math.Round(BarHeight * Native.Scale);
        if (reregister) reg.Reregister(); else reg.SetPos();
    }

    public void Unregister() => reg?.Remove();

    /// <summary>不含时间、电量和应用名的画面（见 Snapshot）。藏起、画完、恢复在同一步里做完，屏幕上看不出来。</summary>
    public System.Windows.Media.Imaging.BitmapSource Picture()
    {
        UIElement[] stale = [appText, clockText, batteryItem, statsItem, driveItem];
        var was = stale.Select(e => e.Visibility).ToArray();
        foreach (var e in stale) if (e.Visibility == Visibility.Visible) e.Visibility = Visibility.Hidden;   // Hidden 还占着位置，其余的不会挪
        Back.UpdateLayout();
        try { return Snapshot.Draw(Back, Width, Height); }
        finally { for (int i = 0; i < stale.Length; i++) stale[i].Visibility = was[i]; }
    }

    void RefreshGlass() => Back.Background = Wallpaper.Slice(0, 0, Width, Height);

    public void BringToTop() => Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

    // ---------- 构建 ----------

    void Build()
    {
        AddMenu(Glyph("⌘", 19, "Segoe UI Symbol"), SystemMenu);
        appText = new TextBlock { Text = "访达", FontWeight = FontWeights.SemiBold };
        AddMenu(appText, AppMenu);
        AddMenu(Label("文件"), FileMenu);
        AddMenu(Label("编辑"), EditMenu);
        AddMenu(Label("显示"), ViewMenu);
        AddMenu(Label("窗口"), WindowMenu);
        AddMenu(Label("帮助"), HelpMenu);

        var stats = new StackPanel { Orientation = Orientation.Horizontal };
        stats.Children.Add(Meter("CPU", s => s.Cpu));
        stats.Children.Add(Meter("GPU", s => s.GpuLoad));
        stats.Children.Add(Meter("内存", s => s.Mem));
        statsItem = AddStatus(stats, () => StatsPanel.Toggle(statsItem), "电脑状态");

        peekIcon = Glyph("", 11);
        AddStatus(peekIcon, SystemTweaks.TogglePeek, "显示 / 隐藏 Windows 任务栏（托盘图标在那里）");

        driveItem = AddStatus(Glyph("\uEDA2", 16), () => DrivePanel.Toggle(driveItem), "移动硬盘");
        driveItem.Visibility = Visibility.Collapsed;   // 插着才显示

        batteryText = Label("");
        batteryText.FontSize = 12;
        batteryText.Margin = new Thickness(0, 0, 5, 0);
        batteryFill = new Border { CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(1.5) };
        batteryFill.SetResourceReference(Border.BackgroundProperty, "BarFg");
        var shell = new Border { Width = 23, Height = 11.5, CornerRadius = new CornerRadius(3.2), BorderThickness = new Thickness(1), Child = batteryFill, Opacity = 0.9 };
        shell.SetResourceReference(Border.BorderBrushProperty, "BarDim");
        var nub = new Border { Width = 1.5, Height = 4, CornerRadius = new CornerRadius(0, 1, 1, 0), Margin = new Thickness(1, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        nub.SetResourceReference(Border.BackgroundProperty, "BarDim");
        var battery = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        battery.Children.Add(batteryText); battery.Children.Add(shell); battery.Children.Add(nub);
        batteryItem = AddStatus(battery, () => BatteryPanel.Toggle(batteryItem), "电池");

        wifiIcon = Glyph("", 15);
        Border wifi = null!, center = null!;
        wifi = AddStatus(wifiIcon, () => WifiPanel.Toggle(wifi), "Wi-Fi");
        AddStatus(Glyph("", 13), () => { if (!AiBot.OpenSearch()) Native.SendKeys(Native.VK_LWIN, 0x53); }, "搜索");
        center = AddStatus(Glyph("", 14), () => ControlCenter.Toggle(center, wifi), "控制中心");
        clockText = Label("");
        Border clock = null!;
        clock = AddStatus(clockText, () => DayPanel.Toggle(clock), "日历和通知");
    }

    /// <summary>电脑状态里的一项：淡色的名称 + 数字。宽度固定，数字变化时旁边的图标不会跟着晃。</summary>
    StackPanel Meter(string name, Func<SysStats.Snap, double> read)
    {
        var label = Label(name);
        label.FontSize = 11;
        label.Opacity = 0.7;
        var value = Label("–");
        value.FontSize = 12;
        value.Width = 35;   // 放得下 100%
        value.Margin = new Thickness(4, 0, 0, 0);
        meters.Add((value, read));
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { label, value } };
    }

    static TextBlock Label(string text)
    {
        var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, "BarFg");
        return t;
    }

    static TextBlock Glyph(string glyph, double size, string font = "Segoe Fluent Icons, Segoe MDL2 Assets")
    {
        var t = Label(glyph);
        t.FontFamily = new FontFamily(font);
        t.FontSize = size;
        return t;
    }

    Border Wrap(FrameworkElement content, double pad)
    {
        if (content is TextBlock tb) { tb.VerticalAlignment = VerticalAlignment.Center; tb.SetResourceReference(TextBlock.ForegroundProperty, "BarFg"); }
        return new Border
        {
            Child = content, Padding = new Thickness(pad, 0, pad, 0), Margin = new Thickness(0, 3, 0, 3),
            CornerRadius = new CornerRadius(6), Background = Brushes.Transparent,
        };
    }

    void AddMenu(FrameworkElement content, Func<List<MenuEntry>> build)
    {
        var item = Wrap(content, 9);
        item.Tag = build;
        item.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            // 鼠标滑过来时菜单已经自动切换好了，这时再点一下表示「就要这个」，不能把它关掉
            if (MacMenu.Anchor == item && hoverOpened == item) { hoverOpened = null; return; }
            hoverOpened = null;
            if (MacMenu.Anchor == item) { MacMenu.Close(); RefocusTarget(); }
            else { Activate(); MacMenu.Show(item, build()); }
        };
        // 菜单已打开时，鼠标滑到别的标题上直接切换，和 macOS 一样。
        item.MouseEnter += (_, _) =>
        {
            if (MacMenu.IsOpen && MacMenu.Anchor is Border b && menuItems.Contains(b) && b != item) { hoverOpened = item; MacMenu.Show(item, build()); }
        };
        menuItems.Add(item);
        LeftPanel.Children.Add(item);
    }

    Border AddStatus(FrameworkElement content, Action click, string tip)
    {
        var item = Wrap(content, 7);
        item.ToolTip = tip;
        item.MouseEnter += (_, _) => item.SetResourceReference(Border.BackgroundProperty, "BarHover");
        item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
        item.MouseLeftButtonDown += (_, e) => { e.Handled = true; MacMenu.Close(); click(); };
        RightPanel.Children.Add(item);
        return item;
    }

    void OnMenuState()
    {
        foreach (var m in menuItems)
        {
            if (MacMenu.Anchor == m) m.SetResourceReference(Border.BackgroundProperty, "BarHover");
            else m.Background = Brushes.Transparent;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (MacMenu.IsOpen) MacMenu.Close();
        RefocusTarget();
    }

    /// <summary>点菜单栏会把焦点抢过来；事后还给原来的应用。</summary>
    void RefocusTarget()
    {
        if (Target is { } t && Native.GetForegroundWindow() == hwnd) Native.SetForegroundWindow(t.Hwnd);
    }

    // ---------- 状态 ----------

    void UpdateAppName() => appText.Text = Target is { } t ? App.Tracker.NameFor(t) : "访达";

    /// <summary>按设置和当前是否看得见，打开或停掉电脑状态。</summary>
    public void ApplyStats(int delay = 0)
    {
        statsItem.Visibility = App.Cfg.ShowStats ? Visibility.Visible : Visibility.Collapsed;
        if (App.Cfg.ShowStats && Visibility != Visibility.Hidden) SysStats.Start(delay); else SysStats.Stop();
    }

    void UpdateDrives()
    {
        driveItem.Visibility = Ejector.Now.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        driveItem.Child.Opacity = Ejector.Busy != null ? 0.45 : 1;
        driveItem.ToolTip = Ejector.Busy != null ? Ejector.Step : string.Join("、", Ejector.Now.Select(d => d.Name));
    }

    void UpdateMeters()
    {
        if (SysStats.Now is not { } s) return;
        foreach (var (text, read) in meters)
        {
            double v = read(s);
            text.Text = StatsPanel.Percent(v);
            text.SetResourceReference(TextBlock.ForegroundProperty, v >= 90 ? "Danger" : "BarFg");
        }
    }

    void UpdateStatus()
    {
        clockText.Text = DateTime.Now.ToString("M月d日 ddd  HH:mm", Zh);
        peekIcon.Text = SystemTweaks.Peeking ? "" : "";
        ((FrameworkElement)peekIcon.Parent).Visibility = App.Cfg.TaskbarOrigState != null ? Visibility.Visible : Visibility.Collapsed;

        bool online = false;
        try { online = NetworkInterface.GetIsNetworkAvailable(); } catch { }
        wifiIcon.Opacity = online ? 1 : 0.35;

        if (Native.GetSystemPowerStatus(out var p) && p.BatteryFlag != 128 && p.BatteryLifePercent <= 100)
        {
            ((FrameworkElement)batteryItem).Visibility = Visibility.Visible;
            batteryText.Text = p.BatteryLifePercent + "%";
            batteryFill.Width = Math.Max(2, 18 * p.BatteryLifePercent / 100.0);
            if (p.ACLineStatus == 1) batteryFill.Background = new SolidColorBrush(Color.FromRgb(0x30, 0xD1, 0x58));
            else if (p.BatteryLifePercent <= 20) batteryFill.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
            else batteryFill.SetResourceReference(Border.BackgroundProperty, "BarFg");
        }
        else ((FrameworkElement)batteryItem).Visibility = Visibility.Collapsed;
    }

    // ---------- 动作 ----------

    static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>先把焦点还给目标窗口，再向它发送按键。</summary>
    void KeysToTarget(params ushort[] keys)
    {
        if (Target is not { } t) return;
        Native.ActivateWindow(t.Hwnd);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) => { timer.Stop(); Native.SendKeys(keys); };
        timer.Start();
    }

    static bool Confirm(string question, string ok) => App.Ask(question, "请先保存正在编辑的内容。", ok);

    IEnumerable<AppTracker.Win> TargetWindows() => Target is { } t ? App.Tracker.Windows.Where(w => w.Key == t.Key) : [];

    // ---------- 各个菜单 ----------

    List<MenuEntry> SystemMenu() =>
    [
        new("关于 MacDesk", App.ShowAbout),
        new("MacDesk 偏好设置…", App.ShowSettings),
        new("检查更新…", () => _ = Updater.CheckAsync(true)),
        MenuEntry.Sep,
        new("系统设置…", () => Open("ms-settings:")),
        new("App Store…", () => Open("ms-windows-store:")),
        MenuEntry.Sep,
        new("强制退出…", () => Open("taskmgr.exe"), "Ctrl+Shift+Esc"),
        MenuEntry.Sep,
        new("睡眠", () => Native.SetSuspendState(false, false, false)),
        new("重新启动…", () => { if (Confirm("要现在重新启动电脑吗？", "重新启动")) { App.Quit(); Process.Start("shutdown", "/r /t 0"); } }),
        new("关机…", () => { if (Confirm("要现在关机吗？", "关机")) { App.Quit(); Process.Start("shutdown", "/s /t 0"); } }),
        MenuEntry.Sep,
        new("锁定屏幕", () => Native.LockWorkStation(), "Win+L"),
        new("退出登录…", () => { if (Confirm("要退出登录吗？", "退出登录")) { App.Quit(); Native.ExitWindowsEx(0, 0); } }),
        MenuEntry.Sep,
        new("退出 MacDesk（恢复 Windows 桌面）", App.Quit),
    ];

    List<MenuEntry> AppMenu()
    {
        string name = appText.Text;
        var wins = TargetWindows().ToList();
        bool has = wins.Count > 0;
        return
        [
            new($"隐藏 {name}", () => { foreach (var w in wins) Native.ShowWindow(w.Hwnd, Native.SW_MINIMIZE); }, Enabled: has),
            new("隐藏其他", () =>
            {
                foreach (var w in App.Tracker.Windows.Where(w => Target == null || w.Key != Target.Key)) Native.ShowWindow(w.Hwnd, Native.SW_MINIMIZE);
            }),
            new("全部显示", () => { foreach (var w in App.Tracker.Windows.Where(w => Native.IsIconic(w.Hwnd))) Native.ShowWindow(w.Hwnd, Native.SW_RESTORE); }),
            MenuEntry.Sep,
            new($"退出 {name}", () => { foreach (var w in wins) Native.PostMessageW(w.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }, "Alt+F4", has),
        ];
    }

    List<MenuEntry> FileMenu() =>
    [
        new("新建访达窗口", () => ShellUtil.Launch(ShellUtil.ExplorerPath), "Win+E"),
        new("打开“下载”文件夹", () => Open("shell:Downloads")),
        new("打开“文稿”文件夹", () => Open("shell:Personal")),
        MenuEntry.Sep,
        new("关闭窗口", () => { if (Target is { } t) Native.PostMessageW(t.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }, "Alt+F4", Target != null),
    ];

    List<MenuEntry> EditMenu()
    {
        bool has = Target != null;
        return
        [
            new("撤销", () => KeysToTarget(Native.VK_CONTROL, 0x5A), "Ctrl+Z", has),
            new("重做", () => KeysToTarget(Native.VK_CONTROL, 0x59), "Ctrl+Y", has),
            MenuEntry.Sep,
            new("剪切", () => KeysToTarget(Native.VK_CONTROL, 0x58), "Ctrl+X", has),
            new("拷贝", () => KeysToTarget(Native.VK_CONTROL, 0x43), "Ctrl+C", has),
            new("粘贴", () => KeysToTarget(Native.VK_CONTROL, 0x56), "Ctrl+V", has),
            new("全选", () => KeysToTarget(Native.VK_CONTROL, 0x41), "Ctrl+A", has),
        ];
    }

    List<MenuEntry> ViewMenu() =>
    [
        new("调度中心", () => Native.SendKeys(Native.VK_LWIN, Native.VK_TAB), "Win+Tab"),
        new("启动台", () => App.Pad.Toggle()),
        new("显示桌面", () => Native.SendKeys(Native.VK_LWIN, 0x44), "Win+D"),
        MenuEntry.Sep,
        new((App.Cfg.DesktopBoxes ? "✓ " : "    ") + "桌面图标分类收纳", () => { App.Cfg.DesktopBoxes = !App.Cfg.DesktopBoxes; App.ApplySettings(); }),
        MenuEntry.Sep,
        new("进入 / 退出全屏幕", () => KeysToTarget(Native.VK_F11), "F11", Target != null),
    ];

    List<MenuEntry> WindowMenu()
    {
        bool has = Target != null;
        var list = new List<MenuEntry>
        {
            new("最小化", () => { if (Target is { } t) Native.ShowWindow(t.Hwnd, Native.SW_MINIMIZE); }, Enabled: has),
            new("缩放", () => { if (Target is { } t) Native.ShowWindow(t.Hwnd, Native.IsZoomed(t.Hwnd) ? Native.SW_RESTORE : Native.SW_MAXIMIZE); }, Enabled: has),
            MenuEntry.Sep,
            new("移到屏幕左半边", () => KeysToTarget(Native.VK_LWIN, Native.VK_LEFT), "Win+←", has),
            new("移到屏幕右半边", () => KeysToTarget(Native.VK_LWIN, Native.VK_RIGHT), "Win+→", has),
        };
        var wins = App.Tracker.Windows.Take(12).ToList();
        if (wins.Count > 0) list.Add(MenuEntry.Sep);
        foreach (var w in wins)
        {
            string title = w.Title.Length > 42 ? w.Title[..42] + "…" : w.Title;
            list.Add(new((Target?.Hwnd == w.Hwnd ? "✓ " : "    ") + title, () => Native.ActivateWindow(w.Hwnd)));
        }
        return list;
    }

    List<MenuEntry> HelpMenu() =>
    [
        new("关于 MacDesk", App.ShowAbout),
        new("MacDesk 偏好设置…", App.ShowSettings),
        new("Windows 帮助", () => Open("ms-settings:troubleshoot")),
    ];
}
