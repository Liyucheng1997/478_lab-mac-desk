using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace MacDesk;

/// <summary>浅色 / 深色外观。画刷放在应用资源里，界面用 DynamicResource 引用。</summary>
internal static class Theme
{
    const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDark { get; private set; }
    public static bool BoxWhiteText { get; private set; }
    public static event Action? Changed;

    public static void Init()
    {
        SystemEvents.UserPreferenceChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => { if (App.Cfg.Appearance == "system") Apply(false); });
        Wallpaper.Changed += () => Apply(false);
        Apply(false);
    }

    /// <param name="writeSystem">用户刚在设置里选了浅色/深色时为 true：同时切换 Windows 的深浅色。</param>
    public static void Apply(bool writeSystem)
    {
        string mode = App.Cfg.Appearance;
        bool dark = mode == "dark" || (mode == "system" && SystemIsDark());
        if (writeSystem && mode != "system") SetSystemDark(dark);
        IsDark = dark;

        Set("MenuBg", dark ? "#B8262628" : "#B8F4F4F6");
        Set("MenuSolid", dark ? "#FF2B2B2E" : "#FFF3F3F5");
        Set("MenuBorder", dark ? "#30FFFFFF" : "#26000000");
        Set("MenuFg", dark ? "#FFFFFFFF" : "#E6000000");
        Set("MenuDim", dark ? "#80FFFFFF" : "#73000000");
        Set("MenuSep", dark ? "#26FFFFFF" : "#1F000000");
        Set("PageBg", dark ? "#FF1E1E20" : "#FFF2F2F5");
        Set("CardBg", dark ? "#FF2C2C2E" : "#FFFFFFFF");
        Set("DialogButton", dark ? "#33FFFFFF" : "#1A000000");
        Set("Festival", dark ? "#FF4CD07D" : "#FF1E9E50");
        Set("DialogInset", dark ? "#1FFFFFFF" : "#0D000000");
        Set("ButtonBg", dark ? "#FF48484A" : "#FFE6E6EA");
        Set("SwitchOff", dark ? "#FF505054" : "#FFD9D9DE");
        Set("DockTint", dark ? "#5C1C1C20" : "#48FFFFFF");
        bool dockWhite = dark || Wallpaper.BottomLuma < 0.45;
        Set("DockSep", dockWhite ? "#52FFFFFF" : "#38000000");
        Set("DockDot", dockWhite ? "#E6FFFFFF" : "#B3000000");

        // 菜单栏和桌面分组直接压在壁纸上：按合成后的亮度决定黑字还是白字
        double a = dark ? 0.30 : 0.16, bar = Wallpaper.TopLuma * (1 - a) + (dark ? 0 : a);
        bool barWhite = bar < 0.56;
        Set("BarTint", dark ? "#4D000000" : "#29FFFFFF");
        Set("BarFg", barWhite ? "#FFFFFFFF" : "#E6000000");
        Set("BarDim", barWhite ? "#8CFFFFFF" : "#66000000");
        Set("BarHover", barWhite ? "#38FFFFFF" : "#1F000000");

        // 亮壁纸配乳白玻璃 + 黑字，暗壁纸配墨色玻璃 + 白字，两种情况对比度都够
        bool boxWhite = dark || Wallpaper.Luma < 0.48;
        Set("BoxTint", dark ? "#66121216" : boxWhite ? "#40141822" : "#80FFFFFF");
        Set("BoxFg", boxWhite ? "#FFFFFFFF" : "#E6000000");
        Set("BoxDim", boxWhite ? "#B3FFFFFF" : "#8C000000");
        Set("BoxHover", boxWhite ? "#2BFFFFFF" : "#17000000");
        BoxWhiteText = boxWhite;

        // 高光边：左上亮、中段几乎没有、右下再有一点反光，看起来才像玻璃的棱
        var edge = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        void Stop(double at, byte alpha) => edge.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 255, 255, 255), at));
        if (dark) { Stop(0, 0x70); Stop(0.35, 0x26); Stop(0.7, 0x1C); Stop(1, 0x40); }
        else if (boxWhite) { Stop(0, 0x99); Stop(0.35, 0x38); Stop(0.7, 0x28); Stop(1, 0x60); }
        else { Stop(0, 0xE6); Stop(0.35, 0x58); Stop(0.7, 0x40); Stop(1, 0x90); }
        edge.Freeze();
        Application.Current.Resources["GlassEdge"] = edge;
        var sheen = new LinearGradientBrush(Color.FromArgb((byte)(dark ? 0x14 : 0x2E), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), new Point(0, 0), new Point(0, 0.55));
        sheen.Freeze();
        Application.Current.Resources["GlassSheen"] = sheen;
        Changed?.Invoke();
    }

    static void Set(string key, string color)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        b.Freeze();
        Application.Current.Resources[key] = b;
    }

    static bool SystemIsDark()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(PersonalizeKey); return (k?.GetValue("SystemUsesLightTheme") as int? ?? 1) == 0; }
        catch { return false; }
    }

    static void SetSystemDark(bool dark)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(PersonalizeKey);
            k.SetValue("AppsUseLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
            k.SetValue("SystemUsesLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
            Native.SendMessageTimeoutW(new IntPtr(0xFFFF), Native.WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet", 2, 500, out _);
        }
        catch (Exception ex) { App.Log(ex); }
    }
}
