using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using RestReminder.Core;
using RestReminder.Services;
using RestReminder.Views;

namespace RestReminder;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\RestReminder.SingleInstance";

    private Mutex? _singleInstance;
    private HiddenMessageWindow? _window;
    private TrayController? _tray;
    private DispatcherTimer? _timer;
    private ActivityMonitor? _monitor;
    private ReminderStateMachine? _machine;
    private StatusCardWindow? _statusCard;
    private ReminderWindow? _reminder;
    private SettingsWindow? _settingsWindow;
    private HistoryWindow? _historyWindow;
    private SessionTracker? _tracker;
    private bool _persistHistory = true;
    private bool _persistTimer = true;
    private ReminderSettings _settings = new();
    private DateTime _lastTickUtc;
    private DateTime _lastTimerSaveUtc = DateTime.MinValue;
    private DateTime _todayDate = DateTime.Today;
    private bool _exiting;
    private bool _ownsMutex;
    private bool _diagMode;
    private bool _renderModeLocked;
    private int _pendingReminderLevel;
    private bool? _forcedResume;
    private bool _lastTickFrozen;
    private bool _newCycleNoticePending;
    private double _pendingRestAway;
    private string? _startupNoticeTitle;
    private string? _startupNotice;
    private string? _diagPath;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --diag=<path>：用独立互斥体并行启动一个诊断实例，不干扰用户已运行的托盘程序。
        string? diagArg = Array.Find(e.Args,
            a => a.StartsWith("--diag", StringComparison.OrdinalIgnoreCase));
        _diagMode = diagArg is not null;
        if (_diagMode)
        {
            int eq = diagArg!.IndexOf('=');
            _diagPath = eq >= 0
                ? diagArg[(eq + 1)..]
                : Path.Combine(Path.GetTempPath(), "RestReminder.diag.json");
        }

        bool smoke = Array.Exists(e.Args,
            a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase));
        bool diagWindows = Array.Exists(e.Args,
            a => string.Equals(a, "--windows", StringComparison.OrdinalIgnoreCase));
        // --ui：只显示主窗口并保持 25 秒，用于人工 / 截图检查窗口风格与今日记录布局。
        bool ui = Array.Exists(e.Args,
            a => string.Equals(a, "--ui", StringComparison.OrdinalIgnoreCase));

        // 仅供自动化重启 / 脚本使用：跳过「继续上次计时 / 重新计时」询问框。
        // 用户手动启动或开机自启不带这个参数，仍然照常询问。
        string? resumeArg = Array.Find(e.Args,
            a => a.StartsWith("--resume=", StringComparison.OrdinalIgnoreCase));
        if (resumeArg is not null)
        {
            string value = resumeArg[9..];
            if (value.Equals("continue", StringComparison.OrdinalIgnoreCase))
                _forcedResume = true;
            else if (value.Equals("restart", StringComparison.OrdinalIgnoreCase))
                _forcedResume = false;
        }

        // 自检 / 诊断实例用独立互斥体，既能与用户正在运行的托盘程序并存，
        // 也不会因为「未持有互斥体却调用 ReleaseMutex」在退出时抛异常。
        string mutexName = _diagMode
            ? SingleInstanceMutexName + ".Diag"
            : smoke
                ? SingleInstanceMutexName + ".Smoke"
                : ui
                    ? SingleInstanceMutexName + ".Ui"
                    : SingleInstanceMutexName;
        _singleInstance = new Mutex(true, mutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "RestReminder 已经在运行了，请查看屏幕右下角的托盘图标。",
                "RestReminder", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settings = SettingsStore.Load();
        _monitor = new ActivityMonitor();
        _monitor.ResetBaseline();

        _machine = new ReminderStateMachine(_settings);
        _machine.ReminderTriggered += OnReminderTriggered;
        _machine.RestCompleted += OnRestCompleted;
        // 记录区间仍以真实活动信号切段；RestRecorded 只负责在「临界保护」那一帧
        // 把被输入打回 0 的离岗时长补交给记录层，避免提醒消失了历史里却没有休息段。
        _machine.RestRecorded += OnRestRecorded;

        // 自检 / 诊断实例只在内存里跑记录逻辑，也不写计时快照，避免污染用户状态。
        _persistHistory = !smoke && !_diagMode && !ui;
        _persistTimer = _persistHistory;
        _tracker = new SessionTracker();
        _tracker.SegmentClosed += OnSegmentClosed;

        // 纯 Win32 隐藏窗口 + 原生托盘：不创建 HwndSource、不加载 WinForms / GDI+，
        // 因此启动时不会初始化 WPF 渲染管线和显卡驱动。
        _window = new HiddenMessageWindow();
        _window.LockChanged += OnLockChanged;
        _window.SuspendChanged += OnSuspendChanged;

        _tray = new TrayController(_window)
        {
            PausePresets = _settings.PausePresetsMinutes
        };
        _tray.Command += OnTrayCommand;

        // 必须在 tracker.Start 之前恢复，让记录段的初始类别与恢复后的状态一致。
        RestoreTimerStateIfNeeded();
        _tracker.Start(DateTime.Now, _machine.Snapshot.State);

        ApplyAutoStart(_settings.StartWithWindows);

        _lastTickUtc = DateTime.UtcNow;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(_settings.SampleIntervalSeconds)
        };
        _timer.Tick += OnTick;
        _timer.Start();

        UpdateUI(_machine.Snapshot);

        // 从快照恢复到「该休息了」时，第一次提醒事件在退出前已经发生过。
        // 重启后立刻补上，否则用户要等下一个 nag 周期才看得见。
        if (_machine.Snapshot.State == ReminderState.Reminding)
            _pendingReminderLevel = Math.Max(1, _machine.Snapshot.RemindLevel);

        if (_diagMode)
        {
            StartDiagnostics(diagWindows);
            return;
        }

        if (ui)
        {
            ShowStatusCard();
            var uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            uiTimer.Tick += (_, _) =>
            {
                uiTimer.Stop();
                ExitApplication();
            };
            uiTimer.Start();
            return;
        }

        // 内置自检模式：完整初始化所有组件后 2 秒自动退出，
        // 用于验证托盘 / 隐藏消息窗口 / XAML 在真实运行时不崩溃且不残留进程。
        if (smoke)
        {
            // 顺带把所有 WPF 窗口真正创建并显示一次，验证 XAML 与呈现层仍能正常初始化
            //（仅自检进程会短暂闪现）。
            ShowStatusCard();
            EnsureReminderWindow();
            _reminder!.Present(1, _machine!.Snapshot);
            // 两种自绘通知模式都真正创建一次，验证 XAML 字段与自动收起计时器可用
            _reminder.PresentNotice("冒烟 · 自绘通知", "普通提示窗口初始化检查");
            ShowSettings();
            ShowHistoryWindow();

            var smokeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            smokeTimer.Tick += (_, _) =>
            {
                smokeTimer.Stop();
                ExitApplication();
            };
            smokeTimer.Start();
        }
    }

    /// <summary>
    /// 稳定 6 秒后自报内存指标，再保持存活 12 秒供外部按 PID 采样专用工作集，然后自行退出。
    /// </summary>
    private void StartDiagnostics(bool withWindows)
    {
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            if (withWindows)
            {
                // 模拟用户点开状态卡 / 收到提醒 / 打开设置后的内存画像
                ShowStatusCard();
                EnsureReminderWindow();
                _reminder!.Present(1, _machine!.Snapshot);
                ShowSettings();
                ShowHistoryWindow();

                var warm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                warm.Tick += (_, _) =>
                {
                    warm.Stop();
                    FinishDiagnostics();
                };
                warm.Start();
            }
            else
            {
                FinishDiagnostics();
            }
        };
        settle.Start();
    }

    private void FinishDiagnostics()
    {
        if (_diagPath is not null)
            MemoryDiagnostics.Write(_diagPath,
                _tray?.IconAdded ?? false, _tray?.CachedIconCount ?? 0);

        var hold = new DispatcherTimer { Interval = TimeSpan.FromSeconds(14) };
        hold.Tick += (_, _) =>
        {
            hold.Stop();
            ExitApplication();
        };
        hold.Start();
    }

    /// <summary>
    /// 只在首次真正创建 WPF 窗口前切到软件渲染，避免把窗口内容提交给 GPU 合成路径。
    /// 放在这里而不是 OnStartup，是为了让托盘常驻阶段完全不碰呈现层（实测约 8MB）；
    /// 若在启动阶段设置 ProcessRenderMode，会立刻初始化 MediaContext，把显卡驱动拉进后台。
    ///
    /// 注意：WPF 的 milcore / wpfgfx 在首次呈现时仍会初始化 D3D 并加载显卡驱动，
    /// 所以打开任一窗口后内存仍会上升且不会回落（实测专用工作集约 48MB，
    /// 仍显著低于旧版 103MB）。要彻底避免这一步只能把窗口也改成原生窗口。
    /// </summary>
    private void EnsureSoftwareRendering()
    {
        if (_renderModeLocked)
            return;
        _renderModeLocked = true;
        System.Windows.Media.RenderOptions.ProcessRenderMode =
            System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_machine is null || _monitor is null || _exiting)
            return;

        var now = DateTime.UtcNow;
        // 上限放宽到 10 分钟：系统省电 / 后台节流时 DispatcherTimer 可能几十秒才回调一次，
        // 旧的 30 秒上限会把这段墙钟时间直接丢掉，让 40 分钟周期越拖越长。
        double delta = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.1, 600);
        _lastTickUtc = now;

        var localNow = DateTime.Now;
        if (localNow.Date != _todayDate)
        {
            // 跨午夜：历史文件换了一天，主窗口的「今日记录」要整体重建
            _todayDate = localNow.Date;
            RefreshTodayForCard();
        }

        var sample = _monitor.Sample();
        _lastTickFrozen = sample.SessionLocked || sample.PowerSuspended;
        _machine.Tick(delta, sample, localNow);

        // 时间统计的边界用真实键鼠活动：最后一次输入时刻 → 休息开始，
        // 下一次输入时刻 → 休息结束；固定 5 分钟只是「是否算离开」的门槛。
        //
        // 临界保护会在「离岗接近门槛 + 一次输入」的同一帧直接判定休息完成，此时
        // OS 空闲已经被那次输入打回 0。用 RestRecorded 捕获的离岗时长补上，
        // 保证「提醒消失」和「历史里有一段休息」始终一致。
        double awayForTracker = Math.Max(sample.IdleSeconds, _pendingRestAway);
        _pendingRestAway = 0;
        var trackerSample = new ActivitySample
        {
            HasActivity = sample.HasActivity,
            IdleSeconds = awayForTracker,
            AutoDndActive = sample.AutoDndActive,
            SessionLocked = sample.SessionLocked,
            PowerSuspended = sample.PowerSuspended
        };
        _tracker?.Observe(localNow, _machine.Snapshot, trackerSample,
            _settings.RestDurationSeconds);

        UpdateUI(_machine.Snapshot);
        FlushPendingReminder();
        SaveTimerStateIfDue(localNow);
    }

    private void UpdateUI(StateSnapshot snapshot)
    {
        if (_tray is null)
            return;

        double progress = ComputeProgress(snapshot);
        bool badge = snapshot.State is ReminderState.Reminding or ReminderState.Paused;

        // 有启动提示时先借托盘悬停文案告知用户，启动阶段不弹任何通知（见 SetStartupNotice）。
        string tooltip = _startupNotice is null
            ? "RestReminder | " + snapshot.Hint
            : "RestReminder | " + _startupNoticeTitle + " · " + snapshot.Hint;

        _tray.Update(
            snapshot.State,
            progress,
            badge,
            tooltip,
            StateLabel(snapshot.State) + "  ·  " + snapshot.Hint,
            snapshot.State == ReminderState.Paused);

        _statusCard?.UpdateIfOpen(snapshot, progress);
        _statusCard?.UpdateOpenSegment(DateTime.Now);
        _reminder?.UpdateIfOpen(snapshot);
    }

    private double ComputeProgress(StateSnapshot s) => s.State switch
    {
        ReminderState.Working =>
            Math.Clamp(s.ActiveElapsed.TotalSeconds / _settings.WorkIntervalSeconds, 0, 1),
        ReminderState.Reminding or ReminderState.Resting =>
            Math.Clamp(s.IdleSeconds.TotalSeconds / _settings.RestDurationSeconds, 0, 1),
        ReminderState.Paused =>
            Math.Clamp(1 - s.PauseRemaining.TotalMinutes / 60.0, 0, 1),
        _ => 0
    };

    private static string StateLabel(ReminderState state) => state switch
    {
        ReminderState.Working => "工作中",
        ReminderState.Reminding => "该休息了",
        ReminderState.Resting => "休息中",
        ReminderState.Paused => "会议勿扰",
        _ => "已锁屏"
    };

    private void OnTrayCommand(TrayAction action, int minutes)
    {
        switch (action)
        {
            case TrayAction.ShowStatus:
                ShowStatusCard();
                break;
            case TrayAction.ShowHistory:
                ShowHistoryWindow();
                break;
            case TrayAction.RestNow:
                _machine?.ConfirmRest();
                ShowStatusCard();
                break;
            case TrayAction.SkipOnce:
                _machine?.SkipOnce();
                break;
            case TrayAction.Pause:
                _machine?.Pause(minutes);
                break;
            case TrayAction.PauseIndefinite:
                _machine?.PauseIndefinitely();
                break;
            case TrayAction.Resume:
                _machine?.Resume();
                break;
            case TrayAction.Settings:
                ShowSettings();
                break;
            case TrayAction.Exit:
                ExitApplication();
                break;
        }
    }

    private void OnReminderTriggered(int level)
    {
        var snapshot = _machine!.Snapshot;
        // 演示 / 全屏 / 系统免打扰期间不打断用户，但提醒绝不能丢：
        // 记下来，恢复可通知状态的第一秒立即补发。状态机照常计时、照常升级 nag 等级。
        if (snapshot.Frozen || snapshot.AutoDndActive)
        {
            _pendingReminderLevel = level;
            return;
        }
        PresentReminder(level, snapshot);
    }

    private void PresentReminder(int level, StateSnapshot snapshot)
    {
        if (_settings.SoundEnabled)
            NativeMethods.MessageBeep(NativeMethods.MB_OK);

        // 只弹软件自绘的提醒窗。旧版这里还会同时发一条系统托盘气泡，两个通知
        // 叠在右下角互相遮挡；现在全程序的通知出口只有 ReminderWindow 一个。
        // 提醒浮层刻意不设 Owner：它必须能在主窗口关闭 / 最小化时依然独立弹出且不抢焦点。
        EnsureReminderWindow();
        _reminder!.Present(level, snapshot);
    }

    /// <summary>勿扰 / 锁屏结束后补发被暂缓的提醒；用户已休息、跳过或开会时直接丢弃。</summary>
    private void FlushPendingReminder()
    {
        if (_pendingReminderLevel <= 0 || _machine is null)
            return;

        var snapshot = _machine.Snapshot;
        if (snapshot.State != ReminderState.Reminding)
        {
            _pendingReminderLevel = 0;
            return;
        }
        if (snapshot.Frozen || snapshot.AutoDndActive)
            return;

        int level = _pendingReminderLevel;
        _pendingReminderLevel = 0;
        PresentReminder(level, snapshot);
    }

    /// <summary>
    /// 休息完成当帧把真实离岗时长交给记录层。临界保护触发时时长可能略小于门槛
    /// （用户差几秒就回来动了鼠标），按门槛计，不把这段已完成的休息吞掉。
    /// </summary>
    private void OnRestRecorded(RestCompletion completion)
    {
        _pendingRestAway = Math.Max(completion.DurationSeconds, _settings.RestDurationSeconds);
    }

    private void OnRestCompleted()
    {
        _pendingReminderLevel = 0;
        _reminder?.Dismiss();
        // 锁屏 / 休眠期间的离岗判定是静默的：对着锁屏界面弹通知没有意义。
        // 攒到解锁那一刻统一提示，用户看到进度归零才不会以为又出 bug。
        if (_lastTickFrozen)
        {
            _newCycleNoticePending = true;
            return;
        }
        ShowNotice("休息完成", $"已清零，进入下一个 {_settings.WorkIntervalMinutes} 分钟周期");
    }

    /// <summary>
    /// 读取上次的计时快照并决定是否继承。刻意不补算软件未运行期间的墙钟时间：
    /// 那段时间程序没在跑，无法做键鼠检测，补上去只会把关机 / 开会算成久坐。
    /// 离岗超过阈值则连「继续」这个选项都不给：久坐是连续在岗时长，不该跨天继承。
    /// </summary>
    private void RestoreTimerStateIfNeeded()
    {
        if (!_persistTimer || _machine is null)
            return;

        var saved = TimerStateStore.Load();
        if (saved is null || !saved.HasMeaningfulProgress)
            return;

        DateTime now = DateTime.Now;

        // 下班关机 / 隔夜开机：直接丢弃快照开新周期，连询问框都不弹。
        // 这时候问「继续上次计时 / 重新计时」只会诱使用户把昨天的半程账户带回来。
        // --resume=* 是自动化重启专用的显式意图，优先于自动丢弃。
        if (_forcedResume is null && saved.IsStale(now))
        {
            TimerStateStore.Clear();
            SetStartupNotice("已开始新的工作周期",
                $"距上次在电脑前已 {FmtElapsed(saved.AwayDuration(now).TotalSeconds)}，"
                + $"计时清零，重新开始 {_settings.WorkIntervalMinutes} 分钟");
            return;
        }

        bool resume = _forcedResume
            ?? ResumePrompt.AskToContinue(saved, now, _settings.WorkIntervalMinutes);
        if (resume)
        {
            _machine.RestoreState(saved);
            SetStartupNotice("已继续上次计时",
                $"已坐 {FmtElapsed(saved.ActiveSeconds)}，从上次退出处继续（不补算离线时间）");
        }
        else
        {
            TimerStateStore.Clear();
            SetStartupNotice("已重新计时",
                $"计时已清零，开始新的 {_settings.WorkIntervalMinutes} 分钟周期");
        }
    }

    /// <summary>
    /// 启动阶段刻意不弹任何通知：既不让开机就弹窗打扰，也避免为了一条提示把 WPF
    /// 渲染管线拉进常驻进程（实测弹通知的启动会把工作集从 48MB 推到 150MB 且不回落）。
    /// 结论先放进托盘悬停文案，等用户主动打开窗口（呈现层本来就要加载）再补自绘提示。
    /// </summary>
    private void SetStartupNotice(string title, string text)
    {
        _startupNoticeTitle = title;
        _startupNotice = text.Length > 200 ? text[..200] : text;
    }

    private void FlushStartupNotice()
    {
        if (_startupNotice is null)
            return;
        string title = _startupNoticeTitle ?? "RestReminder";
        string text = _startupNotice;
        _startupNoticeTitle = null;
        _startupNotice = null;
        ShowNotice(title, text);
    }

    private static string FmtElapsed(double seconds) => TimeText.Human(seconds);

    /// <summary>约每 10 秒落一次盘，兜底崩溃 / 强杀；正常退出时另有一次完整保存。</summary>
    private void SaveTimerStateIfDue(DateTime localNow)
    {
        if (!_persistTimer || _machine is null)
            return;

        DateTime utc = DateTime.UtcNow;
        if (_lastTimerSaveUtc != DateTime.MinValue &&
            (utc - _lastTimerSaveUtc).TotalSeconds < 10)
            return;

        _lastTimerSaveUtc = utc;
        TimerStateStore.Save(_machine.ExportState(localNow));
    }

    private void OnSegmentClosed(SessionRecord record)
    {
        if (_persistHistory)
            HistoryStore.Append(record);

        // 新闭合的段立刻出现在主窗口的今日时间线里，不必等下次重启
        RefreshTodayForCard();
    }

    private void OnLockChanged(bool locked)
    {
        _monitor?.SetSessionLocked(locked);
        if (!locked)
        {
            _monitor?.ResetBaseline();
            _machine?.OnResumeFromSuspend();
            _lastTickUtc = DateTime.UtcNow;
            _lastTickFrozen = false;
            AnnounceNewCycle();
        }
    }

    private void OnSuspendChanged(bool suspended)
    {
        _monitor?.SetPowerSuspended(suspended);
        if (!suspended)
        {
            _machine?.OnResumeFromSuspend();
            _lastTickUtc = DateTime.UtcNow;
            _lastTickFrozen = false;
            AnnounceNewCycle();
        }
    }

    /// <summary>长时间离岗期间完成的休息是静默的，等用户真的回来再说明进度为什么归零。</summary>
    private void AnnounceNewCycle()
    {
        if (!_newCycleNoticePending)
            return;
        _newCycleNoticePending = false;
        ShowNotice("已开始新的工作周期",
            $"检测到长时间离岗，计时已清零，重新开始 {_settings.WorkIntervalMinutes} 分钟");
    }

    private void ShowStatusCard()
    {
        EnsureStatusCard();
        var snapshot = _machine!.Snapshot;
        _statusCard!.Update(snapshot, ComputeProgress(snapshot));
        _statusCard.Show();
        _statusCard.Activate();
        RefreshTodayForCard();
        // 窗口已呈现，此时补气泡不会再额外拉起 D3D 图形栈
        FlushStartupNotice();
    }

    private void RefreshTodayForCard()
    {
        if (_statusCard is null)
            return;
        // 主窗口「今日记录」按最新在上展示；历史窗口仍使用默认的升序时间线
        _statusCard.SetToday(
            HistoryQuery.ForDay(DateTime.Today, _tracker, newestFirst: true), DateTime.Today);
    }

    /// <summary>
    /// 子窗口统一以主窗口为 Owner：任务栏只出现一个按钮、子窗口始终浮在主窗口之上、
    /// 主窗口最小化时一起收起，Alt+Tab 也不会散落成一堆互不相干的窗口。
    /// WPF 要求 Owner 已经 Show 过，所以从托盘直接打开设置 / 记录时先显示主窗口。
    /// </summary>
    private void OwnToMain(Window dialog)
    {
        if (_statusCard is null || !_statusCard.IsVisible)
            ShowStatusCard();
        if (_statusCard is not null)
            dialog.Owner = _statusCard;
    }

    private void EnsureStatusCard()
    {
        if (_statusCard is not null)
            return;

        EnsureSoftwareRendering();
        _statusCard = new StatusCardWindow();
        _statusCard.RestRequested += () =>
        {
            _machine?.ConfirmRest();
            ShowStatusCard();
        };
        _statusCard.SnoozeRequested += () => _machine?.Snooze();
        _statusCard.MeetingRequested += () => _machine?.Pause(_settings.PausePresetsMinutes[0]);
        _statusCard.ResumeRequested += () => _machine?.Resume();
        _statusCard.SettingsRequested += ShowSettings;
        _statusCard.HistoryRequested += ShowHistoryWindow;
        _statusCard.Closing += (_, args) =>
        {
            if (_exiting)
                return;
            args.Cancel = true;
            // 主窗口收进托盘时，从属对话框一起关掉，避免留下孤立窗口
            _settingsWindow?.Close();
            _historyWindow?.Close();
            _statusCard!.Hide();
            // 收进托盘是用户的主动动作，不需要任何通知：不弹系统气泡，也不弹自绘窗口。
        };
    }

    private void EnsureReminderWindow()
    {
        if (_reminder is not null)
            return;

        EnsureSoftwareRendering();
        _reminder = new ReminderWindow();
        _reminder.RestConfirmed += () =>
        {
            _monitor?.ResetBaseline();
            _machine?.ConfirmRest();
            _reminder?.Dismiss();
        };
        _reminder.SnoozeRequested += () =>
        {
            _machine?.Snooze();
            _reminder?.Dismiss();
        };
        _reminder.MeetingRequested += () =>
        {
            _machine?.Pause(_settings.PausePresetsMinutes[0]);
            _reminder?.Dismiss();
        };
        _reminder.Closing += (_, args) =>
        {
            if (_exiting)
                return;
            args.Cancel = true;
            _reminder!.Hide();
        };
    }

    private void ShowSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        EnsureSoftwareRendering();
        _settingsWindow = new SettingsWindow(_settings);
        _settingsWindow.SettingsSaved += ApplySettings;
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        OwnToMain(_settingsWindow);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ShowHistoryWindow()
    {
        if (_historyWindow is not null)
        {
            _historyWindow.Activate();
            _historyWindow.Refresh();
            return;
        }

        EnsureSoftwareRendering();
        _historyWindow = new HistoryWindow(_tracker);
        _historyWindow.Closed += (_, _) => _historyWindow = null;
        OwnToMain(_historyWindow);
        _historyWindow.Show();
        _historyWindow.Activate();
    }

    private void ApplySettings(ReminderSettings next)
    {
        _settings = next.Validate();
        SettingsStore.Save(_settings);
        _machine?.ReloadSettings(_settings);
        if (_tray is not null)
            _tray.PausePresets = _settings.PausePresetsMinutes;
        if (_timer is not null)
            _timer.Interval = TimeSpan.FromSeconds(_settings.SampleIntervalSeconds);
        ApplyAutoStart(_settings.StartWithWindows);
        if (_machine is not null)
            UpdateUI(_machine.Snapshot);
        ShowNotice("设置已保存", "新参数已立即生效");
    }

    private static void ApplyAutoStart(bool enabled) =>
        RestReminder.Core.AutoStartManager.Apply(enabled);

    /// <summary>
    /// 全程序唯一的通知出口：只弹软件自绘窗口，绝不再发系统托盘气泡（NIF_INFO）。
    /// 正在显示渐进提醒时不叠加普通提示，避免两个自绘窗口互相遮挡；反过来
    /// 提醒到达时会由 Present() 直接覆盖普通提示，保证提醒永远优先。
    /// </summary>
    private void ShowNotice(string title, string text)
    {
        if (_reminder is not null && _reminder.IsVisible && !_reminder.IsNoticeMode)
            return;

        EnsureReminderWindow();
        _reminder!.PresentNotice(title, text.Length > 200 ? text[..200] : text);
    }

    private void ExitApplication()
    {
        _exiting = true;
        _timer?.Stop();

        DateTime now = DateTime.Now;
        if (_persistTimer && _machine is not null)
            TimerStateStore.Save(_machine.ExportState(now));
        _tracker?.Close(now);
        _historyWindow?.Close();
        _reminder?.CloseForExit();
        _statusCard?.CloseForExit();
        _settingsWindow?.Close();
        _tray?.Dispose();
        _tray = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _timer?.Stop();
        _tray?.Dispose();
        _window?.Dispose();
        if (_ownsMutex)
        {
            _singleInstance?.ReleaseMutex();
            _ownsMutex = false;
        }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
