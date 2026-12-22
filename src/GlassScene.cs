using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDesk;

/// <summary>
/// 玻璃窗口里除了模糊层，还可以放贴图（图标、底板、文字）。
/// 贴图一次性传到显存，之后移动、缩放只是改几个数字，由系统合成器直接画到屏幕上，
/// 不经过 WPF 的渲染流程，所以延迟更低、不会因为重画而掉帧。
/// </summary>
internal sealed unsafe partial class Glass
{
    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(IntPtr adapter, int driver, IntPtr software, uint flags, IntPtr levels, uint nLevels, uint sdk, out IntPtr device, IntPtr level, out IntPtr context);

    static readonly Guid IID_Compositor2 = new("735081dc-5e24-45da-a38f-e32cc349a9a0");
    static readonly Guid IID_CompositorInterop = new("25297D5C-3AD4-4C9C-B5CF-E36A38512330");
    static readonly Guid IID_GraphicsDevice = new("fb22c6e1-80a2-4667-9936-dbeaf6eefe95");
    static readonly Guid IID_SurfaceInterop = new("FD04E6E3-FE0C-4C3C-AB19-A07601A576EE");
    static readonly Guid IID_Surface = new("1527540d-42c7-47a6-a408-668f79a90dfb");
    static readonly Guid IID_Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    static readonly Guid IID_Container = new("02f6bc74-ed20-4773-afe6-d49b4a93db32");
    static readonly Guid IID_Sprite = new("08e05581-1ad1-4f97-9757-402d76e4233b");

    static IntPtr d3d, context, graphics;

    static void EnsureGraphics()
    {
        if (graphics != IntPtr.Zero) return;
        const uint bgra = 0x20, sdk = 7;
        if (D3D11CreateDevice(IntPtr.Zero, 1 /* 硬件 */, IntPtr.Zero, bgra, IntPtr.Zero, 0, sdk, out d3d, IntPtr.Zero, out context) < 0)
            Check(D3D11CreateDevice(IntPtr.Zero, 5 /* WARP 软件渲染 */, IntPtr.Zero, bgra, IntPtr.Zero, 0, sdk, out d3d, IntPtr.Zero, out context));
        IntPtr interop = QI(compositor, IID_CompositorInterop), g = IntPtr.Zero;
        try { g = Create(interop, 5, d3d); graphics = QI(g, IID_GraphicsDevice); }
        finally { Free(ref interop); Free(ref g); }
    }

    /// <summary>显卡驱动重置、独显切换后旧贴图会全部失效。发现后清掉设备并返回 true，由调用方重新上传。</summary>
    public static bool GraphicsLost()
    {
        if (d3d == IntPtr.Zero || ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(d3d, 39 /* GetDeviceRemovedReason */))(d3d) >= 0) return false;
        Free(ref graphics); Free(ref context); Free(ref d3d);
        return true;
    }

    /// <summary>显存里的一张贴图。</summary>
    public sealed class Surface : IDisposable
    {
        internal IntPtr Ptr;
        public readonly int W, H;

        public Surface(BitmapSource src)
        {
            EnsureGraphics();
            BitmapSource bmp = src.Format == PixelFormats.Pbgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
            W = bmp.PixelWidth; H = bmp.PixelHeight;
            var px = new byte[W * H * 4];
            bmp.CopyPixels(px, W * 4, 0);

            IntPtr s = IntPtr.Zero, interop = IntPtr.Zero, tex = IntPtr.Zero;
            try
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, Vector2, int, int, IntPtr*, int>)Slot(graphics, 6))(graphics, new Vector2(W, H), 87 /* BGRA8 */, 1 /* 预乘 */, &s));
                interop = QI(s, IID_SurfaceInterop);
                Guid iid = IID_Texture2D;
                Native.POINT at;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, Native.POINT*, int>)Slot(interop, 3))(interop, IntPtr.Zero, &iid, &tex, &at));
                // 系统会把小贴图拼在大图集里，at 是分给我们的那一块的左上角
                uint* box = stackalloc uint[6] { (uint)at.X, (uint)at.Y, 0, (uint)(at.X + W), (uint)(at.Y + H), 1 };
                fixed (byte* p = px)
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint*, byte*, uint, uint, void>)Slot(context, 48))(context, tex, 0, box, p, (uint)(W * 4), 0);
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(interop, 4))(interop));
                Ptr = QI(s, IID_Surface);
            }
            finally { Free(ref tex); Free(ref interop); Free(ref s); }
        }

        public void Dispose() => Free(ref Ptr);
    }

    /// <summary>场景里的一个贴图元素，坐标和大小都是窗口内的物理像素。</summary>
    public sealed class Sprite
    {
        readonly Glass owner;
        IntPtr sprite, vis;
        Surface? image;

        internal Sprite(Glass g)
        {
            owner = g;
            sprite = Create(compositor, 22);
            vis = QI(sprite, IID_Visual);
            Put(g.children, 9 /* InsertAtTop */, vis);
        }

        /// <param name="insetX">大于 0 时按九宫格拉伸：左右（上下）这么多像素保持原样，只拉伸中间</param>
        public void SetImage(Surface s, float insetX = 0, float insetY = 0)
        {
            if (image == s || vis == IntPtr.Zero) return;
            image = s;
            IntPtr sb = Create(compositor, 24 /* CreateSurfaceBrushWithSurface */, s.Ptr), b = IntPtr.Zero, c2 = IntPtr.Zero, nine = IntPtr.Zero, nb = IntPtr.Zero;
            try
            {
                Put(sb, 11 /* Stretch */, 1 /* Fill */);
                Put(sb, 7 /* BitmapInterpolationMode */, 1 /* Linear */);
                b = QI(sb, IID_Brush);
                if (insetX > 0 || insetY > 0)
                {
                    c2 = QI(compositor, IID_Compositor2);
                    nine = Create(c2, 14);
                    Put(nine, 21 /* Source */, b);
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, float, float, float, float, int>)Slot(nine, 27))(nine, insetX, insetY, insetX, insetY));
                    nb = QI(nine, IID_Brush);
                }
                Put(sprite, 7, nb != IntPtr.Zero ? nb : b);
            }
            finally { Free(ref nb); Free(ref nine); Free(ref c2); Free(ref b); Free(ref sb); }
        }

        public void Place(double x, double y, double w, double h)
        {
            if (vis == IntPtr.Zero) return;
            Put(vis, 21, new Vector3((float)x, (float)y, 0));
            Put(vis, 36, new Vector2((float)Math.Max(0, w), (float)Math.Max(0, h)));
        }

        double opacity = 1;
        public double Opacity
        {
            get => opacity;
            set { if (value == opacity || vis == IntPtr.Zero) return; opacity = value; Put(vis, 23, (float)value); }
        }

        public void ToFront()
        {
            if (vis == IntPtr.Zero) return;
            Put(owner.children, 11 /* Remove */, vis);
            Put(owner.children, 9, vis);
        }

        public void Remove()
        {
            if (vis == IntPtr.Zero) return;
            if (owner.children != IntPtr.Zero) Put(owner.children, 11, vis);
            Free(ref vis); Free(ref sprite);
        }
    }

    public Sprite AddSprite() => new(this);

    /// <summary>整个场景的偏移，用来做滑进滑出。</summary>
    public void SetOffset(double x, double y) { if (rootVisual != IntPtr.Zero) Put(rootVisual, 21, new Vector3((float)x, (float)y, 0)); }

    /// <summary>实时模糊层的显示与否；底下的投影等贴图不受影响。</summary>
    public void ShowBackdrop(bool on) { if (visual != IntPtr.Zero) Put(visual, 23, on ? 1f : 0f); }

    static void Put(IntPtr p, int slot, int v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(p, slot))(p, v));

    /// <summary>把一个 WPF 元素画成位图（物理像素）。</summary>
    public static BitmapSource Snapshot(FrameworkElement e, double w, double h)
    {
        double s = Native.Scale;
        e.Measure(new Size(w, h));
        e.Arrange(new Rect(0, 0, w, h));
        e.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(w * s), (int)Math.Ceiling(h * s), 96 * s, 96 * s, PixelFormats.Pbgra32);
        bmp.Render(e);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>高质量缩放成边长 px 的方图。</summary>
    public static BitmapSource Resize(ImageSource src, int px)
    {
        if (src is BitmapSource same && same.PixelWidth == px && same.PixelHeight == px) return same;
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.HighQuality);
        double k = px / Math.Max(src.Width, src.Height), w = src.Width * k, h = src.Height * k;
        using (var dc = v.RenderOpen()) dc.DrawImage(src, new Rect((px - w) / 2, (px - h) / 2, w, h));
        return (BitmapSource)IconFactory.Bake(v, px);
    }
}
