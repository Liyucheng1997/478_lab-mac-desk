using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDesk;

/// <summary>电脑状态面板：处理器、内存、显卡、磁盘、网络的占用和最近两分钟的曲线，储存空间，占用最多的应用。</summary>
internal sealed class StatsPanel : BarPanel
{
    const double W = 372, CpuW = 54, MemW = 66;
    const int Rows = 6;

    readonly Card cpu = new("处理器"), mem = new("内存"), gpu = new("显卡"), disk = new("磁盘"), net = new("网络", percent: false);
    readonly StackPanel drives = new();
    readonly TextBlock uptime = Label("", 12, "MenuDim");
    readonly Border byCpu, byMem;
    readonly StackPanel list = new() { MinHeight = Rows * AppRow.H };
    readonly ProcessUsage usage = new();
    List<ProcessUsage.Group> apps = new();
    static bool sortMemory;   // 下次打开还按上次选的排
    bool reading;

    public static void Toggle(FrameworkElement anchor) => Toggle(typeof(StatsPanel), () => new StatsPanel(anchor));

    StatsPanel(FrameworkElement anchor) : base("MacDesk 电脑状态", anchor, W)
    {
        DockPanel.SetDock(uptime, Dock.Right);
        Body.Children.Add(new DockPanel { Margin = new Thickness(8, 3, 8, 8), LastChildFill = false, Children = { uptime, Label("电脑状态", 14, bold: true) } });

        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(-4, -4, -4, 4) };
        foreach (var c in new[] { cpu, mem, gpu, disk, net }) grid.Children.Add(c);
        grid.Children.Add(Card.Frame(new StackPanel { Children = { new Grid { Height = Card.HeadH, Children = { Label("储存空间", 12, bold: true) } }, drives } }));
        Body.Children.Add(grid);

        byCpu = Sorter("处理器", CpuW, false);
        byMem = Sorter("内存", MemW, true);
        DockPanel.SetDock(byCpu, Dock.Right);
        DockPanel.SetDock(byMem, Dock.Right);
        Body.Children.Add(new DockPanel { Margin = new Thickness(8, 4, 8, 2), Children = { byMem, byCpu, Label("占用最多的应用", 12, bold: true) } });
        Body.Children.Add(list);
        Body.Children.Add(Line());
        Body.Children.Add(Row(Label("Windows 任务管理器…"), () => { Leave(); Launch("taskmgr.exe"); }));

        SysStats.Updated += Draw;
        Closed += (_, _) => SysStats.Updated -= Draw;
        Draw();
        ShowSort();
        LoadDrives();
        LoadApps(true);
    }

    protected override void Poll() => LoadApps(false);

    // ---------- 上半部分 ----------

    void Draw()
    {
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        uptime.Text = "已开机 " + (up.TotalDays >= 1 ? $"{(int)up.TotalDays} 天 {up.Hours} 小时" : up.TotalHours >= 1 ? $"{up.Hours} 小时 {up.Minutes} 分钟" : $"{up.Minutes} 分钟");
        if (SysStats.Now is not { } s) return;
        var h = SysStats.History;
        cpu.Show(Percent(s.Cpu), h.Select(x => x.Cpu), double.IsNaN(s.Ghz) ? "" : $"{s.Ghz:0.00} GHz", $"{s.Processes} 个进程");
        mem.Show(Percent(s.Mem), h.Select(x => x.Mem), $"已用 {Size(s.MemUsed)}", $"共 {Size(s.MemTotal)}");
        gpu.Show(Percent(s.GpuLoad), h.Select(x => x.GpuLoad), s.Gpus.Count > 0 ? GpuLine(s.Gpus[0], s.Gpus.Count > 1) : "没有读到显卡", s.Gpus.Count > 1 ? GpuLine(s.Gpus[1], true) : "");
        gpu.ToolTip = s.Gpus.Count > 0 ? string.Join("\n", s.Gpus.Select(g => g.Name)) : null;
        disk.Show(Percent(s.Disk), h.Select(x => x.Disk), $"读取 {Speed(s.Read)}", $"写入 {Speed(s.Write)}");
        net.Show(Speed(s.Down + s.Up), h.Select(x => x.Down + x.Up), $"下载 {Speed(s.Down)}", $"上传 {Speed(s.Up)}");
    }

    static string GpuLine(SysStats.Gpu g, bool many) => (many ? (g.Integrated ? "核显 " : "独显 ") + Percent(g.Load) : "已用") + (many && g.Integrated ? "" : (many ? " · 显存 " : "显存 ") + Size(g.Vram));

    public static string Percent(double v) => double.IsNaN(v) ? "–" : $"{v:0}%";
    static string Size(double b) => b >= 1L << 40 ? $"{b / (1L << 40):0.0} TB" : b >= 100L << 30 ? $"{b / (1L << 30):0} GB" : b >= 1 << 30 ? $"{b / (1 << 30):0.0} GB" : $"{b / (1 << 20):0} MB";
    static string Speed(double b) => double.IsNaN(b) ? "–" : b >= 1 << 30 ? $"{b / (1 << 30):0.0} GB/s" : b >= 100 << 20 ? $"{b / (1 << 20):0} MB/s" : b >= 1 << 20 ? $"{b / (1 << 20):0.0} MB/s" : $"{b / 1024:0} KB/s";

    async void LoadDrives()
    {
        try
        {
            var found = await Task.Run(() => System.IO.DriveInfo.GetDrives().Where(d => d.DriveType == System.IO.DriveType.Fixed && d.IsReady)
                .Select(d => (name: d.Name[..2], free: (double)d.TotalFreeSpace, total: (double)d.TotalSize)).ToList());
            if (Gone) return;
            // 放得下三个：盘多的时候留最满的三个
            foreach (var d in found.OrderBy(d => d.free / d.total).Take(3).OrderBy(d => d.name))
            {
                double used = 1 - d.free / d.total;
                var free = Label("剩 " + Size(d.free), 11, "MenuDim");
                DockPanel.SetDock(free, Dock.Right);
                var track = new Grid { Height = 4, Margin = new Thickness(0, 2, 0, 0), ColumnDefinitions = { new() { Width = new GridLength(used, GridUnitType.Star) }, new() { Width = new GridLength(1 - used, GridUnitType.Star) } } };
                var back = new Border { CornerRadius = new CornerRadius(2) };
                back.SetResourceReference(Border.BackgroundProperty, "DialogButton");
                Grid.SetColumnSpan(back, 2);
                var fill = new Border { CornerRadius = new CornerRadius(2) };
                fill.SetResourceReference(Border.BackgroundProperty, used >= 0.9 ? "Danger" : "Accent");
                track.Children.Add(back);
                track.Children.Add(fill);
                drives.Children.Add(new StackPanel { Margin = new Thickness(0, 0, 0, 5), Children = { new DockPanel { Children = { free, Label(d.name, 11) } }, track } });
            }
            Refit();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    // ---------- 应用 ----------

    Border Sorter(string text, double width, bool memory)
    {
        var b = new Border { Width = width, Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = new TextBlock { Text = text, FontSize = 12, TextAlignment = TextAlignment.Right } };
        b.ToolTip = $"按{text}占用排序";
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (sortMemory == memory) return; sortMemory = memory; ShowSort(); DrawApps(true); };
        return b;
    }

    void ShowSort()
    {
        foreach (var (b, on) in new[] { (byCpu, !sortMemory), (byMem, sortMemory) })
        {
            var t = (TextBlock)b.Child;
            t.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            t.SetResourceReference(TextBlock.ForegroundProperty, on ? "MenuFg" : "MenuDim");
        }
    }

    async void LoadApps(bool first)
    {
        if (reading) return;
        reading = true;
        try
        {
            if (first) { await Task.Run(usage.Read); await Task.Delay(500); }   // 处理器占用是两次之间的差
            if (Gone) return;
            var got = await Task.Run(usage.Read);
            if (Gone) return;
            apps = got;
            DrawApps(false);
        }
        catch (Exception ex) { App.Log(ex); }
        finally { reading = false; }
    }

    /// <summary>鼠标停在列表上时只更新数字，不换行的位置，免得正要点的那一行突然变成别的应用。</summary>
    void DrawApps(bool resort)
    {
        var top = apps.OrderByDescending(a => sortMemory ? a.Memory : a.Cpu).ThenByDescending(a => a.Memory).Take(Rows).ToList();
        if (!resort && list.IsMouseOver)
        {
            foreach (AppRow r in list.Children) if (apps.FirstOrDefault(a => a.Key == r.Group.Key) is { } a) r.Show(a);
            return;
        }
        var old = list.Children.Cast<AppRow>().ToDictionary(r => r.Group.Key);
        list.Children.Clear();
        foreach (var a in top)
        {
            if (!old.TryGetValue(a.Key, out var row)) row = new AppRow(a, () => Quit(a.Key));
            row.Show(a);
            list.Children.Add(row);
        }
    }

    async void Quit(string key)
    {
        if (apps.FirstOrDefault(a => a.Key == key) is not { } a) return;
        string name = AppRow.NameOf(a);
        Leave();
        if (!App.Ask($"要强制退出“{name}”吗？", "没有保存的内容会丢失。", "强制退出", danger: true)) return;
        // 等用户回答的时候进程可能有变化，按现在的来
        int left = await Task.Run(() => new ProcessUsage().Read().FirstOrDefault(x => x.Key == key) is { } now ? ProcessUsage.Kill(now) : 0);
        if (left > 0) App.Info($"没能退出“{name}”", "它可能是用管理员身份运行的，可以到 Windows 任务管理器里结束它。");
    }

    /// <summary>一行：图标、名称、处理器、内存；鼠标经过时名称右边出现退出按钮。</summary>
    sealed class AppRow : Border
    {
        public const double H = 34;

        readonly TextBlock cpu = Number(CpuW), mem = Number(MemW);
        public ProcessUsage.Group Group { get; private set; }

        public AppRow(ProcessUsage.Group a, Action quit)
        {
            Group = a;
            Height = H; CornerRadius = new CornerRadius(10); Padding = new Thickness(8, 0, 8, 0); Background = Brushes.Transparent;

            var icon = new Image { Width = 24, Height = 24 };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            string path = a.Aumid != null ? "shell:AppsFolder\\" + a.Aumid : a.Exe;
            var slot = new Grid { Width = 24, Margin = new Thickness(0, 0, 9, 0), Children = { Glyph("\uE713", 15, "MenuDim"), icon } };   // 系统进程没有图标，用齿轮
            if (path.Length > 0 && !IsSystem(a)) IconFactory.Get(path, IconFactory.Fit(24), true, i => { icon.Source = i; slot.Children[0].Visibility = Visibility.Collapsed; });

            var shut = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Child = Glyph("\uE711", 9), Visibility = Visibility.Hidden, Margin = new Thickness(6, 0, 0, 0), ToolTip = "强制退出" };
            shut.SetResourceReference(BackgroundProperty, "DialogButton");
            shut.MouseLeftButtonUp += (_, e) => { e.Handled = true; quit(); };

            var name = Label(NameOf(a));
            name.ToolTip = a.Exe.Length > 0 ? a.Exe : a.Image;
            foreach (var e in new FrameworkElement[] { mem, cpu, shut }) DockPanel.SetDock(e, Dock.Right);
            Child = new DockPanel { Children = { mem, cpu, shut, slot, name } };

            bool can = a.Exe.Length > 0 && !IsSystem(a) && !a.Exe.Contains(@"\Windows Defender\") && !a.Exe.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            MouseEnter += (_, _) => { SetResourceReference(BackgroundProperty, "DialogInset"); if (can) shut.Visibility = Visibility.Visible; };
            MouseLeave += (_, _) => { Background = Brushes.Transparent; shut.Visibility = Visibility.Hidden; };
        }

        static TextBlock Number(double width) { var t = Label("", 12.5); t.Width = width; t.TextAlignment = TextAlignment.Right; return t; }

        /// <summary>Windows 自己的程序：不给退出按钮，结束了桌面会出问题。</summary>
        static bool IsSystem(ProcessUsage.Group a) => a.Aumid == null && (a.Exe.Length == 0 || a.Exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)) && a.Key != ShellUtil.ExplorerPath.ToLowerInvariant();

        public static string NameOf(ProcessUsage.Group a) => a.Image.ToLowerInvariant() switch
        {
            "svchost.exe" => "Windows 服务",
            "dwm.exe" => "Windows 画面合成",
            "system" => "Windows 内核",
            "memory compression" => "内存压缩",
            "msmpeng.exe" => "Windows 安全中心",
            _ => a.Exe.Length > 0 || a.Aumid != null ? App.Tracker.NameFor(a.Key, a.Exe) : System.IO.Path.GetFileNameWithoutExtension(a.Image),
        };

        public void Show(ProcessUsage.Group a)
        {
            Group = a;
            cpu.Text = double.IsNaN(a.Cpu) ? "–" : a.Cpu < 0.05 ? "0%" : $"{a.Cpu:0.0}%";
            mem.Text = Size(a.Memory);
        }
    }

    // ---------- 卡片 ----------

    /// <summary>名称、数值、曲线、两行说明。鼠标在曲线上移动时，数值变成那一刻的。</summary>
    sealed class Card : Border
    {
        public const double HeadH = 21;

        readonly TextBlock title, value = Label("–", 15, bold: true), one = Label("", 11, "MenuDim"), two = Label("", 11, "MenuDim");
        readonly Spark spark;
        readonly string name;
        string now = "–";

        public Card(string name, bool percent = true)
        {
            this.name = name;
            title = Label(name, 12, bold: true);
            spark = new Spark(percent) { Height = 34, Margin = new Thickness(0, 5, 0, 5) };
            spark.Hover += () => Head();
            DockPanel.SetDock(value, Dock.Right);
            Dress(this, new StackPanel { Children = { new DockPanel { Height = HeadH, Children = { value, title } }, spark, one, two } });
        }

        public static Border Frame(UIElement content) { var b = new Border(); Dress(b, content); return b; }

        static void Dress(Border b, UIElement content)
        {
            b.Margin = new Thickness(4); b.Padding = new Thickness(12, 9, 12, 10); b.CornerRadius = new CornerRadius(16); b.Child = content;
            b.SetResourceReference(BackgroundProperty, "DialogInset");
        }

        public void Show(string text, IEnumerable<double> history, string line1, string line2)
        {
            now = text; one.Text = line1; two.Text = line2;
            spark.Show(history.ToArray());
            Head();
        }

        void Head()
        {
            bool past = spark.At is { };
            value.Text = spark.At is { } at ? spark.Percent ? StatsPanel.Percent(at.value) : Speed(at.value) : now;
            title.Text = spark.At is { ago: > 0 } a ? $"{a.ago} 秒前" : name;
            title.FontWeight = past && title.Text != name ? FontWeights.Normal : FontWeights.SemiBold;
        }
    }

    /// <summary>最近两分钟的曲线，最右边是现在。百分比固定按 0–100 画，网速按这段时间的最高值画。</summary>
    sealed class Spark(bool percent) : FrameworkElement
    {
        double[] data = [];
        double? mouse;

        public bool Percent => percent;
        public event Action? Hover;
        public (double value, int ago)? At => mouse is { } x && Index(x) is var i && i >= 0 && i < data.Length ? (data[i], (data.Length - 1 - i) * SysStats.Every) : null;

        double Step => ActualWidth / (SysStats.Keep - 1);
        int Index(double x) => data.Length - 1 - (int)Math.Round((ActualWidth - x) / Step);

        public void Show(double[] values) { data = values; InvalidateVisual(); }

        protected override void OnMouseMove(MouseEventArgs e) { mouse = e.GetPosition(this).X; InvalidateVisual(); Hover?.Invoke(); }
        protected override void OnMouseLeave(MouseEventArgs e) { mouse = null; InvalidateVisual(); Hover?.Invoke(); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));   // 整块都能接到鼠标
            var accent = ((SolidColorBrush)FindResource("Accent")).Color;
            dc.DrawRectangle((Brush)FindResource("MenuSep"), null, new Rect(0, h - 1, w, 1));
            if (data.Length < 2) return;

            double top = percent ? 100 : Math.Max(100 * 1024, data.Max());   // 网速很低时别把一点点波动放大成满格
            Point P(int i) => new(w - (data.Length - 1 - i) * Step, h - 1 - Math.Clamp((double.IsNaN(data[i]) ? 0 : data[i]) / top, 0, 1) * (h - 3));
            var points = Enumerable.Range(0, data.Length).Select(P).ToList();

            var area = new StreamGeometry();
            using (var c = area.Open()) { c.BeginFigure(new Point(points[0].X, h - 1), true, true); c.PolyLineTo(points, false, false); c.LineTo(new Point(w, h - 1), false, false); }
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x26, accent.R, accent.G, accent.B)), null, area);
            var line = new StreamGeometry();
            using (var c = line.Open()) { c.BeginFigure(points[0], false, false); c.PolyLineTo(points.Skip(1).ToList(), true, true); }
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(accent), 1.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, line);

            if (mouse is not { } x || Index(x) is var i && (i < 0 || i >= data.Length)) return;
            dc.DrawRectangle((Brush)FindResource("MenuDim"), null, new Rect(points[i].X - 0.5, 0, 1, h - 1));
            dc.DrawEllipse(new SolidColorBrush(accent), new Pen((Brush)FindResource("MenuSolid"), 1.5), points[i], 4, 4);
        }
    }
}
