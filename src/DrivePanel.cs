using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MacDesk;

/// <summary>移动硬盘面板：容量、正在用它的软件、打开、安全推出。</summary>
internal sealed class DrivePanel : BarPanel
{
    const double W = 300;

    readonly StackPanel list = new();
    readonly Dictionary<string, List<Ejector.User>> users = new();   // 还没查到的盘不在里面
    bool looking;
    string drawn = "";
    int ticks;

    public static void Toggle(FrameworkElement anchor) => Toggle(typeof(DrivePanel), () => new DrivePanel(anchor));

    DrivePanel(FrameworkElement anchor) : base("MacDesk 移动硬盘", anchor, W)
    {
        Body.Children.Add(new DockPanel { Margin = new Thickness(8, 3, 8, 6), Children = { Label("移动硬盘", 14, bold: true) } });
        Body.Children.Add(list);
        Ejector.Changed += OnChanged;
        Closed += (_, _) => Ejector.Changed -= OnChanged;
        Draw();
        Look();
    }

    /// <summary>查一次要一两秒，不用每次都查。</summary>
    protected override void Poll() { if (++ticks % 4 == 0) Look(); }

    void OnChanged()
    {
        if (Gone) return;
        if (Ejector.Now.Count == 0) { Leave(); return; }
        Draw();
        if (Ejector.Now.Any(d => !users.ContainsKey(d.Id))) Look();
    }

    async void Look()
    {
        if (looking || Ejector.Busy != null) return;
        looking = true;
        try
        {
            foreach (var d in Ejector.Now)
            {
                var found = await Task.Run(() => Ejector.UsersOf(d));
                if (Gone) return;
                users[d.Id] = found.Where(u => u.Exe.Length > 0 && !u.IsExplorer).OrderBy(u => u.LetsGo).ThenBy(Ejector.NameOf).ToList();
            }
            Draw();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { looking = false; }
    }

    // ---------- 界面 ----------

    void Draw()
    {
        // 没变就不重画，免得鼠标停着的按钮闪一下
        string sig = Ejector.Busy + Ejector.Step + string.Join("|", Ejector.Now.Select(d => $"{d.Id}{d.Name}{string.Join(",", d.Volumes)}{(users.TryGetValue(d.Id, out var w) ? string.Join(",", w.Select(u => u.Key)) : "?")}"));
        if (sig == drawn) return;
        drawn = sig;
        list.Children.Clear();
        foreach (var d in Ejector.Now)
        {
            if (list.Children.Count > 0) list.Children.Add(Line());
            list.Children.Add(Section(d));
        }
        Refit();
    }

    StackPanel Section(Drives.Disk d)
    {
        bool busy = Ejector.Busy == d.Id;
        var icon = Round("\uEDA2", true, 34);
        icon.Margin = new Thickness(0, 0, 10, 0);
        string about = d.Model.Length > 0 && d.Model != d.Name ? $"{d.Letters} · {d.Model}" : d.Letters;
        var box = new StackPanel { Children = { new DockPanel { Margin = new Thickness(8, 0, 8, 8), Children = { icon, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Label(d.Name, bold: true), Label(about, 11.5, "MenuDim") } } } } } };
        foreach (var v in d.Volumes.Where(v => v.Total > 0)) box.Children.Add(Space(v, d.Volumes.Count > 1));

        var title = Label("正在用它的软件", 11.5, "MenuDim", true);
        title.Margin = new Thickness(8, 6, 8, 3);
        box.Children.Add(title);
        if (busy) box.Children.Add(Note(Ejector.Step));
        else if (!users.TryGetValue(d.Id, out var who)) box.Children.Add(Note("正在查看…"));
        else if (who.Count == 0) box.Children.Add(Note("没有"));
        else foreach (var u in who.Take(6)) box.Children.Add(Program(u));

        var open = Pill("打开", "DialogButton", () => { Leave(); Launch(d.Volumes[0].Letter + "\\"); });
        var eject = Pill(busy ? "正在推出…" : "安全推出", "Accent", () => { Leave(); Ejector.Start(d); });
        eject.Foreground = Brushes.White;
        open.IsEnabled = !busy;
        eject.IsEnabled = Ejector.Busy == null;
        box.Children.Add(new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(4, 10, 4, 4), Children = { open, eject } });
        return box;
    }

    static StackPanel Space(Drives.Volume v, bool named)
    {
        double used = Math.Clamp(1 - v.Free / v.Total, 0, 1);
        var track = new Grid { Height = 5, ColumnDefinitions = { new() { Width = new GridLength(used, GridUnitType.Star) }, new() { Width = new GridLength(1 - used, GridUnitType.Star) } } };
        var back = new Border { CornerRadius = new CornerRadius(2.5) };
        back.SetResourceReference(Border.BackgroundProperty, "DialogButton");
        Grid.SetColumnSpan(back, 2);
        var fill = new Border { CornerRadius = new CornerRadius(2.5) };
        fill.SetResourceReference(Border.BackgroundProperty, used >= 0.9 ? "Danger" : "Accent");
        track.Children.Add(back);
        track.Children.Add(fill);
        var text = Label($"{(named ? v.Letter + " " : "")}剩 {Size(v.Free)}，共 {Size(v.Total)}", 11.5, "MenuDim");
        text.Margin = new Thickness(0, 5, 0, 0);
        return new StackPanel { Margin = new Thickness(8, 0, 8, 4), Children = { track, text } };
    }

    static DockPanel Program(Ejector.User u)
    {
        var icon = new Image { Width = 22, Height = 22, Margin = new Thickness(0, 0, 9, 0) };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        if (u.Exe.Length > 0) IconFactory.Get(u.Exe, IconFactory.Fit(22), true, i => icon.Source = i);
        var what = Label(u.LetsGo ? "不用退出" : u.IsWindows ? "系统程序" : "推出时退出", 11.5, "MenuDim");
        DockPanel.SetDock(what, Dock.Right);
        return new DockPanel { Height = 30, Margin = new Thickness(8, 0, 8, 0), Children = { what, icon, Label(Ejector.NameOf(u)) } };
    }

    static TextBlock Note(string text) { var t = Label(text, 12.5); t.Height = 24; t.Margin = new Thickness(8, 3, 8, 0); return t; }

    static Button Pill(string text, string background, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(4, 0, 4, 0) };
        b.SetResourceReference(StyleProperty, "DialogPill");
        b.SetResourceReference(BackgroundProperty, background);
        b.SetResourceReference(ForegroundProperty, "MenuFg");
        b.Click += (_, _) => click();
        return b;
    }

    static string Size(double b) => b >= 1L << 40 ? $"{b / (1L << 40):0.0} TB" : b >= 1 << 30 ? $"{b / (1 << 30):0} GB" : $"{b / (1 << 20):0} MB";
}
