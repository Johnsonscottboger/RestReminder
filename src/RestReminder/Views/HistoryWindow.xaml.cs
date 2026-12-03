using System;
using System.Windows;
using System.Windows.Controls;
using RestReminder.Core;
using RestReminder.Services;

namespace RestReminder.Views;

/// <summary>
/// 「更多历史记录」窗口：按日期查询归档记录。今天的实时记录在主窗口，
/// 所以这里打开时优先定位到最近一个非今天的日期（没有历史数据时仍显示今天）。
/// </summary>
public partial class HistoryWindow : Window
{
    private readonly SessionTracker? _tracker;
    private bool _loading;

    public HistoryWindow(SessionTracker? tracker)
    {
        InitializeComponent();
        WindowStyling.UseDarkTitleBar(this);
        _tracker = tracker;
        LoadDates();
        Refresh();
    }

    public void Refresh()
    {
        if (_loading)
            return;

        DateTime day = DateBox.SelectedItem is DateTime d ? d : DateTime.Today;
        var records = HistoryQuery.ForDay(day, _tracker);
        RecordsList.ItemsSource = records;

        WorkTotal.Text = HistoryQuery.FormatTotal(
            HistoryQuery.TotalMinutes(records, SessionKind.Work));
        RestTotal.Text = HistoryQuery.FormatTotal(
            HistoryQuery.TotalMinutes(records, SessionKind.Rest));
        RestCount.Text = HistoryQuery.CompletedRests(records) + " 次";

        FootNote.Text = records.Count == 0
            ? "这一天还没有记录。记录从程序启动开始生成，状态切换与退出时自动保存。"
            : $"共 {records.Count} 段 · 今天的实时记录显示在主窗口，这里用日期切换查看其它日期 · " +
              $"%APPDATA%\\RestReminder\\history\\{day:yyyy-MM-dd}.json";
    }

    private void LoadDates(DateTime? preferred = null)
    {
        _loading = true;
        var days = HistoryStore.AvailableDates();
        DateTime today = DateTime.Today;
        if (!days.Contains(today))
            days.Insert(0, today);
        DateBox.ItemsSource = days;

        DateTime target;
        if (preferred is not null)
        {
            target = preferred.Value;
        }
        else
        {
            // 有历史数据时直接展示最近一个过去日期，避免与主窗口的今日视图重复
            int past = days.FindIndex(d => d.Date != today);
            target = past >= 0 ? days[past] : today;
        }

        int index = days.IndexOf(target);
        DateBox.SelectedIndex = index >= 0 ? index : 0;
        _loading = false;
    }

    private void OnDateChanged(object sender, SelectionChangedEventArgs e) => Refresh();

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        DateTime selected = DateBox.SelectedItem is DateTime d ? d : DateTime.Today;
        LoadDates(selected);
        Refresh();
    }
}
