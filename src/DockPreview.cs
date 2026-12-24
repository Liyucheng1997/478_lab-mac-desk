using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>能弹出窗口预览的程序坞图标。</summary>
internal interface IPreviewTarget
{
    /// <summary>这个应用的窗口，按出现的先后排，顺序不随切换变化。</summary>
    List<IntPtr> Windows { get; }
    /// <summary>直接点图标会切换到的窗口。</summary>
    IntPtr Next { get; }
    /// <summary>预览面板底边中点的屏幕位置（DIP）。</summary>
    Point Foot { get; }
    string IconPath { get; }
}

/// <summary>
/// 鼠标停在程序坞图标上时，在图标上方列出这个应用打开的窗口：实时缩略图 + 标题，点哪个就切到哪个。
/// 缩略图由系统合成器直接画（DWM thumbnail），不截图，窗口被挡住也能看到真实内容。
/// </summary>
internal sealed class DockPreview
{
    const double OpenDelay = 0.3, SwitchDelay = 0.13, CloseDelay = 0.3, CorridorDelay = 0.7;

    readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    IPreviewTarget? want, current;
    PreviewWindow? window;
    double since, lastOver;
    bool elsewhere;

    public bool IsOpen => window != null;

    public DockPreview() => timer.Tick += (_, _) => Tick();

    /// <summary>程序坞报告鼠标指着谁。</summary>
    /// <param name="onOther">鼠标在程序坞里，但指着没有窗口的图标</param>
    public void Point(IPreviewTarget? target, bool onOther)
    {
        elsewhere = onOther;
        if (target != want) { want = target; since = clock.Elapsed.TotalSeconds; }
        if ((want != null || window != null) && !timer.IsEnabled) timer.Start();
    }

    public void Close()
    {
        want = current = null;
        timer.Stop();
        if (window == null) return;
        window.Dismiss(true);
        window = null;
        ThumbnailSignal.Set(false);
    }

    void Open(IPreviewTarget target)
    {
        var old = window;
        current = target;
        ThumbnailSignal.Set(true);
        window = new PreviewWindow(target, Close);
        window.Open(old == null);
        old?.Dismiss(false);
        lastOver = clock.Elapsed.TotalSeconds;
    }

    void Tick()
    {
        double now = clock.Elapsed.TotalSeconds;
        if (window == null || current == null)
        {
            if (want == null) timer.Stop();
            else if (now - since >= OpenDelay) Open(want);
            return;
        }
        if (current.Windows.Count == 0) { Close(); return; }

        var (over, corridor) = window.HitTest();
        if (over || want == current) lastOver = now;
        else if (want != null) { if (now - since >= SwitchDelay) { Open(want); return; } }
        else if (now - lastOver >= (elsewhere ? SwitchDelay : corridor ? CorridorDelay : CloseDelay)) { Close(); return; }

        if (!window.Matches(current.Windows)) Open(current);   // 窗口开了或关了，重排
        else window.Refresh();
    }

    // ---------- 面板 ----------

    sealed class PreviewWindow : GlassPopup
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct ThumbProps { public uint Flags; public Native.RECT Dest, Source; public byte Opacity; public int Visible, ClientOnly; }

        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref ThumbProps p);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out Native.SIZE size);

        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPLACEMENT { public int Length, Flags, ShowCmd; public Native.POINT Min, Max; public Native.RECT Normal; }
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);

        class Card
        {
            public IntPtr Hwnd, Thumb;
            public Border Frame = null!, Box = null!;
            public TextBlock Title = null!;
            public Border CloseButton = null!;
            public bool Hover;
        }

        readonly IPreviewTarget target;
        readonly Action close;
        readonly List<Card> cards = new();
        readonly List<IntPtr> shown;
        double fade = 1;

        public PreviewWindow(IPreviewTarget target, Action close) : base("MacDesk 窗口预览", 14)
        {
            this.target = target;
            this.close = close;
            shown = target.Windows.ToList();

            // 窗口多的时候先换行，两行还放不下就把缩略图缩小
            double maxW = Native.ScreenW / Native.Scale - 60, h = 132;
            List<List<IntPtr>> rows;
            while ((rows = Split(shown, h, maxW)).Count > 2 && h > 60) h -= 12;

            var panel = new StackPanel { Margin = new Thickness(6) };
            foreach (var row in rows.Take(4))
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                foreach (var w in row) line.Children.Add(MakeCard(w, h));
                panel.Children.Add(line);
            }
            SetBody(panel);
            MoveTo(target.Foot.X - (Width - Pad * 2) / 2, target.Foot.Y - (Height - Pad * 2));
            Refresh();

            var path = target.IconPath;
            IconFactory.Get(path, IconFactory.Fit(44), true, icon =>
            {
                foreach (var c in cards) c.Box.Child = new Image { Source = icon, Width = 44, Height = 44 };
            });
            Loaded += (_, _) => AttachThumbs();
            Closed += (_, _) => { foreach (var c in cards) if (c.Thumb != IntPtr.Zero) { DwmUnregisterThumbnail(c.Thumb); c.Thumb = IntPtr.Zero; } };
        }

        public void Open(bool fading) { if (fading) ShowFading(); else Show(); }

        public bool Matches(List<IntPtr> wins) => shown.SequenceEqual(wins);

        // ---------- 布局 ----------

        const double CardPad = 7;

        /// <summary>缩略图宽度跟着窗口的长宽比走，太窄或太宽的收一收。</summary>
        static double ThumbWidth(IntPtr w, double h)
        {
            var p = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            Native.RECT r;
            if (Native.IsIconic(w) && GetWindowPlacement(w, ref p))
                r = (p.Flags & 2) != 0 /* 还原后是最大化 */ ? new Native.RECT { Right = Native.ScreenW, Bottom = Native.ScreenH } : p.Normal;
            else Native.GetWindowRect(w, out r);
            double ratio = r.Bottom > r.Top ? (double)(r.Right - r.Left) / (r.Bottom - r.Top) : 1.6;
            return Math.Round(h * Math.Clamp(ratio, 1.15, 1.8));
        }

        static List<List<IntPtr>> Split(List<IntPtr> wins, double h, double maxW)
        {
            var rows = new List<List<IntPtr>>();
            double x = double.MaxValue;
            foreach (var w in wins)
            {
                double cw = ThumbWidth(w, h) + CardPad * 2 + 4;
                if (x + cw > maxW) { rows.Add(new()); x = 0; }
                rows[^1].Add(w);
                x += cw;
            }
            return rows;
        }

        Border MakeCard(IntPtr w, double h)
        {
            var c = new Card { Hwnd = w };
            c.Title = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 1) };
            c.Title.SetResourceReference(TextBlock.ForegroundProperty, "MenuFg");

            var cross = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,0 L7,7 M7,0 L0,7"), StrokeThickness = 1.3, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            cross.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MenuFg");
            var x = c.CloseButton = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Brushes.Transparent, Child = cross, Opacity = 0 };
            x.MouseEnter += (_, _) => x.SetResourceReference(Border.BackgroundProperty, "MenuSep");
            x.MouseLeave += (_, _) => x.Background = Brushes.Transparent;
            x.MouseLeftButtonUp += (_, e) => { e.Handled = true; Native.PostMessageW(w, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); };

            var head = new DockPanel { Height = 20, Margin = new Thickness(0, 0, 0, 5), LastChildFill = true };
            DockPanel.SetDock(x, Dock.Right);
            head.Children.Add(x);
            head.Children.Add(c.Title);

            double tw = ThumbWidth(w, h);
            c.Box = new Border { Width = tw, Height = h, CornerRadius = new CornerRadius(4) };
            c.Box.SetResourceReference(Border.BackgroundProperty, "MenuSep");
            var stack = new StackPanel { Width = tw, Children = { head, c.Box } };
            c.Frame = new Border { CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(2), Padding = new Thickness(CardPad - 2), Margin = new Thickness(2), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Child = stack };
            c.Frame.MouseEnter += (_, _) => { c.Hover = true; x.Opacity = 1; Paint(c); };
            c.Frame.MouseLeave += (_, _) => { c.Hover = false; x.Opacity = 0; Paint(c); };
            c.Frame.MouseLeftButtonUp += (_, _) => { close(); Native.ActivateWindow(w); };
            cards.Add(c);
            return c.Frame;
        }

        void Paint(Card c)
        {
            if (c.Hover) c.Frame.SetResourceReference(Border.BackgroundProperty, "MenuSep"); else c.Frame.Background = Brushes.Transparent;
            // 蓝框：直接点图标会打开的就是这一个
            if (cards.Count > 1 && target.Next == c.Hwnd) c.Frame.SetResourceReference(Border.BorderBrushProperty, "Accent"); else c.Frame.BorderBrush = Brushes.Transparent;
        }

        /// <summary>标题和蓝框跟着窗口的实际状态走。</summary>
        public void Refresh()
        {
            foreach (var c in cards)
            {
                string t = Native.WindowText(c.Hwnd);
                if (t.Length > 0 && c.Title.Text != t) c.Title.Text = t;
                Paint(c);
            }
        }

        // ---------- 缩略图 ----------

        void AttachThumbs()
        {
            IntPtr me = new WindowInteropHelper(this).Handle;
            foreach (var c in cards)
                if (DwmRegisterThumbnail(me, c.Hwnd, out var t) == 0) { c.Thumb = t; UpdateThumb(c); }
        }

        void UpdateThumb(Card c)
        {
            if (c.Thumb == IntPtr.Zero || DwmQueryThumbnailSourceSize(c.Thumb, out var src) != 0 || src.cx <= 0 || src.cy <= 0) return;
            double s = Native.Scale, bw = c.Box.ActualWidth * s, bh = c.Box.ActualHeight * s, k = Math.Min(Math.Min(bw / src.cx, bh / src.cy), 1);
            var o = c.Box.TransformToAncestor(this).Transform(new Point(0, 0));
            double w = src.cx * k, h = src.cy * k, x = o.X * s + (bw - w) / 2, y = o.Y * s + (bh - h) / 2;
            var p = new ThumbProps
            {
                Flags = 1 | 4 | 8,   // 位置、不透明度、可见
                Dest = new Native.RECT { Left = (int)Math.Round(x), Top = (int)Math.Round(y), Right = (int)Math.Round(x + w), Bottom = (int)Math.Round(y + h) },
                Opacity = (byte)Math.Round(fade * 255),
                Visible = 1,
            };
            DwmUpdateThumbnailProperties(c.Thumb, ref p);
        }

        protected override void ApplyFade(double v)
        {
            base.ApplyFade(v);
            fade = v;
            foreach (var c in cards) UpdateThumb(c);
        }

        // ---------- 鼠标 ----------

        /// <summary>鼠标是否在面板上；或者在面板和图标之间的空隙里（正从图标移过来）。</summary>
        public (bool over, bool corridor) HitTest()
        {
            Native.GetCursorPos(out var p);
            double s = Native.Scale, x = p.X / s - Left - Pad, y = p.Y / s - Top - Pad, w = Width - Pad * 2, h = Height - Pad * 2;
            if (x < 0 || x >= w || y < 0) return (false, false);
            return (y < h, y >= h);
        }
    }
}
