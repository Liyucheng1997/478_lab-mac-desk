using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MacDesk;

/// <summary>从 GitHub Releases 检查新版本，下载后原地替换 exe 并重启。</summary>
internal static class Updater
{
    const string Repo = "Liyucheng1997/478_lab-mac-desk";
    const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";

    static readonly HttpClient http = CreateClient();
    static bool busy;

    public static Version Current
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0); return new Version(v.Major, v.Minor, Math.Max(v.Build, 0)); }
    }

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MacDesk-Updater");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>启动后和之后每隔几小时调用：距上次检查超过 20 小时才真的去查。</summary>
    public static void StartAutoCheck()
    {
        try { File.Delete(Environment.ProcessPath + ".old"); } catch { }   // 上次更新留下的旧文件
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        timer.Tick += async (_, _) =>
        {
            timer.Interval = TimeSpan.FromHours(3);
            if (App.Cfg.AutoCheckUpdate && (DateTime.Now - App.Cfg.LastUpdateCheck).TotalHours >= 20) await CheckAsync(false);
        };
        timer.Start();
    }

    /// <param name="manual">用户主动点的：没有新版本或出错时也要给个回话。</param>
    public static async Task CheckAsync(bool manual)
    {
        if (busy) return;
        busy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", cts.Token);
            App.Cfg.LastUpdateCheck = DateTime.Now;
            App.Cfg.Save();

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) throw new Exception("无法识别的版本号：" + tag);

            if (latest <= Current)
            {
                if (manual) App.Info($"当前已是最新版本（{Current}）。", "检查更新");
                return;
            }

            // 正在运行的是独立版还是精简版，就下载对应的那个文件
            bool lite = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory().Contains(@"\shared\Microsoft.NETCore.App\", StringComparison.OrdinalIgnoreCase);
            string? url = null; long size = 0;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.Contains("-lite", StringComparison.OrdinalIgnoreCase) != lite) continue;
                url = a.GetProperty("browser_download_url").GetString();
                size = a.GetProperty("size").GetInt64();
                break;
            }

            string notes = (root.TryGetProperty("body", out var b) ? b.GetString() : null) ?? "";
            if (notes.Length > 500) notes = notes[..500] + "…";
            string text = $"发现新版本 {latest}（当前 {Current}）。\n\n{notes.Trim()}\n\n";

            if (url == null)
            {
                if (App.Ask(text + "这个版本没有可自动安装的文件，要打开下载页面吗？", "MacDesk 更新"))
                    Process.Start(new ProcessStartInfo(ReleasesPage) { UseShellExecute = true });
                return;
            }
            if (!App.Ask(text + "现在下载并更新吗？更新时 MacDesk 会自动重启。", "MacDesk 更新")) return;
            await DownloadAndInstall(url, size);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            if (manual) App.Info("检查更新失败：" + ex.Message, "检查更新");
        }
        finally { busy = false; }
    }

    static async Task DownloadAndInstall(string url, long size)
    {
        var bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 12, 0, 0) };
        var label = new TextBlock { Text = "正在下载更新…" };
        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 22) };
        panel.Children.Add(label);
        panel.Children.Add(bar);
        var win = new Window
        {
            Title = "MacDesk 更新", Content = panel, Width = 360, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, FontSize = 13,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
        };
        var cts = new CancellationTokenSource();
        bool done = false;
        win.Closed += (_, _) => { if (!done) cts.Cancel(); };   // 关掉窗口 = 取消下载
        win.Show();

        string current = Environment.ProcessPath!;
        string dir = Path.Combine(Settings.Dir, "update");
        string tmp = Path.Combine(dir, "MacDesk-new.exe");
        string old = current + ".old";
        try
        {
            Directory.CreateDirectory(dir);
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? size;
                await using var src = await resp.Content.ReadAsStreamAsync(cts.Token);
                await using var dst = File.Create(tmp);
                var buf = new byte[81920];
                long got = 0; int n;
                while ((n = await src.ReadAsync(buf, cts.Token)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    got += n;
                    if (total > 0) bar.Value = (double)got / total;
                    label.Text = $"正在下载更新… {got / 1048576.0:0.0} / {total / 1048576.0:0.0} MB";
                }
            }
            if (size > 0 && new FileInfo(tmp).Length != size) throw new Exception("下载的文件不完整，请稍后再试。");

            // 正在运行的 exe 不能覆盖，但可以改名：旧的改成 .old，新的放到原位置。
            label.Text = "正在安装…";
            try { File.Delete(old); } catch { }
            File.Move(current, old);
            try { File.Move(tmp, current); }
            catch { File.Move(old, current); throw; }

            done = true;
            win.Close();
            App.RestartInto(current);
        }
        catch (OperationCanceledException) { try { File.Delete(tmp); } catch { } }
        catch (Exception ex)
        {
            App.Log(ex);
            done = true;
            win.Close();
            App.Info("更新失败：" + ex.Message + "\n\n可以到下载页面手动下载新版本。", "MacDesk 更新");
        }
    }
}
