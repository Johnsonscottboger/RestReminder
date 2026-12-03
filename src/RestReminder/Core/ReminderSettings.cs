using System;
using System.Text.Json.Serialization;

namespace RestReminder.Core;

/// <summary>可持久化的配置。纯数据类，不依赖 WPF / Win32，便于在自测工程里直接引用。</summary>
public sealed class ReminderSettings
{
    public int WorkIntervalMinutes { get; set; } = 40;
    public int RestDurationMinutes { get; set; } = 5;
    public int SampleIntervalSeconds { get; set; } = 1;
    public int NagIntervalMinutes { get; set; } = 3;
    public int RestGraceSeconds { get; set; } = 15;
    public int SnoozeMinutes { get; set; } = 5;
    public int[] PausePresetsMinutes { get; set; } = [15, 30, 60];
    public bool AutoDnd { get; set; } = true;
    public bool SoundEnabled { get; set; } = true;
    public bool StartWithWindows { get; set; }

    [JsonIgnore]
    public double WorkIntervalSeconds => Math.Max(60, WorkIntervalMinutes * 60.0);

    [JsonIgnore]
    public double RestDurationSeconds => Math.Max(30, RestDurationMinutes * 60.0);

    [JsonIgnore]
    public double NagIntervalSeconds => Math.Max(10, NagIntervalMinutes * 60.0);

    /// <summary>把外部输入收敛到安全范围，避免配置文件被手改坏导致状态机卡死。</summary>
    public ReminderSettings Validate()
    {
        WorkIntervalMinutes = Math.Clamp(WorkIntervalMinutes, 1, 240);
        RestDurationMinutes = Math.Clamp(RestDurationMinutes, 1, 60);
        SampleIntervalSeconds = Math.Clamp(SampleIntervalSeconds, 1, 10);
        NagIntervalMinutes = Math.Clamp(NagIntervalMinutes, 1, 60);
        RestGraceSeconds = Math.Clamp(RestGraceSeconds, 0, 120);
        SnoozeMinutes = Math.Clamp(SnoozeMinutes, 1, 60);
        if (PausePresetsMinutes is null || PausePresetsMinutes.Length == 0)
            PausePresetsMinutes = [15, 30, 60];
        return this;
    }
}
