using System.IO;
using System.Text.Json;

namespace MacDesk;

public class AppEntry
{
    public string Name { get; set; } = "";
    /// <summary>启动路径：exe / lnk / shell:AppsFolder\AUMID / macdesk:launchpad</summary>
    public string Path { get; set; } = "";
    /// <summary>用来和正在运行的窗口对应的键：exe 全路径或 AUMID（小写）。</summary>
    public string Key { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string Category { get; set; } = "";
}

/// <summary>桌面上的一个分组大框。</summary>
public class DesktopBox
{
    /// <summary>内置分类的 id（见 Category），自建的分组是随机串。</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>框里的图标，按显示顺序存文件路径。</summary>
    public List<string> Items { get; set; } = new();
}

public class Settings
{
    public string Appearance { get; set; } = "system";   // system / light / dark
    public double IconSize { get; set; } = 50;
    public bool Magnify { get; set; } = true;
    public double MagnifyScale { get; set; } = 1.6;
    public bool AutoHideDock { get; set; }
    public bool HideTaskbar { get; set; } = true;
    public bool UseWallpaper { get; set; }
    public string? OriginalWallpaper { get; set; }
    /// <summary>隐藏任务栏之前它原本的状态；非空表示任务栏正被我们隐藏着。</summary>
    public int? TaskbarOrigState { get; set; }
    /// <summary>菜单栏右侧显示电脑状态。</summary>
    public bool ShowStats { get; set; } = true;
    public bool FirstRun { get; set; } = true;
    public bool AutoCheckUpdate { get; set; } = true;
    public DateTime LastUpdateCheck { get; set; }
    /// <summary>桌面图标收进分类大框（关掉则恢复 Windows 原来的桌面图标）。</summary>
    public bool DesktopBoxes { get; set; } = true;
    public bool DesktopSingleClick { get; set; } = true;
    public double DesktopScale { get; set; } = 1;
    /// <summary>把所有应用图标统一成 macOS 圆角方块。</summary>
    public bool UnifyIcons { get; set; } = true;
    public List<DesktopBox> Boxes { get; set; } = new();
    public List<AppEntry>? Pinned { get; set; }

    /// <summary>设环境变量 MACDESK_DIR 可以换一个数据目录，调试时不碰正式设置。</summary>
    public static string Dir => Environment.GetEnvironmentVariable("MACDESK_DIR") is { Length: > 0 } dir ? dir : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MacDesk");
    /// <summary>调试实例用自己的单实例锁和退出信号，可以和正式运行的那个并存。</summary>
    public static string DebugTag => Environment.GetEnvironmentVariable("MACDESK_DIR") is { Length: > 0 } dir ? "." + dir.ToLowerInvariant().Replace('\\', '/') : "";
    static string File_ => System.IO.Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try { if (File.Exists(File_)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? new(); }
        catch { }
        return new();
    }

    public void Save()
    {
        Snapshot.Touch();   // 固定的应用、分组、大小都在设置里，变了就要重存开机画面
        try
        {
            Directory.CreateDirectory(Dir);
            // 先写临时文件再替换，中途断电也不会把分组和固定列表写坏
            string tmp = File_ + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, File_, true);
        }
        catch { }
    }
}
