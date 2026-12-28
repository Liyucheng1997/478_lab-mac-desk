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

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid Set; public int Id; }

    /// <summary>只用 GetString；前面的方法按顺序占位。</summary>
    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem2
    {
        void BindToHandler(); void GetParent(); void GetDisplayName(); void GetAttributes(); void Compare();
        void GetPropertyStore(); void GetPropertyStoreWithCreateObject(); void GetPropertyStoreForKeys(); void GetPropertyDescriptionList(); void Update();
        void GetProperty(); void GetCLSID(); void GetFileTime(); void GetInt32();
        [PreserveSig] int GetString(ref PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string? value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHCreateItemFromParsingName")]
    static extern int ShellItem(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem2? item);

    static readonly ConcurrentDictionary<string, BitmapSource?> iconCache = new();
    static readonly ConcurrentDictionary<string, Link> lnkCache = new();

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

    public record Link(string Target, string Args, string IconFile, int IconIndex);

    /// <summary>解析 .lnk：目标、参数、自定义图标（要求 STA 线程）。</summary>
    public static Link ReadLink(string lnk)
    {
        if (lnkCache.TryGetValue(lnk, out var hit)) return hit;
        var link = new Link("", "", "", 0);
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic sc = shell.CreateShortcut(lnk);
            string icon = (string)sc.IconLocation ?? "";
            int comma = icon.LastIndexOf(',');
            int.TryParse(comma >= 0 ? icon[(comma + 1)..] : "0", out int index);
            link = new Link((string)sc.TargetPath ?? "", (string)sc.Arguments ?? "",
                Environment.ExpandEnvironmentVariables(comma >= 0 ? icon[..comma] : icon).Trim('"'), index);
        }
        catch { }
        return lnkCache[lnk] = link;
    }

    public static void ForgetLink(string lnk) => lnkCache.TryRemove(lnk, out _);

    public static string ResolveLnk(string lnk) => ReadLink(lnk).Target;

    /// <summary>
    /// 取条目的图标。快捷方式优先用它自己指定的图标，其次用目标 exe 的，
    /// 不直接取快捷方式本身的图标，避免带上小箭头。
    /// </summary>
    public static BitmapSource? GetEntryIcon(string path)
    {
        var bmp = EntryIcon(path);
        if (bmp != null && !IsBlank(bmp)) return bmp;
        // 开机或软件刚更新时，shell 可能一时取不到图标，却照样返回成功，给的是一张白纸。绕开它，直接从程序文件里取。
        string exe = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ReadLink(path).Target
            : path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase) ? AppTarget(path[AppsFolder.Length..]) : path;
        return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe) && Extract(exe, 0) is { } own ? own : bmp;
    }

    const string AppsFolder = "shell:AppsFolder\\";

    /// <summary>应用清单里的条目指向哪个程序；商店应用没有，返回空。</summary>
    static string AppTarget(string id)
    {
        var iid = typeof(IShellItem2).GUID;
        if (ShellItem(AppsFolder + id, IntPtr.Zero, ref iid, out IShellItem2? item) != 0 || item == null) return "";
        try
        {
            var key = new PropertyKey { Set = new("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), Id = 2 };   // System.Link.TargetParsingPath
            return item.GetString(ref key, out var target) == 0 ? target ?? "" : "";
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    static readonly Lazy<byte[]?> blank = new(() =>
        Extract(Path.Combine(Environment.SystemDirectory, "imageres.dll"), -2) is { PixelWidth: 256, PixelHeight: 256 } b ? Pixels(b) : null);

    static byte[] Pixels(BitmapSource src)
    {
        var px = new byte[src.PixelWidth * src.PixelHeight * 4];
        new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0).CopyPixels(px, src.PixelWidth * 4, 0);
        return px;
    }

    /// <summary>是不是系统的「未知文件」白纸图标，也就是没取到真正的图标。</summary>
    public static bool IsBlank(BitmapSource src)
    {
        if (src.PixelWidth != 256 || src.PixelHeight != 256 || blank.Value is not { } b) return false;
        var a = Pixels(src);
        long diff = 0;
        for (int i = 0; i < a.Length; i++) diff += Math.Abs(a[i] - b[i]);
        return diff < a.Length;   // 平均每个通道相差不到 1
    }

    static BitmapSource? EntryIcon(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return GetIcon(path, 256, false);
        var link = ReadLink(path);
        if (link.IconFile.Length > 0 && File.Exists(link.IconFile) && !link.IconFile.Equals(link.Target, StringComparison.OrdinalIgnoreCase))
        {
            var custom = Extract(link.IconFile, link.IconIndex);
            if (custom != null) return custom;
        }
        if (link.IconIndex != 0 && File.Exists(link.Target) && Extract(link.Target, link.IconIndex) is { } own) return own;
        if (link.Target.Length > 0 && (File.Exists(link.Target) || Directory.Exists(link.Target)) && GetIcon(link.Target, 256, false) is { } bmp) return bmp;
        return GetIcon(path, 256, false);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint PrivateExtractIconsW(string file, int index, int cx, int cy, IntPtr[] icons, uint[]? ids, uint count, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    static BitmapSource? Extract(string file, int index)
    {
        var h = new IntPtr[1];
        if (PrivateExtractIconsW(file, index, 256, 256, h, null, 1, 0) is 0 or uint.MaxValue || h[0] == IntPtr.Zero) return null;
        try
        {
            var bmp = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(h[0], System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        finally { DestroyIcon(h[0]); }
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

    /// <summary>对文件执行一个右键菜单动作，例如 properties（属性）、runas（管理员）。</summary>
    public static void Verb(string path, string verb)
    {
        try
        {
            if (verb == "properties")
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                shell.NameSpace(Path.GetDirectoryName(path)).ParseName(Path.GetFileName(path)).InvokeVerb("properties");
            }
            else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = verb });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 }) { }   // 用户取消了授权
        catch (Exception ex) { App.Log(ex); }
    }

    public static void Reveal(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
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
