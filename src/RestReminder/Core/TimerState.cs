using System;
using System.Text.Json.Serialization;

namespace RestReminder.Core;

/// <summary>
/// 状态机计时量在磁盘上的快照。
///
/// 语义：只冻结「退出那一刻的计时」，不补算软件未运行期间的时长——程序没在跑时
/// 无法做键鼠检测，凭墙钟补时间会把开会、关机、离开都算成久坐。
///
/// PauseRemainingSeconds 用 -1 表示「无限期暂停」，因为 JSON 不允许 Infinity。
///
/// V2 新增 LastActiveAt：SavedAt 每 10 秒无条件刷新，锁屏 / 下班期间也在走，
/// 不能拿来算「人离开多久」。只有确认人在电脑前时才推进 LastActiveAt，
/// 重启时据此决定账户是否还值得继承。
/// </summary>
public sealed class TimerState
{
    /// <summary>
    /// 离岗超过这个时长就丢弃快照、直接开新周期。
    /// 用 30 分钟而不是休息门槛 5 分钟：重启路径没有活动采样，5 分钟太敏感，
    /// 一次构建重启就会平白丢掉账户；30 分钟只覆盖「真的离开过」。
    /// </summary>
    public const double StaleAfterMinutes = 30;

    public int Version { get; set; } = 2;

    /// <summary>保存时刻（本地时间），仅用于展示与旧格式兜底。</summary>
    public DateTime SavedAt { get; set; }

    /// <summary>最后一次确认「人在电脑前」的时刻（本地时间）；锁屏 / 休眠 / 离岗期间不刷新。</summary>
    public DateTime? LastActiveAt { get; set; }

    public double ActiveSeconds { get; set; }
    public double IdleSeconds { get; set; }
    public double GraceUsedSeconds { get; set; }
    public double NagTimerSeconds { get; set; }
    public double SnoozeRemainingSeconds { get; set; }
    public double PauseRemainingSeconds { get; set; }
    public int NagCount { get; set; }
    public int RemindLevel { get; set; }
    public bool AwayFromKeyboard { get; set; }
    public ReminderState State { get; set; }
    public ReminderState StateBeforePause { get; set; }

    /// <summary>是否值得弹窗询问。刚启动就退出的全零状态不该打扰用户。</summary>
    [JsonIgnore]
    public bool HasMeaningfulProgress =>
        ActiveSeconds >= 1 || IdleSeconds >= 1 || NagCount > 0
        || State != ReminderState.Working;

    /// <summary>算离岗时使用的锚点；旧格式没有 LastActiveAt 时退回 SavedAt。</summary>
    [JsonIgnore]
    public DateTime LastActiveAnchor => LastActiveAt ?? SavedAt;

    /// <summary>距离最后一次确认人在电脑前过去了多久（本地时钟回拨时收敛为 0）。</summary>
    public TimeSpan AwayDuration(DateTime now)
    {
        TimeSpan away = now - LastActiveAnchor;
        return away < TimeSpan.Zero ? TimeSpan.Zero : away;
    }

    /// <summary>离岗太久，久坐账户不该再跨天继承；此时直接开新周期、不弹询问框。</summary>
    public bool IsStale(DateTime now) =>
        AwayDuration(now) >= TimeSpan.FromMinutes(StaleAfterMinutes);

    /// <summary>把外部 / 损坏文件里的异常数值收敛到安全范围。</summary>
    public void Sanitize()
    {
        ActiveSeconds = Finite(ActiveSeconds);
        IdleSeconds = Finite(IdleSeconds);
        GraceUsedSeconds = Finite(GraceUsedSeconds);
        NagTimerSeconds = Finite(NagTimerSeconds);
        SnoozeRemainingSeconds = Finite(SnoozeRemainingSeconds);
        PauseRemainingSeconds = double.IsFinite(PauseRemainingSeconds)
            ? Math.Max(-1, PauseRemainingSeconds)
            : -1;
        NagCount = Math.Clamp(NagCount, 0, 9999);
        RemindLevel = Math.Clamp(RemindLevel, 0, 3);
        if (!Enum.IsDefined(State))
            State = ReminderState.Working;
        if (!Enum.IsDefined(StateBeforePause))
            StateBeforePause = ReminderState.Working;
        // Locked 只是展示态，不能当内部状态恢复
        if (State == ReminderState.Locked)
            State = ReminderState.Working;
    }

    private static double Finite(double value) =>
        double.IsFinite(value) ? Math.Max(0, value) : 0;
}
