using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MacDesk;

/// <summary>日历上的一条：滴答清单里的任务、习惯，或它绑定的日历（Google 等）里的日程。</summary>
public record Agenda(string Title, DateTime Start, DateTime? End, bool AllDay, bool Done, bool Event, string Color);

/// <summary>
/// 读滴答清单桌面版存在本机的数据库。只读打开，读完就关，不改它的任何数据，也不需要账号。
/// 它自己负责和手机、网页同步，所以要它在运行，这里看到的才是最新的。
/// </summary>
internal static class TickTick
{
    static string Db => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Tick_Tick\TickTick.db");
    public static bool Installed => File.Exists(Db);

    /// <summary>数据库最近一次写入，没变就不用重读。</summary>
    public static DateTime Stamp
    {
        get { try { return new[] { Db, Db + "-wal" }.Where(File.Exists).Max(File.GetLastWriteTimeUtc); } catch { return default; } }
    }

    /// <summary>某段日期（含头不含尾）里的所有条目，按天分好。规则和滴答清单自己的日历一致：任务算在开始那天，没有日期的算在完成那天。</summary>
    public static Dictionary<DateTime, List<Agenda>> Load(DateTime from, DateTime to)
    {
        var all = new List<Agenda>();
        string a = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), b = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using (var db = new Sqlite(Db))
        {
            db.Read($"""
                select t.title, coalesce(t.startDate, t.completedTime), t.dueDate, t.isAllDay, t.status, t.startDate is null, p.color
                from TaskModel t left join ProjectModel p on p.id = t.projectId
                where t.deleted = 0 and (t.startDate >= '{a}' and t.startDate < '{b}' or t.startDate is null and t.status <> 0 and t.completedTime >= '{a}' and t.completedTime < '{b}')
                """, r => { if (Date(r[1]) is { } start) all.Add(new Agenda(r[0], start, Date(r[2]), r[3] == "1" || r[5] == "1", r[4] != "0", false, r[6])); });

            // 重复的日程有一条「总规则」和已经展开的每一次；总规则只用来补没展开到的
            var rules = new List<(Agenda first, string rule, string except)>();
            var known = new HashSet<string>();
            db.Read($"""
                select e.Title, e.DueStart, e.DueEnd, e.IsAllDay, e.RepeatFlag, e.ExDates, e.Deleted, c.Color
                from CalendarEventModel e left join BindCalendarModel c on c.Id = e.CalendarId
                where coalesce(c.Show, 'show') <> 'hidden' and (e.DueStart < '{b}' and coalesce(e.DueEnd, e.DueStart) >= '{a}' or coalesce(e.RepeatFlag, '') <> '' and e.DueStart < '{b}')
                """, r =>
            {
                if (Date(r[1]) is not { } start) return;
                var item = new Agenda(r[0], start, Date(r[2]), r[3] == "1", (Date(r[2]) ?? start) < DateTime.Now, true, r[7]);
                if (r[4].Length > 0) { if (r[6] != "1") rules.Add((item, r[4], r[5])); return; }
                known.Add(item.Title + start.ToString("s"));
                if (r[6] == "1") return;
                // 跨多天的全天日程每天都显示；结束时间是不包含的
                var last = item.AllDay && item.End > start ? item.End.Value.AddDays(-1) : start;
                for (var d = start; d <= last; d = d.AddDays(1)) all.Add(item with { Start = d });
            });
            foreach (var (first, rule, except) in rules)
                foreach (var day in Repeat(first.Start, rule, except, from, to))
                    if (known.Add(first.Title + day.ToString("s"))) all.Add(first with { Start = day, End = day + (first.End - first.Start), Done = day < DateTime.Now });

            // 习惯只出现在今天，和滴答清单一样
            var today = DateTime.Today;
            if (today >= from && today < to)
                db.Read($"""
                    select h.Name, h.RepeatRule, h.Color, (select max(k.CheckStatus) from HabitCheckInModel k where k.HabitId = h.Id and k.CheckinStamp = '{today:yyyyMMdd}')
                    from HabitModel h where h.Status = 0
                    """, r => { if (OnWeekday(r[1], today)) all.Add(new Agenda(r[0], today, null, true, r[3] == "2", false, r[2])); });
        }
        return all.Where(x => x.Start >= from && x.Start < to && x.Title.Trim().Length > 0).GroupBy(x => x.Start.Date)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Done).ThenBy(x => !x.AllDay).ThenBy(x => x.Start).ToList());
    }

    public static void Open()
    {
        try
        {
            using var p = Process.GetProcessesByName("TickTick").FirstOrDefault();
            string? exe = p?.MainModule?.FileName;
            if (exe != null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { App.Log(ex); }
    }

    static DateTime? Date(string s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    static readonly string[] week = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
    static bool OnWeekday(string rule, DateTime day) => Regex.Match(rule, "BYDAY=([A-Z,]+)") is not { Success: true } m || m.Groups[1].Value.Split(',').Contains(week[(int)day.DayOfWeek]);

    /// <summary>按重复规则推出每一次。只认常见写法（每几天 / 周 / 月 / 年），认不出的宁可不显示。</summary>
    internal static IEnumerable<DateTime> Repeat(DateTime first, string rule, string except, DateTime from, DateTime to)
    {
        var part = Regex.Matches(rule, "([A-Z]+)=([^;]+)").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        string freq = part.GetValueOrDefault("FREQ", "");
        if (part.Keys.Any(k => k is not ("FREQ" or "INTERVAL" or "UNTIL" or "COUNT" or "BYDAY" or "WKST" or "TT_SKIP")) || freq is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) yield break;
        bool byDay = part.ContainsKey("BYDAY");
        if (byDay && freq is not "WEEKLY" || byDay && Regex.IsMatch(part["BYDAY"], @"\d")) yield break;
        int every = int.TryParse(part.GetValueOrDefault("INTERVAL"), out int n) && n > 0 ? n : 1;
        int left = int.TryParse(part.GetValueOrDefault("COUNT"), out int c) ? c : int.MaxValue;
        var until = part.TryGetValue("UNTIL", out var u) && DateTime.TryParseExact(u.TrimEnd('Z')[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stop)
            ? u.Length > 8 && DateTime.TryParseExact(u, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exact) ? exact : stop.AddDays(1) : DateTime.MaxValue;
        var skip = Regex.Matches(except, @"\d{4}-\d\d-\d\d").Select(m => m.Value).ToHashSet();
        var monday = first.Date.AddDays(-(((int)first.DayOfWeek + 6) % 7));   // 所在那一周的周一

        for (int i = 0; i < 4000 && left > 0; i++)
        {
            DateTime day;
            if (freq == "WEEKLY")
            {
                day = first.AddDays(i);
                if ((day.Date - monday).Days / 7 % every != 0 || !(byDay ? OnWeekday(rule, day) : day.DayOfWeek == first.DayOfWeek)) continue;
            }
            else if (freq == "DAILY") day = first.AddDays((double)i * every);
            else
            {
                day = first.AddMonths(i * every * (freq == "YEARLY" ? 12 : 1));
                if (day.Day != first.Day) continue;   // 31 号这种，没有的月份跳过
            }
            if (day >= to || day > until) yield break;
            left--;
            if (day >= from && !skip.Contains(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))) yield return day;
        }
    }

    /// <summary>Windows 自带的 SQLite（winsqlite3.dll），不用另外带库。</summary>
    sealed class Sqlite : IDisposable
    {
        [DllImport("winsqlite3.dll")] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_close_v2(IntPtr db);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int len, out IntPtr st, IntPtr tail);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_step(IntPtr st);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_column_count(IntPtr st);
        [DllImport("winsqlite3.dll")] static extern IntPtr sqlite3_column_text16(IntPtr st, int i);
        [DllImport("winsqlite3.dll")] static extern int sqlite3_finalize(IntPtr st);

        readonly IntPtr db;

        public Sqlite(string file)
        {
            int rc = sqlite3_open_v2(file, out db, 1 /* 只读 */, IntPtr.Zero);
            if (rc != 0) { sqlite3_close_v2(db); throw new IOException("打不开滴答清单的数据库，错误 " + rc); }
            sqlite3_busy_timeout(db, 800);
        }

        /// <summary>逐行读出，每列都是文本，空值是空串。</summary>
        public void Read(string sql, Action<string[]> row)
        {
            int rc = sqlite3_prepare_v2(db, sql, -1, out var st, IntPtr.Zero);
            if (rc != 0) throw new IOException("滴答清单的数据库结构和预期不同，错误 " + rc);   // 它大改版后可能出现
            try
            {
                int n = sqlite3_column_count(st);
                while ((rc = sqlite3_step(st)) == 100)
                    row(Enumerable.Range(0, n).Select(i => Marshal.PtrToStringUni(sqlite3_column_text16(st, i)) ?? "").ToArray());
                if (rc != 101) throw new IOException("读滴答清单时出错 " + rc);
            }
            finally { sqlite3_finalize(st); }
        }

        public void Dispose() => sqlite3_close_v2(db);
    }
}
