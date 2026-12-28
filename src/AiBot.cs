using System.Runtime.InteropServices;

namespace MacDesk;

/// <summary>和「我的 AI Bot」配合：它和它的截图模块各开着一个隐藏窗口收消息。</summary>
internal static class AiBot
{
    [StructLayout(LayoutKind.Sequential)] struct COPYDATA { public IntPtr Kind; public int Size; public IntPtr Data; }
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, in COPYDATA l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);

    /// <summary>打开它的搜索框（1.18.1 起支持）。没在运行时返回 false。</summary>
    public static bool OpenSearch() => Yield(Main) && Send(Main, "{\"cmd\":\"search\"}");

    /// <summary>请它正常退出（1.16.1 起支持）。</summary>
    public static bool Quit() => Send(Main, "{\"cmd\":\"quit\"}");

    /// <summary>
    /// 开始截图，和按 F1 一样。它一收到就定格屏幕，所以先关掉自己的面板、等淡出结束再发。
    /// 截图模块没在运行时返回 false，什么也不做。
    /// </summary>
    public static bool Capture(Action closePanel)
    {
        if (!Yield(Shooter)) return false;
        closePanel();
        var wait = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        wait.Tick += (_, _) => { wait.Stop(); Send(Shooter, "capture"); };
        wait.Start();
        return true;
    }

    const string Main = "MyAIBot_IPC", Shooter = "MySOP_IPC_Window";

    /// <summary>我们刚被点过，有资格把前台让给它，它的窗口才能直接收键盘。没在运行时返回 false。</summary>
    static bool Yield(string window)
    {
        IntPtr h = Native.FindWindowW(null, window);
        if (h == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(h, out uint pid);
        AllowSetForegroundWindow(pid);
        return true;
    }

    static bool Send(string window, string text)
    {
        IntPtr h = Native.FindWindowW(null, window);
        if (h == IntPtr.Zero) return false;
        IntPtr data = Marshal.StringToHGlobalUni(text);
        try { return SendMessageTimeoutW(h, 0x4A /* WM_COPYDATA */, IntPtr.Zero, new COPYDATA { Size = text.Length * 2, Data = data }, 2, 1000, out var ok) != IntPtr.Zero && ok != IntPtr.Zero; }
        finally { Marshal.FreeHGlobal(data); }
    }
}
