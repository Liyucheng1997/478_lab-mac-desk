using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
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
                if (manual) App.Info("已经是最新版本", $"当前版本 {Current}。");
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
            int tail = notes.IndexOf("## 下载", StringComparison.Ordinal);   // 「下载哪个文件」那段对自动更新没用
            notes = (tail > 0 ? notes[..tail] : notes).Replace("**", "").Replace("`", "").Replace("\r", "").Trim();
            notes = System.Text.RegularExpressions.Regex.Replace(notes, "(?m)^- ", "• ");
            string heading = $"MacDesk {latest} 可以更新了";

            if (url == null)
            {
                if (App.Ask(heading, $"当前版本 {Current}。这个版本没有可自动安装的文件，需要到下载页面手动下载。", "打开下载页面", "以后再说", notes))
                    Process.Start(new ProcessStartInfo(ReleasesPage) { UseShellExecute = true });
                return;
            }
            if (!App.Ask(heading, $"当前版本 {Current}。更新时 MacDesk 会自动重启。", "下载并更新", "以后再说", notes)) return;
            await DownloadAndInstall(url, size);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            if (manual) App.Info("检查更新失败", ex.Message);
        }
        finally { busy = false; }
    }

    static async Task DownloadAndInstall(string url, long size)
    {
        var cts = new CancellationTokenSource();
        var win = new MacProgress("正在下载更新", "正在连接…");
        win.Cancelled += cts.Cancel;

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
                    win.Report(total > 0 ? (double)got / total : 0, $"{got / 1048576.0:0.0} / {total / 1048576.0:0.0} MB");
                }
            }
            if (size > 0 && new FileInfo(tmp).Length != size) throw new Exception("下载的文件不完整，请稍后再试。");

            // 正在运行的 exe 不能覆盖，但可以改名：旧的改成 .old，新的放到原位置。
            win.Lock("正在安装…");
            try { File.Delete(old); } catch { }
            File.Move(current, old);
            try { File.Move(tmp, current); }
            catch { File.Move(old, current); throw; }

            win.Finish();
            App.RestartInto(current);
        }
        catch (OperationCanceledException) { try { File.Delete(tmp); } catch { } }
        catch (Exception ex)
        {
            App.Log(ex);
            win.Finish();
            App.Info("更新失败", ex.Message + "\n\n可以到下载页面手动下载新版本。");
        }
    }
}
