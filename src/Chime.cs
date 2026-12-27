using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>界面提示音：都是现场合成的，不用 Windows 的「叮」，也不带音频文件。</summary>
internal static class Chime
{
    const int Rate = 48000;
    const double Lead = 0.012;   // 开头留一点静音，声卡刚醒来时不会吃掉起音

    static readonly Lazy<byte[]> volume = new(VolumeSound), clear = new(ClearSound);
    static DispatcherTimer? settle;

    /// <summary>音量变了：停顿一下再响，拖动时不会连成一片，每次停住都能听到当前有多大声。</summary>
    public static void Soon()
    {
        if (settle == null)
        {
            settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settle.Tick += (_, _) => { settle.Stop(); Play(volume); };
        }
        settle.Stop();
        settle.Start();
    }

    /// <summary>通知全部清除。</summary>
    public static void Cleared() => Play(clear);

    static void Play(Lazy<byte[]> sound) => _ = Task.Run(async () =>
    {
        try { await Play(sound.Value); } catch (Exception ex) { App.Log(ex); }
    });

    // ---------- 合成 ----------

    /// <summary>
    /// 调音量：一声木琴。琴键的泛音大约在基频的 1、3.93、9.2 倍，越高的衰减越快，所以起音清脆。
    /// 基音分快慢两段衰减：快的那段是敲击，慢的那段是琴身的余韵；叠一个弱一点的五度，比单音温暖。
    /// </summary>
    internal static byte[] VolumeSound()
    {
        var dry = new double[(int)(2.2 * Rate)];
        Bar(dry, 0, 659.3, 1);        // E5
        Bar(dry, 0, 987.8, 0.32);     // B5
        return Finish(dry, 0.20, 0.62);
    }

    /// <summary>全部清除：一阵由低到高掠过的风声把通知扫走，尾巴上落两个上行的轻音（B5、E6），和调音量的琴声是一家的。</summary>
    internal static byte[] ClearSound()
    {
        var dry = new double[(int)(2.0 * Rate)];
        Sweep(dry, 0, 0.36, 400, 2400, 0.5);
        Bar(dry, 0.13, 987.8, 0.55);
        Bar(dry, 0.22, 1318.5, 0.62);
        return Finish(dry, 0.26, 0.50);
    }

    /// <summary>敲一下琴键。</summary>
    static void Bar(double[] to, double at, double freq, double level)
    {
        (double ratio, double level, double decay)[] parts = [(1, 0.36, 0.11), (1, 0.28, 0.36), (3.93, 0.13, 0.036), (9.2, 0.035, 0.010)];
        int start = (int)(at * Rate);
        for (int i = start; i < to.Length; i++)
        {
            double t = (double)(i - start) / Rate, v = 0;
            foreach (var (r, a, d) in parts) if (freq * r < Rate / 2) v += a * Math.Exp(-t / d) * Math.Sin(2 * Math.PI * freq * r * t);
            to[i] += v * level * Math.Min(1, t / 0.003);
        }
    }

    /// <summary>风声：噪声过一个中心频率一路上升的带通滤波器，音量缓起缓落。</summary>
    static void Sweep(double[] to, double at, double length, double from, double until, double level)
    {
        var random = new Random(7);   // 固定种子，每次听到的都一样
        int start = (int)(at * Rate), n = (int)(length * Rate);
        double low = 0, band = 0, soft = 0;
        for (int i = 0; i < n; i++)
        {
            double x = (double)i / n, f = 2 * Math.Sin(Math.PI * from * Math.Pow(until / from, x) / Rate);
            low += f * band;
            band += f * (random.NextDouble() * 2 - 1 - low - 0.7 * band);
            soft += 0.25 * (band - soft);   // 再压一遍高频，是风声而不是嘶嘶声
            to[start + i] += level * soft * Math.Pow(Math.Sin(Math.PI * Math.Pow(x, 0.8)), 2);
        }
    }

    /// <summary>加一点小房间的混响（左右声道略有不同，听起来有空间），把最响处调到 peak，结尾渐弱到零，写成 16 位立体声。</summary>
    static byte[] Finish(double[] dry, double wet, double peak)
    {
        double[][] sides = [Reverb(dry, 0), Reverb(dry, 23)];
        double top = 0;
        foreach (var s in sides) for (int i = 0; i < s.Length; i++) top = Math.Max(top, Math.Abs(s[i] = dry[i] + wet * s[i]));
        int lead = (int)(Lead * Rate), release = (int)(0.5 * Rate);
        var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        for (int i = 0; i < lead; i++) w.Write(0);
        for (int i = 0; i < dry.Length; i++)
        {
            double fade = Math.Clamp((double)(dry.Length - 1 - i) / release, 0, 1);
            foreach (var s in sides) w.Write((short)Math.Round(s[i] / top * peak * fade * fade * 32767));
        }
        return m.ToArray();
    }

    /// <summary>四个并联的梳状滤波器叠出余响，再过两个全通滤波器打散；回声里的高频逐次变弱，不刺耳。</summary>
    static double[] Reverb(double[] dry, int spread)
    {
        var o = new double[dry.Length];
        foreach (int size in (int[])[1687, 1601, 2053, 2251])
        {
            var line = new double[size + spread];
            double soft = 0;
            for (int i = 0, k = 0; i < o.Length; i++, k = (k + 1) % line.Length)
            {
                double y = line[k];
                soft = y * 0.65 + soft * 0.35;
                line[k] = dry[i] + soft * 0.80;
                o[i] += y * 0.5;
            }
        }
        foreach (int size in (int[])[241, 83])
        {
            var line = new double[size + spread];
            for (int i = 0, k = 0; i < o.Length; i++, k = (k + 1) % line.Length)
            {
                double y = line[k] - 0.6 * o[i];
                line[k] = o[i] + 0.6 * y;
                o[i] = y;
            }
        }
        return o;
    }

    // ---------- 播放 ----------

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct FORMAT { public short Tag, Channels; public int Rate, BytesPerSecond; public short Block, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct HEADER { public IntPtr Data; public int Length, Recorded; public IntPtr User; public int Flags, Loops; public IntPtr Next, Reserved; }

    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr wave, int device, in FORMAT format, IntPtr callback, IntPtr user, int flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr wave, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr wave, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr wave);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr wave, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr wave);

    /// <summary>
    /// 每次单独开一路，放完再关：余音还没完又响一声时两声自然叠在一起。PlaySound 一次只能放一个，会把前一声生生掐断。
    /// 返回是否放出来了（没有声卡时放不了，不算错误）。
    /// </summary>
    internal static async Task<bool> Play(byte[] pcm)
    {
        var format = new FORMAT { Tag = 1, Channels = 2, Rate = Rate, BytesPerSecond = Rate * 4, Block = 4, Bits = 16 };
        if (waveOutOpen(out var wave, -1 /* 默认设备 */, format, 0, 0, 0) != 0) return false;
        int size = Marshal.SizeOf<HEADER>();
        IntPtr header = Marshal.AllocHGlobal(size + pcm.Length), data = header + size;   // 播放期间内存不能动，所以放在托管堆外面
        try
        {
            Marshal.Copy(pcm, 0, data, pcm.Length);
            Marshal.StructureToPtr(new HEADER { Data = data, Length = pcm.Length }, header, false);
            if (waveOutPrepareHeader(wave, header, size) != 0 || waveOutWrite(wave, header, size) != 0) return false;
            await Task.Delay(pcm.Length * 1000 / format.BytesPerSecond + 300);   // 多等一会儿，让声卡缓冲里的也放完
            return true;
        }
        finally
        {
            waveOutReset(wave);
            waveOutUnprepareHeader(wave, header, size);
            waveOutClose(wave);
            Marshal.FreeHGlobal(header);
        }
    }
}
