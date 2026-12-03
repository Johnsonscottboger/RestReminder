using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace RestReminder.Core;

/// <summary>记录用的状态类别。Working 与 Reminding 合并为 Work（人还坐在椅子上）。</summary>
public enum SessionKind
{
    Work,
    Rest,
    Paused,
    Locked
}

/// <summary>
/// 一段连续的状态区间，Start / End 均为本地时间。
/// 实现 INotifyPropertyChanged 是为了让「进行中」那一行的时长每秒就地刷新：
/// 主窗口只需把 End 设为当前时间，列表项会通过绑定自动更新，无需重建 ItemsSource
/// （重建会丢失滚动位置并造成闪烁）。
/// </summary>
public sealed class SessionRecord : INotifyPropertyChanged
{
    private SessionKind _kind;
    private DateTime _start;
    private DateTime _end;
    private bool _isOpen;

    public event PropertyChangedEventHandler? PropertyChanged;

    public SessionKind Kind
    {
        get => _kind;
        set
        {
            if (_kind == value)
                return;
            _kind = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(KindLabel));
        }
    }

    public DateTime Start
    {
        get => _start;
        set
        {
            if (_start == value)
                return;
            _start = value;
            OnPropertyChanged();
            NotifyRangeChanged();
        }
    }

    public DateTime End
    {
        get => _end;
        set
        {
            if (_end == value)
                return;
            _end = value;
            OnPropertyChanged();
            NotifyRangeChanged();
        }
    }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value)
                return;
            _isOpen = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EndText));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(FullRange));
        }
    }

    [JsonIgnore]
    public TimeSpan Duration => End > Start ? End - Start : TimeSpan.Zero;

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        SessionKind.Work => "工作",
        SessionKind.Rest => "休息",
        SessionKind.Paused => "勿扰",
        _ => "锁屏"
    };

    [JsonIgnore]
    public string StartText => Start.ToString("HH:mm:ss");

    [JsonIgnore]
    public string EndText => IsOpen ? "进行中" : End.ToString("HH:mm:ss");

    [JsonIgnore]
    public string DurationText => IsOpen
        ? $"{TimeText.Human(Duration)}（持续中）"
        : TimeText.Human(Duration);

    [JsonIgnore]
    public string FullRange => $"{Start:yyyy-MM-dd HH:mm:ss} → {(IsOpen ? "进行中" : End.ToString("yyyy-MM-dd HH:mm:ss"))}";

    private void NotifyRangeChanged()
    {
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(EndText));
        OnPropertyChanged(nameof(Duration));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(FullRange));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
