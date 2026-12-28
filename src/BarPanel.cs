using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>从菜单栏右侧图标下面弹出的面板（电池、Wi-Fi、控制中心等）。点别处或按 Esc 关闭，同一时间只开一个。</summary>
internal abstract class BarPanel : GlassPopup
{
    static BarPanel? current;
    static (Type? type, long at) justClosed;

    readonly FrameworkElement anchor;
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    protected readonly StackPanel Body = new() { Margin = new Thickness(12) };
    protected bool Gone { get; private set; }

    protected BarPanel(string title, FrameworkElement anchor, double width) : base(title, 20, true)
    {
        this.anchor = anchor;
        Body.Width = width;
        Deactivated += (_, _) => Leave();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Leave(); } };
        Closed += (_, _) => { Gone = true; poll.Stop(); if (current == this) current = null; };
        poll.Tick += (_, _) => Poll();
    }

    /// <summary>再点一次同一个图标是关闭。点图标会先让面板失去焦点而关掉，所以还要看是不是刚刚才关的。</summary>
    protected static void Toggle(Type type, Func<BarPanel> create)
    {
        if (current is { } old) { old.Leave(); if (old.GetType() == type) return; }
        else if (justClosed.type == type && Environment.TickCount64 - justClosed.at < 300) return;
        current = create();
        current.Open();
    }

    void Open()
    {
        SetBody(Body);
        Reposition();
        ShowFading();
        Activate();
        poll.Start();
    }

    protected void Leave()
    {
        if (Gone) return;
        Gone = true;
        poll.Stop();
        if (current == this) current = null;
        justClosed = (GetType(), Environment.TickCount64);
        Dismiss(true);
    }

    /// <summary>面板开着时每两秒调用一次。</summary>
    protected virtual void Poll() { }

    /// <summary>内容变多变少以后重新定大小，右边缘和图标的相对位置不变。</summary>
    protected void Refit() { if (IsLoaded && !Gone) { SetBody(Body); Reposition(); } }

    void Reposition()
    {
        var at = anchor.PointToScreen(new Point(anchor.ActualWidth, 0));
        MoveTo(at.X / Native.Scale - (Width - Pad * 2) + 40, MenuBarWindow.BarHeight + 6);
    }

    // ---------- 共用的小部件 ----------

    protected static TextBlock Label(string text, double size = 13, string color = "MenuFg", bool bold = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, color);
        return t;
    }

    protected static TextBlock Glyph(string glyph, double size = 15, string color = "MenuFg")
    {
        var t = Label(glyph, size, color);
        t.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        t.HorizontalAlignment = HorizontalAlignment.Center;
        return t;
    }

    /// <summary>圆形图标：开着是主题蓝，关着是灰的。</summary>
    protected static Border Round(string glyph, bool on, double size = 32)
    {
        var icon = Glyph(glyph, size * 0.47);
        if (on) icon.Foreground = Brushes.White;
        var b = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Child = icon };
        b.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "DialogButton");
        return b;
    }

    /// <summary>可以点的一行，鼠标经过时变亮。</summary>
    protected static Border Row(UIElement content, Action click)
    {
        var row = new Border { Child = content, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 6, 8, 6), Background = Brushes.Transparent };
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "DialogInset");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return row;
    }

    protected static Border Line()
    {
        var l = new Border { Height = 1, Margin = new Thickness(8, 7, 8, 7) };
        l.SetResourceReference(Border.BackgroundProperty, "MenuSep");
        return l;
    }

    protected static void Launch(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
    }
}

/// <summary>滑动开关，和偏好设置里的一样。</summary>
internal sealed class Switch : Grid
{
    readonly Border lit = new() { CornerRadius = new CornerRadius(12.5), Opacity = 0 };
    readonly TranslateTransform knob = new();
    bool on;

    public event Action<bool>? Flipped;

    public Switch()
    {
        Width = 42; Height = 25; Background = Brushes.Transparent; Cursor = Cursors.Hand; VerticalAlignment = VerticalAlignment.Center;
        var off = new Border { CornerRadius = new CornerRadius(12.5) };
        off.SetResourceReference(Border.BackgroundProperty, "SwitchOff");
        lit.SetResourceReference(Border.BackgroundProperty, "Accent");
        Children.Add(off);
        Children.Add(lit);
        Children.Add(new Border { Width = 21, Height = 21, CornerRadius = new CornerRadius(10.5), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 0, 0, 0), RenderTransform = knob });
        MouseLeftButtonUp += (_, e) => { e.Handled = true; if (!IsEnabled) return; Show(!on); Flipped?.Invoke(on); };
        IsEnabledChanged += (_, _) => Opacity = IsEnabled ? 1 : 0.4;
    }

    public void Show(bool value)
    {
        if (on == value) return;
        on = value;
        var span = TimeSpan.FromMilliseconds(IsLoaded ? 200 : 0);
        knob.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(on ? 17 : 0, span) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        lit.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, span));
    }
}

/// <summary>控制中心里的粗滑块：整条都能拖，图标在里面。滚轮也能调。</summary>
internal sealed class FatSlider : Grid
{
    const double H = 30;
    readonly Border fill = new() { CornerRadius = new CornerRadius(H / 2), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Width = H };
    double value;

    public TextBlock Icon { get; }
    public bool Dragging => IsMouseCaptured;
    public event Action<double>? Moved;
    public event Action? IconClicked;

    public FatSlider(string glyph)
    {
        Height = H; Background = Brushes.Transparent;
        var track = new Border { CornerRadius = new CornerRadius(H / 2) };
        track.SetResourceReference(Border.BackgroundProperty, "DialogButton");
        Icon = new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x5A)),
            Margin = new Thickness(8, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        };
        Children.Add(track);
        Children.Add(fill);
        Children.Add(Icon);
        SizeChanged += (_, _) => Paint();
        bool onIcon = false;
        MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            onIcon = IconClicked != null && e.GetPosition(this).X < H;
            CaptureMouse();
            if (!onIcon) Drag(e.GetPosition(this).X);
        };
        MouseMove += (_, e) => { if (IsMouseCaptured && !onIcon) Drag(e.GetPosition(this).X); };
        MouseLeftButtonUp += (_, e) => { if (!IsMouseCaptured) return; ReleaseMouseCapture(); if (onIcon) IconClicked?.Invoke(); };
        MouseWheel += (_, e) => { e.Handled = true; Move(value + Math.Sign(e.Delta) * 0.04); };
    }

    void Drag(double x) => Move((x - H / 2) / Math.Max(1, ActualWidth - H));
    void Move(double v) { v = Math.Clamp(v, 0, 1); if (v == value) return; value = v; Paint(); Moved?.Invoke(v); }
    public void Show(double v) { if (Dragging) return; value = Math.Clamp(v, 0, 1); Paint(); }
    void Paint() => fill.Width = H + value * Math.Max(0, ActualWidth - H);
}

/// <summary>把连续的修改合并：后台做完一次再做最新的那次，拖滑块时不会排起长队。</summary>
internal sealed class Latest(Action<double> work)
{
    double? next;
    bool busy;

    public async void Push(double v)
    {
        next = v;
        if (busy) return;
        busy = true;
        try { while (next is { } n) { next = null; await Task.Run(() => work(n)); } }
        catch (Exception ex) { App.Log(ex); }
        finally { busy = false; }
    }
}
