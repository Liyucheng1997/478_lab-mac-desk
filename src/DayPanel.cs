using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDesk;

/// <summary>点日期时间弹出的面板：上面是月历和选中那天的安排（来自滴答清单），下面是系统通知。</summary>
internal sealed class DayPanel : BarPanel
{
    const double W = 372;
    static readonly CultureInfo Zh = new("zh-CN");

    readonly TextBlock month = Label("", 17, bold: true);
    readonly UniformGrid days = new() { Columns = 7 };
    readonly DockPanel dayHead = new() { Margin = new Thickness(6, 10, 6, 6) };
    readonly StackPanel agenda = new(), notes = new();
    readonly DockPanel noteHead = new() { Margin = new Thickness(6, 2, 6, 6), LastChildFill = false };
    readonly ScrollViewer agendaView, notesView;
    readonly Button clear;

    DateTime shown = new(DateTime.Today.Year, DateTime.Today.Month, 1), picked = DateTime.Today;
    Dictionary<DateTime, List<Agenda>> items = new();
    DateTime stamp, loaded = DateTime.MinValue;   // 读到的数据的时间，和它从哪天开始
    List<Notifications.Note>? inbox;
    int dropping, drops;   // 正在移除通知的次数、已经移除完的次数
    string drawnNotes = "?", trouble = "";
    bool showDone, busy;

    public static void Toggle(FrameworkElement anchor) => Toggle(typeof(DayPanel), () => new DayPanel(anchor));

    DayPanel(FrameworkElement anchor) : base("MacDesk 日历和通知", anchor, W)
    {
        var bar = new DockPanel { Margin = new Thickness(6, 2, 2, 8), LastChildFill = false };
        var turn = new StackPanel { Orientation = Orientation.Horizontal };
        turn.Children.Add(Pill("\uE76B", () => Go(-1), true));
        turn.Children.Add(Pill("今天", () => { shown = new(DateTime.Today.Year, DateTime.Today.Month, 1); Pick(DateTime.Today); }));
        turn.Children.Add(Pill("\uE76C", () => Go(1), true));
        DockPanel.SetDock(turn, Dock.Right);
        bar.Children.Add(turn);
        bar.Children.Add(month);
        Body.Children.Add(bar);

        var heads = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 2) };
        foreach (char c in "日一二三四五六") { var t = Label(c.ToString(), 11, "MenuDim"); t.HorizontalAlignment = HorizontalAlignment.Center; heads.Children.Add(t); }
        Body.Children.Add(heads);
        Body.Children.Add(days);
        days.Background = Brushes.Transparent;
        days.MouseWheel += (_, e) => { e.Handled = true; Go(e.Delta < 0 ? 1 : -1); };

        Body.Children.Add(dayHead);
        Body.Children.Add(agendaView = Scroller(agenda));
        Body.Children.Add(Line());
        noteHead.Children.Add(Label("通知", 14, bold: true));
        clear = Pill("全部清除", () => { Chime.Cleared(); Dismiss(inbox ?? []); });
        DockPanel.SetDock(clear, Dock.Right);
        noteHead.Children.Add(clear);
        Body.Children.Add(noteHead);
        Body.Children.Add(notesView = Scroller(notes));
        Body.Children.Add(Line());
        if (TickTick.Installed) Body.Children.Add(Row(Label("打开滴答清单"), () => { Leave(); TickTick.Open(); }));
        Body.Children.Add(Row(Label("Windows 通知中心…"), () => { Leave(); Native.SendKeys(Native.VK_LWIN, 0x4E); }));

        DrawMonth();
        DrawDay();
        DrawNotes();
        Fit();
        _ = Load(true);
    }

    protected override void Poll() => _ = Load(false);

    static ScrollViewer Scroller(UIElement content) => new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = content, Focusable = false };

    static Button Pill(string text, Action click, bool glyph = false)
    {
        var b = new Button { Content = text, Height = 26, FontSize = glyph ? 10 : 12, Margin = new Thickness(4, 0, 0, 0), Focusable = false };
        if (glyph) b.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        b.SetResourceReference(StyleProperty, "DialogPill");
        b.SetResourceReference(Control.BackgroundProperty, "DialogButton");
        b.SetResourceReference(Control.ForegroundProperty, "MenuFg");
        b.Click += (_, _) => click();
        return b;
    }

    // ---------- 数据 ----------

    DateTime First => shown.AddDays(-(int)shown.DayOfWeek);
    int Weeks => (int)Math.Ceiling(((int)shown.DayOfWeek + DateTime.DaysInMonth(shown.Year, shown.Month)) / 7.0);

    async Task Load(bool force)
    {
        if (busy) return;
        busy = true;
        try
        {
            DateTime from = First, to = from.AddDays(Weeks * 7), known = stamp;
            int before = drops;
            var (now, found, error, got) = await Task.Run(() =>
            {
                var time = TickTick.Stamp;
                Dictionary<DateTime, List<Agenda>>? data = null;
                string why = "";
                if (TickTick.Installed && (force || time != known || from != loaded))
                    try { data = TickTick.Load(from, to); } catch (Exception ex) { App.Log(ex); why = "这次没读到滴答清单的数据。"; }
                return (time, data, why, Notifications.List());
            });
            if (Gone) return;
            if (found != null && from == First) { items = found; stamp = now; loaded = from; trouble = ""; DrawMonth(); DrawDay(); }
            else if (error.Length > 0 && error != trouble) { trouble = error; DrawDay(); }
            if (dropping == 0 && before == drops) inbox = got;   // 读的同时在移除通知：读到的可能是旧的，等下一轮
            DrawNotes();
            Fit();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { busy = false; }
        if (!Gone && loaded != First && TickTick.Installed && trouble.Length == 0) _ = Load(true);   // 读的时候用户又翻了一页
    }

    void Go(int months)
    {
        if (shown.Year + (shown.Month + months) / 13 is < 1902 or > 2099) return;
        shown = shown.AddMonths(months);
        Pick(shown.Year == DateTime.Today.Year && shown.Month == DateTime.Today.Month ? DateTime.Today : shown);
    }

    void Pick(DateTime day)
    {
        shown = new(day.Year, day.Month, 1);
        picked = day;
        showDone = false;
        DrawMonth();
        DrawDay();
        Fit();
        if (loaded != First) { trouble = ""; _ = Load(true); }
    }

    // ---------- 月历 ----------

    void DrawMonth()
    {
        month.Text = shown.ToString("yyyy年M月", Zh);
        days.Children.Clear();
        for (int i = 0; i < Weeks * 7; i++) days.Children.Add(Cell(First.AddDays(i)));
    }

    static Brush Paint(string color, string fallback)
    {
        try { if (color.StartsWith('#')) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); b.Freeze(); return b; } } catch (FormatException) { }
        return (Brush)Application.Current.Resources[fallback];
    }

    Border Cell(DateTime day)
    {
        bool today = day == DateTime.Today, other = day.Month != shown.Month, on = day == picked;
        var number = Label(day.Day.ToString(), 14, bold: today);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        string? festival = Lunar.Festival(day);
        var small = Label(festival ?? Lunar.Short(day), 9.5, festival != null ? "Festival" : "MenuDim");
        small.HorizontalAlignment = HorizontalAlignment.Center;
        var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 5, Margin = new Thickness(0, 2, 0, 0) };
        if (items.TryGetValue(day, out var list))
            foreach (var x in list.Take(3))
                dots.Children.Add(new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(2.5), Margin = new Thickness(1, 0, 1, 0), Background = today ? Brushes.White : Paint(x.Color, "Accent"), Opacity = x.Done ? 0.4 : 1 });
        if (today) { number.Foreground = Brushes.White; small.Foreground = Brushes.White; }

        var cell = new Border
        {
            Height = 45, Margin = new Thickness(1.5), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent, Background = Brushes.Transparent,
            Opacity = other && !on ? 0.4 : 1, Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { number, small, dots } },
        };
        if (today) cell.SetResourceReference(Border.BackgroundProperty, "Accent");
        else if (on) cell.SetResourceReference(Border.BackgroundProperty, "DialogButton");
        if (on) cell.SetResourceReference(Border.BorderBrushProperty, today ? "MenuFg" : "Accent");
        if (!today && !on)
        {
            cell.MouseEnter += (_, _) => cell.SetResourceReference(Border.BackgroundProperty, "DialogInset");
            cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
        }
        cell.MouseLeftButtonUp += (_, e) => { e.Handled = true; Pick(day); };
        return cell;
    }

    // ---------- 选中那天 ----------

    void DrawDay()
    {
        dayHead.Children.Clear();
        agenda.Children.Clear();
        var list = items.GetValueOrDefault(picked) ?? [];
        var open = list.Where(x => !x.Done).ToList();
        var done = list.Where(x => x.Done).ToList();
        var count = Label(open.Count > 0 ? $"{open.Count} 项" : "", 12, "MenuDim");
        DockPanel.SetDock(count, Dock.Right);
        dayHead.Children.Add(count);
        dayHead.Children.Add(Label(picked.ToString("M月d日 dddd", Zh), 13.5, bold: true));
        var lunar = Label("农历" + Lunar.Full(picked), 12, "MenuDim");
        lunar.Margin = new Thickness(8, 1, 0, 0);
        dayHead.Children.Add(lunar);

        if (trouble.Length > 0) agenda.Children.Add(Quiet(trouble));
        foreach (var x in open) agenda.Children.Add(Line(x));
        if (open.Count == 0 && trouble.Length == 0) agenda.Children.Add(Quiet(!TickTick.Installed ? "装了滴答清单桌面版，这里会显示你的安排。" : done.Count > 0 ? "都完成了。" : "没有安排。"));
        if (done.Count > 0)
        {
            var more = new StackPanel { Orientation = Orientation.Horizontal };
            more.Children.Add(Label($"已完成 {done.Count} 项", 12, "MenuDim"));
            var arrow = Glyph(showDone ? "\uE70E" : "\uE70D", 9, "MenuDim");
            arrow.Margin = new Thickness(6, 1, 0, 0);
            more.Children.Add(arrow);
            agenda.Children.Add(Row(more, () => { showDone = !showDone; DrawDay(); Fit(); }));
            if (showDone) foreach (var x in done) agenda.Children.Add(Line(x));
        }
    }

    static TextBlock Quiet(string text) { var t = Label(text, 12.5, "MenuDim"); t.TextWrapping = TextWrapping.Wrap; t.Margin = new Thickness(8, 4, 8, 6); return t; }

    Border Line(Agenda x)
    {
        var row = new DockPanel();
        row.Children.Add(new Border { Width = 4, Height = 16, CornerRadius = new CornerRadius(2), Background = Paint(x.Color, "Accent"), Margin = new Thickness(0, 0, 9, 0) });
        string when = x.AllDay ? "" : x.Start.ToString("H:mm") + (x.End > x.Start ? "–" + x.End.Value.ToString("H:mm") : "");
        if (when.Length > 0) { var t = Label(when, 12, "MenuDim"); t.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(t, Dock.Right); row.Children.Add(t); }
        var title = Label(x.Title);
        if (x.Done && !x.Event) title.TextDecorations = TextDecorations.Strikethrough;
        row.Children.Add(title);
        var line = Row(row, () => { Leave(); TickTick.Open(); });
        line.ToolTip = x.Title;
        if (x.Done) row.Opacity = 0.5;
        return line;
    }

    // ---------- 通知 ----------

    void DrawNotes()
    {
        string sig = inbox == null ? "null" : string.Join(",", inbox.Select(n => n.Id));
        if (sig == drawnNotes) return;
        drawnNotes = sig;
        notes.Children.Clear();
        clear.Visibility = inbox is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (inbox == null)
        {
            notes.Children.Add(Quiet("Windows 没有允许读取通知。"));
            notes.Children.Add(Row(Label("打开通知权限设置…", color: "Accent"), () => { Leave(); Launch("ms-settings:privacy-notifications"); }));
        }
        else if (inbox.Count == 0) notes.Children.Add(Quiet("没有新通知。"));
        else foreach (var n in inbox) notes.Children.Add(Card(n));
    }

    /// <summary>先从界面上拿掉，再到后台真正移除。</summary>
    async void Dismiss(List<Notifications.Note> old)
    {
        uint[] ids = old.Select(n => n.Id).ToArray();
        inbox = inbox?.Where(n => !ids.Contains(n.Id)).ToList();
        DrawNotes();
        Fit();
        dropping++;
        await Task.Run(() => Notifications.Remove(ids));
        dropping--;
        drops++;
    }

    Border Card(Notifications.Note n)
    {
        var icon = new Image { Width = 34, Height = 34, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 10, 0) };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        if (n.AppId.Length > 0) IconFactory.Get("shell:AppsFolder\\" + n.AppId, IconFactory.Fit(34), true, i => icon.Source = i);

        var time = Label(n.Time.Date == DateTime.Today ? n.Time.ToString("H:mm") : n.Time.ToString("M月d日"), 11.5, "MenuDim");
        var close = Glyph("\uE711", 10, "MenuDim");
        var shut = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Child = close, Visibility = Visibility.Hidden, Margin = new Thickness(4, -3, -5, -3) };
        shut.SetResourceReference(Border.BackgroundProperty, "DialogButton");
        shut.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Dismiss([n]);
        };
        var head = new DockPanel();
        DockPanel.SetDock(shut, Dock.Right);
        DockPanel.SetDock(time, Dock.Right);
        head.Children.Add(shut);
        head.Children.Add(time);
        head.Children.Add(Label(n.App, 11.5, "MenuDim"));
        var text = new StackPanel { Children = { head, Label(n.Title, 13, bold: true) } };
        if (n.Text.Length > 0) { var t = Label(n.Text, 12.5); t.TextWrapping = TextWrapping.Wrap; t.MaxHeight = 36; t.Opacity = 0.8; text.Children.Add(t); }

        var card = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(11, 9, 11, 10), Margin = new Thickness(0, 0, 0, 6), Child = new DockPanel { Children = { icon, text } } };
        card.SetResourceReference(Border.BackgroundProperty, "DialogInset");
        card.MouseEnter += (_, _) => { shut.Visibility = Visibility.Visible; card.SetResourceReference(Border.BackgroundProperty, "DialogButton"); };
        card.MouseLeave += (_, _) => { shut.Visibility = Visibility.Hidden; card.SetResourceReference(Border.BackgroundProperty, "DialogInset"); };
        card.MouseLeftButtonUp += (_, _) => { if (n.AppId.Length > 0) { Leave(); ShellUtil.Launch("shell:AppsFolder\\" + n.AppId); } };
        return card;
    }

    // ---------- 大小 ----------

    /// <summary>整个面板不超过菜单栏和程序坞之间的高度；安排和通知分剩下的空间，放不下的在里面滚动。</summary>
    void Fit()
    {
        double free = Native.ScreenH / Native.Scale - MenuBarWindow.BarHeight - (App.Dock?.ReservedHeight ?? 80) - 20;
        double other = 24 + 36 + 18 + Weeks * 48 + 38 + 15 + 34 + 15 + 32 * (TickTick.Installed ? 2 : 1);
        double left = Math.Max(200, free - other);
        double Need(FrameworkElement e) { e.InvalidateMeasure(); e.Measure(new Size(W - 24, double.PositiveInfinity)); return e.DesiredSize.Height; }
        double a = Need(agenda), n = Need(notes);
        if (a + n > left)
        {
            double half = left / 2;   // 一边用不满就让给另一边
            if (a <= half) n = left - a; else if (n <= half) a = left - n; else a = n = half;
        }
        agendaView.Height = Math.Ceiling(a);
        notesView.Height = Math.Ceiling(n);
        Refit();
    }
}
