using System.IO;

namespace MacDesk;

/// <summary>已安装应用清单（来自 shell:AppsFolder，包含传统程序和商店应用）。</summary>
internal static class AppCatalog
{
    public static List<AppEntry> Apps { get; private set; } = new();
    static Dictionary<string, string> names = new();
    public static event Action? Loaded;

    public static string? NameForKey(string key) => names.TryGetValue(key, out var n) ? n : null;

    public static void LoadAsync()
    {
        var t = new Thread(() =>
        {
            var list = new List<AppEntry>();
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                foreach (dynamic item in folder.Items())
                {
                    try
                    {
                        string name = item.Name, id = item.Path;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;
                        string key = id.ToLowerInvariant();
                        if (!id.Contains('!'))
                        {
                            string? target = item.ExtendedProperty("System.Link.TargetParsingPath") as string;
                            if (!string.IsNullOrEmpty(target) && File.Exists(target))
                            {
                                if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue; // 文档、网址之类不算应用
                                key = target.ToLowerInvariant();
                            }
                        }
                        if (name.Contains("卸载") || name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add(new AppEntry { Name = name, Path = "shell:AppsFolder\\" + id, Key = key });
                    }
                    catch { }
                }
            }
            catch (Exception ex) { App.Log(ex); }

            list = list.GroupBy(a => a.Key).Select(g => g.First())
                       .OrderBy(a => a.Name, StringComparer.Create(new System.Globalization.CultureInfo("zh-CN"), true)).ToList();
            foreach (var a in list) a.Category = Category.Of(a.Name, a.Key);
            var map = new Dictionary<string, string>();
            foreach (var a in list) map[a.Key] = a.Name;
            if (Apps.Count > 0 && Apps.Select(a => a.Key).SequenceEqual(list.Select(a => a.Key))) return;   // 重读后没有变化
            names = map;
            Apps = list;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Loaded?.Invoke());
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
    }

    /// <summary>首次运行时的默认程序坞：访达、启动台、任务栏上已固定的应用、系统设置。</summary>
    public static List<AppEntry> DefaultPinned()
    {
        var list = new List<AppEntry>
        {
            new() { Name = "访达", Path = ShellUtil.ExplorerPath, Key = ShellUtil.ExplorerPath.ToLowerInvariant() },
            new() { Name = "启动台", Path = "macdesk:launchpad", Key = "macdesk:launchpad" },
        };
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            if (Directory.Exists(dir))
                foreach (var lnk in Directory.GetFiles(dir, "*.lnk"))
                {
                    string target = ShellUtil.ResolveLnk(lnk);
                    if (target.Length == 0 || !File.Exists(target)) continue;
                    string key = target.ToLowerInvariant();
                    if (list.Any(a => a.Key == key)) continue;
                    list.Add(new AppEntry { Name = Path.GetFileNameWithoutExtension(lnk), Path = lnk, Key = key });
                }
        }
        catch { }
        const string settings = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
        list.Add(new AppEntry { Name = "系统设置", Path = "shell:AppsFolder\\" + settings, Key = settings });
        return list;
    }
}
