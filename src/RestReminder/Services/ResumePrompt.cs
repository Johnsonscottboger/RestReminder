using System;
using RestReminder.Core;

namespace RestReminder.Services;

/// <summary>
/// 重启后询问「继续上次计时 / 重新计时」。
///
/// 刻意用原生 Win32 消息框而不是 WPF 窗口：任何 WPF 可视化宿主都会初始化
/// milcore / D3D，把显卡驱动拉进常驻托盘进程（实测专用工作集 8MB → 48MB 且不回落）。
/// 这个弹窗出现在启动阶段，不能为了一个询问框付这笔内存代价。
/// </summary>
internal static class ResumePrompt
{
    public static bool AskToContinue(TimerState state, DateTime now, int workIntervalMinutes)
    {
        // 用「最后一次在电脑前」算离岗，而不是快照落盘时间：后者锁屏期间也在刷新，
        // 会把一夜离岗显示成「距今 1 分钟」，诱使用户点「继续」把昨天的账户带回来。
        TimeSpan away = state.AwayDuration(now);

        string status = state.State switch
        {
            ReminderState.Reminding => $"该休息了（已提醒 {state.NagCount + 1} 次）",
            ReminderState.Resting => "休息计时中",
            ReminderState.Paused => "会议勿扰中",
            _ => "计时中"
        };

        string text =
            "RestReminder 检测到上次的计时：\n\n" +
            $"  已坐 {Fmt(state.ActiveSeconds)} / {workIntervalMinutes} 分钟\n" +
            $"  上次状态：{status}\n" +
            $"  最后在电脑前 {state.LastActiveAnchor:MM-dd HH:mm:ss}（距今 {Away(away)}）\n" +
            $"  快照保存于 {state.SavedAt:MM-dd HH:mm:ss}\n\n" +
            "是否继续上次计时？\n\n" +
            "【是】继续累计，不补算软件未运行的时间\n" +
            "【否】清零，从现在开始一个新的周期";

        int result = NativeMethods.MessageBoxW(
            IntPtr.Zero,
            text,
            "RestReminder · 恢复计时",
            NativeMethods.MB_YESNO | NativeMethods.MB_ICONQUESTION |
            NativeMethods.MB_SETFOREGROUND | NativeMethods.MB_TOPMOST);

        return result == NativeMethods.IDYES;
    }

    private static string Fmt(double seconds) => TimeText.Human(seconds);

    private static string Away(TimeSpan value) => value.TotalHours >= 1
        ? $"{(int)value.TotalHours} 小时 {value.Minutes} 分"
        : $"{Math.Max(1, (int)value.TotalMinutes)} 分钟";
}
