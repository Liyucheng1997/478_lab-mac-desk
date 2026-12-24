using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 桌面分组：把桌面图标按类型收进一个个大框，类似手机上的大文件夹。
///
/// 这是一个铺满屏幕、始终待在所有窗口最底下的透明窗口。用窗口区域（region）把它裁剪到
/// 只剩大框所在的范围，所以框以外的地方点的还是 Windows 桌面，右键菜单照旧。
/// </summary>
public class DesktopWindow : Window
{
    // 一个标准框是 4 列 2 行；图标多于 8 个时横向占两格，再多就收进「更多」
    const double CellW = 94, CellH = 102, PadX = 16, TitleH = 42, PadB = 10, Gap = 22, IconSize = 66, Radius = 30;
    const double UnitW = CellW * 4 + PadX * 2, UnitH = TitleH + CellH * 2 + PadB;

    class Tile
    {
        public DeskItem Item = null!;
        public Border Visual = null!;
        public Image Img = null!;
        public TextBlock Label = null!;
        public TranslateTransform Pos = new();
        public ScaleTransform Zoom = new(1, 1);
        public BoxView? Box;
        public double X, Y;
        public bool Placed;
    }

    class BoxView
    {
        public DesktopBox Box = null!;
        public Canvas Root = new();
        public SoftShadow Shadow = new(Radius, 26, 8, 0.30);
        public Border Panel = new() { CornerRadius = new CornerRadius(Radius) };
        public ImageBrush? Glass;
        public Border Hot = new() { CornerRadius = new CornerRadius(Radius), Opacity = 0, IsHitTestVisible = false };
        public TextBlock Title = new();
        public TextBlock Count = new();
        public TranslateTransform Pos = new();
        public double X, Y, W, H;
        public int Slots, Cols;
        public Border? More;
        public bool Placed;
    }

    static readonly StringComparer ByName = StringComparer.Create(new System.Globalization.CultureInfo("zh-CN"), true);

    readonly Canvas root = new(), boxLayer = new(), tileLayer = new(), topLayer = new();
    readonly ScaleTransform zoom = new(1, 1);
    readonly Dictionary<string, Tile> tiles = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, BoxView> views = new();
    readonly DispatcherTimer regionTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    IntPtr hwnd;
    bool allowZ, raised;
    double K => zoom.ScaleX;

    static Settings Cfg => App.Cfg;

    public DesktopWindow()
    {
        Title = "MacDesk 桌面";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        FontSize = 12.5;
        root.RenderTransform = zoom;
        root.Children.Add(boxLayer);
        root.Children.Add(tileLayer);
        root.Children.Add(topLayer);
        Content = root;

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            HwndSource.FromHwnd(hwnd)!.AddHook(Hook);
            Native.NotFullscreenApp(hwnd);
            Glass.MakeTransparent(this);
        };
        Deactivated += (_, _) => { MacMenu.OwnerDeactivated(); commitRename?.Invoke(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !(e.OriginalSource is TextBox)) { MacMenu.Close(); Collapse(); } };
        regionTimer.Tick += (_, _) => { regionTimer.Stop(); ApplyRegion(); };
        DesktopItems.Changed += () => { if (IsVisible) Rescan(true); };
        Wallpaper.Changed += RefreshGlass;
        Theme.Changed += RefreshGlass;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
        LostMouseCapture += (_, _) => { if (dragging) EndDrag(); pressTile = null; pressBox = null; };
    }

    // ---------- 显示、层级 ----------

    /// <summary>按当前设置显示或收起分组。</summary>
    public void Apply()
    {
        if (!Cfg.DesktopBoxes)
        {
            if (IsVisible) Hide();
            SystemTweaks.ShowDesktopIcons(true);
            return;
        }
        Cover();
        DesktopItems.Watch();
        Rescan(false);
        if (!IsVisible)
        {
            Show();
            SendToBottom();
            ApplyRegion();
            if (!App.Booted) PlayIntro();   // 开机时画面已经由先导摆好了，再播一遍入场会闪
        }
        SystemTweaks.ShowDesktopIcons(false);
    }

    void Cover()
    {
        Left = 0; Top = 0;
        Width = Native.ScreenW / Native.Scale;
        Height = Native.ScreenH / Native.Scale;
    }

    /// <summary>屏幕分辨率、程序坞大小变化后重新摆放。</summary>
    public void Reposition()
    {
        if (!Cfg.DesktopBoxes || !IsVisible) return;
        Cover();
        Layout(false);
    }

    [StructLayout(LayoutKind.Sequential)] struct WINDOWPOS { public IntPtr hwnd, after; public int x, y, cx, cy; public uint flags; }

    IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        // 除了我们自己主动调整，任何事（包括被点击、被激活）都不许改变它的层级
        if (msg == 0x46 /* WM_WINDOWPOSCHANGING */ && !allowZ)
        {
            var p = Marshal.PtrToStructure<WINDOWPOS>(l);
            p.flags |= Native.SWP_NOZORDER;
            Marshal.StructureToPtr(p, l, false);
        }
        return IntPtr.Zero;
    }

    /// <summary>资源管理器刚建好桌面：重新沉到底，正好压在它上面。</summary>
    public void ShellStarted()
    {
        if (!Cfg.DesktopBoxes || !IsVisible) return;
        SendToBottom();
        SystemTweaks.ShowDesktopIcons(false);
        Reposition();
    }

    /// <summary>所有大框的画面和它在屏幕上的位置（见 Snapshot）；正在操作时返回 null。</summary>
    public (int x, int y, System.Windows.Media.Imaging.BitmapSource image)? Picture()
    {
        if (!IsVisible || dragging || overlay != null || commitRename != null || views.Count == 0) return null;
        var all = Snapshot.Draw(root, Width, Height);
        double s = Native.Scale * K;
        const int m = 40;   // 留出投影
        int x0 = Math.Max(0, (int)((views.Values.Min(v => v.X) - m) * s)), y0 = Math.Max(0, (int)((views.Values.Min(v => v.Y) - m) * s));
        int x1 = Math.Min(all.PixelWidth, (int)((views.Values.Max(v => v.X + v.W) + m) * s)), y1 = Math.Min(all.PixelHeight, (int)((views.Values.Max(v => v.Y + v.H) + m) * s));
        if (x1 <= x0 || y1 <= y0) return null;
        var part = new System.Windows.Media.Imaging.CroppedBitmap(all, new Int32Rect(x0, y0, x1 - x0, y1 - y0));
        part.Freeze();
        return (x0, y0, part);
    }

    void SetZ(int after)
    {
        allowZ = true;
        Native.SetWindowPos(hwnd, new IntPtr(after), 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        allowZ = false;
    }

    void SendToBottom() { SetZ(-2 /* 取消置顶 */); SetZ(1 /* 置底 */); raised = false; }

    /// <summary>
    /// 「显示桌面」（Win+D）会把系统桌面提到所有窗口上面，连我们一起盖住。
    /// 发现自己跑到系统桌面下面时临时提上来，用户切回别的窗口后再沉下去。
    /// </summary>
    public void CheckZOrder()
    {
        if (hwnd == IntPtr.Zero || !IsVisible) return;
        SystemTweaks.ShowDesktopIcons(false);   // 资源管理器重启或刷新后会把图标重新显示出来
        IntPtr host = SystemTweaks.FindDesktop().host, fg = Native.GetForegroundWindow();
        if (host == IntPtr.Zero) return;
        if (raised)
        {
            if (fg != IntPtr.Zero && fg != host && fg != hwnd && !MacMenu.IsOpen && Native.ClassName(fg) is not ("WorkerW" or "Progman")) SendToBottom();
            return;
        }
        for (IntPtr h = Native.GetWindow(hwnd, 2 /* GW_HWNDNEXT */); h != IntPtr.Zero; h = Native.GetWindow(h, 2))
            if (h == host) return;   // 桌面在我们下面，正常
        raised = true;
        SetZ(-1);
        App.Bar.BringToTop();
        App.Dock.BringToTop();
    }

    /// <summary>把窗口裁剪到大框所在范围，其余地方让给 Windows 桌面。</summary>
    void ApplyRegion()
    {
        if (hwnd == IntPtr.Zero || dragging || overlay != null) return;
        double s = Native.Scale * K;
        IntPtr all = Native.CreateRectRgn(0, 0, 0, 0);
        const int m = 30;   // 给投影留的边
        foreach (var v in views.Values)
        {
            IntPtr r = Native.CreateRectRgn((int)((v.X - m) * s), (int)((v.Y - m) * s), (int)((v.X + v.W + m) * s), (int)((v.Y + v.H + m + 8) * s));
            Native.CombineRgn(all, all, r, 2 /* RGN_OR */);
            Native.DeleteObject(r);
        }
        Native.SetWindowRgn(hwnd, all, true);   // 句柄从此归系统管
    }

    void OpenRegion()
    {
        regionTimer.Stop();
        if (hwnd != IntPtr.Zero) Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
    }

    // ---------- 内容 ----------

    void Rescan(bool animate)
    {
        if (dragging || DesktopItems.Scan() is not { } items) return;
        var alive = items.Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool dirty = false;
        foreach (var b in Cfg.Boxes) dirty |= b.Items.RemoveAll(k => !alive.Contains(k) || !seen.Add(k)) > 0;
        foreach (var it in items.Where(i => !seen.Contains(i.Key)).OrderBy(i => i.Name, ByName))
        {
            BuiltIn(DesktopItems.Classify(it)).Items.Add(it.Key);
            dirty = true;
        }
        if (dirty) Cfg.Save();

        foreach (var gone in tiles.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            tileLayer.Children.Remove(tiles[gone].Visual);
            tiles.Remove(gone);
        }
        foreach (var it in items)
            if (tiles.TryGetValue(it.Key, out var t)) t.Item = it;
            else tiles[it.Key] = MakeTile(it);
        Layout(animate);
    }

    static DesktopBox BuiltIn(string id)
    {
        if (Cfg.Boxes.FirstOrDefault(b => b.Id == id) is { } hit) return hit;
        static int Rank(string id) => Array.FindIndex(Category.All, c => c.Id == id);
        var box = new DesktopBox { Id = id, Name = Category.NameOf(id) };
        int at = Cfg.Boxes.FindIndex(b => Rank(b.Id) > Rank(id));   // 按预设的先后插入，自建的分组排在后面
        Cfg.Boxes.Insert(at < 0 ? Cfg.Boxes.Count : at, box);
        return box;
    }

    static bool IsBuiltIn(string id) => Category.All.Any(c => c.Id == id);

    static (FrameworkElement zoomer, ScaleTransform zoom) Zoomable(Image img)
    {
        var z = new ScaleTransform(1, 1);
        return (new Grid { Children = { img }, RenderTransform = z, RenderTransformOrigin = new Point(0.5, 0.5) }, z);
    }

    Tile MakeTile(DeskItem it)
    {
        var t = new Tile { Item = it, Img = new Image { Width = IconSize, Height = IconSize } };
        RenderOptions.SetBitmapScalingMode(t.Img, BitmapScalingMode.HighQuality);
        t.Label = new TextBlock
        {
            Text = it.Name, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = CellW - 6, HorizontalAlignment = HorizontalAlignment.Center,
        };
        t.Label.SetResourceReference(TextBlock.ForegroundProperty, "BoxFg");
        (var zoomer, t.Zoom) = Zoomable(t.Img);
        t.Visual = new Border
        {
            Width = CellW, Height = CellH, Background = Brushes.Transparent, RenderTransform = t.Pos, ToolTip = it.Name,
            Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { zoomer, t.Label } },
        };
        ToolTipService.SetInitialShowDelay(t.Visual, 900);
        t.Visual.MouseEnter += (_, _) => { if (!dragging) Spring(t.Zoom, 1.09); };
        t.Visual.MouseLeave += (_, _) => { if (t != dragTile) Spring(t.Zoom, 1); };
        t.Visual.MouseLeftButtonDown += (_, e) => { Press(e); pressTile = t; Ease(t.Zoom, 0.90, 90); };
        t.Visual.MouseRightButtonUp += (_, e) => { e.Handled = true; TileMenu(t); };
        tileLayer.Children.Add(t.Visual);
        LoadIcon(t);
        return t;
    }

    static void LoadIcon(Tile t) =>
        IconFactory.Get(t.Item.Key, IconFactory.Fit(IconSize * 1.2), t.Item.IsApp, img => t.Img.Source = img);

    /// <summary>「统一图标外观」开关变化后重新取图标。</summary>
    public void ReloadIcons() { foreach (var t in tiles.Values) LoadIcon(t); }

    BoxView MakeBox(DesktopBox box)
    {
        var v = new BoxView { Box = box };
        v.Root.RenderTransform = v.Pos;
        var tint = new Border { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1) };
        tint.SetResourceReference(Border.BackgroundProperty, "BoxTint");
        tint.SetResourceReference(Border.BorderBrushProperty, "GlassEdge");
        var sheen = new Border { CornerRadius = new CornerRadius(Radius - 1), Margin = new Thickness(1), IsHitTestVisible = false };
        sheen.SetResourceReference(Border.BackgroundProperty, "GlassSheen");
        v.Hot.Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        v.Hot.BorderBrush = new SolidColorBrush(Color.FromArgb(0xD0, 255, 255, 255));
        v.Hot.BorderThickness = new Thickness(1.5);

        v.Title.FontSize = 14.5;
        v.Title.FontWeight = FontWeights.SemiBold;
        v.Title.SetResourceReference(TextBlock.ForegroundProperty, "BoxFg");
        v.Count.Margin = new Thickness(7, 1, 0, 0);
        v.Count.VerticalAlignment = VerticalAlignment.Center;
        v.Count.SetResourceReference(TextBlock.ForegroundProperty, "BoxDim");
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(PadX + 8, 14, 0, 0), VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false, Children = { v.Title, v.Count },
        };
        v.Panel.Child = new Grid { Children = { tint, sheen, v.Hot, head } };
        v.Root.Children.Add(v.Shadow);
        v.Root.Children.Add(v.Panel);
        v.Panel.MouseLeftButtonDown += (_, e) =>
        {
            Press(e);
            if (e.ClickCount == 2 && e.GetPosition(v.Panel).Y < TitleH) { ReleaseMouseCapture(); Rename(v); }
            else pressBox = v;
        };
        v.Panel.MouseRightButtonUp += (_, e) => { e.Handled = true; BoxMenu(v); };
        boxLayer.Children.Add(v.Root);
        return v;
    }

    /// <summary>壁纸或深浅色变化后重做玻璃底和文字阴影。</summary>
    void RefreshGlass()
    {
        foreach (var v in views.Values) { v.Glass = null; AimGlass(v, v.X, v.Y); }
        foreach (var t in tiles.Values) t.Label.Effect = Theme.BoxWhiteText ? textShadow : null;   // 白字加一层淡阴影，浅色壁纸上也看得清
    }

    static readonly DropShadowEffect textShadow = MakeTextShadow();
    static DropShadowEffect MakeTextShadow()
    {
        var e = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Direction = 270, Opacity = 0.45, Color = Colors.Black };
        e.Freeze();
        return e;
    }

    void AimGlass(BoxView v, double x, double y)
    {
        if (v.W <= 0) return;
        if (v.Glass == null) v.Panel.Background = v.Glass = Wallpaper.Slice(x * K, y * K, v.W * K, v.H * K);
        else Wallpaper.Aim(v.Glass, x * K, y * K, v.W * K, v.H * K);
    }

    // ---------- 布局 ----------

    void Layout(bool animate)
    {
        if (animate && overlay == null) { OpenRegion(); regionTimer.Start(); }

        // 空的内置分类不显示；自建的分组即使空着也留着，好往里拖
        var show = Cfg.Boxes.Where(b => b.Items.Any(tiles.ContainsKey) || !IsBuiltIn(b.Id)).ToList();
        if (dragTile == null) foreach (var gone in views.Keys.Except(show.Select(b => b.Id)).ToList()) { boxLayer.Children.Remove(views[gone].Root); views.Remove(gone); }

        // 先按用户选的大小排，放不下再整体缩小
        double top = MenuBarWindow.BarHeight + 14, bottom = (App.Dock?.ReservedHeight ?? 80) + 8;
        // 拖图标时锁定各个框的位置和大小，只在框内让位；否则路过的框临时变宽，会把落点挤走
        bool frozen = dragTile != null;
        double availW = Width - 48, availH = Height - top - bottom, k = Cfg.DesktopScale;
        int rows = 0;
        var plan = new List<(DesktopBox box, int c, int r, int span)>();
        while (!frozen)
        {
            int cols = Math.Clamp((int)((availW / k + Gap) / (UnitW + Gap)), 1, 6);
            plan = Pack(show, cols, out rows);
            if (rows * (UnitH + Gap) - Gap <= availH / k || k < 0.45) break;
            k -= 0.03;
        }
        if (frozen) k = K;
        bool rescaled = zoom.ScaleX != k;
        zoom.ScaleX = zoom.ScaleY = k;
        int usedCols = plan.Count == 0 ? 1 : plan.Max(p => p.c + p.span);
        double totalW = usedCols * (UnitW + Gap) - Gap, totalH = rows * (UnitH + Gap) - Gap;
        double x0 = (Width / k - totalW) / 2, y0 = top / k + Math.Max(0, (availH / k - totalH) * 0.42);

        foreach (var (box, c, r, span) in plan)
        {
            if (!views.TryGetValue(box.Id, out var v)) views[box.Id] = v = MakeBox(box);
            v.Box = box;
            v.X = x0 + c * (UnitW + Gap); v.Y = y0 + r * (UnitH + Gap);
            v.W = span * (UnitW + Gap) - Gap; v.H = UnitH;
            v.Cols = 4 * span; v.Slots = v.Cols * 2;
            v.Shadow.Width = v.Panel.Width = v.W;
            v.Shadow.Height = v.Panel.Height = v.H;
            v.Title.Text = box.Name;
            if (v != dragBox) MoveTo(v.Pos, v.X, v.Y, animate && v.Placed);
            v.Placed = true;
            AimGlass(v, v.X, v.Y);
        }

        foreach (var v in views.Values)
        {
            var mine = v.Box.Items.Where(tiles.ContainsKey).ToList();
            v.Count.Text = mine.Count > 0 ? mine.Count.ToString() : "把图标拖到这里";

            // 放不下的收进最后一格的「更多」
            bool overflow = mine.Count > v.Slots, had = v.More != null;
            double pitch = (v.W - PadX * 2) / v.Cols;
            for (int i = 0; i < mine.Count; i++)
            {
                var t = tiles[mine[i]];
                t.Box = v;
                t.Visual.Visibility = overflow && i >= v.Slots - 1 && t != dragTile ? Visibility.Hidden : Visibility.Visible;
                int slot = Math.Min(i, v.Slots - 1);
                t.X = v.X + PadX + slot % v.Cols * pitch + (pitch - CellW) / 2;
                t.Y = v.Y + TitleH + slot / v.Cols * CellH;
                if (t != dragTile && (dragBox == null || v != dragBox)) MoveTo(t.Pos, t.X, t.Y, animate && t.Placed);
                t.Placed = true;
            }
            if (!frozen || !overflow || had) UpdateMore(v, overflow ? mine.Skip(v.Slots - 1).ToList() : null, pitch);
        }
        if (!animate || rescaled) RefreshGlass();
        else foreach (var t in tiles.Values) t.Label.Effect ??= Theme.BoxWhiteText ? textShadow : null;
        if (!animate) ApplyRegion();
    }

    /// <summary>从左到右、从上到下找第一个放得下的空位，窄框会自动填进前面的空档。</summary>
    List<(DesktopBox, int, int, int)> Pack(List<DesktopBox> boxes, int cols, out int rows)
    {
        var used = new HashSet<(int, int)>();
        var plan = new List<(DesktopBox, int, int, int)>();
        rows = 0;
        foreach (var b in boxes)
        {
            int span = Math.Min(cols, b.Items.Count(tiles.ContainsKey) > 8 ? 2 : 1);
            for (int r = 0; ; r++)
            {
                int at = -1;
                for (int c = 0; c <= cols - span && at < 0; c++) if (Enumerable.Range(c, span).All(x => !used.Contains((r, x)))) at = c;
                if (at < 0) continue;
                for (int x = 0; x < span; x++) used.Add((r, at + x));
                plan.Add((b, at, r, span));
                rows = Math.Max(rows, r + 1);
                break;
            }
        }
        return plan;
    }

    // ---------- 动画 ----------

    static readonly IEasingFunction Smooth = new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut };
    static readonly IEasingFunction Springy = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut };

    static void MoveTo(TranslateTransform t, double x, double y, bool animate)
    {
        if (!animate)
        {
            t.BeginAnimation(TranslateTransform.XProperty, null);
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.X = x; t.Y = y;
            return;
        }
        var d = TimeSpan.FromMilliseconds(420);
        t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, d) { EasingFunction = Smooth });
        t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, d) { EasingFunction = Smooth });
    }

    static void Ease(ScaleTransform t, double to, int ms, IEasingFunction? ease = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease ?? Smooth };
        t.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    static void Spring(ScaleTransform t, double to) => Ease(t, to, 260, Springy);

    static void FadeTo(UIElement e, double to, int ms) => e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));

    /// <summary>首次出现时，各个框依次浮上来。</summary>
    void PlayIntro()
    {
        int i = 0;
        foreach (var v in views.Values.OrderBy(v => v.Y).ThenBy(v => v.X))
        {
            var delay = TimeSpan.FromMilliseconds(45 * i++);
            Rise(v.Root, v.Pos, v.Y, delay);
            foreach (var t in tiles.Values.Where(t => t.Box == v)) Rise(t.Visual, t.Pos, t.Y, delay);
        }
        static void Rise(UIElement e, TranslateTransform pos, double y, TimeSpan delay)
        {
            var fade = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.Zero));
            fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, delay));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, delay + TimeSpan.FromMilliseconds(320)));
            e.BeginAnimation(OpacityProperty, fade);
            pos.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y + 26, y, TimeSpan.FromMilliseconds(520)) { BeginTime = delay, EasingFunction = Smooth });
        }
    }

    // ---------- 点击与拖动 ----------

    Tile? pressTile, dragTile, lastClick;
    BoxView? pressBox, dragBox;
    Point pressPt, grab;
    bool dragging;
    int lastClickAt;

    void Press(MouseButtonEventArgs e)
    {
        e.Handled = true;
        MacMenu.Close();
        commitRename?.Invoke();
        CaptureMouse();   // 可能触发 LostMouseCapture，所以在记录按下对象之前调用
        pressTile = null; pressBox = null;
        pressPt = e.GetPosition(root);
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || (pressTile == null && pressBox == null)) return;
        var p = e.GetPosition(root);
        if (!dragging)
        {
            if ((p - pressPt).Length < 7) return;
            dragging = true;
            OpenRegion();
            if (pressTile != null)
            {
                dragTile = pressTile;
                grab = new Point(pressPt.X - dragTile.X, pressPt.Y - dragTile.Y);
                Panel.SetZIndex(dragTile.Visual, 100);
                dragTile.Visual.Opacity = 0.92;
                Spring(dragTile.Zoom, 1.16);
            }
            else
            {
                dragBox = pressBox!;
                grab = new Point(pressPt.X - dragBox.X, pressPt.Y - dragBox.Y);
                Panel.SetZIndex(dragBox.Root, 100);
                foreach (var t in tiles.Values.Where(t => t.Box == dragBox)) Panel.SetZIndex(t.Visual, 50);
            }
        }
        if (dragTile != null) DragTile(p); else DragBox(p);
    }

    void DragTile(Point p)
    {
        var t = dragTile!;
        MoveTo(t.Pos, p.X - grab.X, p.Y - grab.Y, false);
        var v = views.Values.FirstOrDefault(b => p.X >= b.X && p.X <= b.X + b.W && p.Y >= b.Y && p.Y <= b.Y + b.H);
        foreach (var b in views.Values) FadeTo(b.Hot, b == v ? 1 : 0, 160);
        if (v == null) return;

        int col = Math.Clamp((int)((p.X - v.X - PadX) / ((v.W - PadX * 2) / v.Cols)), 0, v.Cols - 1);
        int row = Math.Clamp((int)((p.Y - v.Y - TitleH) / CellH), 0, 1);
        string key = t.Item.Key;
        var from = Cfg.Boxes.First(b => b.Items.Contains(key));
        int index = Math.Min(row * v.Cols + col, v.Box.Items.Count - (from == v.Box ? 1 : 0));
        if (from == v.Box && from.Items.IndexOf(key) == index) return;
        from.Items.Remove(key);
        v.Box.Items.Insert(index, key);
        Layout(true);
        OpenRegion();
    }

    void DragBox(Point p)
    {
        var v = dragBox!;
        // 拖到别的框中心附近时交换先后
        var over = views.Values.FirstOrDefault(b => b != v && Math.Abs(p.X - b.X - b.W / 2) < b.W * 0.36 && Math.Abs(p.Y - b.Y - b.H / 2) < b.H * 0.4);
        if (over != null)
        {
            int to = Cfg.Boxes.IndexOf(over.Box);
            Cfg.Boxes.Remove(v.Box);
            Cfg.Boxes.Insert(to, v.Box);
            Layout(true);
            OpenRegion();
        }
        double x = p.X - grab.X, y = p.Y - grab.Y;
        MoveTo(v.Pos, x, y, false);
        foreach (var t in tiles.Values.Where(t => t.Box == v)) MoveTo(t.Pos, x + t.X - v.X, y + t.Y - v.Y, false);
        AimGlass(v, x, y);
    }

    void OnUp(object sender, MouseButtonEventArgs e)
    {
        var tile = pressTile;
        bool wasDrag = dragging;
        if (dragTile != null) DragTile(e.GetPosition(root));   // 以松手的位置为准
        if (dragging) EndDrag();
        pressTile = null; pressBox = null;
        ReleaseMouseCapture();
        if (tile == null || wasDrag) return;
        bool over = tile.Visual.InputHitTest(e.GetPosition(tile.Visual)) != null;
        Spring(tile.Zoom, over ? 1.09 : 1);
        if (over && (Cfg.DesktopSingleClick || DoubleClicked(tile))) Open(tile);
    }

    bool DoubleClicked(Tile t)
    {
        bool twice = lastClick == t && Environment.TickCount - lastClickAt < 450;
        lastClick = twice ? null : t;
        lastClickAt = Environment.TickCount;
        return twice;
    }

    void EndDrag()
    {
        dragging = false;
        if (dragTile is { } t) { t.Visual.Opacity = 1; Spring(t.Zoom, 1); }
        if (dragBox is { } b) Panel.SetZIndex(b.Root, 0);
        foreach (var x in tiles.Values) Panel.SetZIndex(x.Visual, 0);
        foreach (var v in views.Values) FadeTo(v.Hot, 0, 200);
        dragTile = null; dragBox = null;
        Cfg.Save();
        Layout(true);
    }

    void Open(Tile t)
    {
        ShellUtil.Launch(t.Item.Key);
        // 图标向外放大并淡出一下，给一个「正在打开」的反馈
        var s = new ScaleTransform(1, 1);
        var ghost = new Image { Source = t.Img.Source, Width = IconSize, Height = IconSize, IsHitTestVisible = false, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = s };
        Canvas.SetLeft(ghost, t.X + (CellW - IconSize) / 2);
        Canvas.SetTop(ghost, t.Y + 9);
        topLayer.Children.Add(ghost);
        Ease(s, 1.7, 420);
        var fade = new DoubleAnimation(0.75, 0, TimeSpan.FromMilliseconds(420));
        fade.Completed += (_, _) => topLayer.Children.Remove(ghost);
        ghost.BeginAnimation(OpacityProperty, fade);
    }

    // ---------- 「更多」：展开一个分组 ----------

    FrameworkElement? overlay;

    void UpdateMore(BoxView v, List<string>? rest, double pitch)
    {
        if (v.More != null) { v.Root.Children.Remove(v.More); v.More = null; }
        if (rest == null) return;
        var mini = new UniformGrid { Rows = 2, Columns = 2, Width = IconSize * 0.86, Height = IconSize * 0.86, Margin = new Thickness(0, 4, 0, 5) };
        foreach (var key in rest.Take(4))
        {
            var img = new Image { Margin = new Thickness(1) };
            IconFactory.Get(key, IconFactory.Fit(IconSize / 2), tiles[key].Item.IsApp, s => img.Source = s);
            mini.Children.Add(img);
        }
        var label = new TextBlock { Text = $"还有 {rest.Count} 个", TextAlignment = TextAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "BoxFg");
        var more = v.More = new Border
        {
            Width = CellW, Height = CellH, CornerRadius = new CornerRadius(16), Background = Brushes.Transparent,
            Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { mini, label } },
        };
        more.MouseEnter += (_, _) => more.SetResourceReference(Border.BackgroundProperty, "BoxHover");
        more.MouseLeave += (_, _) => more.Background = Brushes.Transparent;
        more.MouseLeftButtonDown += (_, e) => e.Handled = true;
        more.MouseLeftButtonUp += (_, e) => { e.Handled = true; Expand(v); };
        Canvas.SetLeft(more, PadX + (v.Cols - 1) * pitch + (pitch - CellW) / 2);
        Canvas.SetTop(more, TitleH + CellH);
        v.Root.Children.Add(more);
    }

    void Expand(BoxView v)
    {
        OpenRegion();
        var keys = v.Box.Items.Where(tiles.ContainsKey).ToList();
        double vw = Width / K, vh = Height / K;
        int cols = Math.Clamp((int)Math.Ceiling(Math.Sqrt(keys.Count * 1.7)), 4, 9), rows = (keys.Count + cols - 1) / cols;
        double w = cols * CellW + PadX * 2 + 12, h = Math.Min(rows * CellH + 40, vh - 240), x = (vw - w) / 2, y = (vh - h) / 2 - 10;

        var dim = new System.Windows.Shapes.Rectangle { Width = vw, Height = vh, Fill = new SolidColorBrush(Color.FromArgb(0x5C, 0, 0, 0)) };
        dim.MouseLeftButtonDown += (_, e) => { e.Handled = true; Collapse(); };
        dim.MouseRightButtonDown += (_, e) => { e.Handled = true; Collapse(); };

        var wrap = new WrapPanel { Width = cols * CellW };
        foreach (var key in keys)
        {
            var it = tiles[key].Item;
            var img = new Image { Width = IconSize, Height = IconSize, Source = tiles[key].Img.Source };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            var (zoomer, z) = Zoomable(img);
            var label = new TextBlock { Text = it.Name, Foreground = Brushes.White, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = CellW - 6 };
            var cell = new Border { Width = CellW, Height = CellH, Background = Brushes.Transparent, ToolTip = it.Name, Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { zoomer, label } } };
            cell.MouseEnter += (_, _) => Spring(z, 1.09);
            cell.MouseLeave += (_, _) => Spring(z, 1);
            cell.MouseLeftButtonUp += (_, e) => { e.Handled = true; ShellUtil.Launch(key); Collapse(); };
            cell.MouseRightButtonUp += (_, e) => { e.Handled = true; if (tiles.TryGetValue(key, out var t)) TileMenu(t, cell); };
            wrap.Children.Add(cell);
        }
        var title = new TextBlock { Text = v.Box.Name, Width = vw, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center };
        Canvas.SetTop(title, y - 46);
        var face = new Border
        {
            CornerRadius = new CornerRadius(38), BorderThickness = new Thickness(1), Background = new SolidColorBrush(Color.FromArgb(0x4D, 0x28, 0x2A, 0x30)),
            Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Margin = new Thickness(0, 20, 0, 20), HorizontalAlignment = HorizontalAlignment.Center, Content = wrap },
        };
        face.SetResourceReference(Border.BorderBrushProperty, "GlassEdge");

        // 从原来的框位置放大到屏幕中央
        var zoomIn = new ScaleTransform(0.55, 0.55);
        var shift = new TranslateTransform(v.X + v.W / 2 - vw / 2, v.Y + v.H / 2 - (y + h / 2));
        var panel = new Border
        {
            Width = w, Height = h, CornerRadius = new CornerRadius(38), Background = Wallpaper.Slice(x * K, y * K, w * K, h * K), Child = face,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new TransformGroup { Children = { zoomIn, shift } },
        };
        Canvas.SetLeft(panel, x); Canvas.SetTop(panel, y);
        overlay = new Canvas { Children = { dim, title, panel } };
        topLayer.Children.Add(overlay);
        overlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        Ease(zoomIn, 1, 380);
        MoveTo(shift, 0, 0, true);
    }

    void Collapse()
    {
        if (overlay is not { } o) return;
        o.IsHitTestVisible = false;
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(170));
        a.Completed += (_, _) => { topLayer.Children.Remove(o); if (overlay == o) overlay = null; ApplyRegion(); };
        o.BeginAnimation(OpacityProperty, a);
    }

    // ---------- 右键菜单 ----------

    void ShowMenu(FrameworkElement anchor, List<MenuEntry> menu)
    {
        // 平时不抢焦点；开菜单时拿一下，点别处失去焦点就能自动关掉
        Native.SetForegroundWindow(hwnd);
        MacMenu.Show(anchor, menu, PlacementMode.MousePoint);
    }

    void TileMenu(Tile t, FrameworkElement? anchor = null)
    {
        string key = t.Item.Key;
        var menu = new List<MenuEntry> { new("打开", () => ShellUtil.Launch(key)) };
        if (key == DesktopItems.Trash)
        {
            menu.Add(new("清倒废纸篓…", DesktopItems.EmptyTrash));
            menu.Add(MenuEntry.Sep);
            menu.Add(new("移到分组…", () => MoveMenu(t)));
            ShowMenu(anchor ?? t.Visual, menu);
            return;
        }
        var link = key.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellUtil.ReadLink(key) : null;
        string real = link is { Target.Length: > 0 } ? link.Target : key;
        bool exe = real.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe) menu.Add(new("以管理员身份打开", () => ShellUtil.Verb(key, "runas")));
        menu.Add(new("在访达中显示", () => ShellUtil.Reveal(real)));
        if (exe)
        {
            string appKey = real.ToLowerInvariant();
            bool pinned = Cfg.Pinned?.Any(p => p.Key == appKey) == true;
            menu.Add(new(pinned ? "已在程序坞中" : "在程序坞中保留", pinned ? null : () => App.Dock.Pin(new AppEntry { Name = t.Item.Name, Path = key, Key = appKey })));
        }
        menu.Add(MenuEntry.Sep);
        menu.Add(new("移到分组…", () => MoveMenu(t)));
        menu.Add(new("显示简介", () => ShellUtil.Verb(key, "properties")));
        menu.Add(MenuEntry.Sep);
        menu.Add(new("移到废纸篓", () => DesktopItems.Delete(key)));
        ShowMenu(anchor ?? t.Visual, menu);
    }

    void MoveMenu(Tile t)
    {
        string key = t.Item.Key;
        if (Cfg.Boxes.FirstOrDefault(b => b.Items.Contains(key)) is not { } from) return;
        void Go(DesktopBox to) { Collapse(); from.Items.Remove(key); to.Items.Add(key); Cfg.Save(); Layout(true); }
        var menu = new List<MenuEntry>();
        foreach (var b in Cfg.Boxes.Where(b => views.ContainsKey(b.Id))) menu.Add(new((b == from ? "✓ " : "    ") + b.Name, b == from ? null : () => Go(b)));
        foreach (var c in Category.All.Where(c => !views.ContainsKey(c.Id))) menu.Add(new("    " + c.Name, () => Go(BuiltIn(c.Id))));
        menu.Add(MenuEntry.Sep);
        menu.Add(new("    新建分组…", () => { var b = NewBox(); Go(b); Rename(views[b.Id]); }));
        ShowMenu(t.Visual, menu);
    }

    void BoxMenu(BoxView v) => ShowMenu(v.Panel,
    [
        new("重新命名", () => Rename(v)),
        new("按名称排序", () =>
        {
            v.Box.Items = v.Box.Items.OrderBy(k => tiles.TryGetValue(k, out var t) ? t.Item.Name : k, ByName).ToList();
            Cfg.Save();
            Layout(true);
        }),
        new("新建分组", () => { var b = NewBox(); Layout(true); Rename(views[b.Id]); }),
        new("解散这个分组", IsBuiltIn(v.Box.Id) ? null : () => { Cfg.Boxes.Remove(v.Box); Cfg.Save(); Rescan(true); }),
        MenuEntry.Sep,
        new("重新自动分类…", ResetBoxes),
        new("桌面设置…", App.ShowSettings),
        new("退出 MacDesk", App.Quit),
    ]);

    static DesktopBox NewBox()
    {
        var b = new DesktopBox { Id = Guid.NewGuid().ToString("N")[..8], Name = "新分组" };
        Cfg.Boxes.Add(b);
        Cfg.Save();
        return b;
    }

    public void ResetBoxes()
    {
        if (!App.Ask("要重新整理所有桌面图标吗？", "会按类型重新分组，你手动调整过的分组、顺序和名称会被清掉。桌面上的文件不受影响。", "重新整理")) return;
        Cfg.Boxes.Clear();
        Rescan(true);
    }

    // ---------- 重命名 ----------

    Action? commitRename;

    void Rename(BoxView v)
    {
        commitRename?.Invoke();
        var box = new TextBox
        {
            Text = v.Box.Name, Width = 190, Height = 28, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Padding = new Thickness(4, 0, 4, 0),
            VerticalContentAlignment = VerticalAlignment.Center, Background = Brushes.White, Foreground = Brushes.Black,
            BorderBrush = (Brush)Application.Current.Resources["Accent"], BorderThickness = new Thickness(2),
        };
        Canvas.SetLeft(box, PadX + 1); Canvas.SetTop(box, 9);
        v.Root.Children.Add(box);
        bool done = false;
        void Finish(bool save)
        {
            if (done) return;
            done = true;
            commitRename = null;
            v.Root.Children.Remove(box);
            if (!save || box.Text.Trim().Length == 0) return;
            v.Box.Name = v.Title.Text = box.Text.Trim();
            Cfg.Save();
        }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Finish(true); else if (e.Key == Key.Escape) Finish(false); };
        Native.SetForegroundWindow(hwnd);
        Activate();
        Dispatcher.BeginInvoke(() => { commitRename = () => Finish(true); box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }
}
