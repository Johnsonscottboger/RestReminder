using System;
using System.Windows;
using RestReminder.Core;
using RestReminder.Services;

namespace RestReminder.Views;

public partial class SettingsWindow : Window
{
    public event Action<ReminderSettings>? SettingsSaved;

    public SettingsWindow(ReminderSettings current)
    {
        InitializeComponent();
        WindowStyling.UseDarkTitleBar(this);

        WorkBox.Text = current.WorkIntervalMinutes.ToString();
        RestBox.Text = current.RestDurationMinutes.ToString();
        NagBox.Text = current.NagIntervalMinutes.ToString();
        GraceBox.Text = current.RestGraceSeconds.ToString();
        SnoozeBox.Text = current.SnoozeMinutes.ToString();
        AutoDndBox.IsChecked = current.AutoDnd;
        SoundBox.IsChecked = current.SoundEnabled;
        AutoStartBox.IsChecked = current.StartWithWindows;
        string? autoStart = AutoStartManager.CurrentCommand();
        PathText.Text = "配置文件：" + SettingsStore.ConfigPath + Environment.NewLine
                      + "开机自启：" + (autoStart ?? "未启用");
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var next = new ReminderSettings
        {
            WorkIntervalMinutes = Parse(WorkBox.Text, 40),
            RestDurationMinutes = Parse(RestBox.Text, 5),
            NagIntervalMinutes = Parse(NagBox.Text, 3),
            RestGraceSeconds = Parse(GraceBox.Text, 15),
            SnoozeMinutes = Parse(SnoozeBox.Text, 5),
            SampleIntervalSeconds = 1,
            PausePresetsMinutes = [15, 30, 60],
            AutoDnd = AutoDndBox.IsChecked == true,
            SoundEnabled = SoundBox.IsChecked == true,
            StartWithWindows = AutoStartBox.IsChecked == true
        }.Validate();

        // 把收敛后的值写回，让用户看到实际生效的参数
        WorkBox.Text = next.WorkIntervalMinutes.ToString();
        RestBox.Text = next.RestDurationMinutes.ToString();
        NagBox.Text = next.NagIntervalMinutes.ToString();
        GraceBox.Text = next.RestGraceSeconds.ToString();
        SnoozeBox.Text = next.SnoozeMinutes.ToString();

        SettingsSaved?.Invoke(next);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private static int Parse(string? text, int fallback) =>
        int.TryParse(text?.Trim(), out int value) ? value : fallback;
}
