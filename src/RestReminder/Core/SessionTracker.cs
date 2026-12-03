using System;

namespace RestReminder.Core;

/// <summary>
/// 把每秒的真实活动信号切成带起止时间的会话区间。纯逻辑、不碰时钟与磁盘，便于单测。
///
/// 时间统计的两条边界都由「真实的键鼠活动」决定，而不是固定时长：
/// 1. 工作 → 休息：闭合工作段的时刻是最后一次键鼠输入时刻
///    （now - ActivitySample.IdleSeconds，来自 GetLastInputInfo 的 OS 级空闲秒数）。
/// 2. 休息 → 工作：闭合休息段、重开工作段的时刻是重新检测到输入的时刻。
///    连续空闲只要还持续，休息段就一直开着，不会因为「满 5 分钟」被切回工作。
///
/// RestDurationSeconds 在这里只作为「是否算真的离开」的判定门槛，
/// 不参与构造任何区间的起止时刻。
///
/// Paused / Locked 是显式状态（会议勿扰、锁屏），优先级高于活动检测。
/// </summary>
public sealed class SessionTracker
{
    private SessionKind _kind = SessionKind.Work;
    private DateTime _start;
    private bool _started;

    public event Action<SessionRecord>? SegmentClosed;

    public static SessionKind KindOf(ReminderState state) => state switch
    {
        ReminderState.Resting => SessionKind.Rest,
        ReminderState.Paused => SessionKind.Paused,
        ReminderState.Locked => SessionKind.Locked,
        _ => SessionKind.Work
    };

    public void Start(DateTime now, ReminderState state)
    {
        if (_started)
            return;
        _started = true;
        _kind = KindOf(state);
        _start = now;
    }

    /// <summary>
    /// 兼容重载：没有活动信号时退回按状态类别切段（自检工具与旧调用方使用）。
    /// 主程序始终使用下面带 ActivitySample 的重载。
    /// </summary>
    public void Observe(DateTime now, StateSnapshot snapshot) =>
        ObserveCore(now, snapshot, null, 0);

    /// <summary>主程序每秒调用：用真实空闲时长决定类别与区间边界。</summary>
    public void Observe(DateTime now, StateSnapshot snapshot,
        ActivitySample activity, double restThresholdSeconds) =>
        ObserveCore(now, snapshot, activity, restThresholdSeconds);

    private void ObserveCore(DateTime now, StateSnapshot snapshot,
        ActivitySample? activity, double restThresholdSeconds)
    {
        if (!_started)
        {
            Start(now, snapshot.State);
            return;
        }

        SessionKind explicitKind = KindOf(snapshot.State);
        SessionKind target;
        DateTime boundary = now;

        if (explicitKind is SessionKind.Paused or SessionKind.Locked)
        {
            // 会议勿扰 / 锁屏由状态机显式声明，边界就是状态切换时刻
            target = explicitKind;
        }
        else if (activity is null)
        {
            target = explicitKind;
        }
        else
        {
            double idle = activity.IdleSeconds;
            if (!double.IsFinite(idle) || idle < 0)
                idle = 0;

            // 最后一次键鼠输入的真实时刻；有输入时约为 now，长时间无输入时就是离开时刻。
            boundary = now - TimeSpan.FromSeconds(idle);
            if (boundary < _start)
                boundary = _start;
            if (boundary > now)
                boundary = now;

            target = idle >= restThresholdSeconds ? SessionKind.Rest : SessionKind.Work;
        }

        if (target == _kind)
            return;

        EmitClosed(_kind, _start, boundary);
        _kind = target;
        _start = boundary;
    }

    /// <summary>
    /// 兼容方法：无活动信号时按固定时长从工作段尾部回溯切出休息段。
    /// 主程序已改用活动驱动的 Observe，不再调用它。
    /// </summary>
    public void MarkNaturalRest(DateTime now, TimeSpan duration)
    {
        if (!_started || _kind != SessionKind.Work || duration <= TimeSpan.Zero)
            return;

        DateTime restStart = now - duration;
        if (restStart < _start)
            restStart = _start;

        EmitClosed(SessionKind.Work, _start, restStart);
        EmitClosed(SessionKind.Rest, restStart, now);

        _kind = SessionKind.Work;
        _start = now;
    }

    /// <summary>当前仍在进行中的区间，供查询窗口显示「进行中」。</summary>
    public SessionRecord? CurrentOpen(DateTime now) => _started
        ? new SessionRecord
        {
            Kind = _kind,
            Start = _start,
            End = now > _start ? now : _start,
            IsOpen = true
        }
        : null;

    /// <summary>程序退出时闭合最后一段。</summary>
    public void Close(DateTime now)
    {
        if (!_started)
            return;
        EmitClosed(_kind, _start, now);
        _started = false;
    }

    private void EmitClosed(SessionKind kind, DateTime start, DateTime end)
    {
        if (end <= start)
            return;
        SegmentClosed?.Invoke(new SessionRecord
        {
            Kind = kind,
            Start = start,
            End = end,
            IsOpen = false
        });
    }
}
