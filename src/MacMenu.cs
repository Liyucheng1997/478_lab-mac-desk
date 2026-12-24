using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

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

    class MenuWindow : GlassPopup
    {
        public MenuWindow(IEnumerable<MenuEntry> entries, FrameworkElement anchor, PlacementMode placement, Point? at) : base("MacDesk 菜单", 11)
        {
            var panel = new StackPanel { Margin = new Thickness(5) };
            foreach (var e in entries) panel.Children.Add(e.Text == "-" ? Separator() : Item(e));
            SetBody(panel, 200);
            Place(anchor, placement, at);
        }

        /// <param name="at">Top 方式时菜单底边中点的屏幕位置（DIP）</param>
        void Place(FrameworkElement anchor, PlacementMode placement, Point? at)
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
            MoveTo(x, y);
        }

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
