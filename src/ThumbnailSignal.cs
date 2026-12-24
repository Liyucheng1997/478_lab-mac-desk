using System.Runtime.InteropServices;

namespace MacDesk;

/// <summary>
/// Chrome、Obsidian、VS Code 这类 Chromium 内核的程序，窗口被完全挡住后会停止绘制，缩略图就是一片空白。
/// 它们只在看到系统任务栏的缩略图窗口（类名 TaskListThumbnailWnd）出现时才恢复绘制，消失后再停。
/// 所以预览打开期间放一个同类名、看不见的 1×1 小窗口，让它们照常画。
/// </summary>
internal static class ThumbnailSignal
{
    const string Class = "TaskListThumbnailWnd";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASS { public uint Style; public IntPtr Proc; public int ClsExtra, WndExtra; public IntPtr Instance, Icon, Cursor, Background; public string? Menu; public string Name; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WNDCLASS c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? name);

    static IntPtr hwnd;

    public static void Set(bool on)
    {
        if (hwnd == IntPtr.Zero)
        {
            if (!on) return;
            IntPtr inst = GetModuleHandleW(null);
            var c = new WNDCLASS { Name = Class, Instance = inst, Proc = NativeLibrary.GetExport(NativeLibrary.Load("user32.dll"), "DefWindowProcW") };
            RegisterClassW(ref c);
            // 分层窗口不设透明度就什么都不显示；再加上点击穿透、不激活、不进任务栏
            hwnd = CreateWindowExW(0x00080000 | 0x20 | 0x08000000 | 0x80, Class, "", 0x80000000 /* WS_POPUP */, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        }
        Native.ShowWindow(hwnd, on ? Native.SW_SHOWNA : Native.SW_HIDE);
    }
}
