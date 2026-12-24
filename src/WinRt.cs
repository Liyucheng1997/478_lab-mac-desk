using System.Runtime.InteropServices;

namespace MacDesk;

/// <summary>按虚表直接调用 WinRT 接口的小工具：只用到几个系统接口，不值得引入 25 MB 的投影程序集。</summary>
internal static unsafe class WinRt
{
    static readonly Guid IID_AsyncInfo = new("00000036-0000-0000-c000-000000000046");

    [DllImport("combase.dll")] static extern int RoInitialize(int type);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string s, int len, out IntPtr h);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr h);
    [DllImport("combase.dll")] static extern char* WindowsGetStringRawBuffer(IntPtr h, out int len);
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(IntPtr cls, in Guid iid, out IntPtr factory);

    static void* Slot(IntPtr p, int i) => p == IntPtr.Zero ? throw new NullReferenceException() : (*(void***)p)[i];
    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    public static IntPtr Factory(string cls, Guid iid)
    {
        RoInitialize(1);
        Check(WindowsCreateString(cls, cls.Length, out var name));
        int hr = RoGetActivationFactory(name, in iid, out var f);
        WindowsDeleteString(name);
        Check(hr);
        return f;
    }

    public static IntPtr Ptr(IntPtr p, int slot) { IntPtr r; Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(p, slot))(p, &r)); return r; }
    public static IntPtr Ptr(IntPtr p, int slot, int arg) { IntPtr r; Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Slot(p, slot))(p, arg, &r)); return r; }
    public static IntPtr Ptr(IntPtr p, int slot, string arg)
    {
        Check(WindowsCreateString(arg, arg.Length, out var h));
        try { IntPtr r; Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(p, slot))(p, h, &r)); return r; }
        finally { WindowsDeleteString(h); }
    }
    public static int Int(IntPtr p, int slot) { int r; Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(p, slot))(p, &r)); return r; }
    public static long Long(IntPtr p, int slot) { long r; Check(((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)Slot(p, slot))(p, &r)); return r; }
    public static string Text(IntPtr p, int slot)
    {
        IntPtr h = Ptr(p, slot);
        try { char* c = WindowsGetStringRawBuffer(h, out int n); return new string(c, 0, n); }
        finally { WindowsDeleteString(h); }
    }
    public static void Call(IntPtr p, int slot) => Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(p, slot))(p));
    public static void Call(IntPtr p, int slot, uint arg) => Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(p, slot))(p, arg));

    /// <summary>等一个异步操作做完；失败或超时返回 false。</summary>
    public static bool Wait(IntPtr op)
    {
        Check(Marshal.QueryInterface(op, in IID_AsyncInfo, out var info));
        try
        {
            for (int i = 0; i < 500; i++)
            {
                int status = Int(info, 7);
                if (status != 0) return status == 1;
                Thread.Sleep(10);
            }
            return false;
        }
        finally { Marshal.Release(info); }
    }
}
