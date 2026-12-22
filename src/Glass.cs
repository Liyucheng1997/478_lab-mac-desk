using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MacDesk;

/// <summary>
/// 实时毛玻璃 + 逐像素透明，全部交给系统合成器（DWM）在显卡上完成。
///
/// WPF 自带的 AllowsTransparency 走的是「分层窗口」：每一帧都要把画面从显存拷回内存再交给系统，
/// 4K 屏上动画必然掉帧。这里改成普通窗口 + DWM 透明背景；模糊则由垫在下面的一个空窗口负责，
/// 里面是 Windows.UI.Composition 的模糊层，圆角大小任意，后面的窗口移动时模糊跟着实时变化。
/// （模糊层会盖住所在窗口自己的内容，所以必须是单独的窗口；它点击穿透，不参与交互。）
///
/// 只用到十来个系统接口，所以直接按虚表调用，不引入 25 MB 的 WinRT 投影程序集。
/// </summary>
internal sealed unsafe partial class Glass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int L, R, T, B; }
    [StructLayout(LayoutKind.Sequential)] struct DispatcherQueueOptions { public int Size, ThreadType, ApartmentType; }

    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("CoreMessaging.dll")] static extern int CreateDispatcherQueueController(DispatcherQueueOptions o, out IntPtr controller);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string s, int len, out IntPtr h);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr h);
    [DllImport("combase.dll")] static extern int RoActivateInstance(IntPtr cls, out IntPtr obj);

    static readonly Guid IID_Compositor3 = new("c9dd8ef0-6eb1-4e3c-a658-675d9c64d4ab");
    static readonly Guid IID_Compositor5 = new("48ea31ad-7fcd-4076-a79c-90cc4b852c9b");
    static readonly Guid IID_Compositor6 = new("7a38b2bd-cec8-4eeb-830f-d8d07aedebc3");
    static readonly Guid IID_Compositor = new("b403ca50-7f8c-4e83-985f-cc45060036d8");
    static readonly Guid IID_DesktopInterop = new("29E691FA-4567-4DCA-B319-D0F207EB6807");
    static readonly Guid IID_Target = new("a1bea8ba-d726-4663-8129-6b5e7927ffa6");
    static readonly Guid IID_Visual = new("117e202d-a859-4c89-873b-c2aa566788e3");
    static readonly Guid IID_Brush = new("ab0d7608-30c0-40e9-b568-b60a6bd1fb46");
    static readonly Guid IID_Geometry = new("e985217c-6a17-4207-abd8-5fd3dd612a9d");
    static readonly Guid IID_Clip = new("1ccd2a52-cfc7-4ace-9983-146bb8eb6a3c");

    static IntPtr compositor, queue;
    static bool failed;

    IntPtr target, visual, geometry;
    IntPtr rootVisual, children;   // 场景根节点和它的子元素列表
    IntPtr host, content;

    Glass() { }

    // ---------- 虚表调用的小工具 ----------

    static void* Slot(IntPtr p, int i) => (*(void***)p)[i];
    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    static IntPtr QI(IntPtr p, Guid iid) { Check(Marshal.QueryInterface(p, in iid, out var r)); return r; }
    static IntPtr Create(IntPtr p, int slot) { IntPtr r; Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(p, slot))(p, &r)); return r; }
    static IntPtr Create(IntPtr p, int slot, IntPtr arg) { IntPtr r; Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(p, slot))(p, arg, &r)); return r; }
    static void Put(IntPtr p, int slot, IntPtr v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(p, slot))(p, v));
    static void Put(IntPtr p, int slot, Vector2 v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Vector2, int>)Slot(p, slot))(p, v));
    static void Put(IntPtr p, int slot, Vector3 v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Vector3, int>)Slot(p, slot))(p, v));
    static void Put(IntPtr p, int slot, float v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Slot(p, slot))(p, v));
    static void Free(ref IntPtr p) { if (p != IntPtr.Zero) Marshal.Release(p); p = IntPtr.Zero; }

    static bool EnsureCompositor()
    {
        if (compositor != IntPtr.Zero) return true;
        if (failed) return false;
        try
        {
            // 合成器要求所在线程有一个 DispatcherQueue
            Check(CreateDispatcherQueueController(new DispatcherQueueOptions { Size = 12, ThreadType = 2, ApartmentType = 0 }, out queue));
            const string cls = "Windows.UI.Composition.Compositor";
            Check(WindowsCreateString(cls, cls.Length, out var hs));
            int hr = RoActivateInstance(hs, out var obj);
            WindowsDeleteString(hs);
            Check(hr);
            compositor = QI(obj, IID_Compositor);
            Marshal.Release(obj);
            return true;
        }
        catch (Exception ex) { failed = true; App.Log(ex); return false; }
    }

    // ---------- 对外 ----------

    /// <summary>让一个普通 WPF 窗口的空白处真正透明（窗口必须没有设 AllowsTransparency）。</summary>
    public static void MakeTransparent(Window w)
    {
        var src = (HwndSource)PresentationSource.FromVisual(w);
        src.CompositionTarget!.BackgroundColor = Colors.Transparent;
        var m = new MARGINS { L = -1, R = -1, T = -1, B = -1 };
        DwmExtendFrameIntoClientArea(src.Handle, ref m);
        int none = 1;   // DWMWCP_DONOTROUND
        DwmSetWindowAttribute(src.Handle, 33, ref none, 4);
        int noBorder = unchecked((int)0xFFFFFFFE);   // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(src.Handle, 34, ref noBorder, 4);
        int noAnim = 1;   // DWMWA_TRANSITIONS_FORCEDISABLED：显示、隐藏的动画由我们自己做
        DwmSetWindowAttribute(src.Handle, 3, ref noAnim, 4);
    }

    /// <summary>系统的「透明效果」开着才有实时模糊；关着时调用方改用模糊过的壁纸。</summary>
    public static bool Available
    {
        get
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if ((k?.GetValue("EnableTransparency") as int? ?? 1) == 0) return false;
            }
            catch { }
            // 节电模式下系统会停掉模糊
            return !(Native.GetSystemPowerStatus(out var p) && p.SystemStatusFlag == 1);
        }
    }

    /// <summary>给内容窗口配一块垫在正下方的模糊玻璃；失败返回 null。</summary>
    public static Glass? TryAttach(IntPtr content)
    {
        if (!EnsureCompositor()) return null;
        var g = new Glass();
        // 直接建一个最朴素的窗口：HwndSource 会抹掉 WS_EX_LAYERED，那样就没法点击穿透了
        const uint exStyle = 0x00200000 /* 不要重定向位图 */ | 0x00080000 | 0x20 /* 分层 + 穿透 */ | 0x08000000 | 0x80 | 0x8;
        IntPtr hwnd = g.host = CreateWindowExW(exStyle, "Static", "MacDesk Glass", 0x80000000 /* WS_POPUP */, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return null;
        SetLayeredWindowAttributes(hwnd, 0, 255, 2);
        g.content = content;
        IntPtr interop = IntPtr.Zero, t = IntPtr.Zero, c3 = IntPtr.Zero, c5 = IntPtr.Zero, c6 = IntPtr.Zero,
               sprite = IntPtr.Zero, backdrop = IntPtr.Zero, brush = IntPtr.Zero, geo = IntPtr.Zero, geoBase = IntPtr.Zero, gclip = IntPtr.Zero, clip = IntPtr.Zero, box = IntPtr.Zero;
        try
        {
            int on = 1;
            Check(DwmSetWindowAttribute(hwnd, 17 /* DWMWA_USE_HOSTBACKDROPBRUSH */, ref on, 4));

            interop = QI(compositor, IID_DesktopInterop);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)Slot(interop, 3))(interop, hwnd, 0, &t));
            g.target = QI(t, IID_Target);

            c3 = QI(compositor, IID_Compositor3);
            c5 = QI(compositor, IID_Compositor5);
            c6 = QI(compositor, IID_Compositor6);
            sprite = Create(compositor, 22);          // CreateSpriteVisual
            backdrop = Create(c3, 6);                 // CreateHostBackdropBrush
            brush = QI(backdrop, IID_Brush);
            Put(sprite, 7, brush);
            geo = Create(c5, 20);                     // CreateRoundedRectangleGeometry
            geoBase = QI(geo, IID_Geometry);
            gclip = Create(c6, 7, geoBase);           // CreateGeometricClip(geometry)
            clip = QI(gclip, IID_Clip);
            g.visual = QI(sprite, IID_Visual);
            Put(g.visual, 15, clip);
            g.geometry = geo; geo = IntPtr.Zero;
            box = Create(compositor, 9);              // CreateContainerVisual
            g.rootVisual = QI(box, IID_Visual);
            g.children = Create(box, 6);              // Children
            Put(g.children, 9, g.visual);
            Put(g.target, 7, g.rootVisual);
            return g;
        }
        catch (Exception ex) { App.Log(ex); g.Dispose(); return null; }
        finally
        {
            Free(ref interop); Free(ref t); Free(ref c3); Free(ref c5); Free(ref c6); Free(ref sprite);
            Free(ref backdrop); Free(ref brush); Free(ref geo); Free(ref geoBase); Free(ref gclip); Free(ref clip); Free(ref box);
        }
    }

    /// <summary>玻璃窗口跟内容窗口对齐（物理像素），并紧贴在它下面。</summary>
    public void Place(int x, int y, int w, int h, bool visible)
    {
        if (host == IntPtr.Zero) return;
        Native.SetWindowPos(host, content, x, y, w, h, Native.SWP_NOACTIVATE | (visible ? 0x40u : 0x80u));
    }

    /// <summary>模糊层的位置和圆角，单位是窗口内的物理像素。</summary>
    public void SetRect(double x, double y, double w, double h, double radius)
    {
        if (visual == IntPtr.Zero) return;
        var size = new Vector2((float)Math.Max(0, w), (float)Math.Max(0, h));
        Put(visual, 21, new Vector3((float)x, (float)y, 0));
        Put(visual, 36, size);
        Put(geometry, 11, size);
        Put(geometry, 7, new Vector2((float)radius));
    }

    public void SetOpacity(double o) { if (rootVisual != IntPtr.Zero) Put(rootVisual, 23, (float)o); }

    public void Dispose() { Free(ref children); Free(ref geometry); Free(ref visual); Free(ref rootVisual); Free(ref target); if (host != IntPtr.Zero) DestroyWindow(host); host = IntPtr.Zero; }
}
