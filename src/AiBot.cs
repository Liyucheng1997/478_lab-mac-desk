using System.Runtime.InteropServices;

namespace MacDesk;

/// <summary>和「我的 AI Bot」配合：它开着一个隐藏窗口收消息。</summary>
internal static class AiBot
{
    [StructLayout(LayoutKind.Sequential)] struct COPYDATA { public IntPtr Kind; public int Size; public IntPtr Data; }
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, in COPYDATA l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);

    /// <summary>打开它的搜索框（1.18.1 起支持）。没在运行时返回 false。</summary>
    public static bool OpenSearch()
    {
        IntPtr h = Native.FindWindowW(null, "MyAIBot_IPC");
        if (h == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(h, out uint pid);
        AllowSetForegroundWindow(pid);   // 我们刚被点过，有资格把前台让给它，搜索框才能直接打字
        const string text = "{\"cmd\":\"search\"}";
        IntPtr data = Marshal.StringToHGlobalUni(text);
        try { return SendMessageTimeoutW(h, 0x4A /* WM_COPYDATA */, IntPtr.Zero, new COPYDATA { Size = text.Length * 2, Data = data }, 2, 1000, out var ok) != IntPtr.Zero && ok != IntPtr.Zero; }
        finally { Marshal.FreeHGlobal(data); }
    }
}
