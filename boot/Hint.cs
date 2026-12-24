using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MacDesk.Boot;

/// <summary>
/// 程序坞上方的等待提示：进度圈里是剩余秒数，旁边两行字。有人提前点了就左右晃一下。
/// 这个阶段不能加载大的图形库，所以圆角、圆环都按「点到形状边缘的距离」逐像素算，文字用 GDI 画出灰度再合成。
/// </summary>
sealed unsafe class Hint
{
    const double W = 234, H = 62, M = 22;   // 胶囊大小和四周留给投影的空间（DIP）

    readonly double s;
    readonly int w, h, x, y;
    readonly nint hwnd, dc, bits;
    readonly double estimate;
    readonly Dictionary<(string, int, int), (int w, int h, byte[] a)> texts = new();
    long nudged = -1;

    /// <param name="bottom">胶囊底边在屏幕上的位置（物理像素）</param>
    /// <param name="estimate">预计总共要等多少毫秒（从先导启动算起）</param>
    public Hint(int screenW, int bottom, double scale, double estimate)
    {
        s = scale;
        this.estimate = estimate;
        w = (int)Math.Round((W + M * 2) * s); h = (int)Math.Round((H + M * 2) * s);
        x = (screenW - w) / 2; y = bottom - h + (int)Math.Round(M * s);
        hwnd = Win.Create(true, x, y, w, h);
        dc = Win.Canvas(w, h, out bits);
    }

    public void Nudge() { if (nudged < 0 || Stopwatch.GetElapsedTime(nudged).TotalMilliseconds > 450) nudged = Stopwatch.GetTimestamp(); }

    public void Show() => Win.Show(hwnd);
    public void KeepPlace() => Win.Raise(hwnd);
    public void LetClicksThrough() => Win.LetClicksThrough(hwnd);
    public void Close() => Win.Destroy(hwnd);

    /// <param name="elapsed">先导启动后过了多少毫秒</param>
    public void Paint(double elapsed, bool done, double alpha)
    {
        double left = estimate - elapsed, since = nudged < 0 ? 1e9 : Stopwatch.GetElapsedTime(nudged).TotalMilliseconds;
        int seconds = (int)Math.Ceiling(left / 1000);
        string title = done ? "准备好了" : "正在准备桌面";
        string note = done ? "可以开始用了" : since < 1800 ? "还没准备好，先别点" : seconds > 0 ? $"大约 {seconds} 秒后就能点了" : "马上就好，再等一下";

        double cx = (M + H / 2) * s, cy = h / 2.0, ring = 17 * s, thick = 3.2 * s, part = done ? 1 : Math.Clamp(elapsed / estimate, 0.02, 0.97);
        double tipX = cx + ring * Math.Sin(part * Math.Tau), tipY = cy - ring * Math.Cos(part * Math.Tau);
        double x0 = M * s, y0 = M * s, pw = W * s, ph = H * s, r = ph / 2;
        var px = (uint*)bits;
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                double fx = i + 0.5, fy = j + 0.5;
                // 到胶囊边缘的距离，里面是负的
                double qx = Math.Abs(fx - x0 - pw / 2) - (pw / 2 - r), qy = Math.Abs(fy - y0 - ph / 2);
                double d = (qx > 0 ? Math.Sqrt(qx * qx + qy * qy) : qy) - r;
                double a, c1, c2, c3;   // 预乘后的不透明度和红绿蓝
                if (d >= 1)
                {
                    double sd = Math.Max(0, d - 3 * s) / (9 * s);
                    a = 0.30 * Math.Exp(-sd * sd * 1.6) * Math.Clamp((M * s - d) / (4 * s), 0, 1);
                    c1 = c2 = c3 = 0;
                }
                else
                {
                    double cover = Math.Clamp(0.5 - d, 0, 1);
                    a = 0.90 * cover;
                    c1 = 0.110 * a; c2 = 0.112 * a; c3 = 0.128 * a;
                    void Over(double cr, double cg, double cb, double ca) { ca *= cover; c1 = cr * ca + c1 * (1 - ca); c2 = cg * ca + c2 * (1 - ca); c3 = cb * ca + c3 * (1 - ca); a = ca + a * (1 - ca); }
                    Over(1, 1, 1, 0.20 * Math.Clamp(1 - Math.Abs(d + 0.6 * s) / (0.8 * s), 0, 1));   // 高光边
                    double rx = fx - cx, ry = fy - cy, dist = Math.Sqrt(rx * rx + ry * ry);
                    if (dist < ring + thick)
                    {
                        double on = Math.Clamp(thick / 2 - Math.Abs(dist - ring) + 0.5, 0, 1);
                        Over(1, 1, 1, 0.22 * on);
                        double turn = Math.Atan2(rx, -ry) / Math.Tau;
                        if (turn < 0) turn += 1;
                        double arc = turn <= part ? on : 0;
                        if (!done)   // 两头是圆的
                        {
                            arc = Math.Max(arc, Math.Clamp(thick / 2 - Math.Sqrt((fx - tipX) * (fx - tipX) + (fy - tipY) * (fy - tipY)) + 0.5, 0, 1));
                            arc = Math.Max(arc, Math.Clamp(thick / 2 - Math.Sqrt(rx * rx + (ry + ring) * (ry + ring)) + 0.5, 0, 1));
                        }
                        if (done) Over(0.19, 0.82, 0.35, arc); else Over(0.04, 0.52, 1, arc);
                        if (done)
                        {
                            double tick = Math.Min(Segment(rx, ry, -6.2 * s, 0.4 * s, -1.8 * s, 4.8 * s), Segment(rx, ry, -1.8 * s, 4.8 * s, 6.4 * s, -4.6 * s));
                            Over(1, 1, 1, Math.Clamp(1.3 * s - tick + 0.5, 0, 1));
                        }
                    }
                }
                px[j * w + i] = (uint)(a * 255 + 0.5) << 24 | (uint)(c1 * 255 + 0.5) << 16 | (uint)(c2 * 255 + 0.5) << 8 | (uint)(c3 * 255 + 0.5);
            }

        double tx = cx + ring + 15 * s;
        Text(title, 15, 600, tx, cy - 20.5 * s, false, 1);
        Text(note, 12.5, 400, tx, cy + 1.5 * s, false, 0.72);
        if (!done) Text(seconds > 0 ? seconds.ToString() : "···", 14, 600, cx, cy, true, 1);

        double shake = since < 420 ? Math.Sin(since / 420 * Math.PI * 5) * (1 - since / 420) * 9 * s : 0;
        Win.Push(hwnd, dc, x + (int)Math.Round(shake), y, w, h, (byte)Math.Round(alpha * 255));
    }

    static double Segment(double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax, vy = by - ay, t = Math.Clamp(((px - ax) * vx + (py - ay) * vy) / (vx * vx + vy * vy), 0, 1), ex = px - ax - vx * t, ey = py - ay - vy * t;
        return Math.Sqrt(ex * ex + ey * ey);
    }

    /// <summary>把白字叠到画面上。center 时 (tx, ty) 是中心，否则是左上角。</summary>
    void Text(string text, double size, int weight, double tx, double ty, bool center, double opacity)
    {
        var key = (text, (int)Math.Round(size * s), weight);
        if (!texts.TryGetValue(key, out var t)) texts[key] = t = Win.Mask(text, key.Item2, weight);
        int ox = (int)Math.Round(center ? tx - t.w / 2.0 : tx), oy = (int)Math.Round(center ? ty - t.h / 2.0 : ty);
        var px = (byte*)bits;
        for (int j = Math.Max(0, -oy); j < t.h && j + oy < h; j++)
            for (int i = Math.Max(0, -ox); i < t.w && i + ox < w; i++)
            {
                double a = t.a[j * t.w + i] / 255.0 * opacity;
                if (a == 0) continue;
                byte* p = px + ((j + oy) * w + i + ox) * 4;
                for (int k = 0; k < 4; k++) p[k] = (byte)Math.Min(255, 255 * a + p[k] * (1 - a) + 0.5);
            }
    }

    /// <summary>最近几次开机从启动到交接用了多久，取中位数：偶尔一次特别慢或特别快不会带偏。</summary>
    public static double Estimate(string log)
    {
        const string mark = "| 交接 ";
        var past = new List<int>();
        try
        {
            foreach (string line in File.ReadAllLines(log))
                if (line.IndexOf(mark, StringComparison.Ordinal) is > 0 and var at && int.TryParse(line.AsSpan(at + mark.Length).ToString().Split(' ')[0], out int ms) && ms > 500) past.Add(ms);
        }
        catch { }
        if (past.Count == 0) return 15000;
        var recent = past.TakeLast(5).Order().ToList();
        return recent[recent.Count / 2];
    }
}
