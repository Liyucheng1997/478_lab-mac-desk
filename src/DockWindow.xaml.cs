using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 屏幕底部的程序坞。由两个窗口组成：
/// 一个只负责毛玻璃底板（尺寸正好等于底板），一个透明大窗口负责画图标——
/// 这样放大的图标可以伸出底板之外，而模糊只发生在底板范围内。
/// </summary>
public partial class DockWindow : Window
{
    class Item
    {
        public string Kind = "app";            // app / launchpad / trash / sep
        public AppEntry App = new();
        public bool Pinned;
        public FrameworkElement Visual = null!;
        public Ellipse? Dot;
        public TranslateTransform Bounce = new();
        public List<IntPtr> Wins = new();
        public double Scale = 1, X, W;
    }

    const double BottomMargin = 6;

    readonly List<Item> items = new();
    readonly List<string> runOrder = new();     // 未固定的运行中应用，按首次出现的顺序
    ImageBrush? glass;                          // 模糊后的壁纸，作为底板的「毛玻璃」
    IntPtr hwnd;
    AppBarReg? reg;
    double? mouseX;
    double lastFrac = 0.5;
    bool rendering, suppressed, autoHidden;
    Item? hover;
    string signature = "";
    long trashCount = -1;
    DateTime lastInside = DateTime.Now;

    Settings Cfg => App.Cfg;
    double S => Cfg.IconSize;
    double BarH => S * 1.3;

    public DockWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            HwndSource.FromHwnd(hwnd)!.AddHook(AppBarReg.Hook);
        };
        // 壁纸换了（包括幻灯片轮播）就重做一次毛玻璃
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is Microsoft.Win32.UserPreferenceCategory.Desktop or Microsoft.Win32.UserPreferenceCategory.General)
                Dispatcher.BeginInvoke(ReloadGlass);
        };
        Deactivated += (_, _) => MacMenu.Close();
        App.Tracker.Changed += Sync;

        MouseMove += (_, e) => { mouseX = e.GetPosition(Root).X; StartRender(); };
        MouseLeave += (_, _) => { mouseX = null; StartRender(); };
        MouseLeftButtonUp += (_, _) => { if (hover != null) Activate(hover); };
        MouseRightButtonUp += (_, _) => ShowContextMenu(hover);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        int tick = 0;
        timer.Tick += (_, _) => { AutoHideTick(); if (++tick % 10 == 0) UpdateTrash(); };
        timer.Start();
    }

    public void ShowDock()
    {
        PlaceWindow();
        ReloadGlass();
        Show();
        Sync();
        Reconfigure();
    }

    void PlaceWindow()
    {
        double sw = Native.ScreenW / Native.Scale, sh = Native.ScreenH / Native.Scale;
        Width = sw;
        Height = S * Math.Max(Cfg.MagnifyScale, 1) + S * 0.3 + BottomMargin + 46;
        Left = 0;
        Top = sh - Height;
    }

    /// <summary>设置或屏幕变化后：重新摆放窗口、重新占位。</summary>
    public void Reconfigure(bool reregister = false)
    {
        if (hwnd == IntPtr.Zero) return;
        PlaceWindow();
        int thickness = (int)Math.Round((BarH + BottomMargin + 4) * Native.Scale);
        if (Cfg.AutoHideDock) { reg?.Remove(); reg = null; }
        else
        {
            reg ??= new AppBarReg(hwnd, Native.ABE_BOTTOM, thickness);
            reg.Thickness = thickness;
            if (reregister) reg.Reregister(); else reg.Register();
            if (autoHidden) SetAutoHidden(false);
        }
        Layout(true);
    }

    /// <summary>
    /// 系统自带的亚克力模糊只能是直角矩形，做不出程序坞的大圆角。
    /// 所以这里把壁纸缩小、高斯模糊成一张小图，底板只显示它对应屏幕位置的那一块。
    /// </summary>
    public void ReloadGlass()
    {
        try
        {
            string file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
            if (!System.IO.File.Exists(file))
            {
                var sb = new System.Text.StringBuilder(520);
                Native.SystemParametersInfoW(0x73, (uint)sb.Capacity, sb, 0);
                file = sb.ToString();
            }
            if (!System.IO.File.Exists(file)) throw new System.IO.FileNotFoundException();

            var src = new System.Windows.Media.Imaging.BitmapImage();
            using (var fs = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
            {
                src.BeginInit();
                src.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                src.DecodePixelWidth = 640;
                src.StreamSource = fs;
                src.EndInit();
            }
            src.Freeze();

            int w = 480, h = Math.Max(1, 480 * Native.ScreenH / Native.ScreenW), m = 60;
            // 镜像平铺一圈，免得模糊时屏幕边缘渗进透明色
            var tile = new ImageBrush(src) { Stretch = Stretch.UniformToFill, TileMode = TileMode.FlipXY, Viewport = new Rect(0, 0, w, h), ViewportUnits = BrushMappingMode.Absolute };
            var inner = new DrawingVisual { Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 22, RenderingBias = System.Windows.Media.Effects.RenderingBias.Quality } };
            using (var dc = inner.RenderOpen()) dc.DrawRectangle(tile, null, new Rect(-m, -m, w + m * 2, h + m * 2));
            var outer = new DrawingVisual();
            outer.Children.Add(inner);
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(outer);
            bmp.Freeze();
            glass = new ImageBrush(bmp) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
            BarShape.Background = glass;
        }
        catch
        {
            glass = null;
            BarShape.Background = new SolidColorBrush(Color.FromRgb(0x80, 0x88, 0x90));   // 纯色桌面等取不到壁纸的情况
        }
        Layout(true);
    }

    public void Unregister() { reg?.Remove(); reg = null; }

    public void SetSuppressed(bool on) { suppressed = on; ApplyVisibility(); }

    void SetAutoHidden(bool on) { autoHidden = on; ApplyVisibility(); }

    void ApplyVisibility()
    {
        bool show = !suppressed && !autoHidden;
        if (show == IsVisible) return;
        if (show) { Show(); Layout(true); BringToTop(); }
        else { MacMenu.Close(); Hide(); }
    }

    public void BringToTop()
    {
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
    }

    void AutoHideTick()
    {
        if (!Cfg.AutoHideDock || suppressed) return;
        Native.GetCursorPos(out var p);
        int zone = (int)((BarH + BottomMargin + 30) * Native.Scale);
        bool atEdge = p.Y >= Native.ScreenH - 2;
        bool inside = p.Y >= Native.ScreenH - zone;
        if (autoHidden) { if (atEdge) { lastInside = DateTime.Now; SetAutoHidden(false); } }
        else if (inside || MacMenu.IsOpen || App.Pad.IsVisible) lastInside = DateTime.Now;
        else if ((DateTime.Now - lastInside).TotalSeconds > 0.8) SetAutoHidden(true);
    }

    // ---------- 内容同步 ----------

    /// <summary>根据「固定的应用 + 正在运行的窗口」更新图标列表。</summary>
    void Sync()
    {
        var pinned = Cfg.Pinned ?? new();
        var groups = App.Tracker.Windows.GroupBy(w => w.Key).ToDictionary(g => g.Key, g => g.ToList());
        var pinnedKeys = pinned.Select(p => p.Key).ToHashSet();
        runOrder.RemoveAll(k => !groups.ContainsKey(k) || pinnedKeys.Contains(k));
        foreach (var k in groups.Keys) if (!pinnedKeys.Contains(k) && !runOrder.Contains(k)) runOrder.Add(k);

        string sig = string.Join("|", pinned.Select(p => p.Key)) + "#" + string.Join("|", runOrder);
        if (sig != signature)
        {
            signature = sig;
            foreach (var it in items) { Root.Children.Remove(it.Visual); if (it.Dot != null) Root.Children.Remove(it.Dot); }
            var old = items.Where(i => i.Kind != "sep").ToDictionary(i => i.Kind + i.App.Key, i => i.Scale);
            items.Clear();
            hover = null;

            foreach (var p in pinned) Add(new Item { Kind = p.Path == "macdesk:launchpad" ? "launchpad" : "app", App = p, Pinned = true });
            if (runOrder.Count > 0) Add(new Item { Kind = "sep" });
            foreach (var k in runOrder)
            {
                var w = groups[k][0];
                Add(new Item { App = new AppEntry { Name = App.Tracker.NameFor(w), Key = k, Path = w.Aumid != null ? "shell:AppsFolder\\" + w.Aumid : w.Exe } });
            }
            Add(new Item { Kind = "sep" });
            Add(new Item { Kind = "trash", App = new AppEntry { Name = "废纸篓", Path = "shell:RecycleBinFolder", Key = "macdesk:trash" } });
            foreach (var it in items) if (it.Kind != "sep" && old.TryGetValue(it.Kind + it.App.Key, out double sc)) it.Scale = sc;
        }

        foreach (var it in items)
        {
            if (it.Kind != "app") continue;
            it.Wins = groups.TryGetValue(it.App.Key, out var ws) ? ws.Select(w => w.Hwnd).ToList() : new();
            if (it.Dot != null) it.Dot.Visibility = it.Wins.Count > 0 ? Visibility.Visible : Visibility.Hidden;
        }
        Layout(true);
    }

    void Add(Item it)
    {
        switch (it.Kind)
        {
            case "sep":
                var line = new Rectangle { Width = 1, IsHitTestVisible = false };
                line.SetResourceReference(Shape.FillProperty, "MenuBorder");
                it.Visual = line;
                break;
            case "launchpad":
                it.Visual = LaunchpadIcon();
                break;
            default:
                var img = new Image { Source = ShellUtil.GetIcon(ShellUtil.IconPath(it.App), 256, it.Kind != "trash") };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                it.Visual = img;
                break;
        }
        it.Visual.RenderTransform = it.Bounce;
        Root.Children.Add(it.Visual);
        if (it.Kind == "app")
        {
            it.Dot = new Ellipse { Width = 4, Height = 4, IsHitTestVisible = false, Visibility = Visibility.Hidden };
            it.Dot.SetResourceReference(Shape.FillProperty, "Fg");
            Root.Children.Add(it.Dot);
        }
        items.Add(it);
    }

    /// <summary>自绘的启动台图标：浅灰圆角底板上九个彩色方块。</summary>
    static FrameworkElement LaunchpadIcon()
    {
        string[] colors = ["#FF5F57", "#FEBC2E", "#28C840", "#0A84FF", "#BF5AF2", "#FF9F0A", "#64D2FF", "#FF375F", "#30D158"];
        var grid = new UniformGrid { Rows = 3, Columns = 3, Margin = new Thickness(17) };
        foreach (var c in colors)
            grid.Children.Add(new Border { CornerRadius = new CornerRadius(5), Margin = new Thickness(3.5), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)) });
        var plate = new Border
        {
            Width = 100, Height = 100, CornerRadius = new CornerRadius(23), Child = grid,
            Background = new LinearGradientBrush(Color.FromRgb(0xF7, 0xF7, 0xF9), Color.FromRgb(0xC8, 0xCA, 0xD2), 90),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)), BorderThickness = new Thickness(0.8),
        };
        return new Viewbox { Child = new Border { Padding = new Thickness(5), Child = plate } };
    }

    void UpdateTrash()
    {
        var info = new Native.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.SHQUERYRBINFO>() };
        if (Native.SHQueryRecycleBinW(null, ref info) != 0 || info.i64NumItems == trashCount) return;
        bool stateChanged = trashCount < 0 || (trashCount == 0) != (info.i64NumItems == 0);
        trashCount = info.i64NumItems;
        if (stateChanged && items.FirstOrDefault(i => i.Kind == "trash")?.Visual is Image img)
            img.Source = ShellUtil.GetIcon("shell:RecycleBinFolder", 256, false);
    }

    // ---------- 布局与放大动画 ----------

    void StartRender()
    {
        if (rendering) return;
        rendering = true;
        CompositionTarget.Rendering += OnRender;
    }

    void OnRender(object? sender, EventArgs e)
    {
        if (Layout(false)) { CompositionTarget.Rendering -= OnRender; rendering = false; }
    }

    double BaseW(Item it) => it.Kind == "sep" ? S * 0.22 : S;

    /// <returns>动画是否已经到位。</returns>
    bool Layout(bool snap)
    {
        if (items.Count == 0 || hwnd == IntPtr.Zero) return true;
        double gap = S * 0.1, padX = S * 0.16, padTop = S * 0.1, padBot = S * 0.2;
        double maxScale = Cfg.Magnify ? Math.Max(1, Cfg.MagnifyScale) : 1;
        double baseline = Height - BottomMargin - padBot;
        double w0 = items.Sum(BaseW) + gap * (items.Count - 1);
        double x0 = (Width - w0) / 2;

        // 1. 每个图标的目标放大倍数：离鼠标越近越大，余弦衰减
        bool settled = true;
        double cx = x0, range = S * 2.8;
        hover = null;
        foreach (var it in items)
        {
            double bw = BaseW(it), center = cx + bw / 2;
            cx += bw + gap;
            double target = 1;
            if (mouseX is double mx && it.Kind != "sep")
            {
                double d = Math.Abs(mx - center);
                if (d < range && maxScale > 1) target = 1 + (maxScale - 1) * (Math.Cos(Math.PI * d / range) + 1) / 2;
            }
            if (snap) it.Scale = target;
            else
            {
                it.Scale += (target - it.Scale) * 0.3;
                if (Math.Abs(target - it.Scale) < 0.004) it.Scale = target; else settled = false;
            }
        }

        // 2. 以鼠标所在比例为锚点向两边撑开
        double w1 = items.Sum(i => BaseW(i) * (i.Kind == "sep" ? 1 : i.Scale)) + gap * (items.Count - 1);
        if (mouseX is double m) lastFrac = Math.Clamp((m - x0) / w0, 0, 1);
        double x = x0 - (w1 - w0) * lastFrac;
        double barLeft = x - padX, barW = w1 + padX * 2, barTop = baseline - S - padTop;

        foreach (var it in items)
        {
            double w = BaseW(it) * (it.Kind == "sep" ? 1 : it.Scale);
            it.X = x; it.W = w;
            if (it.Kind == "sep")
            {
                it.Visual.Height = S * 0.84;
                Canvas.SetLeft(it.Visual, x + w / 2);
                Canvas.SetTop(it.Visual, baseline - S * 0.92);
            }
            else
            {
                it.Visual.Width = it.Visual.Height = w;
                Canvas.SetLeft(it.Visual, x);
                Canvas.SetTop(it.Visual, baseline - w);
                if (it.Dot != null) { Canvas.SetLeft(it.Dot, x + w / 2 - 2); Canvas.SetTop(it.Dot, baseline + padBot * 0.32); }
                if (mouseX is double mx2 && mx2 >= x - gap / 2 && mx2 < x + w + gap / 2) hover = it;
            }
            x += w + gap;
        }

        BarShape.Width = barW; BarShape.Height = BarH;
        BarShape.CornerRadius = BarTint.CornerRadius = new CornerRadius(S * 0.36);
        Canvas.SetLeft(BarShape, barLeft); Canvas.SetTop(BarShape, barTop);
        Hit.Width = barW; Hit.Height = Height - barTop + 4;
        Canvas.SetLeft(Hit, barLeft); Canvas.SetTop(Hit, barTop - 4);

        if (hover != null && !MacMenu.IsOpen)
        {
            NameText.Text = hover.App.Name;
            NameLabel.Visibility = Visibility.Visible;
            NameLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(NameLabel, hover.X + hover.W / 2 - NameLabel.DesiredSize.Width / 2);
            Canvas.SetTop(NameLabel, baseline - hover.W - NameLabel.DesiredSize.Height - 10);
        }
        else NameLabel.Visibility = Visibility.Collapsed;

        // 3. 毛玻璃只取模糊壁纸里正对着底板的那一块
        if (glass != null)
        {
            double sh = Native.ScreenH / Native.Scale;
            glass.Viewbox = new Rect(barLeft / Width, (Top + barTop) / sh, barW / Width, BarH / sh);
        }
        return settled;
    }

    // ---------- 交互 ----------

    void Activate(Item it)
    {
        switch (it.Kind)
        {
            case "launchpad": App.Pad.Toggle(); return;
            case "trash": ShellUtil.Launch("shell:RecycleBinFolder"); return;
        }
        var wins = it.Wins.Where(Native.IsWindow).ToList();
        if (wins.Count == 0) { Launch(it); return; }

        IntPtr fg = Native.GetForegroundWindow();
        int index = wins.IndexOf(fg);
        if (index >= 0 && !Native.IsIconic(fg))
        {
            // 已经在最前：多窗口就轮换，单窗口就最小化
            if (wins.Count > 1) Native.ActivateWindow(wins[(index + 1) % wins.Count]);
            else Native.ShowWindow(fg, Native.SW_MINIMIZE);
        }
        else Native.ActivateWindow(wins[0]);
    }

    void Launch(Item it)
    {
        ShellUtil.Launch(it.App.Path);
        var anim = new DoubleAnimation(0, -S * 0.42, TimeSpan.FromMilliseconds(260))
        {
            AutoReverse = true, RepeatBehavior = new RepeatBehavior(3),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        it.Bounce.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    void ShowContextMenu(Item? it)
    {
        var menu = new List<MenuEntry>();
        if (it == null) menu.Add(new("程序坞设置…", App.ShowSettings));
        else if (it.Kind == "launchpad")
        {
            menu.Add(new("打开启动台", () => App.Pad.Toggle()));
            menu.Add(MenuEntry.Sep);
            menu.Add(new("从程序坞中移除", () => Unpin(it)));
        }
        else if (it.Kind == "trash")
        {
            menu.Add(new("打开", () => ShellUtil.Launch("shell:RecycleBinFolder")));
            menu.Add(new("清倒废纸篓…", () => { Native.SHEmptyRecycleBinW(IntPtr.Zero, null, 0); UpdateTrash(); }, Enabled: trashCount != 0));
        }
        else
        {
            bool running = it.Wins.Count > 0;
            foreach (var h in it.Wins.Take(8))
            {
                string title = Native.WindowText(h);
                menu.Add(new(title.Length > 40 ? title[..40] + "…" : title, () => Native.ActivateWindow(h)));
            }
            if (running) menu.Add(MenuEntry.Sep);
            menu.Add(new(running ? "新建窗口" : "打开", () => Launch(it)));
            menu.Add(it.Pinned ? new("从程序坞中移除", () => Unpin(it)) : new("在程序坞中保留", () => Pin(it.App)));
            if (running)
            {
                menu.Add(MenuEntry.Sep);
                menu.Add(new("隐藏", () => { foreach (var h in it.Wins) Native.ShowWindow(h, Native.SW_MINIMIZE); }));
                menu.Add(new("退出", () => { foreach (var h in it.Wins) Native.PostMessageW(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }));
            }
        }
        // 本窗口平时不抢焦点；开菜单时主动拿一下，这样点别处就能靠失去焦点把菜单关掉。
        Native.SetForegroundWindow(hwnd);
        NameLabel.Visibility = Visibility.Collapsed;
        MacMenu.Show(it?.Visual ?? (FrameworkElement)BarShape, menu, PlacementMode.Top);
    }

    public void Pin(AppEntry app)
    {
        Cfg.Pinned ??= new();
        if (Cfg.Pinned.Any(p => p.Key == app.Key)) return;
        Cfg.Pinned.Add(new AppEntry { Name = app.Name, Path = app.Path, Key = app.Key });
        Cfg.Save();
        Sync();
    }

    void Unpin(Item it)
    {
        Cfg.Pinned?.RemoveAll(p => p.Key == it.App.Key);
        Cfg.Save();
        Sync();
    }
}
