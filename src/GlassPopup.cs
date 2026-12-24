using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MacDesk;

/// <summary>不抢焦点的毛玻璃浮层：圆角、柔和阴影、淡入淡出。菜单和窗口预览都从这里派生。</summary>
internal abstract class GlassPopup : Window
{
    protected const double Pad = 30;   // 四周留给阴影的空间

    readonly double radius;
    readonly Grid body = new() { Margin = new Thickness(Pad) };
    readonly Border face;
    Glass? glass;

    static readonly DependencyProperty FadeProperty = DependencyProperty.Register("Fade", typeof(double), typeof(GlassPopup),
        new PropertyMetadata(1.0, (d, e) => ((GlassPopup)d).ApplyFade((double)e.NewValue)));

    protected GlassPopup(string title, double radius)
    {
        this.radius = radius;
        Title = title;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        FontSize = 13;

        face = new Border { CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1) };
        face.SetResourceReference(Border.BackgroundProperty, "MenuSolid");
        face.SetResourceReference(Border.BorderBrushProperty, "MenuBorder");
        body.Children.Add(new SoftShadow(radius, 22, 7, 0.34));
        body.Children.Add(face);
        Content = body;

        SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(h, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            Glass.MakeTransparent(this);
            HwndSource.FromHwnd(h)!.AddHook(MouseHook);
            if (!Glass.Available || (glass = Glass.TryAttach(h)) == null) return;   // 没有实时模糊就用不透明底色
            face.SetResourceReference(Border.BackgroundProperty, "MenuBg");
            double s = Native.Scale;
            glass.SetRect(Pad * s, Pad * s, (Width - Pad * 2) * s, (Height - Pad * 2) * s, radius * s);
            glass.SetOpacity((double)GetValue(FadeProperty));
        };
        ContentRendered += (_, _) =>
        {
            double s = Native.Scale;
            glass?.Place((int)Math.Round(Left * s), (int)Math.Round(Top * s), (int)Math.Round(Width * s), (int)Math.Round(Height * s), true);
        };
    }

    /// <summary>放入内容并按内容定下窗口大小；之后由派生类设置 Left / Top。</summary>
    protected void SetBody(UIElement child, double minWidth = 0)
    {
        face.Child = child;
        face.MinWidth = minWidth;
        body.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Width = Math.Ceiling(body.DesiredSize.Width);
        Height = Math.Ceiling(body.DesiredSize.Height);
    }

    /// <summary>把可见部分的左上角放到 (x, y)，并保证整个留在屏幕里。</summary>
    protected void MoveTo(double x, double y)
    {
        double s = Native.Scale, sw = Native.ScreenW / s, sh = Native.ScreenH / s, w = Width - Pad * 2, h = Height - Pad * 2;
        Left = Math.Clamp(x, 6, Math.Max(6, sw - w - 6)) - Pad;
        Top = Math.Clamp(y, 4, Math.Max(4, sh - h - 6)) - Pad;
    }

    /// <summary>
    /// 四周的阴影区不接收鼠标，直接交给下面的窗口。否则打开「文件」菜单后，
    /// 旁边的「编辑」「显示」会被这圈看不见的区域盖住，滑过去、点上去都没反应。
    /// </summary>
    IntPtr MouseHook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x21 /* WM_MOUSEACTIVATE */)
        {
            // 本程序已经在前台时，光有 WS_EX_NOACTIVATE 挡不住：在菜单上一按下鼠标，菜单窗口就会被激活，
            // 菜单栏随之「失去焦点」把菜单关掉，等松手时菜单已经没了，点什么都没反应。
            handled = true;
            return new IntPtr(3);   // MA_NOACTIVATE
        }
        if (msg != 0x84 /* WM_NCHITTEST */) return IntPtr.Zero;
        double s = Native.Scale, x = (short)(l.ToInt64() & 0xFFFF) / s - Left, y = (short)(l.ToInt64() >> 16 & 0xFFFF) / s - Top;
        if (x >= Pad && x < Width - Pad && y >= Pad && y < Height - Pad) return IntPtr.Zero;
        handled = true;
        return new IntPtr(-1);   // HTTRANSPARENT
    }

    protected virtual void ApplyFade(double v) { body.Opacity = v; glass?.SetOpacity(v); }

    protected void ShowFading()
    {
        SetValue(FadeProperty, 0.0);
        Show();
        BeginAnimation(FadeProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(110)));
    }

    public void Dismiss(bool fade)
    {
        IsHitTestVisible = false;
        if (!fade) { Finish(); return; }
        var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(130));
        a.Completed += (_, _) => Finish();
        BeginAnimation(FadeProperty, a);
    }

    void Finish() { glass?.Dispose(); glass = null; Close(); }
}
