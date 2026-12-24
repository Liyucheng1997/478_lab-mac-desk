using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDesk;

/// <summary>Wi-Fi 面板：开关、附近的网络、输密码连接。</summary>
internal sealed class WifiPanel : BarPanel
{
    const double W = 288;

    readonly Switch power = new() { IsEnabled = false };
    readonly StackPanel list = new();
    List<Wlan.Net> nets = new();
    Wlan.State state = Wlan.State.Ok;
    bool? on;
    string asking = "", joining = "", problem = "";   // 正在输密码的 / 正在连的网络；上一次失败的原因
    string drawn = "";
    bool loading, loaded;

    public static void Toggle(FrameworkElement anchor) => Toggle(typeof(WifiPanel), () => new WifiPanel(anchor));

    WifiPanel(FrameworkElement anchor) : base("MacDesk Wi-Fi", anchor, W)
    {
        var head = new DockPanel { Margin = new Thickness(8, 3, 8, 8), LastChildFill = false };
        DockPanel.SetDock(power, Dock.Right);
        head.Children.Add(Label("Wi-Fi", 14, bold: true));
        head.Children.Add(power);
        Body.Children.Add(head);
        Body.Children.Add(new ScrollViewer { MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = list, Focusable = false });
        Body.Children.Add(Line());
        Body.Children.Add(Row(Label("网络设置…"), () => { Leave(); Launch("ms-settings:network-wifi"); }));
        power.Flipped += async v =>
        {
            power.IsEnabled = false;
            on = v; asking = problem = "";
            Draw();
            bool ok = await Task.Run(() => Radios.Set(Radios.Kind.Wifi, v));
            if (!ok) problem = "Windows 没有允许切换 Wi-Fi，可以到网络设置里操作。";
            if (v) _ = Task.Run(Wlan.Scan);
            await Load();
        };
        Draw();
        _ = Task.Run(Wlan.Scan);
        _ = Load();
    }

    protected override void Poll() { if (asking.Length == 0 && joining.Length == 0) _ = Load(); }

    async Task Load()
    {
        if (loading) return;
        loading = true;
        try
        {
            var (radio, found) = await Task.Run(() => (Radios.Get(Radios.Kind.Wifi), Wlan.List()));
            if (Gone) return;
            on = radio ?? found.state != Wlan.State.NoAdapter;
            (state, nets) = found;
            loaded = true;
            power.IsEnabled = radio != null;
            power.Show(on == true);
            if (asking.Length == 0) Draw();   // 正在输密码时不重画，否则输了一半的会丢
        }
        catch (Exception ex) { App.Log(ex); }
        finally { loading = false; }
    }

    // ---------- 界面 ----------

    static string Bars(int signal) => signal switch { > 75 => "\uE701", > 50 => "\uE874", > 25 => "\uE873", _ => "\uE872" };

    void Draw()
    {
        string sig = $"{loaded}|{on}|{state}|{asking}|{joining}|{problem}|" + string.Join(",", nets.Select(n => $"{n.Ssid}/{Bars(n.Signal)}/{n.Connected}/{n.Profile.Length > 0}"));
        if (sig == drawn) return;
        drawn = sig;
        list.Children.Clear();
        if (problem.Length > 0 && asking.Length == 0) Say(problem);
        if (!loaded) Say("正在查找网络…");
        else if (state == Wlan.State.NoAdapter) Say(NetworkInterface.GetIsNetworkAvailable() ? "没有无线网卡，正在使用有线网络。" : "没有找到无线网卡。");
        else if (on == false) Say("Wi-Fi 已关闭。");
        else if (state == Wlan.State.NoPermission)
        {
            Say("要显示附近的网络，需要先打开 Windows 的定位服务。");
            list.Children.Add(Row(Label("打开定位设置…", color: "Accent"), () => { Leave(); Launch("ms-settings:privacy-location"); }));
        }
        else if (nets.Count == 0) Say("附近没有找到网络。");
        else
        {
            var known = nets.Where(n => n.Connected || n.Profile.Length > 0).ToList();
            var other = nets.Except(known).ToList();
            foreach (var n in known) Add(n);
            if (known.Count > 0 && other.Count > 0) Header("其他网络");
            foreach (var n in other) Add(n);
        }
        Refit();
    }

    void Say(string text)
    {
        var t = Label(text, 12.5, "MenuDim");
        t.TextWrapping = TextWrapping.Wrap;
        t.Margin = new Thickness(8, 4, 8, 8);
        list.Children.Add(t);
    }

    void Header(string text) { var t = Label(text, 11.5, "MenuDim", true); t.Margin = new Thickness(8, 9, 8, 4); list.Children.Add(t); }

    void Add(Wlan.Net net)
    {
        var row = new DockPanel();
        var icon = Round(Bars(net.Signal), net.Connected, 28);
        var level = (TextBlock)icon.Child;
        icon.Child = null;
        var faint = Glyph("\uE701", level.FontSize);   // 满格的淡影垫在下面，弱信号才看得出是几格
        faint.Opacity = 0.28;
        if (net.Connected) faint.Foreground = Brushes.White;
        icon.Child = new Grid { Children = { faint, level } };
        icon.Margin = new Thickness(0, 0, 10, 0);
        row.Children.Add(icon);
        if (joining == net.Ssid) { var t = Label("正在连接…", 12, "MenuDim"); t.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(t, Dock.Right); row.Children.Add(t); }
        else if (net.Connected)
        {
            var off = new Button { Content = "断开", Height = 24, FontSize = 12, Margin = new Thickness(8, 0, -2, 0) };
            off.SetResourceReference(StyleProperty, "DialogPill");
            off.SetResourceReference(Control.BackgroundProperty, "DialogButton");
            off.SetResourceReference(Control.ForegroundProperty, "MenuFg");
            off.Click += async (_, _) => { off.IsEnabled = false; await Task.Run(Wlan.Disconnect); await Load(); };
            DockPanel.SetDock(off, Dock.Right);
            row.Children.Add(off);
        }
        else if (net.Secured) { var l = Glyph("\uE72E", 11, "MenuDim"); l.Margin = new Thickness(8, 0, 2, 0); DockPanel.SetDock(l, Dock.Right); row.Children.Add(l); }
        row.Children.Add(Label(net.Ssid, bold: net.Connected));
        list.Children.Add(Row(row, () => Click(net)));
        if (asking == net.Ssid) list.Children.Add(PasswordRow(net));
    }

    void Click(Wlan.Net net)
    {
        if (joining.Length > 0 || net.Connected) return;   // 断开要点那个按钮，免得误点就断网
        problem = "";
        if (net.Ready) { _ = Join(net, null); return; }
        if (net.Enterprise) { Leave(); Launch("ms-settings:network-wifi"); return; }
        asking = asking == net.Ssid ? "" : net.Ssid;
        Draw();
    }

    UIElement PasswordRow(Wlan.Net net)
    {
        var box = new PasswordBox { BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 0, 6, 0) };
        box.SetResourceReference(Control.ForegroundProperty, "MenuFg");
        box.SetResourceReference(PasswordBox.CaretBrushProperty, "MenuFg");
        var hint = Label("输入密码", color: "MenuDim");
        hint.Margin = new Thickness(9, 0, 0, 0); hint.IsHitTestVisible = false;
        var field = new Border { Height = 32, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1.5), Child = new Grid { Children = { hint, box } } };
        field.SetResourceReference(Border.BackgroundProperty, "DialogInset");
        field.SetResourceReference(Border.BorderBrushProperty, "Accent");
        var join = new Button { Content = "加入", Width = 62, Foreground = Brushes.White, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        join.SetResourceReference(StyleProperty, "DialogPill");
        join.SetResourceReference(Control.BackgroundProperty, "Accent");
        void Go() { if (box.Password.Length >= 8) _ = Join(net, box.Password); }
        box.PasswordChanged += (_, _) => { hint.Visibility = box.Password.Length == 0 ? Visibility.Visible : Visibility.Hidden; join.IsEnabled = box.Password.Length >= 8; };
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Go(); };
        join.Click += (_, _) => Go();
        box.Loaded += (_, _) => box.Focus();

        var row = new DockPanel { Margin = new Thickness(8, 2, 8, 6) };
        DockPanel.SetDock(join, Dock.Right);
        row.Children.Add(join);
        row.Children.Add(field);
        if (problem.Length == 0) return row;
        var why = Label(problem, 12, "Danger");
        why.Margin = new Thickness(10, 0, 8, 6);
        return new StackPanel { Children = { row, why } };
    }

    async Task Join(Wlan.Net net, string? password)
    {
        asking = problem = "";
        joining = net.Ssid;
        Draw();
        string? error = await Task.Run(() => Wlan.Connect(net, password));
        joining = "";
        if (Gone) return;
        if (error != null) { problem = error; if (!net.Enterprise && net.Secured) asking = net.Ssid; Draw(); }
        else await Load();
    }
}
