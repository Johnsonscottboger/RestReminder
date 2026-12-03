using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RestReminder.Core;

/// <summary>
/// 计时快照落到 %APPDATA%\RestReminder\timer-state.json，与 settings.json 并列。
/// 写盘用「写临时文件 → 原子替换」，避免程序被强杀时留下半截 JSON。
/// </summary>
public static class TimerStateStore
{
    // V1 快照没有 LastActiveAt，无法判断隔了多久；升级后直接丢弃，避免把昨天的账户带回来。
    private const int CurrentVersion = 2;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string _directory = DefaultDirectory;

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RestReminder");

    /// <summary>可替换的存储目录，仅供自测使用。</summary>
    public static string StateDirectory
    {
        get => _directory;
        set => _directory = string.IsNullOrWhiteSpace(value) ? DefaultDirectory : value;
    }

    public static string StatePath => Path.Combine(StateDirectory, "timer-state.json");

    public static TimerState? Load()
    {
        try
        {
            if (!File.Exists(StatePath))
                return null;

            var state = JsonSerializer.Deserialize<TimerState>(
                File.ReadAllText(StatePath), Options);
            // V1 旧格式版本号不匹配；V2 却没有锚点的残缺文件同样不可信：
            // 两种都无法算出真实离岗时长，宁可开新周期也不继承未知账户。
            if (state is null || state.Version != CurrentVersion
                || state.SavedAt == default || state.LastActiveAt is null)
                return null;

            state.Sanitize();
            return state;
        }
        catch
        {
            // 状态文件损坏时当作没有，不让托盘程序起不来
            return null;
        }
    }

    public static void Save(TimerState state)
    {
        try
        {
            Directory.CreateDirectory(StateDirectory);
            state.Version = CurrentVersion;
            state.Sanitize();
            state.LastActiveAt ??= state.SavedAt;
            string temp = StatePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Options));
            File.Move(temp, StatePath, true);
        }
        catch
        {
            // 计时快照是辅助功能，写盘失败绝不能影响提醒主流程
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(StatePath))
                File.Delete(StatePath);
        }
        catch
        {
            // 同上
        }
    }
}
