using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 把当前界面存成画面，下次开机由先导程序（boot 目录）先摆出来，等我们加载好再换成真的。
/// 每种分辨率各存一份（boot-宽x高.bin）：玩游戏、换显示器会临时改分辨率，只存一份的话，那时的画面会盖掉平时用的，下次开机尺寸对不上就没有画面可摆。
/// 时间、电量、当前应用名这些会过时的不画进去。
/// </summary>
internal static class Snapshot
{
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUT { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUT i);

    static string BootFile(int w, int h) => Path.Combine(Settings.Dir, $"boot-{w}x{h}.bin");   // 和先导程序的 Main 一致
    static bool dirty = true, saving;
    static (int w, int h) lastSize;   // 上一次存的是哪种分辨率
    static DateTime last = DateTime.MinValue;

    /// <summary>界面变了，过一会儿重存。</summary>
    public static void Touch() => dirty = true;

    public static void Start()
    {
        Theme.Changed += Touch;   // 壁纸变化也会触发
        try { File.Delete(Path.Combine(Settings.Dir, "boot.bin")); } catch { }   // 0.2.6 及以前不分分辨率的那一份
        var t = new DispatcherTimer(DispatcherPriority.ContextIdle) { Interval = TimeSpan.FromSeconds(2) };
        t.Tick += (_, _) => { if ((dirty || lastSize != Screen) && !saving && Quiet()) _ = Save(); };
        t.Start();
    }

    static (int w, int h) Screen => (Native.ScreenW, Native.ScreenH);

    /// <summary>画一次要占用界面线程一小会儿，趁用户没在动鼠标键盘时做；动态壁纸一直在变，所以同一种分辨率十分钟最多一次。</summary>
    static bool Quiet()
    {
        var i = new LASTINPUT { Size = 8 };
        GetLastInputInfo(ref i);
        return (uint)Environment.TickCount - i.Time > 3000 && (lastSize != Screen || (DateTime.Now - last).TotalMinutes >= 10);
    }

    public static async Task Save()
    {
        saving = true;
        var size = Screen;
        try
        {
            var layers = new List<(bool top, int x, int y, BitmapSource image)>();
            if (App.Cfg.DesktopBoxes)
            {
                if (App.Desk.Picture() is not { } desk) return;   // 正在拖图标或展开着「更多」，下次再说
                layers.Add((false, desk.x, desk.y, desk.image));
            }
            var bar = App.Bar.Picture();
            if (Math.Abs(bar.PixelWidth - size.w) > 1) return;   // 分辨率刚变，界面还没跟上
            layers.Add((true, 0, 0, bar));
            if (App.Dock.Picture() is { } dock) layers.Add((true, dock.x, dock.y, dock.image));
            dirty = false;
            last = DateTime.Now;
            lastSize = size;
            await Task.Run(() => Write(size.w, size.h, layers));
        }
        catch (Exception ex) { App.Log(ex); dirty = true; last = DateTime.Now; lastSize = size; }   // 十分钟后再试
        finally { saving = false; }
    }

    static void Write(int sw, int sh, List<(bool top, int x, int y, BitmapSource image)> layers)
    {
        string file = BootFile(sw, sh), tmp = file + ".tmp";
        using (var w = new BinaryWriter(File.Create(tmp)))
        {
            w.Write(0x3142444D);   // "MDB1"
            w.Write(sw); w.Write(sh); w.Write(layers.Count);
            foreach (var (top, x, y, image) in layers)
            {
                var px = new byte[image.PixelWidth * image.PixelHeight * 4];
                image.CopyPixels(px, image.PixelWidth * 4, 0);
                var packed = new MemoryStream();
                using (var z = new DeflateStream(packed, CompressionLevel.Fastest, true)) z.Write(px);
                w.Write(top ? 1 : 0); w.Write(x); w.Write(y); w.Write(image.PixelWidth); w.Write(image.PixelHeight);
                w.Write((int)packed.Length);
                w.Write(packed.GetBuffer(), 0, (int)packed.Length);
            }
        }
        File.Move(tmp, file, true);
    }

    /// <summary>按屏幕像素画一个元素（单位是 DIP）。</summary>
    public static BitmapSource Draw(Visual v, double width, double height)
    {
        double s = Native.Scale;
        var bmp = new RenderTargetBitmap((int)Math.Round(width * s), (int)Math.Round(height * s), 96 * s, 96 * s, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>告诉先导程序：真的界面已经画好了，可以撤了。平时没有先导，什么也不会发生。</summary>
    public static void HandOver()
    {
        if (!EventWaitHandle.TryOpenExisting("MacDesk.Ready" + Settings.DebugTag, out var ready)) return;
        ready.Set();
        ready.Dispose();
    }
}
