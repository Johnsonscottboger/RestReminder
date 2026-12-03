using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using RestReminder.Core;
using RestReminder.Services;
using MediaColor = System.Windows.Media.Color;

namespace RestReminder.Views;

/// <summary>
/// 主窗口：上半部分是当前状态，下半部分是今天的实时工作 / 休息记录。
/// 其它日期的记录由「更多历史记录」打开 HistoryWindow 查看。
/// </summary>
public partial class StatusCardWindow : Window
{
    public event Action? RestRequested;
    public event Action? SnoozeRequested;
    public event Action? MeetingRequested;
    public event Action? ResumeRequested;
    public event Action? SettingsRequested;
    public event Action? HistoryRequested;

    private List<SessionRecord> _todayRecords = new();
    private SessionRecord? _openItem;

    public StatusCardWindow()
    {
        InitializeComponent();
        WindowStyling.UseDarkTitleBar(this);
    }

    public void UpdateIfOpen(StateSnapshot snapshot, double progress)
    {
        if (IsVisible)
            Update(snapshot, progress);
    }

    public void CloseForExit() => Close();

    /// <summary>
    /// 由主程序在窗口显示、段闭合、跨午夜时调用，重建今日时间线。
    /// 传入的记录已按「最新在上」排好序，这里只负责绑定和把视图带回顶部。
    /// </summary>
    public void SetToday(List<SessionRecord> records, DateTime day)
    {
        _todayRecords = new List<SessionRecord>(records);
        _openItem = _todayRecords.FirstOrDefault(r => r.IsOpen);
        TodayList.ItemsSource = _todayRecords;
        TodayDate.Text = day.ToString("yyyy-MM-dd") + " · 实时";

        // ItemsSource 重建后滚动位置可能停留在原来的偏移，主动回到顶部，
        // 保证第一眼看到的就是最新的一段（通常是「进行中」）。
        if (_todayRecords.Count > 0)
        {
            var newest = _todayRecords[0];
            Dispatcher.BeginInvoke(new Action(() => TodayList.ScrollIntoView(newest)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        RefreshTodaySummary();
    }

    /// <summary>
    /// 每秒调用：只把进行中那一行的 End 推到当前时间（绑定会自动刷新），
    /// 不重建 ItemsSource，因此滚动位置与选中项都不会被重置。
    /// </summary>
    public void UpdateOpenSegment(DateTime now)
    {
        if (!IsVisible)
            return;

        if (_openItem is not null)
            _openItem.End = now;
        RefreshTodaySummary();
    }

    private void RefreshTodaySummary()
    {
        WorkTotal.Text = HistoryQuery.FormatTotal(
            HistoryQuery.TotalMinutes(_todayRecords, SessionKind.Work));
        RestTotal.Text = HistoryQuery.FormatTotal(
            HistoryQuery.TotalMinutes(_todayRecords, SessionKind.Rest));
        RestCount.Text = HistoryQuery.CompletedRests(_todayRecords) + " 次";
        TodayFootNote.Text = _todayRecords.Count == 0
            ? "今天还没有记录，记录从程序启动开始生成，状态切换与退出时自动保存。"
            : $"共 {_todayRecords.Count} 段 · 最新在上 · 进行中的那一段实时更新 · 按天保存在 %APPDATA%\\RestReminder\\history";
    }

    public void Update(StateSnapshot s, double progress)
    {
        var accent = AccentOf(s.State);
        StateDot.Fill = new SolidColorBrush(accent);
        Ring.Stroke = new SolidColorBrush(accent);
        LevelLabel.Foreground = new SolidColorBrush(accent);
        RestBtn.Background = new SolidColorBrush(accent);

        StateLabel.Text = LabelOf(s.State);
        StateCode.Text = s.State.ToString();
        LevelLabel.Text = s.RemindLevel > 0
            ? $"提醒等级 {s.RemindLevel}"
            : s.Frozen ? "锁屏 / 休眠中" : "提醒等级 0";

        switch (s.State)
        {
            case ReminderState.Working:
                BigNumber.Text = TimeText.Clock(s.ActiveElapsed);
                BigLabel.Text = "本轮已坐";
                ProgressCaption.Text = $"目标 {TimeText.Human(s.ActiveElapsed + s.UntilNextReminder)} · 进度 {progress:P0}";
                Hint2.Text = s.AutoDndActive
                    ? "投屏 / 全屏中，计时继续；提醒暂缓到结束后立即补发"
                    : "短空闲仍按工作中处理，活跃时长持续入账";
                Chips.Text = "活跃检测  ·  账户入账  ·  短空闲仍算工作";
                break;

            case ReminderState.Reminding:
                BigNumber.Text = TimeText.Clock(s.IdleSeconds);
                BigLabel.Text = "离岗时长";
                ProgressCaption.Text = $"需满 {TimeText.Human(Math.Round((s.IdleSeconds + s.RestRemaining).TotalSeconds))} · 进度 {progress:P0}";
                Hint2.Text = "快到点时动一下鼠标也算休息完成，不会从头计时";
                Chips.Text = "活跃检测  ·  账户已停账  ·  循环提醒中";
                break;

            case ReminderState.Resting:
                BigNumber.Text = TimeText.Clock(s.RestRemaining);
                BigLabel.Text = "休息剩余";
                ProgressCaption.Text = $"已离岗 {TimeText.Human(s.IdleSeconds)} / {TimeText.Human(Math.Round((s.IdleSeconds + s.RestRemaining).TotalSeconds))}";
                Hint2.Text = "满时长后自动清零并进入下一周期，零星输入有容差";
                Chips.Text = "活跃检测  ·  账户已停账  ·  休息计时中";
                break;

            case ReminderState.Paused:
                BigNumber.Text = TimeText.Clock(s.PauseRemaining);
                BigLabel.Text = "勿扰剩余";
                ProgressCaption.Text = "状态机冻结 · 账户保持不变";
                Hint2.Text = "到点自动恢复；托盘常驻灰角标，防止忘记开回来";
                Chips.Text = "活跃检测已关  ·  账户冻结  ·  提醒冻结";
                break;

            default:
                BigNumber.Text = "--:--:--";
                BigLabel.Text = "检测暂停";
                ProgressCaption.Text = "锁屏期间仍按 OS 空闲判定离岗";
                Hint2.Text = "连续离岗满休息时长会自动清零，回来后从 0 开始新周期";
                Chips.Text = "活跃检测已关  ·  离岗判定继续  ·  回来自动开新周期";
                break;
        }

        Hint1.Text = s.Hint;
        Footer.Text = $"StateMachine.Snapshot · IsIdle={s.IsIdle} · Frozen={s.Frozen} · " +
                      $"AutoDnd={s.AutoDndActive} · NagCount={s.NagCount}";

        bool locked = s.State == ReminderState.Locked;
        bool paused = s.State == ReminderState.Paused;
        RestBtn.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        SnoozeBtn.Visibility = s.State == ReminderState.Reminding ? Visibility.Visible : Visibility.Collapsed;
        MeetingBtn.Visibility = !paused && !locked ? Visibility.Visible : Visibility.Collapsed;
        ResumeBtn.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        SettingsBtn.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;

        UpdateRing(progress);
    }

    private void UpdateRing(double progress)
    {
        if (progress <= 0.001)
        {
            Ring.Data = null;
            return;
        }

        const double center = 75;
        const double radius = 62;
        double angle = Math.Clamp(progress, 0, 0.9999) * 360;
        double radians = (angle - 90) * Math.PI / 180;
        var end = new Point(
            center + radius * Math.Cos(radians),
            center + radius * Math.Sin(radians));

        var figure = new PathFigure
        {
            StartPoint = new Point(center, center - radius),
            IsClosed = false
        };
        figure.Segments.Add(new ArcSegment(
            end,
            new Size(radius, radius),
            0,
            angle > 180,
            SweepDirection.Clockwise,
            true));

        Ring.Data = new PathGeometry(new[] { figure });
    }

    private static MediaColor AccentOf(ReminderState state) => state switch
    {
        ReminderState.Reminding => MediaColor.FromRgb(239, 159, 39),
        ReminderState.Resting => MediaColor.FromRgb(93, 202, 165),
        ReminderState.Paused => MediaColor.FromRgb(180, 178, 169),
        ReminderState.Locked => MediaColor.FromRgb(175, 169, 236),
        _ => MediaColor.FromRgb(133, 183, 235)
    };

    private static string LabelOf(ReminderState state) => state switch
    {
        ReminderState.Working => "工作中",
        ReminderState.Reminding => "该休息了",
        ReminderState.Resting => "休息中",
        ReminderState.Paused => "会议勿扰",
        _ => "已锁屏"
    };

    private void OnRest(object sender, RoutedEventArgs e) => RestRequested?.Invoke();
    private void OnSnooze(object sender, RoutedEventArgs e) => SnoozeRequested?.Invoke();
    private void OnMeeting(object sender, RoutedEventArgs e) => MeetingRequested?.Invoke();
    private void OnResume(object sender, RoutedEventArgs e) => ResumeRequested?.Invoke();
    private void OnSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
    private void OnHistory(object sender, RoutedEventArgs e) => HistoryRequested?.Invoke();
}
