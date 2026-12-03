using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using RestReminder.Core;

namespace RestReminder.Views;

/// <summary>
/// 软件自绘的唯一通知窗口：既承载渐进提醒（1 = 右下角、2 = 居中、3 = 全屏遮罩），
/// 也承载普通提示的小卡片。系统托盘气泡（NIF_INFO）已彻底停用——它会和本窗口
/// 同时出现造成遮挡，还会把 WPF 渲染管线意外拉进常驻后台进程。
/// ShowActivated=False，任何模式都不抢走正在打字的焦点。
/// </summary>
public partial class ReminderWindow : Window
{
    private static readonly SolidColorBrush AccentOrange =
        new(System.Windows.Media.Color.FromRgb(0xEF, 0x9F, 0x27));
    private static readonly SolidColorBrush AccentBlue =
        new(System.Windows.Media.Color.FromRgb(0x85, 0xB7, 0xEB));
    private static readonly SolidColorBrush HeadlineOrange =
        new(System.Windows.Media.Color.FromRgb(0xFA, 0xC7, 0x75));
    private static readonly SolidColorBrush HeadlineBlue =
        new(System.Windows.Media.Color.FromRgb(0x85, 0xB7, 0xEB));

    private DispatcherTimer? _autoHide;
    private bool _noticeMode;

    public event Action? RestConfirmed;
    public event Action? SnoozeRequested;
    public event Action? MeetingRequested;

    /// <summary>当前是否正在显示普通提示。提醒优先，普通提示绝不盖住正在显示的提醒。</summary>
    public bool IsNoticeMode => _noticeMode;

    public ReminderWindow()
    {
        InitializeComponent();
    }

    public void Present(int level, StateSnapshot snapshot)
    {
        StopAutoHide();
        _noticeMode = false;
        ApplyReminderChrome();

        var area = SystemParameters.WorkArea;

        switch (level)
        {
            case 1:
                Width = 380;
                Height = 205;
                Left = area.Right - Width - 16;
                Top = area.Bottom - Height - 16;
                Card.Width = 360;
                Card.Height = 185;
                Root.Background = Brushes.Transparent;
                Card.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                Card.VerticalAlignment = System.Windows.VerticalAlignment.Center;
                Headline.Text = "该休息一下了";
                break;

            case 2:
                Width = 470;
                Height = 225;
                Left = area.Left + (area.Width - Width) / 2;
                Top = area.Top + (area.Height - Height) / 2;
                Card.Width = 430;
                Card.Height = 195;
                Root.Background = Brushes.Transparent;
                Headline.Text = "还没休息 · 再提醒一次";
                break;

            default:
                Left = area.Left;
                Top = area.Top;
                Width = area.Width;
                Height = area.Height;
                Card.Width = 460;
                Card.Height = 210;
                Root.Background = new SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(205, 12, 15, 20));
                Card.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                Card.VerticalAlignment = System.Windows.VerticalAlignment.Center;
                Headline.Text = "请现在站起来";
                break;
        }

        Detail.Text = level >= 3
            ? "已经提醒多次了。站起来离开键鼠 5 分钟，遮罩会自动消失。快到点时动一下鼠标不会从头计时。"
            : "起来活动 5 分钟吧。离开键鼠满 5 分钟自动结束；快到点时动一下鼠标不会从头计时。";

        if (!IsVisible)
            Show();
        UpdateIfOpen(snapshot);
    }

    /// <summary>普通提示：右下角小卡片、无按钮、几秒后自动收起，全程不抢焦点。</summary>
    public void PresentNotice(string title, string text, int autoHideSeconds = 6)
    {
        _noticeMode = true;
        var area = SystemParameters.WorkArea;
        Width = 340;
        Height = 132;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
        Card.Width = 320;
        Card.Height = 112;
        Root.Background = Brushes.Transparent;
        Card.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
        Card.VerticalAlignment = System.Windows.VerticalAlignment.Center;
        Card.BorderBrush = AccentBlue;
        Headline.Foreground = HeadlineBlue;
        Headline.Text = title;
        Detail.Text = text;
        IdleLine.Visibility = Visibility.Collapsed;
        Actions.Visibility = Visibility.Collapsed;

        if (!IsVisible)
            Show();
        StartAutoHide(autoHideSeconds);
    }

    public void UpdateIfOpen(StateSnapshot snapshot)
    {
        if (!IsVisible || _noticeMode)
            return;

        // IdleSeconds + RestRemaining 恒定等于休息门槛，但两个 TimeSpan 相加可能少 1 tick，
        // 被 Human 的 floor 显示成「4 分 59 秒」。先取整再格式化，目标值才是准确的 5 分。
        double targetSeconds = Math.Round(
            (snapshot.IdleSeconds + snapshot.RestRemaining).TotalSeconds);
        IdleLine.Text = $"离岗 {Fmt(snapshot.IdleSeconds)} / " +
                        $"{Fmt(TimeSpan.FromSeconds(targetSeconds))} · " +
                        $"已提醒 {snapshot.NagCount + 1} 次";
    }

    public void Dismiss()
    {
        StopAutoHide();
        Hide();
        _noticeMode = false;
    }

    public void CloseForExit()
    {
        StopAutoHide();
        Close();
    }

    private void ApplyReminderChrome()
    {
        Card.BorderBrush = AccentOrange;
        Headline.Foreground = HeadlineOrange;
        IdleLine.Visibility = Visibility.Visible;
        Actions.Visibility = Visibility.Visible;
    }

    private void StartAutoHide(int seconds)
    {
        StopAutoHide();
        _autoHide = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Max(2, seconds))
        };
        _autoHide.Tick += (_, _) =>
        {
            StopAutoHide();
            Hide();
            _noticeMode = false;
        };
        _autoHide.Start();
    }

    private void StopAutoHide()
    {
        if (_autoHide is null)
            return;
        _autoHide.Stop();
        _autoHide = null;
    }

    private static string Fmt(TimeSpan value) => TimeText.Human(value);

    private void OnConfirm(object sender, RoutedEventArgs e) => RestConfirmed?.Invoke();
    private void OnSnooze(object sender, RoutedEventArgs e) => SnoozeRequested?.Invoke();
    private void OnMeeting(object sender, RoutedEventArgs e) => MeetingRequested?.Invoke();
}
