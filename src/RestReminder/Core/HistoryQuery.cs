using System;
using System.Collections.Generic;
using System.Linq;

namespace RestReminder.Core;

/// <summary>
/// 软件内所有「时长」的统一文本口径。旧实现到处写 (int)TotalMinutes，
/// 于是 9 小时的时长被显示成「541 分 27 秒」甚至「541:27」，既不直观也看不出跨了几小时。
/// Human 用于说明文字 / 列表 / 提示，Clock 用于圆环大数字这类窄小的等宽位置。
/// </summary>
public static class TimeText
{
    /// <summary>零值单位自动省略：541 分 27 秒 → 「9 小时 1 分 27 秒」，整点 → 「1 小时」。</summary>
    public static string Human(TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
            return "0 秒";

        long seconds = (long)Math.Floor(value.TotalSeconds);
        long hours = seconds / 3600;
        long minutes = seconds % 3600 / 60;
        long secs = seconds % 60;

        var parts = new List<string>(3);
        if (hours > 0) parts.Add($"{hours} 小时");
        if (minutes > 0) parts.Add($"{minutes} 分");
        if (secs > 0) parts.Add($"{secs} 秒");
        return parts.Count == 0 ? "0 秒" : string.Join(" ", parts);
    }

    public static string Human(double seconds)
    {
        // 配置 / 历史文件被手改坏时可能读到 NaN 或天文数字，TimeSpan.FromSeconds 会直接抛。
        if (!double.IsFinite(seconds) || seconds <= 0)
            return "0 秒";
        return Human(TimeSpan.FromSeconds(Math.Min(seconds, 1_000_000_000)));
    }

    /// <summary>紧凑等宽 HH:MM:SS，小时永远显式写出来，不会再退化成「541:27」。</summary>
    public static string Clock(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
            value = TimeSpan.Zero;
        long seconds = (long)Math.Floor(value.TotalSeconds);
        return $"{seconds / 3600:00}:{seconds % 3600 / 60:00}:{seconds % 60:00}";
    }
}

/// <summary>
/// 记录查询的共享口径：把磁盘上按天存的闭合区间与内存里「进行中」的那一段合并。
/// 主窗口（今日实时）与历史窗口（按日期）都走这里，避免两处算出不同的汇总数字。
/// </summary>
public static class HistoryQuery
{
    /// <summary>
    /// 某一天的完整时间线。默认按开始时间升序（历史窗口的归档时间线视角）；
    /// newestFirst=true 时按开始时间倒序，最新的一段排在最上面，供主窗口「今日记录」使用。
    /// 今天会额外附上内存中的进行中段。
    /// </summary>
    public static List<SessionRecord> ForDay(DateTime day, SessionTracker? tracker = null,
        bool newestFirst = false)
    {
        var records = HistoryStore.Load(day.Date);
        if (tracker is not null && day.Date == DateTime.Today)
        {
            SessionRecord? open = tracker.CurrentOpen(DateTime.Now);
            if (open is not null)
                records.Add(open);
        }

        if (newestFirst)
        {
            // 开始时间相同时，后加入的段（更晚创建 / 进行中的那一段）排前面
            return records
                .Select((record, index) => (record, index))
                .OrderByDescending(x => x.record.Start)
                .ThenByDescending(x => x.index)
                .Select(x => x.record)
                .ToList();
        }

        records.Sort((a, b) => a.Start.CompareTo(b.Start));
        return records;
    }

    public static double TotalMinutes(IEnumerable<SessionRecord> records, SessionKind kind) =>
        records.Where(r => r.Kind == kind).Sum(r => r.Duration.TotalMinutes);

    public static int CompletedRests(IEnumerable<SessionRecord> records) =>
        records.Count(r => r.Kind == SessionKind.Rest && !r.IsOpen);

    /// <summary>汇总时长同样走统一口径，跨小时、带秒都不会丢。</summary>
    public static string FormatTotal(double minutes) => TimeText.Human(minutes * 60.0);
}
