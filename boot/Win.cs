using System.Runtime.InteropServices;

namespace MacDesk.Boot;

/// <summary>先导用到的透明窗口：不进任务栏、不抢焦点，挡下鼠标点击并记一笔。</summary>
static unsafe class Win
{
    /// <summary>有人点了画面。</summary>
    public static bool Clicked;

    static nint cls;

    [UnmanagedCallersOnly]
    static nint Proc(nint h, uint msg, nint w, nint l)
    {
        switch (msg)
        {
            case 0x21: return 3;   // WM_MOUSEACTIVATE → 不激活
            case 0x201 or 0x204: Clicked = true; return 0;   // 左键、右键按下
            case 0x20: SetCursor(LoadCursorW(0, 32514)); return 1;   // 等待光标
        }
        return DefWindowProcW(h, msg, w, l);
    }

    public static nint Create(bool top, int x, int y, int w, int h)
    {
        if (cls == 0)
            fixed (char* name = "MacDeskBoot\0")
            {
                var wc = new WNDCLASS { Proc = &Proc, Name = (nint)name };
                RegisterClassW(wc);
                cls = 1;
            }
        nint hwnd = CreateWindowExW(0x80000 | 0x80 | 0x08000000 | (top ? 8u : 0), "MacDeskBoot", "MacDesk Boot", 0x80000000, x, y, w, h, 0, 0, 0, 0);
        SetPropW(hwnd, "NonRudeHWND", 1);   // 铺满屏幕也不算全屏应用
        return hwnd;
    }

    /// <summary>建一块从上往下排的 32 位画布。</summary>
    public static nint Canvas(int w, int h, out nint bits)
    {
        nint dc = CreateCompatibleDC(0);
        var bmi = new BITMAPINFOHEADER { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
        SelectObject(dc, CreateDIBSection(dc, bmi, 0, out bits, 0, 0));
        if (bits == 0) throw new OutOfMemoryException();
        return dc;
    }

    public static void Push(nint hwnd, nint dc, int x, int y, int w, int h, byte alpha)
    {
        var at = new POINT { X = x, Y = y };
        var from = new POINT();
        var size = new POINT { X = w, Y = h };
        uint blend = 0x01000000u | (uint)alpha << 16;   // AC_SRC_ALPHA + 整体透明度
        UpdateLayeredWindow(hwnd, 0, at, size, dc, from, 0, blend, 2);
    }

    /// <summary>白字黑底画一遍，取亮度当不透明度。</summary>
    public static (int w, int h, byte[] a) Mask(string text, int px, int weight)
    {
        nint font = CreateFontW(-px, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 4 /* 灰度抗锯齿 */, 0, "Microsoft YaHei UI");
        nint probe = CreateCompatibleDC(0);
        SelectObject(probe, font);
        GetTextExtentPoint32W(probe, text, text.Length, out var size);
        DeleteDC(probe);
        int w = size.X + 2, h = size.Y;
        nint dc = Canvas(w, h, out nint bits);
        SelectObject(dc, font);
        SetTextColor(dc, 0xFFFFFF);
        SetBkMode(dc, 1);
        TextOutW(dc, 0, 0, text, text.Length);
        GdiFlush();
        var a = new byte[w * h];
        for (int i = 0; i < a.Length; i++) a[i] = ((byte*)bits)[i * 4 + 1];
        DeleteDC(dc);
        return (w, h, a);
    }

    public static void Show(nint h) => ShowWindow(h, 8);
    public static void Raise(nint h) => SetWindowPos(h, -1, 0, 0, 0, 0, 0x13);
    public static void Sink(nint h) => SetWindowPos(h, 1, 0, 0, 0, 0, 0x13);
    public static void Destroy(nint h) => DestroyWindow(h);
    /// <summary>真的界面已经在下面了，鼠标直接交给它。</summary>
    public static void LetClicksThrough(nint h) => SetWindowLongPtrW(h, -20, GetWindowLongPtrW(h, -20) | 0x20);

    struct POINT { public int X, Y; }
    struct BITMAPINFOHEADER { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, Used, Important; }
    struct WNDCLASS { public uint Style; public delegate* unmanaged<nint, uint, nint, nint, nint> Proc; public int A, B; public nint Instance, Icon, Cursor, Brush, Menu, Name; }

    [DllImport("user32")] static extern ushort RegisterClassW(in WNDCLASS c);
    [DllImport("user32")] static extern nint DefWindowProcW(nint h, uint m, nint w, nint l);
    [DllImport("user32")] static extern nint LoadCursorW(nint inst, nint id);
    [DllImport("user32")] static extern nint SetCursor(nint c);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint p);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool SetPropW(nint h, string name, nint v);
    [DllImport("user32")] static extern bool UpdateLayeredWindow(nint h, nint screen, in POINT at, in POINT size, nint src, in POINT from, uint key, in uint blend, uint flags);
    [DllImport("user32")] static extern bool ShowWindow(nint h, int cmd);
    [DllImport("user32")] static extern bool DestroyWindow(nint h);
    [DllImport("user32")] static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32")] static extern nint GetWindowLongPtrW(nint h, int i);
    [DllImport("user32")] static extern nint SetWindowLongPtrW(nint h, int i, nint v);
    [DllImport("gdi32")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] static extern nint SelectObject(nint dc, nint o);
    [DllImport("gdi32")] static extern nint CreateDIBSection(nint dc, in BITMAPINFOHEADER bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32", CharSet = CharSet.Unicode)] static extern nint CreateFontW(int h, int w, int esc, int ori, int weight, uint i, uint u, uint st, uint cs, uint op, uint cp, uint q, uint pf, string face);
    [DllImport("gdi32", CharSet = CharSet.Unicode)] static extern bool GetTextExtentPoint32W(nint dc, string s, int n, out POINT size);
    [DllImport("gdi32", CharSet = CharSet.Unicode)] static extern bool TextOutW(nint dc, int x, int y, string s, int n);
    [DllImport("gdi32")] static extern uint SetTextColor(nint dc, uint c);
    [DllImport("gdi32")] static extern int SetBkMode(nint dc, int m);
    [DllImport("gdi32")] static extern bool GdiFlush();
}
