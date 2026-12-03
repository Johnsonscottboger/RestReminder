using System;

namespace RestReminder.Core;

/// <summary>状态机对外可见的五种状态。Locked 只用于展示，内部状态在解锁后自动恢复。</summary>
public enum ReminderState
{
    Working,
    Reminding,
    Resting,
    Paused,
    Locked
}

/// <summary>每秒推送一次的状态快照，UI 只做绑定，不自行计算时间。</summary>
public sealed record StateSnapshot(
    ReminderState State,
    TimeSpan ActiveElapsed,
    TimeSpan UntilNextReminder,
    TimeSpan IdleSeconds,
    TimeSpan RestRemaining,
    TimeSpan PauseRemaining,
    int NagCount,
    int RemindLevel,
    bool IsIdle,
    bool Frozen,
    bool AutoDndActive,
    string Hint)
{
    public static StateSnapshot Empty { get; } = new(
        ReminderState.Working,
        TimeSpan.Zero,
        TimeSpan.FromMinutes(40),
        TimeSpan.Zero,
        TimeSpan.Zero,
        TimeSpan.Zero,
        0, 0, false, false, false,
        "初始化中");
}

/// <summary>
/// 一次休息完成的元信息。WasResting=false 表示「自然休息」——用户连续空闲达标，
/// 状态没有经过 Resting，历史记录需要据此从工作段尾部回溯切出一段休息。
/// </summary>
public sealed record RestCompletion(bool WasResting, double DurationSeconds);
