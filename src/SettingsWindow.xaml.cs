using System.Windows;
using System.Windows.Controls;

namespace MacDesk;

public partial class SettingsWindow : Window
{
    readonly bool loading = true;

    public SettingsWindow()
    {
        InitializeComponent();
        var c = App.Cfg;
        foreach (ComboBoxItem item in Appearance.Items) if ((string)item.Tag == c.Appearance) Appearance.SelectedItem = item;
        Wallpaper.IsChecked = c.UseWallpaper;
        IconSize.Value = c.IconSize;
        Magnify.IsChecked = c.Magnify;
        MagnifyScale.Value = c.MagnifyScale;
        AutoHide.IsChecked = c.AutoHideDock;
        HideTaskbar.IsChecked = c.HideTaskbar;
        AutoStart.IsChecked = SystemTweaks.AutoStart;
        AutoUpdate.IsChecked = c.AutoCheckUpdate;
        VersionText.Text = "当前版本 " + Updater.Current;
        loading = false;
    }

    void Read()
    {
        var c = App.Cfg;
        c.IconSize = Math.Round(IconSize.Value);
        c.Magnify = Magnify.IsChecked == true;
        c.MagnifyScale = Math.Round(MagnifyScale.Value, 2);
        c.AutoHideDock = AutoHide.IsChecked == true;
        c.HideTaskbar = HideTaskbar.IsChecked == true;
        c.AutoCheckUpdate = AutoUpdate.IsChecked == true;
    }

    void CheckUpdate_Click(object sender, RoutedEventArgs e) => _ = Updater.CheckAsync(true);

    void Changed(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        Read();
        App.ApplySettings();
    }

    void Appearance_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loading || Appearance.SelectedItem is not ComboBoxItem item) return;
        App.Cfg.Appearance = (string)item.Tag;
        App.ApplySettings(themeChosen: true);
    }

    void Wallpaper_Click(object sender, RoutedEventArgs e)
    {
        App.Cfg.UseWallpaper = Wallpaper.IsChecked == true;
        App.Cfg.Save();
        SystemTweaks.ApplyWallpaper(App.Cfg.UseWallpaper);
    }

    void AutoStart_Click(object sender, RoutedEventArgs e) => SystemTweaks.AutoStart = AutoStart.IsChecked == true;

    void Done_Click(object sender, RoutedEventArgs e) => Close();

    void Quit_Click(object sender, RoutedEventArgs e) => App.Quit();
}
