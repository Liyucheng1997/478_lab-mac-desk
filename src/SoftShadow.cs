using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDesk;

/// <summary>
/// 圆角矩形的柔和投影，只画在形状外面（里面留空，不会透过半透明玻璃把底色弄脏）。
/// 贴图只生成一次，之后按九宫格拉伸，改大小不需要重新算模糊，适合每帧都在变宽的程序坞。
/// 元素的宽高就是投影所属形状的宽高，投影画在边界之外。
/// </summary>
internal class SoftShadow : FrameworkElement
{
    readonly double pad, corner;
    readonly ImageSource[,] tiles = new ImageSource[3, 3];

    public SoftShadow(double radius, double blur, double offsetY, double opacity)
    {
        IsHitTestVisible = false;
        pad = blur + offsetY;
        var (bmp, c) = Texture(radius, blur, offsetY, opacity);
        corner = c / Native.Scale;
        int[] at = [0, c, c + 2], size = [c, 2, c];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                var part = new CroppedBitmap(bmp, new Int32Rect(at[i], at[j], size[i], size[j]));
                part.Freeze();
                tiles[i, j] = part;
            }
    }

    /// <summary>生成九宫格投影贴图；corner 是四角的像素大小，贴图比形状每边多出 blur + offsetY。</summary>
    public static (BitmapSource bmp, int corner) Texture(double radius, double blur, double offsetY, double opacity)
    {
        double s = Native.Scale, pad = blur + offsetY;
        int c = (int)Math.Ceiling((pad + radius) * s), n = c * 2 + 2;
        var px = new byte[n * n * 4];
        double half = n / s / 2 - pad;   // 形状在贴图里的半宽
        double Sdf(double x, double y)
        {
            double qx = Math.Abs(x) - half + radius, qy = Math.Abs(y) - half + radius;
            return Math.Sqrt(Math.Pow(Math.Max(qx, 0), 2) + Math.Pow(Math.Max(qy, 0), 2)) + Math.Min(Math.Max(qx, qy), 0) - radius;
        }
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                double dx = (x + 0.5) / s - n / s / 2, dy = (y + 0.5) / s - n / s / 2;
                double t = Math.Clamp(1 - Sdf(dx, dy - offsetY) / blur, 0, 1);
                double a = opacity * t * t * (3 - 2 * t) * t * Math.Clamp(Sdf(dx, dy) * s + 0.5, 0, 1);   // 最后一项把形状内部挖空
                px[(y * n + x) * 4 + 3] = (byte)(a * 255);
            }
        var bmp = BitmapSource.Create(n, n, 96, 96, PixelFormats.Pbgra32, null, px, n * 4);
        bmp.Freeze();
        return (bmp, c);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        double[] xs = [-pad, corner - pad, w + pad - corner, w + pad], ys = [-pad, corner - pad, h + pad - corner, h + pad];
        if (xs[2] <= xs[1] || ys[2] <= ys[1]) return;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                if (i != 1 || j != 1) dc.DrawImage(tiles[i, j], new Rect(xs[i], ys[j], xs[i + 1] - xs[i], ys[j + 1] - ys[j]));
    }
}
