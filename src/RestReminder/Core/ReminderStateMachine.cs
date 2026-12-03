using System;

namespace RestReminder.Core;

/// <summary>一次采样的结果。HasActivity 以"最后一次输入 tick 是否变化"为准，不读取按键内容。</summary>
public sealed class ActivitySample
{
    public bool HasActivity { get; init; }
    public double IdleSeconds { get; init; }
    public bool AutoDndActive { get; init; }
    public bool SessionLocked { get; init; }
    public bool PowerSuspended { get; init; }
}

/// <summary>
/// 久坐提醒的核心状态机，纯逻辑、无 UI / Win32 依赖。
///
/// 规则（按需求确认）：
/// 1. 活跃时长账户：只有连续空闲达到 RestDuration 才判定"真的离开"，否则短空闲仍按工作中处理、持续入账。
/// 2. 账户满 WorkInterval 进入 Reminding 并停账；未休息则每 NagInterval 重复提醒并逐级加强。
/// 3. 混合休息判定：连续 RestDuration 无输入自动完成；手动确认则切 Resting，以确认时刻为起点重新计时。
/// 4. 完成休息后清零账户，进入下一周期；暂停（会议）冻结整个状态机并默认定时自动恢复。
/// 5. 自动勿扰（演示 / 全屏 / 系统免打扰）只暂缓「提醒展示」，不停计时；锁屏 / 休眠才真正停账。
/// 6. 空闲时长一律取 ActivitySample.IdleSeconds（OS 级 GetLastInputInfo），不再按采样 delta
///    累加，避免定时器节流或勿扰冻结留下补不回的「计时黑洞」。
/// 7. 离岗判定优先于硬冻结：锁屏 / 休眠时 OS 空闲读数照常增长，连续 RestDuration 没碰电脑
///    就等于休息过，账户清零。否则下班锁屏一整夜会被当成「时间暂停」，第二天解锁后接着
///    累加，只坐半小时就误报该休息。计时账户衡量的是连续在岗时长，与日历日期无关。
/// 8. 临界保护：离岗已达 门槛-RestGrace 之后出现的第一次输入（回来动鼠标、屏幕点亮、
///    解锁唤醒）直接判定休息完成，而不是把整段离岗抹成 0。显示器关闭超时常常恰好等于
///    休息门槛，旧逻辑会在这个时间点反复清零，用户休息了五分钟却一直收不到「休息完成」。
///    该保护只对「已经离岗很久」生效，正常工作时每几十秒动一下鼠标不受影响。
/// </summary>
public sealed class ReminderStateMachine
{
    private ReminderSettings _s;
    private double _activeSeconds;
    private double _idleSeconds;
    private double _lastIdleSeconds;
    private double _graceUsedSeconds;
    private double _nagTimerSeconds;
    private double _snoozeRemainingSeconds;
    private double _pauseRemainingSeconds;
    private int _nagCount;
    private int _remindLevel;
    private bool _awayFromKeyboard;
    private bool _frozen;
    private bool _autoDnd;
    private DateTime? _lastActiveAt;
    private ReminderState _state = ReminderState.Working;
    private ReminderState _stateBeforePause = ReminderState.Working;
    private ActivitySample _last = new();

    public event Action<int>? ReminderTriggered;
    public event Action? RestCompleted;
    public event Action<RestCompletion>? RestRecorded;
    public event Action<ReminderState, ReminderState>? StateTransition;

    public ReminderStateMachine(ReminderSettings settings)
    {
        _s = settings.Validate();
        BuildSnapshot();
    }

    public StateSnapshot Snapshot { get; private set; } = StateSnapshot.Empty;

    public void ReloadSettings(ReminderSettings settings)
    {
        _s = settings.Validate();
        _activeSeconds = Math.Min(_activeSeconds, _s.WorkIntervalSeconds);
        BuildSnapshot();
    }

    /// <param name="now">当前本地时刻，仅用于记录「最后一次确认人在电脑前」；自测可不传。</param>
    public void Tick(double deltaSeconds, ActivitySample sample, DateTime? now = null)
    {
        double delta = deltaSeconds > 0 ? deltaSeconds : 1;
        _last = sample;

        // 空闲时长以 OS 的 GetLastInputInfo 为准，不再由本状态机按 delta 自行累加。
        // 旧实现在「自动勿扰冻结」时既不入账、也不推进空闲计时：用户短暂离开后
        // 回来会留下一段永远补不回的计时黑洞，40 分钟周期被拖成一小时以上。
        double previousIdle = _idleSeconds;
        double idle = double.IsFinite(sample.IdleSeconds) && sample.IdleSeconds > 0
            ? sample.IdleSeconds
            : 0;
        bool inputSignal = sample.HasActivity || idle < 0.9 || idle < _lastIdleSeconds - 0.5;
        _lastIdleSeconds = idle;
        _idleSeconds = idle;

        // 自动勿扰只抑制「弹提醒」，绝不冻结计时：全屏演示 / 专注助手 / 系统免打扰
        // 时段里用户仍在用电脑，账户必须照常累计，否则提醒永远不会来。
        // 只有锁屏 / 休眠这类确实无法检测键鼠的情况才停账。
        _autoDnd = _s.AutoDnd && sample.AutoDndActive;
        _frozen = sample.SessionLocked || sample.PowerSuspended;

        // 记录「最后一次确认人在电脑前」的时刻。SavedAt 是每 10 秒无条件刷新的落盘时间，
        // 锁屏期间也在走，拿它算离岗会把一夜离岗显示成「距今 1 分钟」。
        // 只有真的检测到键鼠输入时才推进；人已经离开时不该继续刷新锚点。
        if (!_frozen && !_awayFromKeyboard && inputSignal && now is not null)
            _lastActiveAt = now.Value;

        // 临界保护：上一帧离岗读数已经接近门槛，本帧出现一次输入（回来看进度、
        // 动了下鼠标、屏幕点亮、解锁），旧逻辑会把整段离岗抹成 0 重新计时。
        // 显示器关闭超时常常恰好等于休息门槛，这个「差几秒就清零」会反复发生，
        // 用户明明休息了五分钟却一直被提醒。此时直接判定休息完成：
        // 人离开够久之后回来，那一输入就是休息结束，而不是休息中断。
        // 只影响「已经离岗 门槛-容差 以上」的情形，工作时每几十秒动一下鼠标不受影响。
        if (inputSignal && !_awayFromKeyboard && _state != ReminderState.Paused &&
            previousIdle >= _s.RestDurationSeconds - _s.RestGraceSeconds)
        {
            _idleSeconds = previousIdle;   // 让 RestRecorded 拿到真实的离岗时长
            CompleteRest();
            BuildSnapshot();
            return;
        }

        if (_state == ReminderState.Paused)
        {
            if (double.IsFinite(_pauseRemainingSeconds))
            {
                _pauseRemainingSeconds -= delta;
                if (_pauseRemainingSeconds <= 0)
                    Resume();
            }
            BuildSnapshot();
            return;
        }

        // 离岗判定必须先于硬冻结：锁屏 / 休眠期间 GetLastInputInfo 的空闲读数照常增长，
        // 只因为「检测不到键鼠」就整段跳过，会把一夜离岗错当成时间暂停。
        // 统一语义就是「连续 RestDuration 没碰电脑 = 休息过」，锁不锁屏都一样；
        // 短锁屏（接水 2 分钟）达不到门槛，仍走下面的冻结分支、账户不清零。
        // _awayFromKeyboard 防止整夜每秒重复触发完成事件与通知。
        if (_frozen && !_awayFromKeyboard && _idleSeconds >= _s.RestDurationSeconds)
        {
            CompleteRest();
            BuildSnapshot();
            return;
        }

        // 未达离岗门槛的锁屏 / 休眠：账户、空闲计时、提醒计时全部冻结，不采样。
        // 注意：自动勿扰不在此列，它只影响提醒的展示时机。
        if (_frozen)
        {
            BuildSnapshot();
            return;
        }

        switch (_state)
        {
            case ReminderState.Working:
                // 上一次已判定"人离开了"：保持冻结，直到检测到键鼠活动才重新开始计时，
                // 避免用户离开后无人操作的时间被反复算成久坐、或重复触发休息完成通知。
                // 用「空闲读数回落」兜底，避免 1 秒采样恰好错过一次输入而一直误判人没回来。
                if (inputSignal)
                    _awayFromKeyboard = false;

                if (!_awayFromKeyboard)
                {
                    if (_idleSeconds >= _s.RestDurationSeconds)
                    {
                        CompleteRest();
                        break;
                    }
                    _activeSeconds += delta;   // 短空闲仍算工作中，持续入账
                    if (_activeSeconds >= _s.WorkIntervalSeconds)
                        EnterReminding();
                }
                break;

            case ReminderState.Reminding:
                if (_idleSeconds >= _s.RestDurationSeconds)
                {
                    CompleteRest();
                    break;
                }
                if (_snoozeRemainingSeconds > 0)
                {
                    _snoozeRemainingSeconds = Math.Max(0, _snoozeRemainingSeconds - delta);
                    break;
                }
                _nagTimerSeconds += delta;
                if (_nagTimerSeconds >= _s.NagIntervalSeconds)
                {
                    _nagTimerSeconds = 0;
                    _nagCount++;
                    _remindLevel = Math.Min(3, 1 + _nagCount);
                    // 事件处理方要读本帧的勿扰 / 状态标志来决定是否暂缓展示，先刷新快照。
                    BuildSnapshot();
                    ReminderTriggered?.Invoke(_remindLevel);
                }
                break;

            case ReminderState.Resting:
                if (_idleSeconds >= _s.RestDurationSeconds)
                {
                    CompleteRest();
                    break;
                }
                if (inputSignal)
                {
                    _graceUsedSeconds += delta;
                    if (_graceUsedSeconds > _s.RestGraceSeconds)
                        BackToReminding();
                }
                else
                {
                    _graceUsedSeconds = 0;
                }
                break;

            case ReminderState.Paused:
            case ReminderState.Locked:
            default:
                break;
        }

        BuildSnapshot();
    }

    /// <summary>手动点「我去休息了」：把空闲计时重新锚定到当前时刻（按钮点击本身由采样层天然重置）。</summary>
    public bool ConfirmRest()
    {
        if (_state is not (ReminderState.Working or ReminderState.Reminding or ReminderState.Resting))
            return false;

        _idleSeconds = 0;
        _lastIdleSeconds = 0;
        _graceUsedSeconds = 0;
        _nagTimerSeconds = 0;
        _snoozeRemainingSeconds = 0;
        _awayFromKeyboard = false;
        TransitionTo(ReminderState.Resting);
        BuildSnapshot();
        return true;
    }

    public void Snooze()
    {
        if (_state != ReminderState.Reminding)
            return;
        _snoozeRemainingSeconds = SnoozeSeconds();
        _nagTimerSeconds = 0;
        BuildSnapshot();
    }

    public void SkipOnce()
    {
        if (_state == ReminderState.Paused)
            return;
        _activeSeconds = 0;
        _nagCount = 0;
        _remindLevel = 0;
        _nagTimerSeconds = 0;
        _snoozeRemainingSeconds = 0;
        _graceUsedSeconds = 0;
        TransitionTo(ReminderState.Working);
        BuildSnapshot();
    }

    public void Pause(int minutes) => PauseInternal(Math.Max(1, minutes) * 60.0);

    public void PauseIndefinitely() => PauseInternal(double.PositiveInfinity);

    public void Resume()
    {
        if (_state != ReminderState.Paused)
            return;
        _pauseRemainingSeconds = 0;
        TransitionTo(_stateBeforePause);
        BuildSnapshot();
    }

    /// <summary>
    /// 休眠唤醒 / 解锁后调用。刻意不再清零空闲读数：OS 的 GetLastInputInfo 会如实
    /// 报出「人已经多久没碰电脑」，这段离岗该由门槛判定，不该被一次系统广播抹掉。
    /// 旧实现在这里把 _idleSeconds 归零，屏幕关闭 / Modern Standby 唤醒时每次都把
    /// 即将走满的休息倒计时打回 0，用户休息了五分钟却一直被认为没休息。
    /// 只重置「连续输入容差」，下一帧采样会自然决定是继续离岗还是人已回来。
    /// </summary>
    public void OnResumeFromSuspend()
    {
        _graceUsedSeconds = 0;
        BuildSnapshot();
    }

    /// <summary>导出计时快照，供定期落盘与重启恢复。</summary>
    public TimerState ExportState(DateTime savedAt) => new()
    {
        SavedAt = savedAt,
        // 还没跑过第一次采样时用 savedAt 兜底，避免写出无锚点的快照被下次启动丢弃。
        LastActiveAt = _lastActiveAt ?? savedAt,
        ActiveSeconds = _activeSeconds,
        IdleSeconds = _idleSeconds,
        GraceUsedSeconds = _graceUsedSeconds,
        NagTimerSeconds = _nagTimerSeconds,
        SnoozeRemainingSeconds = _snoozeRemainingSeconds,
        // JSON 不能表示 Infinity，-1 代表「勿扰直到手动恢复」
        PauseRemainingSeconds = double.IsPositiveInfinity(_pauseRemainingSeconds)
            ? -1
            : _pauseRemainingSeconds,
        NagCount = _nagCount,
        RemindLevel = _remindLevel,
        AwayFromKeyboard = _awayFromKeyboard,
        State = _state,
        StateBeforePause = _stateBeforePause
    };

    /// <summary>
    /// 恢复上次计时。刻意不补算软件未运行期间的墙钟时长——程序没在跑时无法检测键鼠，
    /// 凭 elapsed 补时间会把开会、关机、离开都算成久坐。
    /// 账户按当前配置 clamp，避免用户把间隔改小后一启动就立刻触发提醒。
    /// LastActiveAt 保持旧值：下一帧采样确认人在电脑前时会自然刷新。
    /// </summary>
    public void RestoreState(TimerState state)
    {
        state.Sanitize();
        _lastActiveAt = state.LastActiveAt ?? state.SavedAt;
        _activeSeconds = Math.Min(state.ActiveSeconds, _s.WorkIntervalSeconds);
        _idleSeconds = Math.Min(state.IdleSeconds, _s.RestDurationSeconds);
        _lastIdleSeconds = _idleSeconds;
        _graceUsedSeconds = Math.Min(state.GraceUsedSeconds, _s.RestGraceSeconds);
        _nagTimerSeconds = state.NagTimerSeconds;
        _snoozeRemainingSeconds = state.SnoozeRemainingSeconds;
        _pauseRemainingSeconds = state.PauseRemainingSeconds < 0
            ? double.PositiveInfinity
            : state.PauseRemainingSeconds;
        _nagCount = state.NagCount;
        _remindLevel = state.RemindLevel;
        _awayFromKeyboard = state.AwayFromKeyboard;
        _stateBeforePause = state.StateBeforePause;
        _state = state.State;
        _last = new ActivitySample();
        _frozen = false;
        _autoDnd = false;
        BuildSnapshot();
    }

    private double SnoozeSeconds() => Math.Max(30, _s.SnoozeMinutes * 60.0);

    private void PauseInternal(double seconds)
    {
        if (_state == ReminderState.Paused)
        {
            _pauseRemainingSeconds = seconds;
            BuildSnapshot();
            return;
        }
        _stateBeforePause = _state;
        _pauseRemainingSeconds = seconds;
        TransitionTo(ReminderState.Paused);
        BuildSnapshot();
    }

    private void TransitionTo(ReminderState next)
    {
        if (_state == next)
            return;
        var previous = _state;
        _state = next;
        StateTransition?.Invoke(previous, next);
    }

    private void EnterReminding()
    {
        _nagCount = 0;
        _remindLevel = 1;
        _nagTimerSeconds = 0;
        _snoozeRemainingSeconds = 0;
        TransitionTo(ReminderState.Reminding);
        BuildSnapshot();
        ReminderTriggered?.Invoke(1);
    }

    private void CompleteRest()
    {
        // 先捕获元信息：下面会把 _idleSeconds 归零、状态切回 Working。
        // WasResting=false 表示自然休息（没经过 Resting 状态），历史记录需据此回溯切段。
        bool wasResting = _state == ReminderState.Resting;
        double restSeconds = _idleSeconds;

        _activeSeconds = 0;
        _idleSeconds = 0;
        _lastIdleSeconds = 0;
        _graceUsedSeconds = 0;
        _nagTimerSeconds = 0;
        _snoozeRemainingSeconds = 0;
        _nagCount = 0;
        _remindLevel = 0;
        _awayFromKeyboard = true;
        TransitionTo(ReminderState.Working);
        RestCompleted?.Invoke();
        RestRecorded?.Invoke(new RestCompletion(wasResting, restSeconds));
    }

    private void BackToReminding()
    {
        _graceUsedSeconds = 0;
        _nagTimerSeconds = 0;
        _remindLevel = Math.Min(3, 1 + _nagCount);
        TransitionTo(ReminderState.Reminding);
        BuildSnapshot();
        ReminderTriggered?.Invoke(_remindLevel);
    }

    private void BuildSnapshot()
    {
        bool hardFreeze = _last.SessionLocked || _last.PowerSuspended;
        var display = hardFreeze ? ReminderState.Locked : _state;

        var active = TimeSpan.FromSeconds(_activeSeconds);
        var until = TimeSpan.FromSeconds(Math.Max(0, _s.WorkIntervalSeconds - _activeSeconds));
        var idle = TimeSpan.FromSeconds(_idleSeconds);
        var restRemaining = _state is ReminderState.Reminding or ReminderState.Resting
            ? TimeSpan.FromSeconds(Math.Max(0, _s.RestDurationSeconds - _idleSeconds))
            : TimeSpan.Zero;
        var pauseRemaining = _state == ReminderState.Paused && double.IsFinite(_pauseRemainingSeconds)
            ? TimeSpan.FromSeconds(Math.Max(0, _pauseRemainingSeconds))
            : TimeSpan.Zero;

        string hint = display switch
        {
            ReminderState.Locked => _last.PowerSuspended
                ? "系统休眠中 · 长时间离岗将自动开启新周期"
                : _awayFromKeyboard
                    ? "离岗已判定为休息 · 回来后从 0 开始新周期"
                    : "会话已锁定 · 持续离岗将自动清零计时",
            ReminderState.Paused => double.IsFinite(_pauseRemainingSeconds)
                ? $"会议勿扰 · 剩余 {Fmt(pauseRemaining)} · 到点自动恢复"
                : "勿扰直到手动恢复 · 账户已冻结",
            ReminderState.Resting =>
                $"休息剩余 {Fmt(restRemaining)} · 零星输入容差 {_s.RestGraceSeconds}s",
            ReminderState.Reminding =>
                $"已提醒 {_nagCount + 1} 次 · 离岗 {Fmt(idle)} / {Fmt(TimeSpan.FromSeconds(_s.RestDurationSeconds))} · 快到点时动下鼠标不会从头计时",
            _ => _autoDnd
                ? "演示 / 全屏中，计时继续 · 提醒暂缓到结束后立即补发"
                : $"距下次提醒 {Fmt(until)}"
        };

        Snapshot = new StateSnapshot(
            display,
            active,
            until,
            idle,
            restRemaining,
            pauseRemaining,
            _nagCount,
            _state == ReminderState.Reminding ? _remindLevel : 0,
            !_last.HasActivity,
            _frozen,
            _autoDnd,
            hint);
    }

    private static string Fmt(TimeSpan value) => TimeText.Human(value);
}
