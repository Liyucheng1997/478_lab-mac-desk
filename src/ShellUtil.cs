using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDesk;

/// <summary>图标提取、快捷方式解析、进程信息、启动应用。</summary>
internal static class ShellUtil
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(Native.SIZE size, int flags, out IntPtr hbm); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);

    static readonly ConcurrentDictionary<string, BitmapSource?> iconCache = new();
    static readonly Dictionary<string, string> lnkCache = new();

    /// <summary>取任意 shell 路径（exe、文件夹、shell:AppsFolder\…）的高清图标。</summary>
    public static BitmapSource? GetIcon(string path, int size = 256, bool cache = true)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith("macdesk:")) return null;
        string key = path + "|" + size;
        if (cache && iconCache.TryGetValue(key, out var hit)) return hit;
        BitmapSource? bmp = null;
        try { bmp = Load(path, size); } catch { }
        if (cache) iconCache[key] = bmp;
        return bmp;
    }

    static BitmapSource? Load(string path, int size)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) != 0 || factory == null) return null;
        IntPtr hbm = IntPtr.Zero;
        try
        {
            if (factory.GetImage(new Native.SIZE { cx = size, cy = size }, 0x4 /* ICONONLY */, out hbm) != 0 || hbm == IntPtr.Zero) return null;
            Native.GetObjectW(hbm, Marshal.SizeOf<Native.BITMAP>(), out var info);
            int w = info.bmWidth, h = info.bmHeight;
            if (w <= 0 || h <= 0) return null;
            var px = new byte[w * h * 4];
            var bmi = new Native.BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            Native.GetDIBits(dc, hbm, 0, (uint)h, px, ref bmi, 0);
            Native.ReleaseDC(IntPtr.Zero, dc);

            // 老式图标没有 alpha 通道：全 0 时当作不透明。
            bool anyAlpha = false;
            for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha) for (int i = 3; i < px.Length; i += 4) px[i] = 255;

            BitmapSource src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);

            // 只有小尺寸图标的程序，shell 会把小图放在大画布一角；裁掉透明边。
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (px[(y * w + x) * 4 + 3] > 8)
                    {
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
            if (maxX >= 0)
            {
                int side = Math.Max(maxX - minX + 1, maxY - minY + 1);
                if (side < w * 0.6)
                {
                    int cx = Math.Clamp(minX - (side - (maxX - minX + 1)) / 2, 0, w - side);
                    int cy = Math.Clamp(minY - (side - (maxY - minY + 1)) / 2, 0, h - side);
                    src = new CroppedBitmap(src, new System.Windows.Int32Rect(cx, cy, side, side));
                }
            }
            src.Freeze();
            return src;
        }
        finally
        {
            if (hbm != IntPtr.Zero) Native.DeleteObject(hbm);
            Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>解析 .lnk 的目标路径（只在界面线程调用）。</summary>
    public static string ResolveLnk(string lnk)
    {
        if (lnkCache.TryGetValue(lnk, out var t)) return t;
        string target = "";
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            target = (string)shell.CreateShortcut(lnk).TargetPath ?? "";
        }
        catch { }
        return lnkCache[lnk] = target;
    }

    /// <summary>应用条目该用哪个路径取图标（快捷方式用目标 exe，避免带小箭头）。</summary>
    public static string IconPath(AppEntry e)
    {
        if (e.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var t = ResolveLnk(e.Path);
            if (t.Length > 0 && File.Exists(t)) return t;
        }
        return e.Path;
    }

    public static (string exe, string? aumid) ProcessInfo(uint pid)
    {
        string exe = ""; string? aumid = null;
        IntPtr h = Native.OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return (exe, aumid);
        try
        {
            var sb = new StringBuilder(1024); uint n = (uint)sb.Capacity;
            if (Native.QueryFullProcessImageNameW(h, 0, sb, ref n)) exe = sb.ToString();
            var id = new StringBuilder(512); uint len = (uint)id.Capacity;
            if (Native.GetApplicationUserModelId(h, ref len, id) == 0 && id.Length > 0) aumid = id.ToString();
        }
        finally { Native.CloseHandle(h); }
        return (exe, aumid);
    }

    public static void Launch(string path)
    {
        try
        {
            if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public static string ExplorerPath => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
}
