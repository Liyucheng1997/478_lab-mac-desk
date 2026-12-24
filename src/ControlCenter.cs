using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MacDesk;

/// <summary>控制中心：Wi-Fi、蓝牙、深色外观、截屏，屏幕亮度和音量。</summary>
internal sealed class ControlCenter : BarPanel
{
    const double W = 312;

    readonly Tile wifi = new("\uE701", "Wi-Fi"), bluetooth = new("\uE702", "蓝牙"), dark = new("\uE708", "深色外观"), shot = new("\uE722", "截屏");
    readonly StackPanel screens = new();
    readonly FatSlider sound = new("\uE767");
    readonly Border soundCard;
    readonly Latest setVolume = new(Volume.Set);
    bool muted, loading, switching;

    public static void Toggle(FrameworkElement anchor, FrameworkElement wifiAnchor) => Toggle(typeof(ControlCenter), () => new ControlCenter(anchor, wifiAnchor));

    ControlCenter(FrameworkElement anchor, FrameworkElement wifiAnchor) : base("MacDesk 控制中心", anchor, W)
    {
        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(-4, -4, -4, 4) };
        foreach (var t in new[] { wifi, bluetooth, dark, shot }) grid.Children.Add(t);
        Body.Children.Add(grid);
        Body.Children.Add(screens);
        Body.Children.Add(soundCard = Card("声音", sound));
        soundCard.Visibility = Visibility.Collapsed;
        Body.Children.Add(Line());
        Body.Children.Add(Row(Label("MacDesk 偏好设置…"), () => { Leave(); App.ShowSettings(); }));
        Body.Children.Add(Row(Label("更多 Windows 开关…"), () => { Leave(); Native.SendKeys(Native.VK_LWIN, 0x41); }));

        wifi.Clicked += () => { Leave(); WifiPanel.Toggle(wifiAnchor); };
        wifi.Toggled += () => Flip(wifi, Radios.Kind.Wifi);
        bluetooth.Clicked += () => Flip(bluetooth, Radios.Kind.Bluetooth);
        dark.Clicked += () => { App.Cfg.Appearance = Theme.IsDark ? "light" : "dark"; App.ApplySettings(true); ShowDark(); };
        shot.Clicked += () => { if (AiBot.Capture(Leave)) return; Leave(); Native.SendKeys(Native.VK_LWIN, 0x10 /* Shift */, 0x53); };
        shot.Set(false, "选取屏幕区域");
        wifi.Set(false, "…"); bluetooth.Set(false, "…");
        ShowDark();

        sound.Moved += v => { muted = false; ShowSpeaker(v); setVolume.Push(v); Chime.Soon(); };
        sound.IconClicked += () => { muted = !muted; bool m = muted; _ = Task.Run(() => Volume.Mute(m)); if (!m) Chime.Soon(); Load(false); };
        Load(true);
    }

    protected override void Poll() => Load(false);

    static Border Card(string title, UIElement content)
    {
        var t = Label(title, 12, bold: true);
        t.Margin = new Thickness(2, 0, 0, 8);
        var card = new Border { CornerRadius = new CornerRadius(16), Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 4, 0, 4), Child = new StackPanel { Children = { t, content } } };
        card.SetResourceReference(Border.BackgroundProperty, "DialogInset");
        return card;
    }

    void ShowDark() => dark.Set(Theme.IsDark, Theme.IsDark ? "已打开" : "已关闭");
    void ShowSpeaker(double v) => sound.Icon.Text = muted || v <= 0 ? "\uE74F" : v < 0.34 ? "\uE993" : v < 0.67 ? "\uE994" : "\uE767";

    async void Flip(Tile tile, Radios.Kind kind)
    {
        if (switching || !tile.Usable) return;
        switching = true;
        bool to = !tile.On;
        tile.Set(to, to ? "正在打开…" : "正在关闭…");
        try { await Task.Run(() => Radios.Set(kind, to)); }
        finally { switching = false; }
        Load(false);
    }

    /// <param name="withScreens">亮度读一次要几十毫秒，只在打开面板时读。</param>
    async void Load(bool withScreens)
    {
        if (withScreens) LoadScreens();
        if (loading || switching) return;
        loading = true;
        try
        {
            var (w, b, net, vol) = await Task.Run(() =>
            {
                bool? w = Radios.Get(Radios.Kind.Wifi);
                return (w, Radios.Get(Radios.Kind.Bluetooth), w == true ? Wlan.List().nets.FirstOrDefault(n => n.Connected)?.Ssid : null, Volume.Get());
            });
            if (Gone || switching) return;
            wifi.Set(w == true, w == null ? "没有无线网卡" : w == false ? "已关闭" : net ?? "未连接", w != null);
            bluetooth.Set(b == true, b == null ? "没有蓝牙" : b == true ? "已打开" : "已关闭", b != null);
            if (vol is { } v && !sound.Dragging) { muted = v.muted; sound.Show(v.level); ShowSpeaker(v.level); }
            var show = vol != null ? Visibility.Visible : Visibility.Collapsed;
            if (soundCard.Visibility != show) { soundCard.Visibility = show; Refit(); }
        }
        catch (Exception ex) { App.Log(ex); }
        finally { loading = false; }
    }

    async void LoadScreens()
    {
        try
        {
            var found = await Task.Run(Brightness.List);
            if (Gone) return;
            foreach (var s in found.Take(3))
            {
                var slider = new FatSlider("\uE706");
                var set = new Latest(v => Brightness.Set(s, v));
                slider.Show(s.Level);
                slider.Moved += set.Push;
                screens.Children.Add(Card(s.Name + "亮度", slider));
            }
            if (found.Count > 0) Refit();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>一格：圆形图标 + 名称 + 状态。</summary>
    sealed class Tile : Border
    {
        readonly string glyph;
        readonly Border slot = new() { Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock status = Label("", 11.5, "MenuDim");

        public bool On { get; private set; }
        public bool Usable { get; private set; } = true;
        /// <summary>点整格；有 Toggled 的话，点圆形图标触发它。</summary>
        public event Action? Clicked, Toggled;

        public Tile(string glyph, string name)
        {
            this.glyph = glyph;
            Margin = new Thickness(4);
            Padding = new Thickness(10);
            CornerRadius = new CornerRadius(16);
            SetResourceReference(BackgroundProperty, "DialogInset");
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Label(name, 13, bold: true), status } };
            var row = new DockPanel { Children = { slot, text } };
            Child = row;
            MouseEnter += (_, _) => { if (Usable) SetResourceReference(BackgroundProperty, "DialogButton"); };
            MouseLeave += (_, _) => SetResourceReference(BackgroundProperty, "DialogInset");
            slot.MouseLeftButtonUp += (_, e) => { if (Toggled == null || !Usable) return; e.Handled = true; Toggled(); };
            MouseLeftButtonUp += (_, _) => { if (Usable) Clicked?.Invoke(); };
        }

        public void Set(bool on, string text, bool usable = true)
        {
            if (slot.Child == null || on != On) slot.Child = Round(glyph, on, 34);
            On = on;
            status.Text = text;
            Usable = usable;
            Opacity = usable ? 1 : 0.5;
        }
    }
}
