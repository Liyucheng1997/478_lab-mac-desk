using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MacDesk;

/// <summary>启动台：模糊壁纸铺底，应用按页排列，可横向翻页、按类型筛选、直接打字搜索。</summary>
public partial class LaunchpadWindow : Window
{
    const double CellH = 136, IconSize = 84;

    readonly Dictionary<string, FrameworkElement> cells = new();
    List<AppEntry> shown = new();
    IntPtr hwnd;
    string category = "";          // 空串表示全部
    int page, pageCount = 1, lastWheel;
    double pageW, dragFrom, scrollFrom;
    bool pressing, swiping, closing;

    static readonly IEasingFunction Smooth = new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut };

    public LaunchpadWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW);
            Native.NotFullscreenApp(hwnd);
            Glass.MakeTransparent(this);
        };
        Deactivated += (_, _) => { MacMenu.Close(); Dismiss(); };
        PreviewKeyDown += OnKey;
        AppCatalog.Loaded += () => { cells.Clear(); if (IsVisible) Refresh(); };
    }

    // ---------- 打开 / 关闭 ----------

    public void Toggle()
    {
        if (IsVisible && !closing) { Dismiss(); return; }
        closing = false;
        Left = 0; Top = 0;
        Width = Native.ScreenW / Native.Scale; Height = Native.ScreenH / Native.Scale;
        RootGrid.Background = Wallpaper.Slice(0, 0, Width, Height);
        Search.Text = "";
        category = "";
        RootGrid.BeginAnimation(OpacityProperty, null);
        RootGrid.Opacity = 0;      // 第一帧先透明，免得窗口出现时闪一下
        Show();
        Activate();
        Search.Focus();
        UpdateLayout();
        page = 0;
        Refresh();
        Animate(1, 1.14, 1, 260);
        App.Dock.BringToTop();     // 程序坞留在启动台上面，和 macOS 一样
    }

    public void Dismiss()
    {
        if (!IsVisible || closing) return;
        closing = true;
        MacMenu.Close();
        Animate(0, Zoom.ScaleX, 1.08, 170);
    }

    void Animate(double opacity, double from, double to, int ms)
    {
        var d = TimeSpan.FromMilliseconds(ms);
        var fade = new DoubleAnimation(opacity, d);
        if (opacity == 0) fade.Completed += (_, _) => { if (closing) { closing = false; Hide(); } };
        RootGrid.BeginAnimation(OpacityProperty, fade);
        var z = new DoubleAnimation(from, to, d + TimeSpan.FromMilliseconds(80)) { EasingFunction = Smooth };
        Zoom.BeginAnimation(ScaleTransform.ScaleXProperty, z);
        Zoom.BeginAnimation(ScaleTransform.ScaleYProperty, z);
    }

    void Run(AppEntry app)
    {
        Dismiss();
        ShellUtil.Launch(app.Path);
    }

    // ---------- 内容 ----------

    void Refresh()
    {
        string q = Search.Text.Trim();
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        BuildChips();
        shown = AppCatalog.Apps.Where(a => (category.Length == 0 || a.Category == category) && (q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

        // 图标格子只建一次、反复使用；先从旧页面上摘下来
        foreach (UniformGrid old in Pages.Children) old.Children.Clear();
        Pages.Children.Clear();
        pageW = Width;
        Stage.Margin = new Thickness(0, 0, 0, App.Dock.ReservedHeight + 14);   // 页码点要露在程序坞上面
        double availH = Height - 58 - 34 - 16 - 46 - 22 - App.Dock.ReservedHeight - 24;
        int cols = Math.Clamp((int)((Width - 240) / 168), 4, 8), rows = Math.Clamp((int)(availH / CellH), 2, 6), per = cols * rows;
        double gridW = Math.Min(Width - 240, cols * 176), gridH = rows * Math.Min(CellH + 14, availH / rows);
        pageCount = Math.Max(1, (shown.Count + per - 1) / per);
        for (int p = 0; p < pageCount; p++)
        {
            var grid = new UniformGrid { Columns = cols, Rows = rows, Width = gridW, Height = gridH, Margin = new Thickness((pageW - gridW) / 2, 0, (pageW - gridW) / 2, 0) };
            foreach (var app in shown.Skip(p * per).Take(per)) grid.Children.Add(Cell(app));
            Pages.Children.Add(grid);
        }

        Dots.Children.Clear();
        for (int p = 0; p < pageCount && pageCount > 1; p++)
        {
            int target = p;
            var dot = new Border { Padding = new Thickness(6), Background = Brushes.Transparent, Child = new Ellipse { Width = 8, Height = 8, Fill = Brushes.White } };
            dot.MouseLeftButtonDown += (_, e) => e.Handled = true;
            dot.MouseLeftButtonUp += (_, e) => { e.Handled = true; GoTo(target); };
            Dots.Children.Add(dot);
        }
        GoTo(Math.Min(page, pageCount - 1), false);
    }

    FrameworkElement Cell(AppEntry app)
    {
        if (cells.TryGetValue(app.Key, out var hit)) return hit;
        var img = new Image { Width = IconSize, Height = IconSize };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        IconFactory.Get(app.Path, IconFactory.Fit(IconSize), true, s => img.Source = s);
        var z = new ScaleTransform(1, 1);
        var label = new TextBlock { Text = app.Name, Foreground = Brushes.White, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150, Margin = new Thickness(0, 4, 0, 0) };
        var cell = new Border
        {
            Background = Brushes.Transparent, Tag = app, ToolTip = app.Name, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Width = 150,
            Child = new StackPanel { Children = { new Grid { Children = { img }, RenderTransform = z, RenderTransformOrigin = new Point(0.5, 0.5) }, label } },
        };
        ToolTipService.SetInitialShowDelay(cell, 900);
        void Scale(double to, int ms)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Smooth };
            z.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            z.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }
        cell.MouseEnter += (_, _) => Scale(1.08, 260);
        cell.MouseLeave += (_, _) => Scale(1, 260);
        cell.MouseLeftButtonDown += (_, _) => Scale(0.92, 90);
        cell.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            bool pinned = App.Cfg.Pinned?.Any(p => p.Key == app.Key) == true;
            MacMenu.Show(cell,
            [
                new("打开", () => Run(app)),
                new(pinned ? "已在程序坞中" : "在程序坞中保留", pinned ? null : () => App.Dock.Pin(app)),
            ], PlacementMode.MousePoint);
        };
        return cells[app.Key] = cell;
    }

    /// <summary>「统一图标外观」开关变化后，下次打开重新取图标。</summary>
    public void ForgetIcons() => cells.Clear();

    void BuildChips()
    {
        Chips.Children.Clear();
        var used = AppCatalog.Apps.Select(a => a.Category).ToHashSet();
        foreach (var (id, name) in Category.All.Where(c => used.Contains(c.Id)).Select(c => (c.Id, c.Name)).Prepend(("", "全部")))
        {
            bool on = id == category;
            var text = new TextBlock { Text = name, Foreground = on ? new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)) : Brushes.White, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal };
            var normal = new SolidColorBrush(on ? Color.FromArgb(0xE6, 255, 255, 255) : Color.FromArgb(0x24, 255, 255, 255));
            var chip = new Border { CornerRadius = new CornerRadius(15), Padding = new Thickness(14, 5, 14, 6), Margin = new Thickness(4, 0, 4, 0), Background = normal, Child = text };
            if (!on)
            {
                chip.MouseEnter += (_, _) => chip.Background = new SolidColorBrush(Color.FromArgb(0x42, 255, 255, 255));
                chip.MouseLeave += (_, _) => chip.Background = normal;
            }
            chip.MouseLeftButtonDown += (_, e) => e.Handled = true;
            chip.MouseLeftButtonUp += (_, e) => { e.Handled = true; category = id; page = 0; Refresh(); };
            Chips.Children.Add(chip);
        }
    }

    void Search_TextChanged(object sender, TextChangedEventArgs e) { if (IsVisible) { page = 0; Refresh(); } }

    // ---------- 翻页 ----------

    void GoTo(int p, bool animate = true)
    {
        page = Math.Clamp(p, 0, pageCount - 1);
        double from = Scroll.X, to = -page * pageW;
        Scroll.BeginAnimation(TranslateTransform.XProperty, null);
        Scroll.X = to;
        if (animate) Scroll.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(480)) { EasingFunction = Smooth, FillBehavior = FillBehavior.Stop });
        for (int i = 0; i < Dots.Children.Count; i++) Dots.Children[i].Opacity = i == page ? 1 : 0.35;
    }

    void Root_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Environment.TickCount - lastWheel < 260) return;   // 触控板一次滑动会连发很多格，只翻一页
        lastWheel = Environment.TickCount;
        GoTo(page + (e.Delta < 0 ? 1 : -1));
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (MacMenu.IsOpen) MacMenu.Close(); else if (Search.Text.Length > 0) Search.Text = ""; else Dismiss(); }
        else if (e.Key == Key.Enter && shown.Count > 0) Run(shown[0]);
        else if (Search.Text.Length == 0 && e.Key is Key.Right or Key.PageDown) GoTo(page + 1);
        else if (Search.Text.Length == 0 && e.Key is Key.Left or Key.PageUp) GoTo(page - 1);
        else return;
        e.Handled = true;
    }

    void Root_Down(object sender, MouseButtonEventArgs e)
    {
        if (MacMenu.IsOpen) { MacMenu.Close(); return; }
        pressing = true; swiping = false;
        dragFrom = e.GetPosition(this).X;
        scrollFrom = Scroll.X;
    }

    void Root_Move(object sender, MouseEventArgs e)
    {
        if (!pressing || e.LeftButton != MouseButtonState.Pressed) return;
        double dx = e.GetPosition(this).X - dragFrom;
        if (!swiping)
        {
            if (Math.Abs(dx) < 10) return;
            swiping = true;
            RootGrid.CaptureMouse();
            Scroll.BeginAnimation(TranslateTransform.XProperty, null);
        }
        double x = scrollFrom + dx, min = -(pageCount - 1) * pageW;
        if (x > 0) x *= 0.3; else if (x < min) x = min + (x - min) * 0.3;   // 到头后拉不动的橡皮筋手感
        Scroll.X = x;
    }

    void Root_Up(object sender, MouseButtonEventArgs e)
    {
        if (!pressing) return;
        pressing = false;
        if (swiping)
        {
            swiping = false;
            RootGrid.ReleaseMouseCapture();
            double dx = e.GetPosition(this).X - dragFrom;
            GoTo(page + (Math.Abs(dx) < pageW * 0.12 ? 0 : dx < 0 ? 1 : -1));
            return;
        }
        // 点中图标就打开，点搜索框不算，点空白处关闭
        for (var d = e.OriginalSource as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is TextBox) return;
            if (d is Border { Tag: AppEntry app }) { Run(app); return; }
        }
        Dismiss();
    }
}
