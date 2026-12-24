using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// macOS 风格的对话框：毛玻璃底、居中的应用图标、粗体标题、胶囊按钮。代替 Windows 自带的消息框。
/// 按住空白处可以拖动；回车是主按钮，Esc 是取消。
/// </summary>
internal class MacDialog : GlassPopup
{
    const double ContentW = 300;

    static readonly List<MacDialog> open = new();
    readonly DispatcherFrame frame = new();
    readonly StackPanel panel = new() { Width = ContentW, Margin = new Thickness(22, 22, 22, 20) };
    bool result, done;

    protected MacDialog(string heading) : base("MacDesk · " + heading, 22, true)
    {
        var icon = new Image { Width = 62, Height = 62, Source = ShellUtil.GetIcon(Environment.ProcessPath ?? ""), Margin = new Thickness(0, 0, 0, 12) };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        panel.Children.Add(icon);
        panel.Children.Add(Text(heading, 15, "MenuFg", FontWeights.SemiBold));
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        Closed += (_, _) => { open.Remove(this); frame.Continue = false; };
    }

    // ---------- 对外 ----------

    /// <summary>显示并等用户回答；点了主按钮返回 true。等待期间菜单栏、程序坞照常工作。</summary>
    /// <param name="notes">较长的说明（更新内容），放进单独的一块，太长时可以滚动。</param>
    /// <param name="danger">不可撤销的操作：主按钮用红色，而且不响应回车。</param>
    public static bool Show(string heading, string text, string ok = "好", string? cancel = null, string? notes = null, bool danger = false)
    {
        string title = "MacDesk · " + heading;
        if (open.FirstOrDefault(d => d.Title == title) is { } same) { same.Activate(); return false; }   // 同一个问题不叠两层
        var dialog = new MacDialog(heading);
        dialog.Fill(text, ok, cancel, notes, danger);
        dialog.Present();
        Dispatcher.PushFrame(dialog.frame);
        return dialog.result;
    }

    // ---------- 内容 ----------

    void Fill(string text, string ok, string? cancel, string? notes, bool danger)
    {
        if (text.Length > 0) AddLine(text);
        if (!string.IsNullOrWhiteSpace(notes))
        {
            var body = Text(notes.Trim(), 12.5, "MenuFg");
            body.TextAlignment = TextAlignment.Left;
            var card = new Border
            {
                CornerRadius = new CornerRadius(12), Padding = new Thickness(13, 10, 6, 11), Margin = new Thickness(0, 14, 0, 0),
                Child = new ScrollViewer { MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body, Focusable = false, Padding = new Thickness(0, 0, 7, 0) },
            };
            card.SetResourceReference(Border.BackgroundProperty, "DialogInset");
            panel.Children.Add(card);
        }

        var primary = Button(ok, danger ? "Danger" : "Accent", Brushes.White, () => Answer(true));
        primary.IsDefault = !danger;
        if (cancel == null) { primary.IsCancel = true; AddButtons(primary); return; }
        var no = Button(cancel, "DialogButton", null, () => Answer(false));
        no.IsCancel = true;
        AddButtons(no, primary);
    }

    protected TextBlock AddLine(string text)
    {
        var t = Text(text, 13, "MenuFg");
        t.Margin = new Thickness(0, 7, 0, 0);
        t.Opacity = 0.78;
        panel.Children.Add(t);
        return t;
    }

    protected void Add(UIElement e) => panel.Children.Add(e);

    /// <summary>按钮等宽并排，主按钮在右边。</summary>
    protected void AddButtons(params Button[] buttons)
    {
        var row = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(-4, 20, -4, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        panel.Children.Add(row);
    }

    static TextBlock Text(string text, double size, string color, FontWeight? weight = null)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, LineHeight = Math.Round(size * 1.5),
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, color);
        return t;
    }

    protected static Button Button(string text, string background, Brush? foreground, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(4, 0, 4, 0) };
        b.SetResourceReference(StyleProperty, "DialogPill");
        b.SetResourceReference(BackgroundProperty, background);
        if (foreground != null) b.Foreground = foreground; else b.SetResourceReference(ForegroundProperty, "MenuFg");
        b.Click += (_, _) => click();
        return b;
    }

    // ---------- 显示、关闭 ----------

    protected void Present()
    {
        MacMenu.Close();
        SetBody(panel);
        double sw = Native.ScreenW / Native.Scale, sh = Native.ScreenH / Native.Scale;
        MoveTo((sw - Width) / 2 + Pad, (sh - Height) * 0.42 + Pad);
        open.Add(this);
        ShowFading();
        Activate();
    }

    void Answer(bool yes)
    {
        if (done) return;
        done = true;
        result = yes;
        Dismiss(true);
        frame.Continue = false;   // 不等淡出结束，马上执行用户选的操作
    }
}

/// <summary>同样外观的进度框：标题、进度条、一行小字、取消按钮。</summary>
internal sealed class MacProgress : MacDialog
{
    readonly Border fill = new() { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
    readonly Grid track = new() { Height = 6, Margin = new Thickness(0, 16, 0, 2) };
    readonly TextBlock label;
    readonly Button cancel;
    bool closed;

    public event Action? Cancelled;

    public MacProgress(string heading, string text) : base(heading)
    {
        var back = new Border { CornerRadius = new CornerRadius(3) };
        back.SetResourceReference(Border.BackgroundProperty, "DialogButton");
        fill.SetResourceReference(Border.BackgroundProperty, "Accent");
        track.Children.Add(back);
        track.Children.Add(fill);
        Add(track);
        label = AddLine(text);
        cancel = Button("取消", "DialogButton", null, () => { if (!closed) { Finish(); Cancelled?.Invoke(); } });
        cancel.IsCancel = true;
        AddButtons(cancel);
        Present();
    }

    public void Report(double part, string text)
    {
        fill.Width = track.ActualWidth * Math.Clamp(part, 0, 1);
        label.Text = text;
    }

    /// <summary>已经开始替换文件，不能再取消。</summary>
    public void Lock(string text) { label.Text = text; cancel.IsEnabled = false; }

    public void Finish() { if (closed) return; closed = true; Dismiss(true); }
}
