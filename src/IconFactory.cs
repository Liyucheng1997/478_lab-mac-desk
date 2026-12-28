using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MacDesk;

/// <summary>
/// 把 Windows 上形状各异的图标统一成 macOS 的圆角方块：
/// 本来就是满幅方块的，按统一的圆角重新裁切；其余的缩小后放到一块白色（或深色）底板上。
/// 全部在一个后台线程里做，按最终显示的像素大小输出，界面线程不用再缩放大图。
/// </summary>
internal static class IconFactory
{
    record Job(string Key, string Path, int Px, bool Plate, Action<ImageSource> Done, int Try = 0);

    static readonly BlockingCollection<Job> queue = new();
    static readonly ConcurrentDictionary<string, ImageSource> cache = new();
    static Thread? worker;

    /// <summary>方块在图标画布里占的比例，四周留白给投影。</summary>
    public const double TileRatio = 0.86;

    /// <summary>显示尺寸（DIP）换成取图标用的像素，按 32 一档取整：拖动大小滑块时不会生成几十种尺寸。</summary>
    public static int Fit(double dip) => Math.Min(256, (int)Math.Ceiling(dip * Native.Scale / 32) * 32);

    /// <param name="px">物理像素边长</param>
    /// <param name="app">应用图标才套圆角底板；文件夹、文档保持原样</param>
    public static void Get(string path, int px, bool app, Action<ImageSource> done)
    {
        bool plate = app && App.Cfg.UnifyIcons;
        string key = $"{path}|{px}|{plate}";
        if (cache.TryGetValue(key, out var hit)) { done(hit); return; }
        if (worker == null)
        {
            worker = new Thread(Work) { IsBackground = true, Name = "Icons" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        queue.Add(new Job(key, path, px, plate, done));
    }

    /// <summary>目前排队的图标都做完以后，在界面线程上调用一次。首批图标用正常优先级赶出来，之后降下去，不和动画抢 CPU。</summary>
    public static void WhenIdle(Action done) => queue.Add(new Job("", "", 0, false, _ => done()));

    /// <summary>没取到图标时，隔多少秒再试。</summary>
    static readonly int[] RetryAfter = { 3, 10, 30, 120 };

    static void Work()
    {
        foreach (var job in queue.GetConsumingEnumerable())
        {
            try
            {
                if (job.Px == 0) { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; Application.Current?.Dispatcher.BeginInvoke(() => job.Done(null!)); continue; }
                if (!cache.TryGetValue(job.Key, out var icon))
                {
                    var src = ShellUtil.GetEntryIcon(job.Path);
                    // 应用没取到图标（或只拿到白纸）：先凑合显示，但不记下来，过一会儿再取
                    bool missing = src == null || job.Plate && ShellUtil.IsBlank(src);
                    if (missing && job.Try < RetryAfter.Length)
                        Task.Delay(RetryAfter[job.Try] * 1000).ContinueWith(_ => queue.Add(job with { Try = job.Try + 1 }));
                    if (src == null) continue;
                    icon = Render(src, job.Px, job.Plate);
                    if (!missing || job.Try >= RetryAfter.Length) cache[job.Key] = icon;
                }
                Application.Current?.Dispatcher.BeginInvoke(() => job.Done(icon));
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    // ---------- 绘制 ----------

    /// <summary>苹果图标用的是「超椭圆」，曲率连续，比普通圆角更顺。</summary>
    public static Geometry Squircle(Rect r)
    {
        const double n = 5;
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            var pts = new List<Point>();
            for (int i = 0; i < 180; i++)
            {
                double t = i * Math.PI * 2 / 180, co = Math.Cos(t), si = Math.Sin(t);
                pts.Add(new Point(r.X + r.Width / 2 * (1 + Math.Sign(co) * Math.Pow(Math.Abs(co), 2 / n)),
                                  r.Y + r.Height / 2 * (1 + Math.Sign(si) * Math.Pow(Math.Abs(si), 2 / n))));
            }
            c.BeginFigure(pts[0], true, true);
            c.PolyLineTo(pts.Skip(1).ToList(), true, true);
        }
        g.Freeze();
        return g;
    }

    static ImageSource Render(BitmapSource src, int px, bool plate)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        var outer = new DrawingVisual();
        if (plate) DrawTile(outer, visual, src, px);
        else
        {
            double m = px * 0.07, side = px - m * 2, k = side / Math.Max(src.PixelWidth, src.PixelHeight);
            double w = src.PixelWidth * k, h = src.PixelHeight * k;
            using (var dc = visual.RenderOpen()) dc.DrawImage(src, new Rect((px - w) / 2, (px - h) / 2, w, h));
        }
        outer.Children.Add(visual);
        return Bake(outer, px);
    }

    public static ImageSource Bake(Visual v, int px)
    {
        var bmp = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    static Rect TileRect(int px) => new(px * (1 - TileRatio) / 2, px * (1 - TileRatio) / 2 - px * 0.01, px * TileRatio, px * TileRatio);

    /// <summary>方块底下的投影。</summary>
    public static void DrawShadow(DrawingVisual under, int px)
    {
        using var dc = under.RenderOpen();
        dc.DrawGeometry(Brushes.Black, null, Squircle(TileRect(px)));
        under.Effect = new DropShadowEffect { BlurRadius = px * 0.07, ShadowDepth = px * 0.018, Direction = 270, Opacity = 0.35 };
    }

    static void DrawTile(DrawingVisual root, DrawingVisual top, BitmapSource src, int px)
    {
        var shadow = new DrawingVisual();
        DrawShadow(shadow, px);
        root.Children.Add(shadow);

        var info = Analyze(src);
        var tile = TileRect(px);
        var shape = Squircle(tile);
        using var dc = top.RenderOpen();
        dc.PushClip(shape);
        if (info.Full)
        {
            // 满幅方块：把有内容的部分撑满，圆角处露出来的缝隙用边缘颜色补上
            dc.DrawRectangle(new SolidColorBrush(info.Edge), null, tile);
            double kx = tile.Width / info.Box.Width, ky = tile.Height / info.Box.Height;
            dc.DrawImage(src, new Rect(tile.X - info.Box.X * kx, tile.Y - info.Box.Y * ky, src.PixelWidth * kx, src.PixelHeight * ky));
        }
        else
        {
            var bg = info.Light
                ? new LinearGradientBrush(Color.FromRgb(0x48, 0x4A, 0x52), Color.FromRgb(0x22, 0x23, 0x28), 90)
                : new LinearGradientBrush(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xE9, 0xEA, 0xEE), 90);
            dc.DrawRectangle(bg, null, tile);
            double side = tile.Width * (info.Round ? 0.80 : 0.72);
            double k = side / Math.Max(info.Box.Width, info.Box.Height);
            double x = tile.X + tile.Width / 2 - (info.Box.X + info.Box.Width / 2) * k, y = tile.Y + tile.Height / 2 - (info.Box.Y + info.Box.Height / 2) * k;
            dc.DrawImage(src, new Rect(x, y, src.PixelWidth * k, src.PixelHeight * k));
        }
        dc.Pop();
        // 极淡的描边，白色图标放在浅色背景上也有边界
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(0x1C, 0, 0, 0)), Math.Max(1, px / 160.0)), shape);
    }

    record struct IconInfo(bool Full, bool Round, bool Light, Rect Box, Color Edge);

    /// <summary>判断图标本身是不是满幅方块、是否圆形、是否浅色。</summary>
    static IconInfo Analyze(BitmapSource src)
    {
        var bmp = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        var px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (px[(y * w + x) * 4 + 3] > 110) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
        if (x1 < x0) return new(false, false, false, new Rect(0, 0, w, h), Colors.White);

        double bw = x1 - x0 + 1, bh = y1 - y0 + 1;
        int inside = 0, filled = 0, opaque = 0;
        double lum = 0, sat = 0;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                int i = (y * w + x) * 4;
                bool solid = px[i + 3] > 200;
                double u = Math.Abs((x - x0 + 0.5) / bw * 2 - 1), v = Math.Abs((y - y0 + 0.5) / bh * 2 - 1);
                if (Math.Pow(u, 5) + Math.Pow(v, 5) <= 1) { inside++; if (solid) filled++; }
                if (!solid) continue;
                opaque++;
                double b = px[i], g = px[i + 1], r = px[i + 2];
                lum += 0.114 * b + 0.587 * g + 0.299 * r;
                sat += Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            }
        double cover = inside > 0 ? (double)filled / inside : 0, aspect = bw / bh;
        opaque = Math.Max(opaque, 1);

        // 边缘颜色：四条边中点往里一点
        double er = 0, eg = 0, eb = 0;
        int cx = (x0 + x1) / 2, cy = (y0 + y1) / 2, inX = (int)(bw * 0.05), inY = (int)(bh * 0.05);
        foreach (var (x, y) in new[] { (cx, y0 + inY), (cx, y1 - inY), (x0 + inX, cy), (x1 - inX, cy) })
        {
            int i = (y * w + x) * 4;
            eb += px[i] / 4.0; eg += px[i + 1] / 4.0; er += px[i + 2] / 4.0;
        }
        return new(cover > 0.945 && aspect is > 0.92 and < 1.08, cover > 0.78 && aspect is > 0.9 and < 1.1,
                   lum / opaque > 205 && sat / opaque < 28, new Rect(x0, y0, bw, bh), Color.FromRgb((byte)er, (byte)eg, (byte)eb));
    }
}
