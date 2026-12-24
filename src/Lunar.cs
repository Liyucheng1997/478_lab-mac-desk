using System.Globalization;

namespace MacDesk;

/// <summary>农历日子和常见节日。</summary>
internal static class Lunar
{
    static readonly ChineseLunisolarCalendar cal = new();
    static readonly string[] months = ["正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月"];
    const string Digits = "一二三四五六七八九十";

    static readonly Dictionary<string, string> solar = new()
    {
        ["1-1"] = "元旦", ["2-14"] = "情人节", ["3-8"] = "妇女节", ["4-1"] = "愚人节", ["5-1"] = "劳动节", ["5-4"] = "青年节", ["6-1"] = "儿童节",
        ["9-10"] = "教师节", ["10-1"] = "国庆节", ["10-31"] = "万圣夜", ["12-24"] = "平安夜", ["12-25"] = "圣诞节",
    };
    static readonly Dictionary<string, string> lunar = new()
    {
        ["1-1"] = "春节", ["1-15"] = "元宵节", ["2-2"] = "龙抬头", ["5-5"] = "端午节", ["7-7"] = "七夕", ["7-15"] = "中元节", ["8-15"] = "中秋节", ["9-9"] = "重阳节", ["12-8"] = "腊八节",
    };

    static (int month, bool leap, int day) Of(DateTime d)
    {
        int y = cal.GetYear(d), m = cal.GetMonth(d), leap = cal.GetLeapMonth(y);   // 有闰月的年份，闰月及之后的月份序号多 1
        return (leap > 0 && m >= leap ? m - 1 : m, leap > 0 && m == leap, cal.GetDayOfMonth(d));
    }

    static bool InRange(DateTime d) => d >= cal.MinSupportedDateTime && d < cal.MaxSupportedDateTime.AddDays(-1);
    static string Day(int d) => d switch { 10 => "初十", 20 => "二十", 30 => "三十", < 10 => "初" + Digits[d - 1], < 20 => "十" + Digits[d - 11], _ => "廿" + Digits[d - 21] };

    public static string? Festival(DateTime d)
    {
        if (solar.TryGetValue($"{d.Month}-{d.Day}", out var s)) return s;
        if (!InRange(d)) return null;
        var (m, leap, day) = Of(d);
        if (!leap && lunar.TryGetValue($"{m}-{day}", out var l)) return l;
        var next = Of(d.AddDays(1));
        return next is { month: 1, day: 1, leap: false } ? "除夕" : null;
    }

    /// <summary>格子里的小字：每月初一写月份，其余写日子。</summary>
    public static string Short(DateTime d) { if (!InRange(d)) return ""; var (m, leap, day) = Of(d); return day == 1 ? (leap ? "闰" : "") + months[m - 1] : Day(day); }
    public static string Full(DateTime d) { if (!InRange(d)) return ""; var (m, leap, day) = Of(d); return (leap ? "闰" : "") + months[m - 1] + Day(day); }
}
