using System;
using System.Runtime.InteropServices;

namespace RestReminder.Core;

/// <summary>每秒采样一次系统活动。只读时间戳，不记录按键内容、窗口标题或任何可识别信息。</summary>
public sealed class ActivityMonitor
{
    private uint _observedTick;
    private bool _initialized;
    private bool _sessionLocked;
    private bool _powerSuspended;

    public void SetSessionLocked(bool locked) => _sessionLocked = locked;

    public void SetPowerSuspended(bool suspended)
    {
        _powerSuspended = suspended;
        if (!suspended)
            ResetBaseline();
    }

    /// <summary>
    /// 休眠唤醒、解锁、手动确认休息后重置「上次观测到的输入 tick」，避免把唤醒瞬间的
    /// 时间戳跳变误判成一次键鼠活动。
    ///
    /// 刻意不再把 IdleSeconds 锚到当前时刻：旧实现用 min(OS 空闲, 距锚点墙钟) 压制读数，
    /// 一旦系统因为屏幕关闭 / Modern Standby 唤醒 / 解锁而重复投递电源广播，锚点就被反复
    /// 刷新，已经累计的真实离岗会被抹成 0，休息倒计时永远走不到终点。OS 空闲读数必须
    /// 如实上报，由状态机决定「这次输入是否打断休息」。
    /// </summary>
    public void ResetBaseline()
    {
        _observedTick = ReadLastInputTick();
        _initialized = true;
    }

    public ActivitySample Sample()
    {
        uint tick = ReadLastInputTick();
        if (!_initialized)
        {
            _observedTick = tick;
            _initialized = true;
        }

        // 时间戳变化即说明这一秒内有过键鼠输入；手动确认按钮的点击本身就是一次真实输入，
        // OS 的 GetLastInputInfo 会自然把空闲读数归零，无需额外豁免或锚点裁剪。
        bool hasActivity = tick != _observedTick;
        _observedTick = tick;

        uint now = NativeMethods.GetTickCount();
        // 直接上报 OS 的真实空闲秒数，不做任何锚点裁剪。uint 无符号减法处理 49.7 天回绕。
        // 屏幕关闭、唤醒、解锁这类系统事件不该改写「人多久没碰电脑」这个事实。
        double idleSeconds = unchecked(now - tick) / 1000.0;
        if (idleSeconds < 0 || !double.IsFinite(idleSeconds))
            idleSeconds = 0;

        return new ActivitySample
        {
            HasActivity = hasActivity && !_sessionLocked && !_powerSuspended,
            IdleSeconds = idleSeconds,
            AutoDndActive = IsNotificationSuppressed(),
            SessionLocked = _sessionLocked,
            PowerSuspended = _powerSuspended
        };
    }

    private static uint ReadLastInputTick()
    {
        var info = new NativeMethods.LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.LASTINPUTINFO>()
        };
        return NativeMethods.GetLastInputInfo(ref info)
            ? info.dwTime
            : NativeMethods.GetTickCount();
    }

    /// <summary>
    /// 投屏、全屏 3D / 演示、专注助手、用户不在时，系统建议不要弹通知。
    /// 这里只作为「暂缓展示提醒」的依据，绝不能用来停掉久坐计时：
    /// 全屏演示 / 免打扰时段里用户仍在用电脑，账户必须照常累计。
    /// </summary>
    private static bool IsNotificationSuppressed()
    {
        if (NativeMethods.SHQueryUserNotificationState(out var state) != 0)
            return false;

        return state is
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_NOT_PRESENT or
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY or
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN or
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE or
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_QUIET_TIME or
            NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_APP;
    }
}
