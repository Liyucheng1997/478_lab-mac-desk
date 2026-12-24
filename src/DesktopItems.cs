using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>桌面上的一个图标。Key 就是文件路径（回收站是 shell 路径）。</summary>
public record DeskItem(string Key, string Name, bool IsApp);

/// <summary>读取桌面文件夹（当前用户 + 公用），有增删时通知界面。</summary>
internal static class DesktopItems
{
    public const string Trash = "shell:RecycleBinFolder";

    static readonly string[] dirs =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
    ];
    static readonly List<FileSystemWatcher> watchers = new();
    static DispatcherTimer? debounce;

    public static event Action? Changed;

    public static void Watch()
    {
        if (watchers.Count > 0) return;
        debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        debounce.Tick += (_, _) => { debounce.Stop(); Changed?.Invoke(); };
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            var w = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
            void Kick(string path) => Application.Current?.Dispatcher.BeginInvoke(() => { ShellUtil.ForgetLink(path); debounce?.Stop(); debounce?.Start(); });
            w.Created += (_, e) => Kick(e.FullPath);
            w.Deleted += (_, e) => Kick(e.FullPath);
            w.Renamed += (_, e) => Kick(e.FullPath);
            w.EnableRaisingEvents = true;
            watchers.Add(w);
        }
    }

    /// <summary>读取失败时返回 null——这时不能当成「桌面空了」，否则会把用户排好的分组清掉。</summary>
    public static List<DeskItem>? Scan()
    {
        var list = new List<DeskItem>();
        foreach (var dir in dirs)
        {
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if ((f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    bool isDir = (f.Attributes & FileAttributes.Directory) != 0;
                    string ext = isDir ? "" : f.Extension.ToLowerInvariant();
                    bool shortcut = ext is ".lnk" or ".url";
                    string name = shortcut || ext == ".exe" ? Path.GetFileNameWithoutExtension(f.Name) : f.Name;
                    foreach (var tail in new[] { " - 快捷方式", " - Shortcut" }) if (name.EndsWith(tail)) name = name[..^tail.Length];
                    list.Add(new DeskItem(f.FullName, name, shortcut || ext is ".exe" or ".appref-ms"));
                }
            }
            catch (Exception ex) { App.Log(ex); return null; }
        }
        list.Add(new DeskItem(Trash, "废纸篓", false));
        return list;
    }

    public static string Classify(DeskItem it)
    {
        if (it.Key == Trash) return "system";
        if (!it.IsApp) return "files";
        if (it.Key.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var link = ShellUtil.ReadLink(it.Key);
            // 指向文件夹或文档的快捷方式归到「文件」
            if (Directory.Exists(link.Target)) return "files";
            if (File.Exists(link.Target) && Path.GetExtension(link.Target).ToLowerInvariant() is not (".exe" or ".bat" or ".cmd" or ".msc" or ".ps1" or ".com")) return "files";
            return Category.Of(it.Name, link.Target, link.Args);
        }
        return Category.Of(it.Name, it.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? it.Key : "");
    }

    public static void EmptyTrash()
    {
        var info = new Native.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.SHQUERYRBINFO>() };
        if (Native.SHQueryRecycleBinW(null, ref info) == 0 && info.i64NumItems == 0) return;
        string count = info.i64NumItems > 0 ? $"里面的 {info.i64NumItems} 个项目" : "里面的项目";
        if (App.Ask("要清倒废纸篓吗？", count + "会被永久删除，无法恢复。", "清倒废纸篓", danger: true))
            Native.SHEmptyRecycleBinW(IntPtr.Zero, null, 1 /* SHERB_NOCONFIRMATION：上面已经问过了 */);
    }

    /// <summary>删到回收站，由系统负责确认和提权。</summary>
    public static void Delete(string path)
    {
        try
        {
            const Microsoft.VisualBasic.FileIO.UIOption ui = Microsoft.VisualBasic.FileIO.UIOption.AllDialogs;
            const Microsoft.VisualBasic.FileIO.RecycleOption bin = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
            if (Directory.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, ui, bin);
            else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, ui, bin);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.Log(ex); }
    }
}
