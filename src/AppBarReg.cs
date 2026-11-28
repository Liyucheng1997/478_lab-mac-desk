using System.Runtime.InteropServices;

namespace MacDesk;

/// <summary>把窗口注册成系统 AppBar，让最大化的窗口自动避开菜单栏 / 程序坞。</summary>
internal class AppBarReg
{
    public static readonly uint CallbackMsg = Native.RegisterWindowMessageW("MacDesk.AppBar");
    public static readonly uint TaskbarCreatedMsg = Native.RegisterWindowMessageW("TaskbarCreated");

    readonly IntPtr hwnd;
    readonly uint edge;
    public int Thickness;
    bool registered;

    public AppBarReg(IntPtr hwnd, uint edge, int thicknessPx) { this.hwnd = hwnd; this.edge = edge; Thickness = thicknessPx; }

    Native.APPBARDATA Data() => new() { cbSize = (uint)Marshal.SizeOf<Native.APPBARDATA>(), hWnd = hwnd, uCallbackMessage = CallbackMsg, uEdge = edge };

    public void Register()
    {
        if (!registered)
        {
            var d = Data();
            Native.SHAppBarMessage(Native.ABM_NEW, ref d);
            registered = true;
        }
        SetPos();
    }

    public void SetPos()
    {
        if (!registered) return;
        var d = Data();
        d.rc = new Native.RECT { Left = 0, Top = 0, Right = Native.ScreenW, Bottom = Native.ScreenH };
        if (edge == Native.ABE_TOP) d.rc.Bottom = Thickness; else d.rc.Top = d.rc.Bottom - Thickness;
        Native.SHAppBarMessage(Native.ABM_QUERYPOS, ref d);
        if (edge == Native.ABE_TOP) d.rc.Bottom = d.rc.Top + Thickness; else d.rc.Top = d.rc.Bottom - Thickness;
        Native.SHAppBarMessage(Native.ABM_SETPOS, ref d);
    }

    public void Remove()
    {
        if (!registered) return;
        var d = Data();
        Native.SHAppBarMessage(Native.ABM_REMOVE, ref d);
        registered = false;
    }

    /// <summary>资源管理器重启后原注册失效，需要重新来一遍。</summary>
    public void Reregister() { registered = false; Register(); }

    /// <summary>挂在两个 AppBar 窗口上的消息钩子。</summary>
    public static IntPtr Hook(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == CallbackMsg && wParam.ToInt32() == Native.ABN_FULLSCREENAPP) App.OnFullscreen(lParam != IntPtr.Zero);
        else if ((uint)msg == TaskbarCreatedMsg) App.OnExplorerRestarted();
        return IntPtr.Zero;
    }
}
