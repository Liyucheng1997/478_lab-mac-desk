using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 把当前界面存成画面（boot.bin），下次开机由先导程序（boot 目录）先摆出来，等我们加载好再换成真的。
/// 时间、电量、当前应用名这些会过时的不画进去。
/// </summary>
internal static class Snapshot
{
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUT { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUT i);

    static string BootFile => Path.Combine(Settings.Dir, "boot.bin");
    static bool dirty = true, saving;
    static DateTime last = DateTime.MinValue;

    /// <summary>界面变了，过一会儿重存。</summary>
    public static void Touch() => dirty = true;

    public static void Start()
    {
        Theme.Changed += Touch;   // 壁纸变化也会触发
        var t = new DispatcherTimer(DispatcherPriority.ContextIdle) { Interval = TimeSpan.FromSeconds(2) };
        t.Tick += (_, _) => { if (dirty && !saving && Quiet()) _ = Save(); };
        t.Start();
    }

    /// <summary>画一次要占用界面线程一小会儿，趁用户没在动鼠标键盘时做；动态壁纸一直在变，所以十分钟最多一次。</summary>
    static bool Quiet()
    {
        var i = new LASTINPUT { Size = 8 };
        GetLastInputInfo(ref i);
        return (uint)Environment.TickCount - i.Time > 3000 && (DateTime.Now - last).TotalMinutes >= 10;
    }

    public static async Task Save()
    {
        saving = true;
        try
        {
            var layers = new List<(bool top, int x, int y, BitmapSource image)>();
            if (App.Cfg.DesktopBoxes)
            {
                if (App.Desk.Picture() is not { } desk) return;   // 正在拖图标或展开着「更多」，下次再说
                layers.Add((false, desk.x, desk.y, desk.image));
            }
            layers.Add((true, 0, 0, App.Bar.Picture()));
            if (App.Dock.Picture() is { } dock) layers.Add((true, dock.x, dock.y, dock.image));
            dirty = false;
            last = DateTime.Now;
            int sw = Native.ScreenW, sh = Native.ScreenH;
            await Task.Run(() => Write(sw, sh, layers));
        }
        catch (Exception ex) { App.Log(ex); last = DateTime.Now; }
        finally { saving = false; }
    }

    static void Write(int sw, int sh, List<(bool top, int x, int y, BitmapSource image)> layers)
    {
        string tmp = BootFile + ".tmp";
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
        File.Move(tmp, BootFile, true);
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
