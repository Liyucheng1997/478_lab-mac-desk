using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacDesk;

/// <summary>对 Windows 本身做的改动：隐藏任务栏、壁纸、开机自启。全部可还原。</summary>
internal static class SystemTweaks
{
    static DispatcherTimer? keepHidden;
    /// <summary>用户从菜单栏临时把任务栏叫出来（为了点托盘图标）。</summary>
    public static bool Peeking { get; private set; }

    static IntPtr Tray => Native.FindWindowW("Shell_TrayWnd", null);

    static int GetState()
    {
        var d = new Native.APPBARDATA { cbSize = (uint)Marshal.SizeOf<Native.APPBARDATA>(), hWnd = Tray };
        return (int)Native.SHAppBarMessage(Native.ABM_GETSTATE, ref d);
    }

    static void SetState(int state)
    {
        var d = new Native.APPBARDATA { cbSize = (uint)Marshal.SizeOf<Native.APPBARDATA>(), hWnd = Tray, lParam = new IntPtr(state) };
        Native.SHAppBarMessage(Native.ABM_SETSTATE, ref d);
    }

    public static void HideTaskbar()
    {
        var cfg = App.Cfg;
        // 先把原状态落盘，再动手：即使之后崩溃，--restore 也能恢复。
        if (cfg.TaskbarOrigState == null) { cfg.TaskbarOrigState = GetState(); cfg.Save(); }
        Peeking = false;
        SetState(1 /* ABS_AUTOHIDE：让出工作区 */);
        Native.ShowWindow(Tray, Native.SW_HIDE);
        if (keepHidden == null)
        {
            // 资源管理器偶尔会把任务栏重新显示出来（比如它自己重启后）。
            keepHidden = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            keepHidden.Tick += (_, _) =>
            {
                if (Peeking || App.Cfg.TaskbarOrigState == null) return;
                IntPtr tray = Tray;
                if (tray != IntPtr.Zero && Native.IsWindowVisible(tray)) { SetState(1); Native.ShowWindow(tray, Native.SW_HIDE); }
            };
        }
        keepHidden.Start();
    }

    public static void RestoreTaskbar()
    {
        keepHidden?.Stop();
        Peeking = false;
        var cfg = App.Cfg;
        if (cfg.TaskbarOrigState is int state)
        {
            SetState(state);
            cfg.TaskbarOrigState = null;
            cfg.Save();
        }
        Native.ShowWindow(Tray, Native.SW_SHOWNA);
    }

    /// <summary>临时显示 / 再次隐藏 Windows 任务栏。</summary>
    public static void TogglePeek()
    {
        if (App.Cfg.TaskbarOrigState == null) return;
        if (Peeking) { HideTaskbar(); return; }
        Peeking = true;
        SetState(0);
        Native.ShowWindow(Tray, Native.SW_SHOWNA);
    }

    // ---------- 桌面图标 ----------

    /// <summary>桌面图标所在的顶层窗口（Progman，或某个 WorkerW）和图标列表本身。</summary>
    public static (IntPtr host, IntPtr icons) FindDesktop()
    {
        IntPtr host = Native.FindWindowW("Progman", null), view = Native.FindWindowExW(host, IntPtr.Zero, "SHELLDLL_DefView", null);
        for (IntPtr w = IntPtr.Zero; view == IntPtr.Zero && (w = Native.FindWindowExW(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero;)
        {
            view = Native.FindWindowExW(w, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (view != IntPtr.Zero) host = w;
        }
        return (host, view == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowExW(view, IntPtr.Zero, "SysListView32", null));
    }

    /// <summary>只是把系统的图标列表藏起来，图标位置和「显示桌面图标」设置都不动，随时能还原。</summary>
    public static void ShowDesktopIcons(bool show)
    {
        IntPtr icons = FindDesktop().icons;
        if (icons == IntPtr.Zero) return;
        if (show)
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            if ((k?.GetValue("HideIcons") as int? ?? 0) == 1) return;   // 用户自己在 Windows 里关掉了桌面图标
        }
        if (Native.IsWindowVisible(icons) != show) Native.ShowWindow(icons, show ? Native.SW_SHOWNA : Native.SW_HIDE);
    }

    // ---------- 壁纸 ----------

    public static void ApplyWallpaper(bool on)
    {
        var cfg = App.Cfg;
        try
        {
            if (on)
            {
                if (cfg.OriginalWallpaper == null)
                {
                    var sb = new StringBuilder(520);
                    Native.SystemParametersInfoW(0x73 /* SPI_GETDESKWALLPAPER */, (uint)sb.Capacity, sb, 0);
                    cfg.OriginalWallpaper = sb.ToString();
                    cfg.Save();
                }
                string file = Path.Combine(Settings.Dir, "wallpaper.png");
                Directory.CreateDirectory(Settings.Dir);
                RenderWallpaper(file, Native.ScreenW, Native.ScreenH);
                Native.SystemParametersInfoW(0x14 /* SPI_SETDESKWALLPAPER */, 0, file, 3);
            }
            else if (cfg.OriginalWallpaper != null)
            {
                Native.SystemParametersInfoW(0x14, 0, cfg.OriginalWallpaper, 3);
                cfg.OriginalWallpaper = null;
                cfg.Save();
            }
        }
        catch (Exception ex) { App.Log(ex); }
        Wallpaper.ReloadSoon();
    }

    /// <summary>程序生成的一张抽象渐变壁纸（深蓝到暖橙的流动色带）。</summary>
    static void RenderWallpaper(string file, int w, int h)
    {
        static Color C(string s) => (Color)ColorConverter.ConvertFromString(s);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            bg.GradientStops.Add(new GradientStop(C("#0A1A4A"), 0));
            bg.GradientStops.Add(new GradientStop(C("#2B2F8F"), 0.35));
            bg.GradientStops.Add(new GradientStop(C("#8E3F9E"), 0.62));
            bg.GradientStops.Add(new GradientStop(C("#E8617A"), 0.82));
            bg.GradientStops.Add(new GradientStop(C("#F7A860"), 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

            void Blob(double cx, double cy, double rx, double ry, string color, double angle)
            {
                var c = C(color);
                var brush = new RadialGradientBrush(c, Color.FromArgb(0, c.R, c.G, c.B));
                dc.PushTransform(new RotateTransform(angle, cx * w, cy * h));
                dc.DrawEllipse(brush, null, new Point(cx * w, cy * h), rx * w, ry * h);
                dc.Pop();
            }
            Blob(0.18, 0.95, 0.75, 0.42, "#D01C8FFF", -18);
            Blob(0.55, 1.05, 0.70, 0.40, "#C05B3FD9", -12);
            Blob(0.95, 0.80, 0.60, 0.45, "#B0FF7A59", -25);
            Blob(0.80, 0.10, 0.55, 0.35, "#902C6BFF", 15);
            Blob(0.10, 0.20, 0.50, 0.35, "#8010164A", 0);
            Blob(0.45, 0.62, 0.55, 0.16, "#70FFC2E8", -16);
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    // ---------- 开机自启 ----------

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool AutoStart
    {
        get { try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("MacDesk") != null; } catch { return false; } }
        set
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value) k.SetValue("MacDesk", "\"" + Environment.ProcessPath + "\"");
                else k.DeleteValue("MacDesk", false);
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }
}
