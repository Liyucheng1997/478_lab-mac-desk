using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDesk;

/// <summary>电池面板：电量、充电和续航时间，切换电源模式（接通电源和使用电池时分开设置）。</summary>
internal sealed class BatteryPanel : BarPanel
{
    const double W = 288;

    static readonly (Power.Mode mode, string glyph, string name, string about)[] Modes =
    [
        (Power.Mode.Saver, "\uEC0A", "最佳能效", "更省电，也更安静"),
        (Power.Mode.Balanced, "\uEC49", "平衡", "按需要自动调节"),
        (Power.Mode.Performance, "\uE945", "最佳性能", "反应最快，耗电更多"),
    ];

    readonly TextBlock percent = Label("", 14), status = Label("", 12, "MenuDim"), note = Label("", 12, "MenuDim");
    readonly Border onAc, onBattery;
    readonly StackPanel list = new();
    Power.State now;
    bool? picked;         // 手动选了看哪一种供电；没选过就跟着当前供电走
    bool failed, saving;
    string drawn = "";

    bool Ac => picked ?? now.Ac;

    public static void Toggle(FrameworkElement anchor) => Toggle(typeof(BatteryPanel), () => new BatteryPanel(anchor));

    BatteryPanel(FrameworkElement anchor) : base("MacDesk 电池", anchor, W)
    {
        DockPanel.SetDock(percent, Dock.Right);
        Body.Children.Add(new DockPanel { Margin = new Thickness(8, 3, 8, 0), LastChildFill = false, Children = { percent, Label("电池", 14, bold: true) } });
        status.Margin = new Thickness(8, 3, 8, 0);
        Body.Children.Add(status);
        Body.Children.Add(Line());

        var title = Label("电源模式", 11.5, "MenuDim", true);
        title.Margin = new Thickness(8, 2, 8, 7);
        Body.Children.Add(title);
        onAc = Tab("接通电源", true);
        onBattery = Tab("使用电池", false);
        Grid.SetColumn(onBattery, 1);
        var tabs = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(2), Margin = new Thickness(8, 0, 8, 6), Child = new Grid { ColumnDefinitions = { new(), new() }, Children = { onAc, onBattery } } };
        tabs.SetResourceReference(Border.BackgroundProperty, "DialogInset");
        Body.Children.Add(tabs);
        Body.Children.Add(list);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(8, 6, 8, 2);
        Body.Children.Add(note);
        Body.Children.Add(Line());
        Body.Children.Add(Row(Label("电池设置…"), () => { Leave(); Launch("ms-settings:batterysaver"); }));
        Load();
    }

    protected override void Poll() => Load();

    void Load()
    {
        if (saving) return;
        now = Power.Read();
        Draw();
    }

    Border Tab(string text, bool ac)
    {
        var b = new Border { Height = 26, CornerRadius = new CornerRadius(7), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = new TextBlock { Text = text, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; picked = ac; failed = false; Draw(); };
        return b;
    }

    // ---------- 界面 ----------

    void Draw()
    {
        percent.Text = $"{now.Percent}%";
        status.Text = Describe(now);
        var mode = Ac ? now.OnAc : now.OnBattery;
        string say = failed ? "Windows 没有允许切换，可以到电池设置里操作。"
            : now.Saver ? "节能模式开着，关掉后才按这里选的运行。"
            : Ac != now.Ac ? (Ac ? "接上电源后生效。" : "拔掉电源后生效。") : "";
        string sig = $"{Ac}|{mode}|{say}";
        if (sig == drawn) return;   // 没变就不重画，免得鼠标停着的那行闪一下
        drawn = sig;

        foreach (var (b, on) in new[] { (onAc, Ac), (onBattery, !Ac) })
        {
            var t = (TextBlock)b.Child;
            t.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            t.SetResourceReference(TextBlock.ForegroundProperty, on ? "MenuFg" : "MenuDim");
            if (on) b.SetResourceReference(Border.BackgroundProperty, Theme.IsDark ? "DialogButton" : "CardBg"); else b.Background = Brushes.Transparent;
        }
        list.Children.Clear();
        foreach (var m in Modes)
        {
            var icon = Round(m.glyph, m.mode == mode, 30);
            icon.Margin = new Thickness(0, 0, 10, 0);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Label(m.name, bold: m.mode == mode), Label(m.about, 11.5, "MenuDim") } };
            list.Children.Add(Row(new DockPanel { Children = { icon, text } }, () => Choose(m.mode)));
        }
        note.Text = say;
        note.SetResourceReference(TextBlock.ForegroundProperty, failed ? "Danger" : "MenuDim");
        note.Visibility = say.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Refit();
    }

    async void Choose(Power.Mode mode)
    {
        bool ac = Ac;
        if (saving || (ac ? now.OnAc : now.OnBattery) == mode) return;
        saving = true;
        failed = false;
        now = ac ? now with { OnAc = mode } : now with { OnBattery = mode };   // 先亮起来，再等系统
        Draw();
        try { failed = !await Task.Run(() => Power.Set(ac, mode)); }
        catch (Exception ex) { failed = true; App.Log(ex); }
        finally { saving = false; }
        if (!Gone) Load();
    }

    static string Describe(Power.State s)
    {
        string left = s.Left is { TotalMinutes: >= 1 } t ? Span(t) : "";
        if (!s.Ac) return left.Length > 0 ? $"正在使用电池，还能用约 {left}" : "正在使用电池";
        if (s.Charging) return left.Length > 0 ? $"正在充电，约 {left}后充满" : "正在充电";
        return s.Percent >= 100 ? "已接通电源，电已充满" : "已接通电源，没有在充电";
    }

    static string Span(TimeSpan t) => t.TotalHours < 1 ? $"{t.Minutes} 分钟" : t.Minutes == 0 ? $"{(int)t.TotalHours} 小时" : $"{(int)t.TotalHours} 小时 {t.Minutes} 分钟";
}
