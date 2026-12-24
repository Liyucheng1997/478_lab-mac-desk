using System.Diagnostics;
using System.IO;

namespace MacDesk;

/// <summary>记录每次启动各阶段的耗时（startup.log），开机慢的时候有据可查。只保留最近二十次。</summary>
internal static class StartupLog
{
    static readonly List<string> marks = new();
    static readonly DateTime born = Process.GetCurrentProcess().StartTime;

    /// <summary>记下从进程创建到现在过了多少毫秒。</summary>
    public static void Mark(string stage) { lock (marks) marks.Add($"{stage} {(DateTime.Now - born).TotalMilliseconds:0}"); }

    /// <summary>写进日志；同一次启动里再次调用会更新那一行。</summary>
    public static void Write()
    {
        try
        {
            string file = Path.Combine(Settings.Dir, "startup.log"), line;
            lock (marks) line = $"[{born:yyyy-MM-dd HH:mm:ss.f}] {Updater.Current} " + string.Join(" | ", marks) + " (毫秒)";
            var old = (File.Exists(file) ? File.ReadAllLines(file) : []).Where(l => !l.StartsWith($"[{born:yyyy-MM-dd HH:mm:ss.f}]"));
            Directory.CreateDirectory(Settings.Dir);
            File.WriteAllLines(file, old.TakeLast(19).Append(line));
        }
        catch { }
    }
}
