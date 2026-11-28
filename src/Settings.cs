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
    public bool FirstRun { get; set; } = true;
    public bool AutoCheckUpdate { get; set; } = true;
    public DateTime LastUpdateCheck { get; set; }
    public List<AppEntry>? Pinned { get; set; }

    public static string Dir => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MacDesk");
    static string File_ => System.IO.Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try { if (File.Exists(File_)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? new(); }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(File_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
