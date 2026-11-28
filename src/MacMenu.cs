using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MacDesk;

public record MenuEntry(string Text, Action? Action = null, string? Shortcut = null, bool Enabled = true)
{
    public static MenuEntry Sep => new("-");
}

/// <summary>macOS 风格的下拉菜单（圆角、柔和阴影、蓝色高亮）。同一时间只开一个。</summary>
internal static class MacMenu
{
    static Popup? popup;
    public static FrameworkElement? Anchor { get; private set; }
    public static bool IsOpen => popup != null;
    public static event Action? StateChanged;

    public static void Show(FrameworkElement anchor, IEnumerable<MenuEntry> entries, PlacementMode placement = PlacementMode.Bottom)
    {
        CloseCore();
        var panel = new StackPanel { Margin = new Thickness(5) };
        foreach (var e in entries) panel.Children.Add(e.Text == "-" ? Separator() : Item(e));

        var border = new Border
        {
            Margin = new Thickness(16, 6, 16, 22),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = panel,
            MinWidth = 190,
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.28, Color = Colors.Black },
        };
        border.SetResourceReference(Border.BackgroundProperty, "MenuBg");
        border.SetResourceReference(Border.BorderBrushProperty, "MenuBorder");
        TextElement_SetFont(border);

        popup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            PlacementTarget = anchor,
            Placement = placement,
            HorizontalOffset = -16,
            VerticalOffset = placement == PlacementMode.Bottom ? -4 : 12,
            Child = border,
            IsOpen = true,
        };
        Anchor = anchor;
        StateChanged?.Invoke();
    }

    public static void Close()
    {
        if (popup == null) return;
        CloseCore();
        StateChanged?.Invoke();
    }

    static void CloseCore()
    {
        if (popup != null) popup.IsOpen = false;
        popup = null;
        Anchor = null;
    }

    static void TextElement_SetFont(Border b)
    {
        System.Windows.Documents.TextElement.SetFontFamily(b, new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"));
        System.Windows.Documents.TextElement.SetFontSize(b, 13);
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

        var row = new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(10, 4, 10, 5), Background = Brushes.Transparent, Child = grid };
        if (!e.Enabled || e.Action == null) { row.Opacity = 0.4; return row; }

        row.MouseEnter += (_, _) =>
        {
            row.SetResourceReference(Border.BackgroundProperty, "Accent");
            text.Foreground = Brushes.White;
            shortcut.Foreground = Brushes.White;
        };
        row.MouseLeave += (_, _) => { row.Background = Brushes.Transparent; Normal(); };
        row.MouseLeftButtonUp += (_, _) =>
        {
            Close();
            Application.Current.Dispatcher.BeginInvoke(e.Action);
        };
        return row;
    }
}
