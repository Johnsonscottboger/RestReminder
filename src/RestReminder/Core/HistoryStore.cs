using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RestReminder.Core;

/// <summary>
/// 会话区间按天存成 JSON（%APPDATA%\RestReminder\history\yyyy-MM-dd.json）。
/// 每次追加用「读 → 加 → 写临时文件 → 原子替换」，避免程序被结束时刻写坏文件。
/// 跨午夜的区间会按天拆成两段，保证每天的时间线自洽。
/// </summary>
public static class HistoryStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string _directory = DefaultDirectory;

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RestReminder", "history");

    /// <summary>可替换的存储根目录，仅供自测使用。</summary>
    public static string HistoryDirectory
    {
        get => _directory;
        set => _directory = string.IsNullOrWhiteSpace(value) ? DefaultDirectory : value;
    }

    public static string PathFor(DateTime day) =>
        Path.Combine(HistoryDirectory, day.ToString("yyyy-MM-dd") + ".json");

    public static void Append(SessionRecord record)
    {
        if (record.End <= record.Start)
            return;

        DateTime cursor = record.Start;
        int guard = 0;
        while (cursor < record.End && guard++ < 32)
        {
            DateTime midnight = cursor.Date.AddDays(1);
            DateTime segmentEnd = record.End <= midnight ? record.End : midnight;
            AppendToDay(cursor.Date, new SessionRecord
            {
                Kind = record.Kind,
                Start = cursor,
                End = segmentEnd,
                IsOpen = record.IsOpen && segmentEnd == record.End
            });
            cursor = segmentEnd;
        }
    }

    public static List<SessionRecord> Load(DateTime day)
    {
        try
        {
            string path = PathFor(day);
            if (!File.Exists(path))
                return new List<SessionRecord>();
            var list = JsonSerializer.Deserialize<List<SessionRecord>>(
                File.ReadAllText(path), Options) ?? new List<SessionRecord>();
            list.Sort((a, b) => a.Start.CompareTo(b.Start));
            return list;
        }
        catch
        {
            return new List<SessionRecord>();
        }
    }

    /// <summary>有记录的所有日期，倒序。用于查询窗口的日期下拉框。</summary>
    public static List<DateTime> AvailableDates()
    {
        var result = new List<DateTime>();
        try
        {
            if (!Directory.Exists(HistoryDirectory))
                return result;
            foreach (string path in Directory.GetFiles(HistoryDirectory, "*.json"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (DateTime.TryParseExact(name, "yyyy-MM-dd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out DateTime day))
                    result.Add(day);
            }
        }
        catch
        {
            // 目录不可读时返回空列表
        }
        result.Sort((a, b) => b.CompareTo(a));
        return result;
    }

    private static void AppendToDay(DateTime day, SessionRecord segment)
    {
        try
        {
            Directory.CreateDirectory(HistoryDirectory);
            string path = PathFor(day);
            var list = File.Exists(path)
                ? JsonSerializer.Deserialize<List<SessionRecord>>(File.ReadAllText(path), Options)
                  ?? new List<SessionRecord>()
                : new List<SessionRecord>();

            list.Add(segment);
            list.Sort((a, b) => a.Start.CompareTo(b.Start));

            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(list, Options));
            File.Move(temp, path, true);
        }
        catch
        {
            // 历史记录是辅助功能，写盘失败绝不能影响提醒主流程
        }
    }
}
