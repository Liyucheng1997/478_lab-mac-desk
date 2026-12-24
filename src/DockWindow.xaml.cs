using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 屏幕底部的程序坞。
///
/// 画面全部是合成场景里的贴图（见 GlassScene），这个窗口本身只接收鼠标。
/// 动画在一个逐帧循环里按真实经过的时间计算，每帧只改贴图的位置和大小，
/// 所以 60Hz 和 240Hz 屏幕上速度一致。没有动画时循环自动停掉，不占 CPU。
/// </summary>
public partial class DockWindow : Window
{
    class Item : IPreviewTarget
    {
        public string Kind = "app";            // app / launchpad / trash / sep
        public AppEntry App = new();
        public bool Pinned;
        public Glass.Sprite? Icon, Dot;
        public ImageSource? Image;
        public Glass.Surface? Big, Small;      // 放大时用的大图；静止时用的、和屏幕像素一一对应的小图
        public List<IntPtr> Wins = new();      // 按叠放次序，最近用过的在前
        public List<IntPtr> Windows { get; } = new();   // 同一批窗口，按出现的先后，轮换和预览都用这个顺序
        public Point Foot { get; set; }
        public string IconPath => App.Path;
        public double Scale = 1, X, W;
        public double Appear;                  // 0→1：新图标从无到有把位置撑开
        public bool Leaving;
        public double Shift;                   // 换位置后还没滑到位的距离
        public double Bounce = -1;             // 弹跳已进行的秒数；-1 表示没在跳
        public string Id => Kind + "|" + App.Key;

        public void SetWindows(List<IntPtr> wins)
        {
            Wins = wins;
            Windows.RemoveAll(h => !wins.Contains(h));
            Windows.AddRange(wins.Where(h => !Windows.Contains(h)).ToList());
        }

        /// <summary>点图标会切换到的窗口：应用已在最前就轮到下一个，否则是最近用过的那个。只有一个窗口且已在最前时没有。</summary>
        public IntPtr Next
        {
            get
            {
                var alive = Windows.Where(Native.IsWindow).ToList();
                IntPtr fg = Native.GetForegroundWindow();
                int index = alive.IndexOf(fg);
                if (index < 0 || Native.IsIconic(fg)) return Wins.FirstOrDefault(Native.IsWindow);
                return alive.Count > 1 ? alive[(index + 1) % alive.Count] : IntPtr.Zero;
            }
        }
    }

    const double BottomMargin = 6;

    readonly List<Item> items = new();
    readonly List<string> runOrder = new();     // 未固定的运行中应用，按首次出现的顺序
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly FrameClock frames;
    readonly DockPreview preview = new();
    Item? muted;                                // 刚点过的图标：鼠标移开之前不再弹预览
    Glass? glass;
    Glass.Sprite? shadow, face, label;
    Glass.Surface? shadowTex, faceTex, dotTex, sepTex, labelTex;
    int shadowCorner;
    double labelAmt;
    string labelText = "";
    IntPtr hwnd;
    AppBarReg? reg;
    double lastFrame, hoverAmt, lastFrac = 0.5, slide = 1, mouseX;
    bool rendering, inside, suppressed, autoHidden, wideRegion, first = true;
    string signature = "";
    long trashCount = -1;
    DateTime lastInside = DateTime.Now;

    static Settings Cfg => App.Cfg;
    static double S => Cfg.IconSize;
    static double BarH => S * 1.3;

    /// <summary>屏幕底部给程序坞留出的高度。</summary>
    public double ReservedHeight => Cfg.AutoHideDock ? 12 : BarH + BottomMargin + 4;

    public DockWindow()
    {
        InitializeComponent();
        frames = new FrameClock(OnFrame);
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            HwndSource.FromHwnd(hwnd)!.AddHook(AppBarReg.Hook);
            Glass.MakeTransparent(this);
        };
        Theme.Changed += () => { BuildSkin(); Wake(); };   // 壁纸变化也会触发
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, _) => Dispatcher.BeginInvoke(() => { BuildSkin(); Wake(); });   // 节电模式会关掉系统模糊
        Deactivated += (_, _) => MacMenu.OwnerDeactivated();
        MacMenu.StateChanged += Wake;
        App.Tracker.Changed += Sync;

        MouseEnter += (_, _) => Wake();
        MouseLeave += (_, _) => Wake();
        MouseMove += OnMove;
        MouseLeftButtonDown += OnDown;
        MouseLeftButtonUp += OnUp;
        LostMouseCapture += (_, _) => { if (dragging != null) DropItem(false); pressed = null; };
        MouseRightButtonUp += (_, _) => { if (inside) ShowContextMenu(hover); };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        int tick = 0;
        timer.Tick += (_, _) => { AutoHideTick(); if (++tick % 14 == 0) { UpdateTrash(); if (Glass.GraphicsLost()) Reload(); } };
        timer.Start();
    }

    public void ShowDock()
    {
        PlaceWindow();
        Show();
        glass = Glass.TryAttach(hwnd);
        BuildSkin();   // 底板要先建，图标才会叠在它上面
        Sync();
        Reconfigure();
    }

    void PlaceWindow()
    {
        double sw = Native.ScreenW / Native.Scale, sh = Native.ScreenH / Native.Scale;
        Width = sw;
        Height = S * Math.Max(Cfg.MagnifyScale, 1) + S * 0.9 + BottomMargin + 40;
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
            autoHidden = false;
        }

        Reload();
    }

    /// <summary>重新生成并上传所有贴图。</summary>
    void Reload()
    {
        BuildSkin();
        foreach (var it in items) LoadIcon(it);
        PlaceGlass();
        SetRegion(wideRegion, true);
        Wake();
    }

    public void ReloadIcons() { foreach (var it in items) LoadIcon(it); }

    /// <summary>静止时的画面，只含固定的应用和废纸篓（见 Snapshot）。实时模糊截不到，用模糊过的壁纸代替。</summary>
    public (int x, int y, System.Windows.Media.Imaging.BitmapSource image)? Picture()
    {
        if (Cfg.AutoHideDock) return null;
        var show = items.Where(i => i.Pinned || i.Kind == "trash" || i.Kind == "sep" && i.App.Key == "trash").ToList();
        double padX = S * 0.13, padBot = S * 0.17, w = show.Sum(i => BaseW(i) + IconGap) - IconGap + padX * 2, h = BarH;
        const double m = 34;   // 留出投影
        double left = Math.Round((Width - w) / 2 * Native.Scale) / Native.Scale, top = Native.ScreenH / Native.Scale - BottomMargin - h;

        var canvas = new Canvas { Width = w + m * 2, Height = h + m + BottomMargin };
        void Put(FrameworkElement e, double x, double y, double ew, double eh) { e.Width = ew; e.Height = eh; Canvas.SetLeft(e, x); Canvas.SetTop(e, y); canvas.Children.Add(e); }
        Put(new SoftShadow(Radius, 24, 7, 0.32), m, m, w, h);
        Put(new Border { CornerRadius = new CornerRadius(Radius), Background = Wallpaper.Slice(left, top, w, h) }, m, m, w, h);
        var tint = new Border { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1) };
        tint.SetResourceReference(Border.BackgroundProperty, "DockTint");
        tint.SetResourceReference(Border.BorderBrushProperty, "GlassEdge");
        Put(tint, m, m, w, h);
        var sheen = new Border { CornerRadius = new CornerRadius(Radius - 1) };
        sheen.SetResourceReference(Border.BackgroundProperty, "GlassSheen");
        Put(sheen, m + 1, m + 1, w - 2, h - 2);
        double x = m + padX, y = m + h - padBot - S;
        foreach (var it in show)
        {
            if (it.Kind == "sep")
            {
                var line = new Rectangle();
                line.SetResourceReference(Shape.FillProperty, "DockSep");
                Put(line, x + BaseW(it) / 2, y + S * 0.11, 1 / Native.Scale, S * 0.78);
            }
            else
            {
                var img = new Image { Source = it.Image };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                Put(img, x, y, S, S);
            }
            x += BaseW(it) + IconGap;
        }
        canvas.Measure(new Size(canvas.Width, canvas.Height));
        canvas.Arrange(new Rect(0, 0, canvas.Width, canvas.Height));
        canvas.UpdateLayout();
        return ((int)Math.Round((left - m) * Native.Scale), (int)Math.Round((top - m) * Native.Scale), Snapshot.Draw(canvas, canvas.Width, canvas.Height));
    }

    static double Radius => S * 0.36;

    /// <summary>底板、投影、圆点、分隔线的贴图；颜色跟着外观和壁纸走。</summary>
    void BuildSkin()
    {
        if (glass == null) return;
        bool live = Glass.Available;
        glass.ShowBackdrop(live);

        // 底板只画一小段，中间用九宫格拉伸到需要的宽度
        var tint = new Border { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1) };
        tint.SetResourceReference(Border.BackgroundProperty, live ? "DockTint" : "MenuSolid");   // 系统关了模糊时用不透明底色
        tint.SetResourceReference(Border.BorderBrushProperty, "GlassEdge");
        var sheen = new Border { CornerRadius = new CornerRadius(Radius - 1), Margin = new Thickness(1) };
        sheen.SetResourceReference(Border.BackgroundProperty, "GlassSheen");
        Swap(ref faceTex, new Glass.Surface(Glass.Snapshot(new Grid { Children = { tint, sheen } }, Radius * 2 + 8, BarH)));

        var (bmp, corner) = SoftShadow.Texture(Radius, 24, 7, 0.32);
        shadowCorner = corner;
        Swap(ref shadowTex, new Glass.Surface(bmp));

        var dot = new Ellipse { Width = 4, Height = 4 };
        dot.SetResourceReference(Shape.FillProperty, "DockDot");
        Swap(ref dotTex, new Glass.Surface(Glass.Snapshot(dot, 4, 4)));
        var sep = new Rectangle();
        sep.SetResourceReference(Shape.FillProperty, "DockSep");
        Swap(ref sepTex, new Glass.Surface(Glass.Snapshot(sep, 2, 2)));

        float s = (float)Native.Scale;
        shadow ??= glass.AddSprite();
        face ??= glass.AddSprite();
        shadow.SetImage(shadowTex!, corner, corner);
        face.SetImage(faceTex!, (float)(Radius + 1) * s);
        foreach (var it in items) { it.Dot?.SetImage(dotTex!); if (it.Kind == "sep") it.Icon?.SetImage(sepTex!); }
        labelText = "";
    }

    static void Swap(ref Glass.Surface? slot, Glass.Surface next) { slot?.Dispose(); slot = next; }

    const double Headroom = 170;   // 合成窗口比输入窗口高出的部分，拖着图标往上移时不会被切掉

    void PlaceGlass()
    {
        double s = Native.Scale;
        glass?.Place((int)Math.Round(Left * s), (int)Math.Round((Top - Headroom) * s), (int)Math.Round(Width * s), (int)Math.Round((Height + Headroom) * s), IsVisible);
    }

    public void Unregister() { reg?.Remove(); reg = null; }

    /// <summary>有全屏应用时让开。</summary>
    public void SetSuppressed(bool on) { suppressed = on; Wake(); }

    public void BringToTop()
    {
        if (!IsVisible) return;
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        PlaceGlass();
    }

    void AutoHideTick()
    {
        if (!Cfg.AutoHideDock || suppressed) return;
        Native.GetCursorPos(out var p);
        int zone = (int)((BarH + BottomMargin + 30) * Native.Scale);
        bool onScreen = p.X >= 0 && p.X < Native.ScreenW && p.Y < Native.ScreenH + 2;
        if (autoHidden) { if (onScreen && p.Y >= Native.ScreenH - 2) { lastInside = DateTime.Now; autoHidden = false; Wake(); } }
        else if ((onScreen && p.Y >= Native.ScreenH - zone) || MacMenu.IsOpen || preview.IsOpen || App.Pad?.IsVisible == true || dragging != null) lastInside = DateTime.Now;
        else if ((DateTime.Now - lastInside).TotalSeconds > 0.5) { autoHidden = true; Wake(); }
    }

    /// <summary>
    /// 平时把窗口裁剪到正好等于底板，不挡后面窗口的点击；鼠标进来后放宽，让放大的图标也能点到。
    /// 只在进出时各切换一次，不会每帧都做。
    /// </summary>
    void SetRegion(bool wide, bool force = false)
    {
        if (hwnd == IntPtr.Zero || (wide == wideRegion && !force)) return;
        wideRegion = wide;
        double s = Native.Scale, max = Cfg.Magnify ? Math.Max(1, Cfg.MagnifyScale) : 1;
        double w = items.Sum(i => BaseW(i) + IconGap) + S * 0.26, h = BarH + BottomMargin;
        if (wide) { w += S * 6 * (max - 1) + 20; h += S * (max - 1); }
        Native.SetWindowRgn(hwnd, dragging != null ? IntPtr.Zero : Native.CreateRectRgn((int)((Width - w) / 2 * s), (int)((Height - h) * s), (int)((Width + w) / 2 * s), (int)(Height * s) + 4), false);
    }

    // ---------- 内容同步 ----------

    /// <summary>根据「固定的应用 + 正在运行的窗口」更新图标列表；已有的图标原地保留，新的长出来，没了的缩回去。</summary>
    void Sync()
    {
        if (dragging != null) return;
        var pinned = Cfg.Pinned ?? new();
        var groups = App.Tracker.Windows.GroupBy(w => w.Key).ToDictionary(g => g.Key, g => g.ToList());
        var pinnedKeys = pinned.Select(p => p.Key).ToHashSet();
        runOrder.RemoveAll(k => !groups.ContainsKey(k) || pinnedKeys.Contains(k));
        foreach (var k in groups.Keys) if (!pinnedKeys.Contains(k) && !runOrder.Contains(k)) runOrder.Add(k);

        string sig = string.Join("|", pinned.Select(p => p.Key)) + "#" + string.Join("|", runOrder);
        bool changed = sig != signature;
        if (changed)
        {
            signature = sig;
            var want = new List<Item>();
            foreach (var p in pinned) want.Add(new Item { Kind = p.Path == "macdesk:launchpad" ? "launchpad" : "app", App = p, Pinned = true });
            if (runOrder.Count > 0) want.Add(new Item { Kind = "sep", App = new AppEntry { Key = "run" } });
            foreach (var k in runOrder)
            {
                var w = groups[k][0];
                want.Add(new Item { App = new AppEntry { Name = App.Tracker.NameFor(w), Key = k, Path = w.Aumid != null ? "shell:AppsFolder\\" + w.Aumid : w.Exe } });
            }
            want.Add(new Item { Kind = "sep", App = new AppEntry { Key = "trash" } });
            want.Add(new Item { Kind = "trash", App = new AppEntry { Name = "废纸篓", Path = DesktopItems.Trash, Key = "macdesk:trash" } });
            Merge(want);
        }

        foreach (var it in items)
        {
            if (it.Kind != "app") continue;
            it.SetWindows(groups.TryGetValue(it.App.Key, out var ws) ? ws.Select(w => w.Hwnd).ToList() : new());
        }
        if (changed) SetRegion(wideRegion, true);
        Wake();
    }

    void Merge(List<Item> want)
    {
        var old = items.ToDictionary(i => i.Id);
        var before = items.ToList();
        var next = new List<Item>();
        foreach (var w in want)
        {
            if (old.Remove(w.Id, out var it)) { it.App = w.App; it.Pinned = w.Pinned; it.Leaving = false; }
            else
            {
                it = w;
                it.Appear = first ? 1 : 0;
                Build(it);
            }
            next.Add(it);
        }
        // 消失的图标留在原来的邻居后面，缩完再删
        foreach (var gone in old.Values)
        {
            gone.Leaving = true;
            int at = 0;
            for (int j = before.IndexOf(gone) - 1; j >= 0; j--) { int k = next.IndexOf(before[j]); if (k >= 0) { at = k + 1; break; } }
            next.Insert(at, gone);
        }
        items.Clear();
        items.AddRange(next);
        first = false;
    }

    void Build(Item it)
    {
        if (glass == null) return;
        it.Icon = glass.AddSprite();
        if (it.Kind == "sep") { if (sepTex != null) it.Icon.SetImage(sepTex); return; }
        if (it.Kind == "app")
        {
            it.Dot = glass.AddSprite();
            it.Dot.Opacity = 0;
            if (dotTex != null) it.Dot.SetImage(dotTex);
        }
        LoadIcon(it);
    }

    void LoadIcon(Item it)
    {
        if (it.Icon == null || it.Kind == "sep") return;
        int px = IconFactory.Fit(S * (Cfg.Magnify ? Math.Max(1, Cfg.MagnifyScale) : 1));
        void Use(ImageSource src)
        {
            if (it.Icon == null) return;
            it.Image = src;
            Glass.Surface? big = it.Big, small = it.Small;
            it.Big = new Glass.Surface(Glass.Resize(src, px));
            it.Small = new Glass.Surface(Glass.Resize(src, (int)Math.Round(S * Native.Scale)));
            it.Icon.SetImage(it.Small);
            big?.Dispose(); small?.Dispose();
            Wake();
        }
        if (it.Kind == "launchpad") Use(LaunchpadIcon(px));
        else if (it.Kind == "trash") { if (ShellUtil.GetIcon(DesktopItems.Trash, 256, false) is { } bin) Use(bin); }
        else IconFactory.Get(it.App.Path, px, true, Use);
    }

    void Discard(Item it)
    {
        it.Icon?.Remove(); it.Dot?.Remove();
        it.Icon = it.Dot = null;
        it.Big?.Dispose(); it.Small?.Dispose();
        items.Remove(it);
    }

    /// <summary>自绘的启动台图标：浅灰圆角底板上九个彩色方块。</summary>
    static ImageSource LaunchpadIcon(int px)
    {
        string[] colors = ["#FF5F57", "#FEBC2E", "#28C840", "#0A84FF", "#BF5AF2", "#FF9F0A", "#64D2FF", "#FF375F", "#30D158"];
        var root = new DrawingVisual();
        var under = new DrawingVisual();
        IconFactory.DrawShadow(under, px);
        root.Children.Add(under);
        var top = new DrawingVisual();
        double side = px * IconFactory.TileRatio, x0 = (px - side) / 2, y0 = x0 - px * 0.01;
        using (var dc = top.RenderOpen())
        {
            dc.DrawGeometry(new LinearGradientBrush(Color.FromRgb(0xFB, 0xFB, 0xFD), Color.FromRgb(0xD4, 0xD6, 0xDE), 90), null, IconFactory.Squircle(new Rect(x0, y0, side, side)));
            double cell = side * 0.19, gap = side * 0.055, start = (side - cell * 3 - gap * 2) / 2;
            for (int i = 0; i < 9; i++)
                dc.DrawGeometry(new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i])), null,
                    IconFactory.Squircle(new Rect(x0 + start + i % 3 * (cell + gap), y0 + start + i / 3 * (cell + gap), cell, cell)));
        }
        root.Children.Add(top);
        return IconFactory.Bake(root, px);
    }

    void UpdateTrash()
    {
        var info = new Native.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.SHQUERYRBINFO>() };
        if (Native.SHQueryRecycleBinW(null, ref info) != 0 || info.i64NumItems == trashCount) return;
        bool stateChanged = trashCount < 0 || (trashCount == 0) != (info.i64NumItems == 0);
        trashCount = info.i64NumItems;
        if (stateChanged && items.FirstOrDefault(i => i.Kind == "trash") is { } trash) LoadIcon(trash);
    }

    // ---------- 逐帧动画 ----------

    /// <summary>让逐帧循环转起来；到位后它会自己停。</summary>
    void Wake()
    {
        if (rendering || hwnd == IntPtr.Zero) return;
        rendering = true;
        lastFrame = clock.Elapsed.TotalSeconds;
        frames.Start();
    }

    void OnFrame()
    {
        double now = clock.Elapsed.TotalSeconds, dt = Math.Min(now - lastFrame, 0.05);
        if (dt < 0.0005) return;
        lastFrame = now;
        if (!Step(dt)) return;
        frames.Stop();
        rendering = false;
    }

    /// <summary>按时间常数逼近目标，结果与帧率无关。</summary>
    static bool Approach(ref double v, double target, double dt, double speed, double eps = 0.002)
    {
        v += (target - v) * (1 - Math.Exp(-dt * speed));
        if (Math.Abs(target - v) > eps) return false;
        v = target;
        return true;
    }

    static double BaseW(Item it) => it.Kind == "sep" ? S * 0.26 : S;
    static double IconGap => S * 0.03;

    /// <returns>所有动画是否都已到位。</returns>
    bool Step(double dt)
    {
        if (items.Count == 0) return true;
        bool settled = true;

        // 显示 / 隐藏：整条滑进滑出
        bool hide = suppressed || autoHidden;
        if (!hide && !IsVisible) { Show(); BringToTop(); }
        settled &= Approach(ref slide, hide ? 1 : 0, dt, hide ? 14 : 16, 0.004);
        double s = Native.Scale;
        glass?.SetOffset(0, slide * (BarH + BottomMargin + 34) * s);
        if (hide && slide == 1)
        {
            inside = false; labelAmt = 0; hoverAmt = 0;
            if (IsVisible) { MacMenu.Close(); preview.Close(); Hide(); PlaceGlass(); }
            return true;
        }

        // 直接读光标位置，比等鼠标消息少一帧延迟
        Native.GetCursorPos(out var cur);
        mouseX = cur.X / s - Left;
        double my = cur.Y / s - Top, zoneTop = Height - BottomMargin - BarH - hoverAmt * S * ((Cfg.Magnify ? Math.Max(1, Cfg.MagnifyScale) : 1) - 1) * 0.8;
        // 放大时有效范围跟着变高，鼠标停在大图标上不会掉出去
        inside = !hide && IsMouseOver && mouseX >= barX && mouseX <= barX + barWidth && my >= zoneTop;
        if (IsMouseOver) settled = false;   // 鼠标还在上面就一直转，免得走走停停，每次重新启动都丢一帧

        bool magnify = inside && dragging == null;
        settled &= Approach(ref hoverAmt, magnify ? 1 : 0, dt, magnify ? 17 : 13);
        SetRegion(inside || hoverAmt > 0 || dragging != null);

        // 1. 每个图标的放大倍数：离鼠标越近越大，余弦衰减。鼠标位置直接参与计算、不做平滑，所以完全跟手；
        //    平滑的只有进出时的整体强度 hoverAmt。
        double gap = IconGap, padX = S * 0.13, padBot = S * 0.17, padTop = BarH - S - padBot;
        double maxScale = Cfg.Magnify ? Math.Max(1, Cfg.MagnifyScale) : 1, range = S * 2.9;
        double baseline = Height - BottomMargin - padBot;
        double w0 = 0;
        foreach (var it in items)
        {
            settled &= Approach(ref it.Appear, it.Leaving ? 0 : 1, dt, 13);
            settled &= Approach(ref it.Shift, 0, dt, 15, 0.2);
        }
        foreach (var gone in items.Where(i => i.Leaving && i.Appear == 0).ToList())
            Discard(gone);
        foreach (var it in items) w0 += (BaseW(it) + gap) * it.Appear;
        w0 -= gap;
        double x0 = (Width - w0) / 2, cx = x0, w1 = -gap;
        foreach (var it in items)
        {
            double bw = BaseW(it) * it.Appear, d = Math.Abs(mouseX - cx - bw / 2);
            // 预览面板对准图标没放大时的位置，鼠标在图标上移动时不会跟着晃
            it.Foot = new Point(Left + cx + bw / 2, Top + baseline - S * maxScale - 10);
            cx += bw + gap * it.Appear;
            it.Scale = it.Kind != "sep" && d < range ? 1 + (maxScale - 1) * hoverAmt * (Math.Cos(Math.PI * d / range) + 1) / 2 : 1;
            it.W = bw * it.Scale;
            w1 += it.W + gap * it.Appear;
        }

        // 2. 以鼠标所在比例为锚点向两边撑开
        if (magnify) lastFrac = Math.Clamp((mouseX - x0) / w0, 0, 1);
        double x = x0 - (w1 - w0) * lastFrac, top = Headroom;
        double barLeft = barX = x - padX, barW = barWidth = w1 + padX * 2, barTop = baseline - S - padTop;
        bool still = hoverAmt == 0;
        // 静止时对齐到整像素，图标最清晰；运动中保留小数，移动才顺滑
        double Snap(double v) => still ? Math.Round(v * s) : v * s;
        hover = null;
        foreach (var it in items)
        {
            it.X = x;
            double dx = x + it.Shift, dy = 0;
            if (it.Kind == "sep")
            {
                it.Icon?.Place(Math.Round((dx + it.W / 2) * s), (top + baseline - S * 0.89) * s, Math.Max(1, Math.Round(s)), S * 0.78 * s);
                if (it.Icon != null) it.Icon.Opacity = it.Appear;
            }
            else
            {
                if (it.Bounce >= 0)
                {
                    // 启动时弹跳：每 0.62 秒一下；窗口出现后把当前这一下跳完就停
                    const double period = 0.62;
                    int prev = (int)(it.Bounce / period);
                    it.Bounce += dt;
                    double t = it.Bounce % period / period;
                    dy = -S * 0.5 * 4 * t * (1 - t);
                    if (prev != (int)(it.Bounce / period) && (it.Wins.Count > 0 || it.Bounce > period * 7)) { it.Bounce = -1; dy = 0; }
                    settled = false;
                }
                if (it.Icon != null)
                {
                    bool exact = still && it.Scale == 1 && it.Appear == 1;
                    if ((exact ? it.Small : it.Big) is { Ptr: not 0 } tex) it.Icon.SetImage(tex);
                    double size = exact ? Math.Round(S * s) : it.W * s;
                    if (it == dragging) it.Icon.Place(dragX * s, (top + dragY) * s, size, size);
                    else it.Icon.Place(Snap(dx), Snap(top + baseline - it.W + dy), size, size);
                    it.Icon.Opacity = it.Appear;
                }
                if (it.Dot != null)
                {
                    it.Dot.Place(Snap(dx + it.W / 2 - 2), Snap(top + baseline + padBot * 0.36), 4 * s, 4 * s);
                    it.Dot.Opacity = it == dragging || it.Wins.Count == 0 ? 0 : it.Appear;
                }
                if (inside && mouseX >= x - gap / 2 && mouseX < x + it.W + gap / 2 && !it.Leaving) hover = it;
            }
            x += it.W + gap * it.Appear;
        }

        // 3. 底板、投影、玻璃
        if (glass != null)
        {
            double bx = Snap(barLeft), by = Math.Round((top + barTop) * s), bw = Snap(barW), bh = Math.Round(BarH * s), pad = (24 + 7) * s;
            glass.SetRect(bx, by, bw, bh, Radius * s);
            face?.Place(bx, by, bw, bh);
            shadow?.Place(bx - pad, by - pad, bw + pad * 2, bh + pad * 2);
        }

        // 4. 窗口预览；打开后窗口标题已经写在上面，就不再显示名字气泡
        if (hover != muted) muted = null;
        bool canPreview = dragging == null && !MacMenu.IsOpen && hover is { Wins.Count: > 0 } && hover != muted;
        preview.Point(canPreview ? hover : null, hover != null && !canPreview);

        // 5. 名字气泡
        var named = dragging ?? (MacMenu.IsOpen || preview.IsOpen && canPreview ? null : hover);
        if (named != null)
        {
            MakeLabel(dragOut ? "松开即可移除" : named.App.Name);
            double lx = named == dragging ? dragX + S / 2 : named.X + named.W / 2, ly = named == dragging ? dragY : baseline - named.W;
            if (labelTex != null) label?.Place(lx * s - labelTex.W / 2.0, (top + ly - 6) * s - labelTex.H, labelTex.W, labelTex.H);
        }
        settled &= Approach(ref labelAmt, named != null ? 1 : 0, dt, named != null ? 30 : 20, 0.01);
        if (label != null) label.Opacity = labelAmt;
        return settled && dragging == null;
    }

    double barX, barWidth = 1;

    void MakeLabel(string text)
    {
        if (text == labelText || glass == null) return;
        labelText = text;
        var t = new TextBlock { Text = text, FontSize = 13, FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI") };
        t.SetResourceReference(TextBlock.ForegroundProperty, "MenuFg");
        var b = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 5, 11, 6), BorderThickness = new Thickness(1), Child = t };
        b.SetResourceReference(Border.BackgroundProperty, "MenuSolid");
        b.SetResourceReference(Border.BorderBrushProperty, "MenuBorder");
        b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var next = new Glass.Surface(Glass.Snapshot(b, Math.Ceiling(b.DesiredSize.Width), Math.Ceiling(b.DesiredSize.Height)));
        if (label == null) label = glass.AddSprite(); else label.ToFront();
        label.SetImage(next);
        Swap(ref labelTex, next);
    }

    // ---------- 点击、拖动排序 ----------

    Item? hover, pressed, dragging;
    Point pressPt;
    double dragX, dragY;
    bool dragOut;

    void OnDown(object sender, MouseButtonEventArgs e)
    {
        MacMenu.Close();
        if (hover == null) return;
        var target = hover;
        CaptureMouse();
        pressed = target;
        pressPt = e.GetPosition(Root);
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        Wake();
        if (pressed == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Root);
        if (dragging == null)
        {
            if (!pressed.Pinned || (p - pressPt).Length < 8) return;
            dragging = pressed;
            preview.Close();
            dragging.Icon?.ToFront();
            SetRegion(true, true);
        }
        dragX = p.X - S / 2;
        dragY = Math.Min(p.Y - S / 2, Height - BottomMargin - S);
        dragOut = p.Y < Height - BottomMargin - BarH - S * 0.5;

        // 越过相邻图标的中线就换位，被挤开的图标平滑滑过去
        int from = items.IndexOf(dragging);
        if (from < 0) return;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it == dragging || !it.Pinned || it.Leaving) continue;
            double mid = it.X + it.W / 2;
            if (!(i < from && p.X < mid) && !(i > from && p.X > mid)) continue;
            double step = dragging.W + IconGap;
            if (i > from) for (int j = from + 1; j <= i; j++) items[j].Shift += step;
            else for (int j = i; j < from; j++) items[j].Shift -= step;
            items.RemoveAt(from);
            items.Insert(i, dragging);
            break;
        }
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        var target = pressed;
        bool wasDrag = dragging != null;
        if (wasDrag) DropItem(true);
        pressed = null;
        ReleaseMouseCapture();
        if (!wasDrag && target != null && target == hover) Activate(target);
    }

    void DropItem(bool commit)
    {
        var it = dragging!;
        bool remove = commit && dragOut;
        dragging = null;
        dragOut = false;
        SetRegion(true, true);
        it.Shift = dragX - it.X;
        if (remove) { Unpin(it); return; }
        var order = items.Where(i => i.Pinned).Select(i => i.App.Key).ToList();
        Cfg.Pinned = Cfg.Pinned!.OrderBy(p => { int i = order.IndexOf(p.Key); return i < 0 ? int.MaxValue : i; }).ToList();
        Cfg.Save();
        Sync();
    }

    void Activate(Item it)
    {
        switch (it.Kind)
        {
            case "launchpad": App.Pad.Toggle(); return;
            case "trash": ShellUtil.Launch(DesktopItems.Trash); return;
            case "sep": return;
        }
        App.Pad.Dismiss();
        preview.Close();
        muted = it;
        if (!it.Wins.Any(Native.IsWindow)) { Launch(it); return; }
        // 已经在最前：多窗口就轮换，单窗口就最小化
        IntPtr next = it.Next;
        if (next != IntPtr.Zero) Native.ActivateWindow(next);
        else Native.ShowWindow(it.Wins.First(Native.IsWindow), Native.SW_MINIMIZE);
    }

    void Launch(Item it)
    {
        ShellUtil.Launch(it.App.Path);
        if (it.Bounce < 0) it.Bounce = 0;
        Wake();
    }

    void ShowContextMenu(Item? it)
    {
        preview.Close();
        muted = it;
        var menu = new List<MenuEntry>();
        if (it == null)
        {
            menu.Add(new("程序坞设置…", App.ShowSettings));
            menu.Add(MenuEntry.Sep);
            menu.Add(new("退出 MacDesk", App.Quit));
        }
        else if (it.Kind == "launchpad")
        {
            menu.Add(new("打开启动台", () => App.Pad.Toggle()));
            menu.Add(MenuEntry.Sep);
            menu.Add(new("从程序坞中移除", () => Unpin(it)));
            menu.Add(MenuEntry.Sep);
            menu.Add(new("退出 MacDesk", App.Quit));
        }
        else if (it.Kind == "trash")
        {
            menu.Add(new("打开", () => ShellUtil.Launch(DesktopItems.Trash)));
            menu.Add(new("清倒废纸篓…", () => { DesktopItems.EmptyTrash(); UpdateTrash(); }, Enabled: trashCount != 0));
        }
        else
        {
            bool running = it.Wins.Count > 0;
            foreach (var h in it.Windows.Take(8))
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
        // 贴着（可能正放大着的）图标顶部弹出，不盖住图标
        double foot = Math.Min(Height - BottomMargin - BarH, Height - BottomMargin - S * 0.17 - (it?.W ?? 0));
        MacMenu.Show(Root, menu, PlacementMode.Top, new Point(it != null ? it.X + it.W / 2 : mouseX, Top + foot));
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
