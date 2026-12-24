using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>调音量时的提示音：现场合成的一声木琴，不用 Windows 的「叮」。</summary>
internal static class Chime
{
    const int Rate = 48000;

    [DllImport("winmm.dll")] static extern bool PlaySoundW(IntPtr sound, IntPtr module, uint flags);

    static IntPtr wave;
    static DispatcherTimer? settle;

    /// <summary>音量变了：停顿一下再响，拖动时不会连成一片，每次停住都能听到当前有多大声。</summary>
    public static void Soon()
    {
        if (settle == null)
        {
            settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settle.Tick += (_, _) => { settle.Stop(); Play(); };
        }
        settle.Stop();
        settle.Start();
    }

    static void Play()
    {
        if (wave == IntPtr.Zero)
        {
            var bytes = Wave();
            wave = Marshal.AllocHGlobal(bytes.Length);   // 异步播放期间内存不能动，所以放在托管堆外面，一直留着
            Marshal.Copy(bytes, 0, wave, bytes.Length);
        }
        PlaySoundW(wave, IntPtr.Zero, 0x4 /* 内存 */ | 0x1 /* 异步 */ | 0x2 /* 放不了就算了，别换成系统声音 */);
    }

    /// <summary>
    /// 木琴琴键的泛音大约在基频的 1、3.93、9.2 倍，越高的衰减越快，听起来先「笃」一下再留一点圆润的余音。
    /// 叠一个弱一点的五度，比单音温暖。
    /// </summary>
    internal static byte[] Wave()
    {
        (double freq, double level, double decay)[] parts =
        [
            (659.3, 0.62, 0.110), (659.3 * 3.93, 0.13, 0.032), (659.3 * 9.2, 0.035, 0.010),   // E5
            (987.8, 0.20, 0.085), (987.8 * 3.93, 0.03, 0.022),                               // B5
        ];
        const double lead = 0.012, length = 0.62, attack = 0.003, release = 0.08;   // 开头留一点静音，声卡刚醒来时不会吃掉起音
        int n = (int)((lead + length) * Rate);
        var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / Rate - lead, v = 0;
            if (t >= 0)
            {
                foreach (var (f, a, d) in parts) v += a * Math.Exp(-t / d) * Math.Sin(2 * Math.PI * f * t);
                v *= Math.Min(1, t / attack) * Math.Clamp((length - t) / release, 0, 1);   // 头尾渐变，没有「啪」的杂音
            }
            w.Write((short)Math.Round(Math.Clamp(v * 0.72, -1, 1) * 32767));
        }
        return m.ToArray();
    }
}
