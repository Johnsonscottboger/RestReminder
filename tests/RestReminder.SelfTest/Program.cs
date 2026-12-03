using System.Runtime.InteropServices;
using RestReminder.Core;

Console.WriteLine("RestReminder state machine self-test");
Console.WriteLine(new string('-', 58));

var failures = new List<string>();
int total = 0;

void Check(string name, bool condition)
{
    total++;
    if (condition)
        Console.WriteLine("  PASS  " + name);
    else
    {
        Console.WriteLine("  FAIL  " + name);
        failures.Add(name);
    }
}

static void Advance(
    ReminderStateMachine machine,
    int seconds,
    Func<int, bool>? activity = null,
    bool dnd = false,
    bool locked = false)
{
    // 模拟 GetLastInputInfo 的真实读数：连续无输入时逐秒增长，一有输入立刻归零。
    // 状态机现在直接用这个读数判定离开 / 回来，所以自测也必须用同一口径。
    double idle = 0;
    for (int i = 0; i < seconds; i++)
    {
        bool active = activity?.Invoke(i) ?? false;
        idle = active ? 0 : idle + 1;
        machine.Tick(1, new ActivitySample
        {
            HasActivity = active,
            IdleSeconds = idle,
            AutoDndActive = dnd,
            SessionLocked = locked
        });
    }
}

// 缩短周期便于快速验证：工作 2 分钟 / 休息 1 分钟 / 重复提醒 1 分钟
static ReminderSettings Fast() => new()
{
    WorkIntervalMinutes = 2,
    RestDurationMinutes = 1,
    NagIntervalMinutes = 1,
    RestGraceSeconds = 5,
    SnoozeMinutes = 1,
    AutoDnd = true
};

// 每 20 秒一次轻微活动：空闲永远达不到休息阈值，模拟"人一直坐着但有停顿"
static bool SittingWithPauses(int i) => i % 20 == 0;

Console.WriteLine("[1] 活跃累计与触发");
{
    var m = new ReminderStateMachine(Fast());
    int triggered = 0;
    m.ReminderTriggered += _ => triggered++;
    Advance(m, 125, SittingWithPauses);
    Check("短空闲仍按工作中处理，账户能攒满并触发提醒",
        triggered == 1 && m.Snapshot.State == ReminderState.Reminding);
    Check("进入监督态后账户停止入账",
        m.Snapshot.ActiveElapsed == TimeSpan.FromSeconds(120));
}

Console.WriteLine("[2] 自然休息（未提醒就离开）");
{
    var m = new ReminderStateMachine(Fast());
    int triggered = 0, completed = 0;
    m.ReminderTriggered += _ => triggered++;
    m.RestCompleted += () => completed++;
    Advance(m, 70);
    Check("连续空闲达标自动清零，不触发提醒",
        m.Snapshot.ActiveElapsed == TimeSpan.Zero && triggered == 0);
    Check("休息完成事件只触发一次，不会因持续无人操作而重复",
        completed == 1);
}

Console.WriteLine("[3] 未休息时的循环提醒");
{
    var m = new ReminderStateMachine(Fast());
    var levels = new List<int>();
    m.ReminderTriggered += level => levels.Add(level);
    Advance(m, 125, SittingWithPauses);
    Advance(m, 65, SittingWithPauses);
    Check("按间隔重复提醒并升级等级",
        levels.Count >= 2 && levels[1] == 2 && m.Snapshot.NagCount >= 1);
    Check("监督态 Hint 含离岗进度与提醒次数",
        m.Snapshot.Hint.Contains("离岗") && m.Snapshot.Hint.Contains("已提醒"));
}

Console.WriteLine("[4] 自动休息判定");
{
    var m = new ReminderStateMachine(Fast());
    int completed = 0;
    m.RestCompleted += () => completed++;
    Advance(m, 125, SittingWithPauses);
    Advance(m, 62);
    Check("连续无输入达标后完成休息，清零并进入下一周期",
        completed == 1 &&
        m.Snapshot.State == ReminderState.Working &&
        m.Snapshot.ActiveElapsed == TimeSpan.Zero);
}

Console.WriteLine("[5] 混合判定：手动确认 + 容差");
{
    var m = new ReminderStateMachine(Fast());
    Advance(m, 125, SittingWithPauses);
    Check("点「我去休息了」进入 Resting",
        m.ConfirmRest() && m.Snapshot.State == ReminderState.Resting);
    Advance(m, 4, _ => true);
    Check("零星输入在 15s 容差内不打断休息",
        m.Snapshot.State == ReminderState.Resting);
    Advance(m, 61);
    Check("手动确认路径同样能完成休息",
        m.Snapshot.State == ReminderState.Working && m.Snapshot.ActiveElapsed == TimeSpan.Zero);
}
{
    var m = new ReminderStateMachine(Fast());
    Advance(m, 125, SittingWithPauses);
    m.ConfirmRest();
    Advance(m, 8, _ => true);
    Check("持续操作超过容差退回监督态",
        m.Snapshot.State == ReminderState.Reminding);
}

Console.WriteLine("[6] 临时关闭（会议）");
{
    var m = new ReminderStateMachine(Fast());
    Advance(m, 60, SittingWithPauses);
    var before = m.Snapshot.ActiveElapsed;
    m.Pause(1);
    Advance(m, 30, i => i % 5 == 0);
    Check("暂停期间账户冻结且状态为 Paused",
        m.Snapshot.State == ReminderState.Paused && m.Snapshot.ActiveElapsed == before);
    Advance(m, 30, i => i % 5 == 0);
    Check("暂停到点自动恢复且账户保持不变",
        m.Snapshot.State == ReminderState.Working && m.Snapshot.ActiveElapsed == before);
}
{
    var m = new ReminderStateMachine(Fast());
    m.PauseIndefinitely();
    Advance(m, 300, i => i % 5 == 0);
    Check("直到手动恢复的勿扰不会自动恢复", m.Snapshot.State == ReminderState.Paused);
    m.Resume();
    Check("手动恢复生效", m.Snapshot.State == ReminderState.Working);
}

Console.WriteLine("[7] 锁屏与自动勿扰");
{
    var m = new ReminderStateMachine(Fast());
    Advance(m, 30, _ => true, locked: true);
    Check("锁屏期间不累计且展示 Locked",
        m.Snapshot.State == ReminderState.Locked && m.Snapshot.ActiveElapsed == TimeSpan.Zero);
    Advance(m, 30, _ => true, dnd: true);
    Check("演示 / 全屏自动勿扰只暂缓提醒，账户照常累计",
        m.Snapshot.AutoDndActive && !m.Snapshot.Frozen
        && m.Snapshot.ActiveElapsed == TimeSpan.FromSeconds(30));
}

Console.WriteLine("[8] 稍后提醒与跳过本次");
{
    var m = new ReminderStateMachine(Fast());
    var levels = new List<int>();
    m.ReminderTriggered += level => levels.Add(level);
    Advance(m, 125, SittingWithPauses);
    m.Snooze();
    Advance(m, 59, SittingWithPauses);
    Check("稍后提醒期间不重复打扰", levels.Count == 1);
    m.SkipOnce();
    Check("跳过本次回到 Working 并清零账户",
        m.Snapshot.State == ReminderState.Working && m.Snapshot.ActiveElapsed == TimeSpan.Zero);
}

Console.WriteLine("[9] 配置热加载");
{
    var m = new ReminderStateMachine(Fast());
    Advance(m, 90, SittingWithPauses);
    m.ReloadSettings(new ReminderSettings { WorkIntervalMinutes = 1 });
    Check("缩短工作时长后账户被收敛到新阈值",
        m.Snapshot.ActiveElapsed <= TimeSpan.FromSeconds(60));
}

Console.WriteLine("[10] 本机 Win32 采样能力");
{
    var (ok, detail) = PlatformProbe.Run();
    Check("GetLastInputInfo / SHQueryUserNotificationState 可调用：" + detail, ok);
}

Console.WriteLine("[11] 开机自启入口路径校验");
{
    Check("安装目录路径可作为自启入口",
        AutoStartManager.IsStableExecutable(@"D:\Apps\RestReminder\RestReminder.exe"));
    Check("bin/Release 构建产物被拒绝",
        !AutoStartManager.IsStableExecutable(@"D:\trace\RestReminder\src\RestReminder\bin\Release\net10.0-windows\RestReminder.exe"));
    Check("publish-opt 诊断产物被拒绝",
        !AutoStartManager.IsStableExecutable(@"D:\trace\RestReminder\publish-opt\RestReminder.exe"));
    Check("空路径与非 exe 被拒绝",
        !AutoStartManager.IsStableExecutable(null) && !AutoStartManager.IsStableExecutable("readme.txt"));
    Check("含空格路径加引号且不重复加",
        AutoStartManager.Quote(@"C:\Program Files\Rest Reminder\app.exe") == "\"C:\\Program Files\\Rest Reminder\\app.exe\""
        && AutoStartManager.Quote("\"D:\\a b\\app.exe\"") == "\"D:\\a b\\app.exe\"");
    string? before = AutoStartManager.CurrentCommand();
    AutoStartManager.Apply(true, @"D:\trace\RestReminder\publish-opt\RestReminder.exe");
    Check("构建目录实例不改写已注册的自启入口",
        AutoStartManager.CurrentCommand() == before);
}

Console.WriteLine("[12] 工作 / 休息区间切分");
{
    static StateSnapshot Snap(ReminderState state) => StateSnapshot.Empty with { State = state };
    DateTime t0 = new(2026, 11, 16, 9, 0, 0);
    var closed = new List<SessionRecord>();
    var tracker = new SessionTracker();
    tracker.SegmentClosed += closed.Add;
    tracker.Start(t0, ReminderState.Working);

    tracker.Observe(t0.AddMinutes(5), Snap(ReminderState.Working));
    tracker.Observe(t0.AddMinutes(10), Snap(ReminderState.Reminding));
    Check("工作与监督态同属一段工作", closed.Count == 0);

    tracker.Observe(t0.AddMinutes(12), Snap(ReminderState.Resting));
    Check("切入休息时闭合工作段",
        closed.Count == 1 && closed[0].Kind == SessionKind.Work
        && closed[0].Start == t0 && closed[0].End == t0.AddMinutes(12));

    tracker.Observe(t0.AddMinutes(17), Snap(ReminderState.Working));
    Check("休息段起止与时长正确",
        closed.Count == 2 && closed[1].Kind == SessionKind.Rest
        && closed[1].Duration == TimeSpan.FromMinutes(5));

    tracker.Observe(t0.AddMinutes(20), Snap(ReminderState.Paused));
    tracker.Observe(t0.AddMinutes(25), Snap(ReminderState.Locked));
    tracker.Observe(t0.AddMinutes(28), Snap(ReminderState.Working));
    Check("暂停与锁屏各自独立成段",
        closed.Count == 5 && closed[3].Kind == SessionKind.Paused
        && closed[4].Kind == SessionKind.Locked);

    var open = tracker.CurrentOpen(t0.AddMinutes(30));
    Check("进行中段可读且标记 IsOpen",
        open is not null && open.IsOpen && open.Kind == SessionKind.Work);

    tracker.Close(t0.AddMinutes(32));
    Check("退出时闭合最后一段", closed.Count == 6);
}

Console.WriteLine("[13] 自然休息回溯切段");
{
    DateTime t0 = new(2026, 11, 16, 14, 0, 0);
    var closed = new List<SessionRecord>();
    var tracker = new SessionTracker();
    tracker.SegmentClosed += closed.Add;
    tracker.Start(t0, ReminderState.Working);
    tracker.Observe(t0.AddMinutes(30), StateSnapshot.Empty with { State = ReminderState.Working });
    tracker.MarkNaturalRest(t0.AddMinutes(35), TimeSpan.FromMinutes(5));
    Check("自然休息从工作段尾部切出 Rest",
        closed.Count == 2 && closed[0].Kind == SessionKind.Work
        && closed[0].End == t0.AddMinutes(30)
        && closed[1].Kind == SessionKind.Rest
        && closed[1].Duration == TimeSpan.FromMinutes(5));
    Check("休息后重开工作段",
        tracker.CurrentOpen(t0.AddMinutes(40))!.Start == t0.AddMinutes(35));

    tracker.Observe(t0.AddMinutes(42), StateSnapshot.Empty with { State = ReminderState.Resting });
    tracker.MarkNaturalRest(t0.AddMinutes(47), TimeSpan.FromMinutes(5));
    Check("手动休息不会重复插入休息段", closed.Count == 3);
}

Console.WriteLine("[14] 状态机区分自然休息与手动休息");
{
    var naturalMachine = new ReminderStateMachine(Fast());
    RestCompletion? natural = null;
    naturalMachine.RestRecorded += c => natural = c;
    Advance(naturalMachine, 70, _ => false);
    Check("自然休息上报 WasResting=false 且时长达标",
        natural is not null && !natural.WasResting && natural.DurationSeconds >= 60);

    var manualMachine = new ReminderStateMachine(Fast());
    RestCompletion? manual = null;
    manualMachine.RestRecorded += c => manual = c;
    manualMachine.ConfirmRest();
    Advance(manualMachine, 70, _ => false);
    Check("手动休息上报 WasResting=true", manual is not null && manual.WasResting);
}

Console.WriteLine("[15] 历史记录按天存储与查询");
{
    string dir = Path.Combine(Path.GetTempPath(),
        "RestReminder.HistoryTest." + Guid.NewGuid().ToString("N"));
    string original = HistoryStore.HistoryDirectory;
    HistoryStore.HistoryDirectory = dir;
    try
    {
        DateTime d = new(2026, 11, 16, 9, 0, 0);
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Work, Start = d, End = d.AddMinutes(25)
        });
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Rest, Start = d.AddMinutes(25), End = d.AddMinutes(30)
        });
        var loaded = HistoryStore.Load(d);
        Check("按天写入并可查询两段",
            loaded.Count == 2 && loaded[0].Kind == SessionKind.Work
            && loaded[1].Kind == SessionKind.Rest);
        Check("可用日期列表包含该天", HistoryStore.AvailableDates().Contains(d.Date));

        DateTime night = new(2026, 11, 16, 23, 50, 0);
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Locked, Start = night, End = night.AddMinutes(20)
        });
        Check("跨午夜区间拆分到两天",
            HistoryStore.Load(night.Date).Count == 3
            && HistoryStore.Load(night.Date.AddDays(1)).Count == 1);
    }
    finally
    {
        HistoryStore.HistoryDirectory = original;
        try { Directory.Delete(dir, true); } catch { }
    }
}

Console.WriteLine("[16] 主窗口今日记录查询口径");
{
    string dir = Path.Combine(Path.GetTempPath(),
        "RestReminder.QueryTest." + Guid.NewGuid().ToString("N"));
    string original = HistoryStore.HistoryDirectory;
    HistoryStore.HistoryDirectory = dir;
    try
    {
        DateTime today = DateTime.Today;
        DateTime a = today.AddHours(9);
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Work, Start = a, End = a.AddMinutes(40)
        });
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Rest, Start = a.AddMinutes(40), End = a.AddMinutes(45)
        });

        var archived = HistoryQuery.ForDay(today);
        Check("归档查询返回两段且不含进行中段",
            archived.Count == 2 && archived.All(r => !r.IsOpen));

        var tracker = new SessionTracker();
        tracker.Start(a.AddMinutes(45), ReminderState.Working);
        var live = HistoryQuery.ForDay(today, tracker);
        Check("今日查询合并内存中的进行中段且按开始时间排序",
            live.Count == 3 && live[2].IsOpen && live[2].Kind == SessionKind.Work
            && live[0].Start <= live[1].Start && live[1].Start <= live[2].Start);

        Check("主窗口与历史窗口共用同一套汇总口径",
            Math.Abs(HistoryQuery.TotalMinutes(archived, SessionKind.Work) - 40) < 0.001
            && Math.Abs(HistoryQuery.TotalMinutes(archived, SessionKind.Rest) - 5) < 0.001
            && HistoryQuery.CompletedRests(archived) == 1
            && HistoryQuery.CompletedRests(live) == 1);

        Check("总时长格式化跨小时", HistoryQuery.FormatTotal(125) == "2 小时 5 分"
            && HistoryQuery.FormatTotal(5) == "5 分");

        var newestFirst = HistoryQuery.ForDay(today, tracker, newestFirst: true);
        Check("主窗口今日记录最新在上，进行中段排第一行",
            newestFirst.Count == 3 && newestFirst[0].IsOpen
            && newestFirst[0].Start >= newestFirst[1].Start
            && newestFirst[1].Start >= newestFirst[2].Start
            && newestFirst[1].Kind == SessionKind.Rest
            && newestFirst[2].Kind == SessionKind.Work);

        Check("倒序只改变展示顺序，汇总数字与升序视图完全一致",
            Math.Abs(HistoryQuery.TotalMinutes(newestFirst, SessionKind.Work)
                     - HistoryQuery.TotalMinutes(live, SessionKind.Work)) < 0.001
            && Math.Abs(HistoryQuery.TotalMinutes(newestFirst, SessionKind.Rest)
                        - HistoryQuery.TotalMinutes(live, SessionKind.Rest)) < 0.001
            && HistoryQuery.CompletedRests(newestFirst) == HistoryQuery.CompletedRests(live)
            && newestFirst.Count == live.Count);

        var open = live[2];
        var notified = new List<string>();
        open.PropertyChanged += (_, args) => notified.Add(args.PropertyName ?? string.Empty);
        open.End = open.End.AddSeconds(1);
        Check("进行中段 End 推进会通知时长与结束列（列表无需重建）",
            notified.Contains("DurationText") && notified.Contains("EndText")
            && notified.Contains("Duration"));

        DateTime yesterday = today.AddDays(-1);
        DateTime b = yesterday.AddHours(9);
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Work, Start = b, End = b.AddMinutes(10)
        });
        HistoryStore.Append(new SessionRecord
        {
            Kind = SessionKind.Rest, Start = b, End = b.AddMinutes(15)
        });
        var tied = HistoryQuery.ForDay(yesterday, null, newestFirst: true);
        Check("开始时间相同时，后写入的段仍排在前面",
            tied.Count == 2 && tied[0].Kind == SessionKind.Rest
            && tied[1].Kind == SessionKind.Work);
    }
    finally
    {
        HistoryStore.HistoryDirectory = original;
        try { Directory.Delete(dir, true); } catch { }
    }
}

Console.WriteLine("[17] 时间统计边界使用真实活动检测");
{
    static StateSnapshot Snap(ReminderState state) => StateSnapshot.Empty with { State = state };
    static ActivitySample Idle(double seconds) => new() { HasActivity = false, IdleSeconds = seconds };
    static ActivitySample Active(double idle = 0.5) => new() { HasActivity = true, IdleSeconds = idle };

    const double threshold = 300; // 5 分钟只作「是否算离开」的门槛
    DateTime t0 = new(2026, 11, 16, 14, 0, 0);
    var closed = new List<SessionRecord>();
    var tracker = new SessionTracker();
    tracker.SegmentClosed += closed.Add;
    tracker.Start(t0, ReminderState.Working);

    tracker.Observe(t0.AddMinutes(30), Snap(ReminderState.Working), Active(), threshold);
    Check("持续活动时不切段", closed.Count == 0);

    // 14:35:00 系统真实空闲 300s → 最后一次输入是 14:30:00
    tracker.Observe(t0.AddMinutes(35), Snap(ReminderState.Working), Idle(300), threshold);
    Check("工作→休息：起点锚到最后一次键鼠输入，而非 now 减固定时长",
        closed.Count == 1 && closed[0].Kind == SessionKind.Work
        && closed[0].End == t0.AddMinutes(30)
        && tracker.CurrentOpen(t0.AddMinutes(35))!.Start == t0.AddMinutes(30));

    // 状态机此时已判定「休息完成」切回 Working，但人还没回来（真实空闲 480s）
    tracker.Observe(t0.AddMinutes(38), Snap(ReminderState.Working), Idle(480), threshold);
    Check("休息完成后继续空闲仍算休息，不被固定 5 分钟切回工作",
        closed.Count == 1
        && tracker.CurrentOpen(t0.AddMinutes(38))!.Kind == SessionKind.Rest);

    DateTime backAt = t0.AddMinutes(42).AddSeconds(30);
    tracker.Observe(backAt, Snap(ReminderState.Working), Active(), threshold);
    Check("休息→工作：终点锚到真实回来时刻，时长是实际离开时长",
        closed.Count == 2 && closed[1].Kind == SessionKind.Rest
        && Math.Abs(closed[1].Duration.TotalMinutes - 12.5) < 0.02
        && tracker.CurrentOpen(backAt)!.Kind == SessionKind.Work);

    DateTime t2 = t0.AddHours(2);
    var closed2 = new List<SessionRecord>();
    var tracker2 = new SessionTracker();
    tracker2.SegmentClosed += closed2.Add;
    tracker2.Start(t2, ReminderState.Reminding);
    tracker2.Observe(t2.AddSeconds(1), Snap(ReminderState.Resting), Active(), threshold);
    tracker2.Observe(t2.AddMinutes(5), Snap(ReminderState.Resting), Idle(299), threshold);
    Check("手动确认后未达门槛不提前记休息", closed2.Count == 0);

    tracker2.Observe(t2.AddMinutes(5).AddSeconds(1), Snap(ReminderState.Resting), Idle(300), threshold);
    Check("手动休息的起点回溯到按钮点击时刻",
        closed2.Count == 1 && closed2[0].Kind == SessionKind.Work
        && Math.Abs((closed2[0].End - t2).TotalSeconds) < 2);

    tracker2.Observe(t2.AddMinutes(6), Snap(ReminderState.Paused), Idle(360), threshold);
    Check("显式勿扰状态优先于活动检测",
        closed2.Count == 2 && closed2[1].Kind == SessionKind.Rest);
    tracker2.Observe(t2.AddMinutes(8), Snap(ReminderState.Locked), Idle(480), threshold);
    Check("锁屏独立成段",
        closed2.Count == 3 && closed2[2].Kind == SessionKind.Paused
        && tracker2.CurrentOpen(t2.AddMinutes(8))!.Kind == SessionKind.Locked);
}

Console.WriteLine("[18] 计时状态导出与恢复");
{
    var state = new TimerState
    {
        SavedAt = new DateTime(2026, 11, 16, 14, 0, 0),
        ActiveSeconds = 1234,
        IdleSeconds = 42,
        GraceUsedSeconds = 3,
        NagTimerSeconds = 17,
        SnoozeRemainingSeconds = 8,
        PauseRemainingSeconds = -1, // 勿扰直到手动恢复
        NagCount = 2,
        RemindLevel = 3,
        AwayFromKeyboard = true,
        State = ReminderState.Paused,
        StateBeforePause = ReminderState.Resting
    };

    var machine = new ReminderStateMachine(new ReminderSettings());
    machine.RestoreState(state);
    var back = machine.ExportState(state.SavedAt);
    Check("往返保存全部计时量（含无限暂停编码）",
        back.ActiveSeconds == 1234 && back.IdleSeconds == 42
        && back.GraceUsedSeconds == 3 && back.NagTimerSeconds == 17
        && back.SnoozeRemainingSeconds == 8 && back.PauseRemainingSeconds == -1
        && back.NagCount == 2 && back.RemindLevel == 3
        && back.AwayFromKeyboard && back.State == ReminderState.Paused
        && back.StateBeforePause == ReminderState.Resting);
    Check("恢复后保留「最后一次在电脑前」锚点",
        back.LastActiveAt == state.SavedAt);
    Check("恢复后快照反映上次状态", machine.Snapshot.State == ReminderState.Paused);

    var small = new ReminderStateMachine(Fast()); // 工作间隔 120 秒
    small.RestoreState(state);
    Check("恢复时按当前配置 clamp 账户", small.ExportState(DateTime.Now).ActiveSeconds == 120);

    var locked = new TimerState { SavedAt = DateTime.Now, State = ReminderState.Locked, ActiveSeconds = 10 };
    locked.Sanitize();
    Check("展示态 Locked 不被当作内部状态恢复", locked.State == ReminderState.Working);

    var broken = new TimerState
    {
        SavedAt = DateTime.Now,
        ActiveSeconds = double.NaN,
        PauseRemainingSeconds = double.PositiveInfinity,
        NagCount = -5
    };
    broken.Sanitize();
    Check("损坏数值被收敛",
        broken.ActiveSeconds == 0 && broken.PauseRemainingSeconds == -1 && broken.NagCount == 0);

    Check("全零状态不打扰用户",
        !new TimerState { SavedAt = DateTime.Now }.HasMeaningfulProgress);
    Check("有累计时长时值得询问", state.HasMeaningfulProgress);
}

Console.WriteLine("[19] 计时快照持久化");
{
    string dir = Path.Combine(Path.GetTempPath(),
        "RestReminder.TimerStateTest." + Guid.NewGuid().ToString("N"));
    string original = TimerStateStore.StateDirectory;
    TimerStateStore.StateDirectory = dir;
    try
    {
        Check("无状态文件时不询问", TimerStateStore.Load() is null);

        TimerStateStore.Save(new TimerState
        {
            SavedAt = new DateTime(2026, 11, 16, 14, 0, 0),
            ActiveSeconds = 765,
            State = ReminderState.Reminding,
            NagCount = 1
        });
        var loaded = TimerStateStore.Load();
        Check("保存后可完整读回",
            loaded is not null && loaded.ActiveSeconds == 765
            && loaded.State == ReminderState.Reminding && loaded.NagCount == 1);

        TimerStateStore.Save(new TimerState { SavedAt = DateTime.Now, ActiveSeconds = 10 });
        Check("再次保存是覆盖而非追加", TimerStateStore.Load()!.ActiveSeconds == 10);

        TimerStateStore.Clear();
        Check("选择重新计时后快照被删除", TimerStateStore.Load() is null);

        File.WriteAllText(TimerStateStore.StatePath, "{ broken json");
        Check("损坏文件回落为无状态", TimerStateStore.Load() is null);
    }
    finally
    {
        TimerStateStore.StateDirectory = original;
        try { Directory.Delete(dir, true); } catch { }
    }
}

Console.WriteLine("[20] 回归：自动勿扰 / 系统免打扰不再吞掉久坐计时");
{
    // 现场复现：全屏演示或专注助手一直开着，用户其实一直在敲键盘。
    // 旧实现把 AutoDnd 当成「整个状态机冻结」，账户一秒不涨，提醒永远不会来。
    var m = new ReminderStateMachine(Fast());
    int triggered = 0;
    m.ReminderTriggered += _ => triggered++;
    Advance(m, 125, SittingWithPauses, dnd: true);
    Check("勿扰持续期间账户照常累计，到点仍进入监督态",
        triggered == 1 && m.Snapshot.State == ReminderState.Reminding
        && m.Snapshot.ActiveElapsed == TimeSpan.FromSeconds(120));
    Check("勿扰只标记展示抑制，不再冻结检测",
        m.Snapshot.AutoDndActive && !m.Snapshot.Frozen);
}
{
    // 系统判「用户不在」且持续抑制通知：真实空闲仍要能被识别成一次自然休息，
    // 账户清零重开周期，而不是让空闲计时一起停住、留下补不回的黑洞。
    var m = new ReminderStateMachine(Fast());
    int completed = 0;
    m.RestCompleted += () => completed++;
    for (int i = 1; i <= 65; i++)
        m.Tick(1, new ActivitySample
        {
            HasActivity = false,
            IdleSeconds = i,
            AutoDndActive = true
        });
    Check("勿扰期间真实空闲仍能完成休息并清零账户",
        completed == 1 && m.Snapshot.ActiveElapsed == TimeSpan.Zero);
}
{
    // 定时器被系统节流：一次 Tick 携带 40 秒墙钟。账户按真实 delta 入账，
    // 空闲判定也不会因为跳变而漏掉。
    var m = new ReminderStateMachine(Fast());
    for (int i = 0; i < 3; i++)
        m.Tick(40, new ActivitySample { HasActivity = true, IdleSeconds = 0.2 });
    Check("墙钟跳变时账户按真实 delta 入账",
        m.Snapshot.State == ReminderState.Reminding
        && m.Snapshot.ActiveElapsed == TimeSpan.FromSeconds(120));
}

Console.WriteLine("[21] 回归：隔夜锁屏不继承昨天的半程计时");
{
    // 现场复现：17:07 开始坐，17:30 锁屏下班，第二天 09:01 解锁。
    // 旧实现把锁屏当成「时间暂停」，账户冻结但不清零，解锁后接着累加，
    // 于是 60 分钟周期里今天只坐 38 分钟就被提醒。
    var m = new ReminderStateMachine(Fast());
    int completed = 0;
    m.RestCompleted += () => completed++;
    DateTime t0 = new(2026, 11, 17, 17, 0, 0);

    for (int i = 0; i < 90; i++)
        m.Tick(1, new ActivitySample { HasActivity = i % 20 == 0, IdleSeconds = i % 20 },
            t0.AddSeconds(i));
    Check("下班前账户已攒到 90 秒",
        Math.Abs(m.Snapshot.ActiveElapsed.TotalSeconds - 90) < 0.01);

    // 锁屏后 OS 空闲读数照常增长，一路涨到几小时（这里用 400 秒覆盖 60 秒门槛）
    for (int i = 1; i <= 400; i++)
        m.Tick(1, new ActivitySample
        {
            HasActivity = false, IdleSeconds = 10 + i, SessionLocked = true
        }, t0.AddSeconds(90 + i));
    Check("隔夜锁屏被判定为一次休息，账户清零",
        completed == 1 && m.Snapshot.ActiveElapsed == TimeSpan.Zero);
    Check("锁屏期间仍展示 Locked", m.Snapshot.State == ReminderState.Locked);

    for (int i = 1; i <= 400; i++)
        m.Tick(1, new ActivitySample
        {
            HasActivity = false, IdleSeconds = 410 + i, SessionLocked = true
        }, t0.AddSeconds(490 + i));
    Check("整夜只完成一次休息，不重复触发完成事件", completed == 1);

    // 解锁：ActivityMonitor.ResetBaseline 会把空闲锚回 0
    m.OnResumeFromSuspend();
    for (int i = 0; i < 10; i++)
        m.Tick(1, new ActivitySample { HasActivity = true, IdleSeconds = 0.1 },
            t0.AddSeconds(900 + i));
    Check("解锁后从 0 开始，只累计解锁之后的时长",
        m.Snapshot.State == ReminderState.Working
        && Math.Abs(m.Snapshot.ActiveElapsed.TotalSeconds - 10) < 0.01);
}
{
    var m = new ReminderStateMachine(Fast());
    int completed = 0;
    m.RestCompleted += () => completed++;
    for (int i = 0; i < 90; i++)
        m.Tick(1, new ActivitySample { HasActivity = i % 20 == 0, IdleSeconds = i % 20 });
    double before = m.Snapshot.ActiveElapsed.TotalSeconds;
    for (int i = 1; i <= 30; i++)
        m.Tick(1, new ActivitySample
        {
            HasActivity = false, IdleSeconds = 10 + i, SessionLocked = true
        });
    Check("接水 30 秒的短锁屏不清零，账户保持冻结",
        completed == 0
        && Math.Abs(m.Snapshot.ActiveElapsed.TotalSeconds - before) < 0.01
        && m.Snapshot.State == ReminderState.Locked);
}
{
    // 反向边界：通宵写代码跨过 00:00，人一直没离开，不能因为换了一天就清零。
    var m = new ReminderStateMachine(Fast());
    int completed = 0;
    m.RestCompleted += () => completed++;
    DateTime t0 = new(2026, 11, 17, 23, 50, 0);
    for (int i = 0; i < 1200; i++)
        m.Tick(1, new ActivitySample { HasActivity = i % 20 == 0, IdleSeconds = i % 20 },
            t0.AddSeconds(i));
    Check("通宵连续工作跨午夜不清零，到点照常进入监督态",
        completed == 0 && m.Snapshot.State == ReminderState.Reminding
        && Math.Abs(m.Snapshot.ActiveElapsed.TotalSeconds - 120) < 0.01);
}
{
    var m = new ReminderStateMachine(Fast());
    DateTime t0 = new(2026, 11, 17, 17, 0, 0);
    m.Tick(1, new ActivitySample { HasActivity = true, IdleSeconds = 0.1 }, t0);
    m.Tick(1, new ActivitySample { HasActivity = true, IdleSeconds = 0.1 }, t0.AddSeconds(1));
    for (int i = 1; i <= 400; i++)
        m.Tick(1, new ActivitySample
        {
            HasActivity = false, IdleSeconds = i, SessionLocked = true
        }, t0.AddSeconds(1 + i));
    var exported = m.ExportState(t0.AddSeconds(10000));
    Check("锁屏期间 LastActiveAt 停在锁定前时刻，不被 SavedAt 覆盖",
        exported.LastActiveAt == t0.AddSeconds(1)
        && exported.SavedAt == t0.AddSeconds(10000));
}

Console.WriteLine("[22] 计时快照离岗判定与旧格式兼容");
{
    DateTime now = new(2026, 11, 18, 9, 0, 0);
    var overnight = new TimerState
    {
        // 锁屏期间 SavedAt 每 10 秒照常刷新，看起来「距今 1 分钟」
        SavedAt = now.AddMinutes(-1),
        LastActiveAt = now.AddHours(-15.5),
        ActiveSeconds = 1365
    };
    Check("隔夜快照按 LastActiveAt 判为过期（不弹询问框）",
        overnight.IsStale(now) && overnight.AwayDuration(now).TotalHours > 15);
    Check("SavedAt 不再被误当成离岗锚点",
        overnight.LastActiveAnchor == now.AddHours(-15.5));

    var shortRestart = new TimerState
    {
        SavedAt = now.AddMinutes(-1),
        LastActiveAt = now.AddMinutes(-1),
        ActiveSeconds = 1365
    };
    Check("崩溃后 1 分钟重启仍会询问继续 / 重新计时",
        !shortRestart.IsStale(now));

    Check("缺锚点的旧对象回退 SavedAt",
        !new TimerState { SavedAt = now, ActiveSeconds = 100 }.IsStale(now));

    string dir = Path.Combine(Path.GetTempPath(),
        "RestReminder.StaleTest." + Guid.NewGuid().ToString("N"));
    string original = TimerStateStore.StateDirectory;
    TimerStateStore.StateDirectory = dir;
    try
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TimerStateStore.StatePath,
            "{\"Version\":1,\"SavedAt\":\"2026-11-17T17:30:00\",\"ActiveSeconds\":1365,\"State\":\"Working\"}");
        Check("V1 旧快照被丢弃，升级后不会继承昨天的账户",
            TimerStateStore.Load() is null);

        TimerStateStore.Save(new TimerState { SavedAt = now, ActiveSeconds = 100 });
        var loaded = TimerStateStore.Load();
        Check("V2 快照缺锚点时自动补 SavedAt 并可正常读回",
            loaded is not null && loaded.LastActiveAt == now && loaded.ActiveSeconds == 100);

        File.WriteAllText(TimerStateStore.StatePath,
            "{\"Version\":2,\"SavedAt\":\"2026-11-18T09:00:00\",\"ActiveSeconds\":100}");
        Check("V2 但没有锚点的残缺文件同样不可信",
            TimerStateStore.Load() is null);

        TimerStateStore.Save(overnight);
        Check("隔夜快照能读回且仍被判过期", TimerStateStore.Load()!.IsStale(now));
    }
    finally
    {
        TimerStateStore.StateDirectory = original;
        try { Directory.Delete(dir, true); } catch { }
    }
}

Console.WriteLine("[23] 时长文本人性化：不再出现 541 分 27 秒");
{
    Check("541 分 27 秒 → 9 小时 1 分 27 秒",
        TimeText.Human(TimeSpan.FromSeconds(541 * 60 + 27)) == "9 小时 1 分 27 秒");
    Check("零值单位自动省略",
        TimeText.Human(TimeSpan.FromHours(1)) == "1 小时"
        && TimeText.Human(TimeSpan.FromMinutes(1)) == "1 分"
        && TimeText.Human(TimeSpan.FromSeconds(45)) == "45 秒");
    Check("跨小时但不整分、超 24 小时都保留小时",
        TimeText.Human(TimeSpan.FromSeconds(3600 + 27)) == "1 小时 27 秒"
        && TimeText.Human(TimeSpan.FromHours(25)) == "25 小时");
    Check("零与负数收敛为 0 秒",
        TimeText.Human(TimeSpan.Zero) == "0 秒"
        && TimeText.Human(TimeSpan.FromSeconds(-8)) == "0 秒"
        && TimeText.Human(double.NaN) == "0 秒");
    Check("圆环大数字用 HH:MM:SS，小时显式写出",
        TimeText.Clock(TimeSpan.FromSeconds(541 * 60 + 27)) == "09:01:27"
        && TimeText.Clock(TimeSpan.FromMinutes(40)) == "00:40:00"
        && TimeText.Clock(TimeSpan.Zero) == "00:00:00");
    Check("汇总时长与说明文字共用同一套口径",
        HistoryQuery.FormatTotal(125) == "2 小时 5 分"
        && HistoryQuery.FormatTotal(541.45) == "9 小时 1 分 27 秒");

    var rec = new SessionRecord
    {
        Start = new DateTime(2026, 11, 18, 9, 0, 0),
        End = new DateTime(2026, 11, 18, 18, 1, 27)
    };
    Check("记录列表的时长带小时", rec.DurationText == "9 小时 1 分 27 秒");
    rec.IsOpen = true;
    Check("进行中段标注持续中", rec.DurationText == "9 小时 1 分 27 秒（持续中）");

    var longCycle = new ReminderStateMachine(
        new ReminderSettings { WorkIntervalMinutes = 120, AutoDnd = false });
    Check("状态机 Hint 也用人性化时长", longCycle.Snapshot.Hint.Contains("2 小时"));
}

Console.WriteLine("[24] 回归：离岗快到点时的一次输入不再把计时抹回 0");
{
    // 现场复现：显示器关闭超时恰好等于休息门槛，用户起身快 5 分钟时回来看一眼 /
    // 屏幕点亮 / 解锁，GetLastInputInfo 归零，旧逻辑整段离岗作废、提醒继续升级。
    static ActivitySample Away(int seconds) => new() { HasActivity = false, IdleSeconds = seconds };
    static ActivitySample Back() => new() { HasActivity = true, IdleSeconds = 0.1 };

    static ReminderStateMachine InReminding()
    {
        var m = new ReminderStateMachine(Fast());
        for (int i = 0; i < 125; i++)
            m.Tick(1, Back());
        return m;
    }

    {
        var m = InReminding();
        int completed = 0;
        double recordedAway = 0;
        m.RestCompleted += () => completed++;
        m.RestRecorded += c => recordedAway = c.DurationSeconds;
        for (int i = 1; i <= 57; i++)
            m.Tick(1, Away(i));
        Check("离岗 57 秒尚未走满 60 秒门槛", completed == 0
            && m.Snapshot.State == ReminderState.Reminding);

        m.Tick(1, Back());   // 回来动一下鼠标
        Check("临界输入直接判定休息完成，不再从零开始",
            completed == 1 && m.Snapshot.State == ReminderState.Working
            && m.Snapshot.ActiveElapsed == TimeSpan.Zero);
        Check("RestRecorded 带出真实离岗时长供历史切段使用", recordedAway >= 56);
    }
    {
        var m = InReminding();
        int completed = 0;
        m.RestCompleted += () => completed++;
        for (int i = 1; i <= 20; i++)
            m.Tick(1, Away(i));
        m.Tick(1, Back());
        Check("离岗只有 20 秒时动鼠标仍会从头计时，不误判休息",
            completed == 0 && m.Snapshot.State == ReminderState.Reminding
            && m.Snapshot.IdleSeconds.TotalSeconds < 1);
    }
    {
        var m = InReminding();
        int completed = 0;
        m.RestCompleted += () => completed++;
        for (int i = 1; i <= 40; i++)
            m.Tick(1, Away(i));
        double before = m.Snapshot.IdleSeconds.TotalSeconds;
        m.OnResumeFromSuspend();
        Check("唤醒 / 解锁不再把已累计的离岗读数清零",
            Math.Abs(m.Snapshot.IdleSeconds.TotalSeconds - before) < 0.01);
        for (int i = 41; i <= 62; i++)
            m.Tick(1, Away(i));
        Check("唤醒后继续累计能正常完成休息", completed == 1);
    }
    {
        var m = InReminding();
        int completed = 0;
        m.RestCompleted += () => completed++;
        for (int i = 1; i <= 57; i++)
            m.Tick(1, new ActivitySample
            {
                HasActivity = false, IdleSeconds = i, SessionLocked = true
            });
        m.Tick(1, Back());   // 解锁
        Check("锁屏快到门槛时解锁同样算休息完成",
            completed == 1 && m.Snapshot.State == ReminderState.Working);
    }
    {
        var m = new ReminderStateMachine(Fast());
        int completed = 0;
        m.RestCompleted += () => completed++;
        for (int i = 0; i < 300; i++)
            m.Tick(1, new ActivitySample
            {
                HasActivity = i % 20 == 0, IdleSeconds = i % 20
            });
        Check("每 20 秒动一下鼠标的连续工作不会被临界保护误判成休息",
            completed == 0 && m.Snapshot.State == ReminderState.Reminding
            && m.Snapshot.ActiveElapsed == TimeSpan.FromSeconds(120));
    }
    {
        var m = new ReminderStateMachine(Fast());
        DateTime t0 = new(2026, 11, 20, 10, 0, 0);
        m.Tick(1, Back(), t0);
        for (int i = 1; i <= 40; i++)
            m.Tick(1, Away(i), t0.AddSeconds(i));
        var exported = m.ExportState(t0.AddSeconds(100));
        Check("离岗期间 LastActiveAt 不再每帧刷新",
            exported.LastActiveAt == t0 && exported.SavedAt == t0.AddSeconds(100));
    }
}

Console.WriteLine(new string('-', 58));
Console.WriteLine($"Result: {total - failures.Count}/{total} passed");

if (failures.Count > 0)
{
    Console.WriteLine("Failed cases:");
    foreach (var name in failures)
        Console.WriteLine("  - " + name);
    return 1;
}

Console.WriteLine("All state machine scenarios passed.");
return 0;

/// <summary>验证真实 Windows API 可用，以及 uint 无符号回绕计算在本机取值合理。</summary>
internal static class PlatformProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    public static (bool Ok, string Detail) Run()
    {
        var info = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>()
        };

        if (!GetLastInputInfo(ref info))
            return (false, "GetLastInputInfo 返回 false");

        uint idleMs = unchecked(GetTickCount() - info.dwTime);
        if (idleMs > uint.MaxValue / 2)
            return (false, "空闲时间计算异常");

        int hr = SHQueryUserNotificationState(out int state);
        if (hr != 0)
            return (false, $"SHQueryUserNotificationState HRESULT={hr}");
        if (state is < 1 or > 7)
            return (false, $"通知状态值异常 {state}");

        return (true, $"idle={idleMs / 1000.0:F1}s, QUNS={state}");
    }
}
