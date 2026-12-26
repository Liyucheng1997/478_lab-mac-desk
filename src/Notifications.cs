using System.Runtime.InteropServices;

namespace MacDesk;

/// <summary>系统通知：读取、移除（Windows.UI.Notifications.Management）。只在后台线程用。</summary>
internal static class Notifications
{
    public record Note(uint Id, string App, string AppId, DateTime Time, string Title, string Text);

    static readonly Guid IID_Statics = new("ff6123cf-4386-4aa3-b73d-b804e5b63b23");

    /// <summary>用户在 Windows 里禁止读取通知时返回 null。</summary>
    public static List<Note>? List() => With(listener =>
    {
        var list = new List<Note>();
        if (WinRt.Int(listener, 7 /* GetAccessStatus */) == 0)
        {
            IntPtr ask = WinRt.Ptr(listener, 6);   // RequestAccessAsync
            try { WinRt.Wait(ask); } finally { Marshal.Release(ask); }
        }
        if (WinRt.Int(listener, 7) != 1) return null;
        IntPtr op = WinRt.Ptr(listener, 10, 1 /* 弹出式通知 */), notes = IntPtr.Zero;
        try
        {
            if (!WinRt.Wait(op)) return list;
            notes = WinRt.Ptr(op, 8);
            for (int i = 0, n = WinRt.Int(notes, 7); i < n; i++)
            {
                IntPtr one = WinRt.Ptr(notes, 6, i);
                try { if (Read(one) is { } note) list.Add(note); }
                catch (Exception ex) when (ex is COMException or InvalidCastException or NullReferenceException) { }   // 发通知的程序已卸载等：跳过这一条
                finally { Marshal.Release(one); }
            }
        }
        finally { if (notes != IntPtr.Zero) Marshal.Release(notes); Marshal.Release(op); }
        return list.OrderByDescending(n => n.Time).ToList();
    }, new List<Note>());

    /// <summary>逐条移除。不用系统的 ClearNotifications：它会报 0x80070490（找不到元素），一条也不删。</summary>
    public static void Remove(params uint[] ids) => With(l =>
    {
        foreach (uint id in ids)
            try { WinRt.Call(l, 13, id); } catch (COMException ex) { App.Log(ex); }   // 一条删不掉不影响其余的
        return 0;
    }, 0);

    static T With<T>(Func<IntPtr, T> use, T none)
    {
        IntPtr statics = IntPtr.Zero, listener = IntPtr.Zero;
        try
        {
            statics = WinRt.Factory("Windows.UI.Notifications.Management.UserNotificationListener", IID_Statics);
            listener = WinRt.Ptr(statics, 6);
            return use(listener);
        }
        catch (Exception ex) { App.Log(ex); return none; }
        finally { if (listener != IntPtr.Zero) Marshal.Release(listener); if (statics != IntPtr.Zero) Marshal.Release(statics); }
    }

    static Note? Read(IntPtr note)
    {
        var free = new List<IntPtr>();
        IntPtr Get(IntPtr p, int slot) { var r = WinRt.Ptr(p, slot); if (r != IntPtr.Zero) free.Add(r); return r; }
        try
        {
            string app = "", appId = "";
            try
            {
                IntPtr info = Get(note, 7);                       // AppInfo
                if (info != IntPtr.Zero) { appId = WinRt.Text(info, 7); app = WinRt.Text(Get(info, 8), 6); }
            }
            catch (COMException) { }                              // 没有登记过的程序，拿不到名字
            IntPtr visual = Get(Get(note, 6), 8);                 // Notification.Visual
            IntPtr binding = WinRt.Ptr(visual, 9, "ToastGeneric");
            if (binding == IntPtr.Zero) return null;
            free.Add(binding);
            IntPtr texts = Get(binding, 11);                      // GetTextElements
            var lines = new List<string>();
            for (int i = 0, n = WinRt.Int(texts, 7); i < n; i++)
            {
                IntPtr t = WinRt.Ptr(texts, 6, i);
                free.Add(t);
                if (WinRt.Text(t, 6).Trim() is { Length: > 0 } s) lines.Add(s);
            }
            if (lines.Count == 0) return null;
            return new Note((uint)WinRt.Int(note, 8), app, appId, DateTime.FromFileTimeUtc(WinRt.Long(note, 9)).ToLocalTime(), lines[0], string.Join("\n", lines.Skip(1)));
        }
        finally { free.ForEach(p => Marshal.Release(p)); }
    }
}
