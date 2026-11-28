using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MacDesk;

public class LaunchItem : INotifyPropertyChanged
{
    public AppEntry Entry { get; init; } = new();
    public string Name => Entry.Name;
    ImageSource? icon;
    public ImageSource? Icon { get => icon; set { icon = value; PropertyChanged?.Invoke(this, new(nameof(Icon))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>启动台：全屏毛玻璃 + 所有已安装应用的图标网格 + 搜索。</summary>
public partial class LaunchpadWindow : Window
{
    List<LaunchItem> all = new();
    IntPtr hwnd;

    public LaunchpadWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW);
            Native.EnableBlur(hwnd, 0x66201810);
        };
        Deactivated += (_, _) => Close_();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close_();
            else if (e.Key == Key.Enter && List.Items.Count > 0) Run((LaunchItem)List.Items[0]!);
        };
        AppCatalog.Loaded += LoadApps;
        if (AppCatalog.Apps.Count > 0) LoadApps();
    }

    void LoadApps()
    {
        all = AppCatalog.Apps.Select(a => new LaunchItem { Entry = a }).ToList();
        Filter();
        // 图标在后台线程慢慢取，取到一个显示一个。
        var items = all;
        var t = new Thread(() =>
        {
            foreach (var it in items)
            {
                var icon = ShellUtil.GetIcon(it.Entry.Path, 128);
                Dispatcher.BeginInvoke(() => it.Icon = icon);
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
    }

    void Filter()
    {
        string q = Search.Text.Trim();
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = q.Length == 0 ? all : all.Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    void Search_TextChanged(object sender, TextChangedEventArgs e) => Filter();

    public void Toggle()
    {
        if (IsVisible) { Close_(); return; }
        Left = 0; Top = 0;
        Width = Native.ScreenW / Native.Scale; Height = Native.ScreenH / Native.Scale;
        Search.Text = "";
        Show();
        Activate();
        Search.Focus();
        var dur = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur));
        Zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.12, 1, dur) { EasingFunction = ease });
        Zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.12, 1, dur) { EasingFunction = ease });
        App.Dock.BringToTop();   // 程序坞留在启动台上面，和 macOS 一样
    }

    void Close_() { if (IsVisible) Hide(); }

    void Run(LaunchItem item)
    {
        Close_();
        ShellUtil.Launch(item.Entry.Path);
    }

    void Background_Click(object sender, MouseButtonEventArgs e)
    {
        // 点在空白处才关闭；点在图标或搜索框上不算。
        for (var d = e.OriginalSource as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is TextBox || (d is FrameworkElement { DataContext: LaunchItem })) return;
        Close_();
    }

    void Item_Click(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is LaunchItem item) Run(item);
    }

    void Item_RightClick(object sender, MouseButtonEventArgs e)
    {
        var fe = (FrameworkElement)sender;
        if (fe.DataContext is not LaunchItem item) return;
        bool pinned = App.Cfg.Pinned?.Any(p => p.Key == item.Entry.Key) == true;
        MacMenu.Show(fe,
        [
            new("打开", () => Run(item)),
            new(pinned ? "已在程序坞中" : "在程序坞中保留", pinned ? null : () => App.Dock.Pin(item.Entry)),
        ], PlacementMode.MousePoint);
        e.Handled = true;
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (MacMenu.IsOpen && e.ChangedButton == MouseButton.Left) MacMenu.Close();
        base.OnPreviewMouseDown(e);
    }

    protected override void OnDeactivated(EventArgs e) { MacMenu.Close(); base.OnDeactivated(e); }
}
