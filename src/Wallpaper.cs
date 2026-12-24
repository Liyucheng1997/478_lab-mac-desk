using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacDesk;

/// <summary>
/// 当前壁纸的「毛玻璃版」：缩小、模糊、稍微提高饱和度。
/// 菜单栏、桌面分组、启动台后面永远只有壁纸，用这张静态小图当玻璃底，显卡几乎零开销。
/// </summary>
internal static class Wallpaper
{
    const int W = 480;

    public static BitmapSource Blur { get; private set; } = Solid(0x70, 0x78, 0x84);
    /// <summary>整张壁纸 / 顶部菜单栏那一条 / 底部程序坞那一条的平均亮度（0–1），用来决定文字用黑还是白。</summary>
    public static double Luma { get; private set; } = 0.5;
    public static double TopLuma { get; private set; } = 0.5;
    public static double BottomLuma { get; private set; } = 0.5;
    public static event Action? Changed;

    static string stamp = "";
    static DispatcherTimer? debounce;

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitor, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitor);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint index);
        uint GetMonitorDevicePathCount();
        Native.RECT GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitor);
    }

    /// <summary>主显示器正在用的壁纸文件。多屏时每块屏幕的壁纸可以不同，不能直接用系统缓存的那一张。</summary>
    static string FindFile()
    {
        // 这个接口由资源管理器提供，刚登录它还没起来时去调用会卡住；先用系统转存的那张顶上，稍后会重读
        if (Native.FindWindowW("Progman", null) != IntPtr.Zero) try
        {
            var dw = (IDesktopWallpaper)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD"))!)!;
            try
            {
                uint n = dw.GetMonitorDevicePathCount();
                for (uint i = 0; i < n; i++)
                {
                    string id = dw.GetMonitorDevicePathAt(i);
                    Native.RECT r;
                    try { r = dw.GetMonitorRECT(id); } catch { continue; }   // 已拔掉的显示器
                    if (r.Left != 0 || r.Top != 0 || r.Right <= 0) continue;
                    string file = dw.GetWallpaper(id);
                    if (File.Exists(file)) return file;
                }
            }
            finally { Marshal.ReleaseComObject(dw); }
        }
        catch (Exception ex) { App.Log(ex); }
        if (File.Exists(TranscodedFile)) return TranscodedFile;
        var sb = new StringBuilder(520);
        Native.SystemParametersInfoW(0x73, (uint)sb.Capacity, sb, 0);
        return sb.ToString();
    }

    static string TranscodedFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");

    record Result(string Stamp, BitmapSource Blur, byte[] Pixels, double Luma, double TopLuma, double BottomLuma);
    static byte[] current = [];

    public static void Init()
    {
        Use(Compute());
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General) Application.Current?.Dispatcher.BeginInvoke(ReloadSoon);
        };
        // Windows 聚焦换图时不一定有通知，动态壁纸更是一直在变，所以隔一会儿看一眼
        var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        poll.Tick += (_, _) => Reload();
        poll.Start();
    }

    /// <summary>系统转存新壁纸需要一点时间，等安静下来再读。</summary>
    public static void ReloadSoon()
    {
        if (debounce == null)
        {
            debounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
            debounce.Tick += (_, _) => { debounce.Stop(); Reload(); };
        }
        debounce.Stop();
        debounce.Start();
    }

    static bool busy;

    /// <summary>在后台线程重算；画面确实变了才通知界面，动态壁纸的细微变化不理会。</summary>
    static async void Reload()
    {
        if (busy) return;
        busy = true;
        try
        {
            string known = stamp;
            var r = await Task.Run(() => LiveWindow() == IntPtr.Zero && FileStamp(FindFile()) == known ? null : Compute());
            if (r == null || Difference(r.Pixels, current) < 5) return;
            Use(r);
            Changed?.Invoke();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { busy = false; }
    }

    static void Use(Result r) { stamp = r.Stamp; Blur = r.Blur; current = r.Pixels; Luma = r.Luma; TopLuma = r.TopLuma; BottomLuma = r.BottomLuma; }

    static double Difference(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 255;
        long sum = 0; int n = 0;
        for (int i = 0; i < a.Length; i += 37) { sum += Math.Abs(a[i] - b[i]); n++; }
        return (double)sum / n;
    }

    static string FileStamp(string file) { try { return file + File.GetLastWriteTimeUtc(file).Ticks; } catch { return ""; } }

    // ---------- 动态壁纸（Wallpaper Engine、Lively 等） ----------

    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Native.EnumWindowsProc proc, IntPtr l);

    /// <summary>动态壁纸软件会把自己的窗口塞进系统桌面窗口里：找其中盖住主屏、又不属于资源管理器的那个。</summary>
    static IntPtr LiveWindow()
    {
        IntPtr found = IntPtr.Zero, progman = Native.FindWindowW("Progman", null);
        if (progman == IntPtr.Zero) return IntPtr.Zero;   // 桌面还没建好
        Native.GetWindowThreadProcessId(progman, out uint shell);
        bool Look(IntPtr h, IntPtr _)
        {
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (pid == shell || !Native.IsWindowVisible(h) || !Native.GetWindowRect(h, out var r)) return true;
            if (r.Left > 0 || r.Top > 0 || r.Right < Native.ScreenW || r.Bottom < Native.ScreenH) return true;
            found = h;
            return false;
        }
        EnumChildWindows(progman, Look, IntPtr.Zero);
        for (IntPtr w = IntPtr.Zero; found == IntPtr.Zero && (w = Native.FindWindowExW(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero;) EnumChildWindows(w, Look, IntPtr.Zero);
        return found;
    }

    /// <summary>截一帧动态壁纸，缩小到够用的尺寸；截到黑屏（对方暂停渲染）时返回 null。</summary>
    static BitmapSource? CaptureLive(int w, int h)
    {
        IntPtr hwnd = LiveWindow();
        if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var r)) return null;
        int fw = r.Right - r.Left, fh = r.Bottom - r.Top;
        IntPtr screen = Native.GetDC(IntPtr.Zero), full = CreateCompatibleDC(screen), small = CreateCompatibleDC(screen);
        IntPtr fullBmp = CreateCompatibleBitmap(screen, fw, fh), smallBmp = CreateCompatibleBitmap(screen, w, h);
        IntPtr oldFull = SelectObject(full, fullBmp), oldSmall = SelectObject(small, smallBmp);
        try
        {
            if (!PrintWindow(hwnd, full, 2 /* PW_RENDERFULLCONTENT */)) return null;
            SetStretchBltMode(small, 4 /* HALFTONE */);
            StretchBlt(small, 0, 0, w, h, full, -r.Left, -r.Top, Native.ScreenW, Native.ScreenH, 0x00CC0020 /* SRCCOPY */);
            SelectObject(small, oldSmall);
            var px = new byte[w * h * 4];
            var bmi = new Native.BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            Native.GetDIBits(small, smallBmp, 0, (uint)h, px, ref bmi, 0);
            bool black = true;
            for (int i = 0; i < px.Length && black; i += 4) if (px[i] + px[i + 1] + px[i + 2] > 36) black = false;
            return black ? null : BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, w * 4);
        }
        finally
        {
            SelectObject(full, oldFull);
            Native.DeleteObject(fullBmp); Native.DeleteObject(smallBmp);
            DeleteDC(full); DeleteDC(small);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>截取正对屏幕某个位置的那一块玻璃（单位：DIP）。</summary>
    public static ImageBrush Slice(double x, double y, double w, double h)
    {
        var b = new ImageBrush(Blur) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
        Aim(b, x, y, w, h);
        return b;
    }

    public static void Aim(ImageBrush b, double x, double y, double w, double h)
    {
        double sw = Native.ScreenW / Native.Scale, sh = Native.ScreenH / Native.Scale;
        b.Viewbox = new Rect(x / sw, y / sh, Math.Max(w, 1) / sw, Math.Max(h, 1) / sh);
    }

    static Result Compute()
    {
        string mark = "";
        try
        {
            int h = Math.Max(1, W * Native.ScreenH / Native.ScreenW);
            if (CaptureLive(W, h) is not { } source)
            {
                string file = FindFile();
                mark = FileStamp(file);
                source = LoadFile(file, h);
            }
            var small = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
            int pw = small.PixelWidth, ph = small.PixelHeight;
            var px = new byte[pw * ph * 4];
            small.CopyPixels(px, pw * 4, 0);

            for (int pass = 0; pass < 3; pass++) { BoxBlur(px, pw, ph, 13, true); BoxBlur(px, pw, ph, 13, false); }

            double sum = 0, top = 0, bottom = 0;
            int topRows = Math.Max(1, (int)(ph * 0.03)), dockRows = Math.Max(1, (int)(ph * 0.07));
            for (int y = 0, i = 0; y < ph; y++)
                for (int x = 0; x < pw; x++, i += 4)
                {
                    double b = px[i], g = px[i + 1], r = px[i + 2], l = 0.114 * b + 0.587 * g + 0.299 * r;
                    sum += l;
                    if (y < topRows) top += l;
                    if (y >= ph - dockRows) bottom += l;
                    const double sat = 1.4;   // 模糊会让颜色发灰，补一点饱和度才有「透亮」的感觉
                    px[i] = Clamp(l + (b - l) * sat); px[i + 1] = Clamp(l + (g - l) * sat); px[i + 2] = Clamp(l + (r - l) * sat);
                    px[i + 3] = 255;
                }
            var bmp = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Bgr32, null, px, pw * 4);
            bmp.Freeze();
            return new Result(mark, bmp, px, sum / (pw * ph) / 255, top / (pw * topRows) / 255, bottom / (pw * dockRows) / 255);
        }
        catch (Exception ex)
        {
            App.Log(ex);   // 纯色桌面等取不到壁纸的情况
            return new Result(mark, Solid(0x70, 0x78, 0x84), [], 0.46, 0.46, 0.46);
        }
    }

    /// <summary>读静态壁纸，和系统的「填充」方式一致：按屏幕比例居中裁切，再缩小。</summary>
    static BitmapSource LoadFile(string file, int h)
    {
        var img = new BitmapImage();
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 960;
            img.StreamSource = fs;
            img.EndInit();
        }
        double k = Math.Max((double)W / img.PixelWidth, (double)h / img.PixelHeight);
        int cw = Math.Min(img.PixelWidth, (int)Math.Round(W / k)), ch = Math.Min(img.PixelHeight, (int)Math.Round(h / k));
        var crop = new CroppedBitmap(img, new Int32Rect((img.PixelWidth - cw) / 2, (img.PixelHeight - ch) / 2, cw, ch));
        return new TransformedBitmap(crop, new ScaleTransform((double)W / cw, (double)h / ch));
    }

    static byte Clamp(double v) => (byte)Math.Clamp(v, 0, 255);

    static BitmapSource Solid(byte r, byte g, byte b)
    {
        var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[] { b, g, r, 255 }, 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>滑动窗口方框模糊，叠三遍就很接近高斯模糊；边缘用最外圈像素延伸。</summary>
    static void BoxBlur(byte[] px, int w, int h, int r, bool horizontal)
    {
        int lines = horizontal ? h : w, len = horizontal ? w : h, step = horizontal ? 4 : w * 4, lineStep = horizontal ? w * 4 : 4;
        var buf = new byte[len];
        for (int line = 0; line < lines; line++)
            for (int c = 0; c < 3; c++)
            {
                int o = line * lineStep + c;
                for (int i = 0; i < len; i++) buf[i] = px[o + i * step];
                int acc = 0;
                for (int i = -r; i <= r; i++) acc += buf[Math.Clamp(i, 0, len - 1)];
                for (int i = 0; i < len; i++)
                {
                    px[o + i * step] = (byte)(acc / (2 * r + 1));
                    acc += buf[Math.Min(i + r + 1, len - 1)] - buf[Math.Max(i - r, 0)];
                }
            }
    }
}
