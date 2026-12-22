using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MacDesk;

public record MenuEntry(string Text, Action? Action = null, string? Shortcut = null, bool Enabled = true)
{
    public static MenuEntry Sep => new("-");
}

/// <summary>macOS 风格的下拉菜单（实时毛玻璃、圆角、柔和阴影、蓝色高亮）。同一时间只开一个。</summary>
internal static class MacMenu
{
    static MenuWindow? window;
    public static FrameworkElement? Anchor { get; private set; }
    public static bool IsOpen => window != null;
    public static event Action? StateChanged;

    public static void Show(FrameworkElement anchor, IEnumerable<MenuEntry> entries, PlacementMode placement = PlacementMode.Bottom, Point? at = null)
    {
        var old = window;
        Anchor = anchor;
        window = new MenuWindow(entries, anchor, placement, at);
        window.Show();
        old?.Dismiss(false);   // 在标题之间滑动切换时，旧的立刻消失，不做淡出
        StateChanged?.Invoke();
    }

    /// <summary>开菜单的窗口失去焦点时调用：用户点了别处，关掉菜单。焦点只是到了菜单自己身上则不算。</summary>
    public static void OwnerDeactivated()
    {
        if (window != null && Native.GetForegroundWindow() != new WindowInteropHelper(window).Handle) Close();
    }

    public static void Close()
    {
        if (window == null) return;
        var w = window;
        window = null;
        Anchor = null;
        w.Dismiss(true);
        StateChanged?.Invoke();
    }

    class MenuWindow : Window
    {
        const double Pad = 30, Radius = 11;   // Pad 是四周留给阴影的空间

        readonly Grid body = new() { Margin = new Thickness(Pad) };
        readonly PlacementMode placement;
        readonly FrameworkElement anchor;
        readonly Point? at;                   // Top 方式时菜单底边中点的屏幕位置（DIP）
        Glass? glass;

        static readonly DependencyProperty FadeProperty = DependencyProperty.Register("Fade", typeof(double), typeof(MenuWindow),
            new PropertyMetadata(1.0, (d, e) => { var m = (MenuWindow)d; m.body.Opacity = (double)e.NewValue; m.glass?.SetOpacity((double)e.NewValue); }));

        public MenuWindow(IEnumerable<MenuEntry> entries, FrameworkElement anchor, PlacementMode placement, Point? at)
        {
            this.anchor = anchor; this.placement = placement; this.at = at;
            Title = "MacDesk 菜单";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Background = Brushes.Transparent;
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
            FontSize = 13;

            var panel = new StackPanel { Margin = new Thickness(5) };
            foreach (var e in entries) panel.Children.Add(e.Text == "-" ? Separator() : Item(e));
            var face = new Border { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1), MinWidth = 200, Child = panel };
            face.SetResourceReference(Border.BackgroundProperty, "MenuSolid");
            face.SetResourceReference(Border.BorderBrushProperty, "MenuBorder");
            body.Children.Add(new SoftShadow(Radius, 22, 7, 0.34));
            body.Children.Add(face);
            Content = body;

            body.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Width = Math.Ceiling(body.DesiredSize.Width);
            Height = Math.Ceiling(body.DesiredSize.Height);
            Place();

            SourceInitialized += (_, _) =>
            {
                IntPtr h = new WindowInteropHelper(this).Handle;
                Native.AddExStyle(h, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                Glass.MakeTransparent(this);
                HwndSource.FromHwnd(h)!.AddHook(MouseHook);
                if (!Glass.Available || (glass = Glass.TryAttach(h)) == null) return;   // 没有实时模糊就用不透明底色
                face.SetResourceReference(Border.BackgroundProperty, "MenuBg");
                double s = Native.Scale;
                glass.SetRect(Pad * s, Pad * s, (Width - Pad * 2) * s, (Height - Pad * 2) * s, Radius * s);
            };
            ContentRendered += (_, _) =>
            {
                double s = Native.Scale;
                glass?.Place((int)Math.Round(Left * s), (int)Math.Round(Top * s), (int)Math.Round(Width * s), (int)Math.Round(Height * s), true);
            };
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

        /// <summary>算出菜单位置，并保证整个留在屏幕里。</summary>
        void Place()
        {
            double s = Native.Scale, sw = Native.ScreenW / s, sh = Native.ScreenH / s, w = Width - Pad * 2, h = Height - Pad * 2, x, y;
            switch (placement)
            {
                case PlacementMode.Top:
                    var foot = at ?? new Point(sw / 2, sh);
                    x = foot.X - w / 2;
                    y = foot.Y - h - 12;
                    break;
                case PlacementMode.MousePoint:
                    Native.GetCursorPos(out var p);
                    x = p.X / s + 1; y = p.Y / s + 1;
                    if (x + w > sw - 6) x -= w + 2;
                    if (y + h > sh - 6) y -= h + 2;
                    break;
                default:
                    Point c = anchor.PointToScreen(new Point(0, anchor.ActualHeight));
                    x = c.X / s; y = c.Y / s + 3;
                    break;
            }
            Left = Math.Clamp(x, 6, Math.Max(6, sw - w - 6)) - Pad;
            Top = Math.Clamp(y, 4, Math.Max(4, sh - h - 6)) - Pad;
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

        static UIElement Separator()
        {
            var line = new Border { Height = 1, Margin = new Thickness(10, 5, 10, 5) };
            line.SetResourceReference(Border.BackgroundProperty, "MenuSep");
            return line;
        }

        static UIElement Item(MenuEntry e)
        {
            var text = new TextBlock { Text = e.Text, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320 };
            var shortcut = new TextBlock { Text = e.Shortcut ?? "", Margin = new Thickness(30, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            void Normal()
            {
                text.SetResourceReference(TextBlock.ForegroundProperty, "MenuFg");
                shortcut.SetResourceReference(TextBlock.ForegroundProperty, "MenuDim");
            }
            Normal();
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(shortcut, 1);
            grid.Children.Add(text);
            grid.Children.Add(shortcut);

            var row = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 4, 10, 5), Background = Brushes.Transparent, Child = grid };
            if (!e.Enabled || e.Action == null) { row.Opacity = 0.4; return row; }

            void Highlight()
            {
                row.SetResourceReference(Border.BackgroundProperty, "Accent");
                text.Foreground = Brushes.White;
                shortcut.Foreground = Brushes.White;
            }
            row.MouseEnter += (_, _) => Highlight();
            row.MouseLeave += (_, _) => { row.Background = Brushes.Transparent; Normal(); };
            bool chosen = false;
            row.MouseLeftButtonUp += async (_, _) =>
            {
                if (chosen) return;
                chosen = true;
                // 选中后闪一下再执行，和 macOS 一样，让人确认点中了哪一项
                row.Background = Brushes.Transparent; Normal();
                await Task.Delay(45);
                Highlight();
                await Task.Delay(45);
                MacMenu.Close();
                _ = Application.Current.Dispatcher.BeginInvoke(e.Action);
            };
            return row;
        }
    }
}
