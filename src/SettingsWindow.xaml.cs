using System.Windows;
using System.Windows.Controls;

namespace MacDesk;

public partial class SettingsWindow : Window
{
    readonly bool loading = true;   // 填初始值时不触发保存

    public SettingsWindow()
    {
        InitializeComponent();
        var c = App.Cfg;
        foreach (ComboBoxItem item in Appearance.Items) if ((string)item.Tag == c.Appearance) Appearance.SelectedItem = item;
        UseWallpaper.IsChecked = c.UseWallpaper;
        DesktopBoxes.IsChecked = c.DesktopBoxes;
        SingleClick.IsChecked = c.DesktopSingleClick;
        DesktopScale.Value = c.DesktopScale;
        UnifyIcons.IsChecked = c.UnifyIcons;
        IconSize.Value = c.IconSize;
        Magnify.IsChecked = c.Magnify;
        MagnifyScale.Value = c.MagnifyScale;
        AutoHide.IsChecked = c.AutoHideDock;
        HideTaskbar.IsChecked = c.HideTaskbar;
        ShowStats.IsChecked = c.ShowStats;
        AutoStart.IsChecked = MacDesk.AutoStart.Enabled;
        AutoUpdate.IsChecked = c.AutoCheckUpdate;
        VersionText.Text = "当前版本 " + Updater.Current;
        loading = false;
    }

    void Read()
    {
        var c = App.Cfg;
        c.DesktopBoxes = DesktopBoxes.IsChecked == true;
        c.DesktopSingleClick = SingleClick.IsChecked == true;
        c.DesktopScale = Math.Round(DesktopScale.Value, 2);
        c.IconSize = Math.Round(IconSize.Value);
        c.Magnify = Magnify.IsChecked == true;
        c.MagnifyScale = Math.Round(MagnifyScale.Value, 2);
        c.AutoHideDock = AutoHide.IsChecked == true;
        c.HideTaskbar = HideTaskbar.IsChecked == true;
        c.ShowStats = ShowStats.IsChecked == true;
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
        App.Cfg.UseWallpaper = UseWallpaper.IsChecked == true;
        App.Cfg.Save();
        SystemTweaks.ApplyWallpaper(App.Cfg.UseWallpaper);
    }

    void AutoStart_Click(object sender, RoutedEventArgs e) => MacDesk.AutoStart.Enabled = AutoStart.IsChecked == true;

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (PageSystem == null) return;   // 界面还没建完
        PageDesk.Visibility = sender == TabDesk ? Visibility.Visible : Visibility.Collapsed;
        PageDock.Visibility = sender == TabDock ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility = sender == TabSystem ? Visibility.Visible : Visibility.Collapsed;
    }

    void Unify_Click(object sender, RoutedEventArgs e)
    {
        App.Cfg.UnifyIcons = UnifyIcons.IsChecked == true;
        App.Desk.ReloadIcons();
        App.Pad.ForgetIcons();
        App.ApplySettings();
    }

    void ResetBoxes_Click(object sender, RoutedEventArgs e) => App.Desk.ResetBoxes();

    void Done_Click(object sender, RoutedEventArgs e) => Close();

    void Quit_Click(object sender, RoutedEventArgs e) => App.Quit();
}
