using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace MacDesk;

/// <summary>
/// 开机自启动，用「登录时触发」的计划任务实现。
///
/// 不用注册表的 Run 项：资源管理器要等桌面加载完，才把里面的程序一个接一个地启动，
/// 排在后面的要等上几十秒。计划任务在登录的那一刻就执行，不用排队。
/// 代价是启动时任务栏和桌面可能还没出来，见 App.WaitForShell。
///
/// 任务启动的不是 MacDesk.exe 本身，而是很小的先导程序（boot 目录），由它遮住 Windows 桌面、再拉起 MacDesk.exe。
/// </summary>
internal static class AutoStart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>任务库是整台电脑共用的，名字里带上用户名，多个用户互不影响。</summary>
    static string TaskName => "MacDesk " + Environment.UserName;

    public static bool Enabled
    {
        get { try { return ReadTask() is { enabled: true } || RunEntryActive(); } catch (Exception ex) { App.Log(ex); return false; } }
        set
        {
            try
            {
                if (!value) { DeleteTask(); SetRunEntry(false); return; }
                try { WriteTask(); }
                catch (Exception ex)
                {
                    App.Log(ex);   // 有的公司电脑不允许建计划任务，退回老办法：慢一点，但能用
                    SetRunEntry(true);
                    return;
                }
                SetRunEntry(false);
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>启动后在后台调用：把旧版留下的 Run 项换成计划任务；exe 换了位置时让任务跟过来。</summary>
    public static void MaintainAsync()
    {
        if (Settings.DebugTag.Length > 0) return;   // 调试实例不能动正式的自启动
        var t = new Thread(() =>
        {
            try
            {
                var task = ReadTask();
                var (exe, args) = Command;
                bool moved = task is { enabled: true } t && !(t.exe.Equals(exe, StringComparison.OrdinalIgnoreCase) && t.args.Equals(args, StringComparison.OrdinalIgnoreCase));
                if (moved || RunEntryActive()) Enabled = true;
                else if (task is { enabled: true }) InstallBoot();   // 更新后换上新版先导
            }
            catch (Exception ex) { App.Log(ex); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    // ---------- 计划任务 ----------

    static dynamic Root()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        service.Connect();
        return service.GetFolder("\\");
    }

    static string BootPath => Path.Combine(Settings.Dir, "MacDeskBoot.exe");
    static bool HasBoot => typeof(AutoStart).Assembly.GetManifestResourceInfo("MacDeskBoot.exe") != null;

    /// <summary>计划任务要执行的命令。编译时没带先导就直接启动自己。</summary>
    static (string exe, string args) Command => HasBoot ? (BootPath, $"\"{Environment.ProcessPath}\"") : (Environment.ProcessPath!, "");

    /// <summary>把嵌在程序里的先导放到数据目录；内容一样就不动。</summary>
    static void InstallBoot()
    {
        if (!HasBoot) return;
        using var res = typeof(AutoStart).Assembly.GetManifestResourceStream("MacDeskBoot.exe")!;
        var bytes = new byte[res.Length];
        res.ReadExactly(bytes);
        if (File.Exists(BootPath) && File.ReadAllBytes(BootPath).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(Settings.Dir);
        File.WriteAllBytes(BootPath + ".new", bytes);
        File.Move(BootPath + ".new", BootPath, true);
    }

    static (bool enabled, string exe, string args)? ReadTask()
    {
        dynamic task;
        try { task = Root().GetTask(TaskName); }
        catch (Exception ex) when (ex is FileNotFoundException or COMException { HResult: unchecked((int)0x80070002) }) { return null; }
        dynamic action = task.Definition.Actions[1];
        return ((bool)task.Enabled, ((string)action.Path).Trim('"'), (string?)action.Arguments ?? "");
    }

    static void DeleteTask()
    {
        try { Root().DeleteTask(TaskName, 0); }
        catch (Exception ex) when (ex is FileNotFoundException or COMException { HResult: unchecked((int)0x80070002) }) { }
    }

    static void WriteTask()
    {
        InstallBoot();
        var (exe, args) = Command;
        Root().RegisterTask(TaskName, TaskXml(exe, args), 6 /* 新建或更新 */, null, null, 3 /* 用当前登录的用户身份 */);
    }

    /// <summary>
    /// 默认值里有几项必须改：Priority 默认是 7（CPU 和磁盘都低优先级，开机时会被别的程序挤到后面，
    /// 从 MacDesk 打开的应用也会继承），默认用电池时不启动，默认运行三天后强行结束。
    /// </summary>
    static string TaskXml(string exe, string args)
    {
        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().User!.Value)!;
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>登录时启动 MacDesk。可在 MacDesk 的偏好设置里关闭。</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{SecurityElement.Escape(args)}</Arguments></Exec></Actions>
            </Task>
            """;
    }

    // ---------- 注册表 Run 项（旧版用的，现在只当后备） ----------

    /// <summary>Run 项存在，而且没有在任务管理器的「启动应用」里被停用。</summary>
    static bool RunEntryActive()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue("MacDesk") == null) return false;
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return approved?.GetValue("MacDesk") is not byte[] { Length: > 0 } state || (state[0] & 1) == 0;
    }

    static void SetRunEntry(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("MacDesk", "\"" + Environment.ProcessPath + "\"");
        else k.DeleteValue("MacDesk", false);
    }
}
