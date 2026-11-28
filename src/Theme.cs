using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace MacDesk;

/// <summary>浅色 / 深色外观。画刷放在应用资源里，界面用 DynamicResource 引用。</summary>
internal static class Theme
{
    const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    // 亚克力底色，格式 AABBGGRR
    public static uint BarTint => IsDark ? 0x99242424u : 0x99F4F4F4u;

    public static void Init()
    {
        SystemEvents.UserPreferenceChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => { if (App.Cfg.Appearance == "system") Apply(false); });
        Apply(false);
    }

    /// <param name="writeSystem">用户刚在设置里选了浅色/深色时为 true：同时切换 Windows 的深浅色。</param>
    public static void Apply(bool writeSystem)
    {
        string mode = App.Cfg.Appearance;
        bool dark = mode == "dark" || (mode == "system" && SystemIsDark());
        if (writeSystem && mode != "system") SetSystemDark(dark);
        IsDark = dark;

        Set("Fg", dark ? "#FFFFFFFF" : "#E6000000");
        Set("ItemHover", dark ? "#33FFFFFF" : "#22000000");
        Set("MenuBg", dark ? "#F02A2A2C" : "#F5F6F6F6");
        Set("MenuBorder", dark ? "#40FFFFFF" : "#30000000");
        Set("MenuFg", dark ? "#FFFFFFFF" : "#E6000000");
        Set("MenuDim", dark ? "#80FFFFFF" : "#73000000");
        Set("MenuSep", dark ? "#26FFFFFF" : "#1F000000");
        Set("DockBorder", dark ? "#38FFFFFF" : "#73FFFFFF");
        Set("DockTint", dark ? "#66202022" : "#52FFFFFF");
        Set("LabelBg", dark ? "#EB323234" : "#EBF2F2F2");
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
