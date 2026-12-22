using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>
/// 跟屏幕刷新严格同步的节拍器：系统合成器每准备好画一帧，就在界面线程上回调一次。
///
/// WPF 自带的 CompositionTarget.Rendering 在窗口本身没有内容要重画时会退化成 15.6ms 的系统定时器，
/// 和 60Hz 的 16.7ms 对不齐，每隔十几帧就重复或漏掉一帧，看起来就是「一顿一顿」。
/// </summary>
internal sealed class FrameClock
{
    [DllImport("dcomp.dll")] static extern uint DCompositionWaitForCompositorClock(uint count, IntPtr[]? handles, uint timeoutMs);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    readonly Action tick;
    readonly ManualResetEventSlim running = new(false);
    readonly Dispatcher ui = Application.Current.Dispatcher;
    int pending;

    public FrameClock(Action tick)
    {
        this.tick = tick;
        new Thread(Loop) { IsBackground = true, Name = "FrameClock", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public void Start() => running.Set();
    public void Stop() => running.Reset();

    void Loop()
    {
        bool native = true;
        while (true)
        {
            running.Wait();   // 没有动画时线程睡着，不占 CPU
            if (native)
                try { if (DCompositionWaitForCompositorClock(0, null, 100) == 0xFFFFFFFF /* WAIT_FAILED */) native = false; }
                catch (EntryPointNotFoundException) { native = false; }
            if (!native && DwmFlush() < 0) Thread.Sleep(8);
            // 界面线程正忙时不堆积，下一帧再说
            if (Interlocked.Exchange(ref pending, 1) == 0)
                ui.BeginInvoke(DispatcherPriority.Send, () => { Interlocked.Exchange(ref pending, 0); if (running.IsSet) tick(); });
        }
    }
}
