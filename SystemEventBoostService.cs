using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Alife.Function.FunctionCaller;
using Alife.Function.SystemEvent;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Alife.Plugin.SystemEventBoost;

[Module(
    "主动事件增强版",
    "定时任务、灵活计时报点模式、Track B 第二主轨（自建库与多开主任务）、专注学习模式、连环催办轰炸与陪伴模式，外加对话窗口自由拖拽倒计时挂件；实现官方 ISystemEventService。",
    url: "https://github.com/L134283/Alife-SystemEventBoost",
    defaultCategory: "Doro的妙妙工具",
    editorUI: typeof(SystemEventBoostServiceUI),
    globalUI: typeof(CountdownOverlayWidget),
    launchOrder: 200)]
public class SystemEventBoostService(
    XmlFunctionCaller functionService,
    Interactor<SystemEventBoostService> interactor,
    ConfigurationSystem configurationSystem,
    ILogger<SystemEventBoostService> logger) :
    ChatBehaviour,
    IConfigurable<SystemEventBoostServiceConfig>,
    ISystemEventService
{
    SystemEventBoostServiceConfig _configuration = null!;
    public SystemEventBoostServiceConfig Configuration
    {
        get => _configuration;
        set
        {
            SystemEventBoostServiceConfig old = _configuration;
            _configuration = value;
            if (old != null && old != value && SchedulingConfigChanged(old, value))
            {
                try
                {
                    SyncTrackBFromConfigChange(old, value);
                    ResetScheduling();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "配置变更后重置调度失败");
                }
            }
        }
    }

    #region 运行时状态

    DateTime nextActivityTime;
    DateTime lastScheduleTime;
    DateTime? awakeReminderTime;
    string awakeReminderRemark = "";
    int continuousTimerCount;
    bool forceNextPoke;
    DateTime? sleepUntil;
    bool sleepWaitForUser;
    bool groupSilenceFlag;
    bool sleepWakePending;
    bool handlersBound;
    bool reportPromptPreInjected;
    DateTime lastUserInteractionTime;
    string? scheduleFingerprint;
    DateTime lastTickTime;

    DateTime lastTimerResetTime;
    string lastResetSource = "";

    int studyFocusLevel;
    DateTime? studyPhaseStartTime;
    bool isStudyBreakPhase;
    bool isActiveEventsPaused;
    string activeEventsPauseReason = "";

    public DateTime? TrackBNextActivityTime { get; set; }
    public string CurrentTrackBTask { get; set; } = "";
    public string CurrentTrackBSourceLabel { get; set; } = "自建";
    public string CurrentTrackBMode { get; set; } = "Poke";
    public int TrackBTriggeredCount { get; set; }
    public int CurrentTrackBMaxTimes { get; set; }
    DateTime? trackBAlertUntil;
    string? trackBToastText;
    DateTime? trackBLastFiredAt;
    string? trackBLastTaskName;
    readonly object trackBStateLock = new();

    readonly List<BombardTaskItem> bombardTasks = [];
    readonly object bombardLock = new();

    WorkPhase workPhase;
    string workTask = "";
    List<WorkStep> workSteps = [];
    int workCurrentIndex = -1;
    DateTime workPhaseStartTime;
    DateTime workStepStartTime;
    StringBuilder workPlanBuffer = new();
    readonly HashSet<Guid> workSessionTaskIds = [];

    bool IsSleeping => sleepWaitForUser || (sleepUntil != null && sleepUntil > DateTime.Now);
    bool IsStudyModeActive => Configuration.MasterStudyMode && Configuration.StudyModeEnabled;
    bool IsGameModeActive => Configuration.MasterGameMode && Configuration.GameModeEnabled;
    bool IsCuteModeActive => Configuration.MasterCuteMode && Configuration.CuteModeEnabled;
    bool IsDndActive => Configuration.MasterDndMode && Configuration.DndModeEnabled;
    bool IsWorkModeActive => Configuration.MasterWorkMode
        && workPhase is WorkPhase.Planning or WorkPhase.Executing or WorkPhase.Paused;

    string CharacterStorageDir => Path.Combine(
        Alife.Foundation.AlifePath.StorageFolderPath,
        string.IsNullOrWhiteSpace(Character?.StorageKey) ? Path.Combine("Character", "__unknown__") : Character!.StorageKey,
        "SystemEventBoost");

    string TrackBStatePath => Path.Combine(CharacterStorageDir, "trackb_state.json");
    string BombardStatePath => Path.Combine(CharacterStorageDir, "bombard_state.json");

    #endregion

    #region UI 展示数据

    public DateTime NextActivityTime => nextActivityTime;
    public bool IsSleepingNow => IsSleeping;
    public DateTime? SleepEndTime => sleepUntil;
    public bool SleepAwaitingUser => sleepWaitForUser;
    public WorkPhase CurrentWorkPhase => workPhase;
    public int CurrentWorkStep => workCurrentIndex >= 0 ? workCurrentIndex + 1 : 0;
    public int TotalWorkSteps => workSteps.Count;
    public string CurrentWorkTask => workTask;
    public DateTime? AwakeTime => awakeReminderTime;
    public double TickAgeSeconds => (DateTime.Now - lastTickTime).TotalSeconds;
    public bool IsStudyBreakPhaseNow => isStudyBreakPhase;
    public int StudyFocusLevelNow => studyFocusLevel;
    public bool IsActiveEventsPausedNow => isActiveEventsPaused;
    public string ActiveEventsPauseReasonNow => activeEventsPauseReason;

    public double IntervalProgressPercent
    {
        get
        {
            double total = (nextActivityTime - lastScheduleTime).TotalMilliseconds;
            if (total <= 0)
                return 0;
            return Math.Clamp((DateTime.Now - lastScheduleTime).TotalMilliseconds / total * 100, 0, 100);
        }
    }

    public string LastResetSource => lastResetSource;
    public DateTime? LastResetTime => lastTimerResetTime == default ? null : lastTimerResetTime;
    public string ActivityStatus => ClassifyActivity().Text;
    public string CharacterName => Character?.Name ?? "";
    public string OverlayStateCode => ClassifyActivity().Code;

    public bool OfficialSystemEventEnabled =>
        Character?.Modules?.Contains("Alife.Function.SystemEvent.SystemEventService") ?? false;

    // 官方 5.x 把定时任务拆成独立插件（Alife.Function.TimedTask），旧版则内嵌在 SystemEvent 里：
    // 两种模块标识都算「官方定时任务已启用」，命中即让出同名 <Awake>/<Await>
    public bool OfficialTimedTaskEnabled =>
        Character?.Modules?.Any(m => m.Contains("TimedTask", StringComparison.OrdinalIgnoreCase)) ?? false;

    public IReadOnlyList<BombardTaskItem> GetBombardTasksSnapshot()
    {
        lock (bombardLock)
            return bombardTasks.ToList();
    }

    (string Code, string Text) ClassifyActivity()
    {
        if (TickAgeSeconds > 30)
            return ("stall", "框架更新循环已停止·请停用后重新激活");
        if (IsWorkModeActive)
            return ("work", $"工作模式·{workPhase}");
        if (isActiveEventsPaused)
            return ("active_paused", string.IsNullOrWhiteSpace(activeEventsPauseReason) ? "主动事件·已暂停" : $"主动事件·{activeEventsPauseReason}");
        if (IsSleeping)
            return ("sleep", sleepWaitForUser ? "睡眠中·等待主人消息" : "睡眠中·倒计时中");
        if (IsStudyModeActive)
        {
            if (isStudyBreakPhase)
                return ("break", $"学习放风中 ({Configuration.StudyBreakMinutes}m)");
            return ("study", $"学习专注 Lv.{studyFocusLevel}");
        }
        if (Configuration.MasterPeakMode && Configuration.PeakModeEnabled)
        {
            if (IsPeakHour(DateTime.Now))
                return ("peak", "高峰时段·自主活跃已暂停");
            if (Configuration.PeakHolidayExempt && TodayHolidayName is string holiday)
                return ("period", $"节假日（{holiday}）·峰谷已豁免");
        }
        if (IsGameModeActive)
            return ("game", "游戏陪伴");
        if (IsCuteModeActive && !IsDndActive)
            return ("cute", "撒娇");
        if (IsDndActive)
            return ("dnd", "勿扰");
        CustomReportMode? activeMode = GetActiveReportMode();
        return ("period", activeMode != null ? $"报点·{activeMode.Name}" : "周期报点");
    }

    public void TriggerActivityNow()
    {
        // 主动事件已暂停时不响应挂件「催一下」，避免冻结语义被绕过
        if (isActiveEventsPaused)
            return;
        if (IsSleeping)
        {
            WakeUp(silent: false);
            nextActivityTime = DateTime.Now;
            lastScheduleTime = DateTime.Now;
            return;
        }
        if (IsWorkModeActive)
        {
            interactor.Poke("(主人在挂件上点了「催促进度」：请汇报当前步骤进展，或尽快完成当前步骤后继续)");
            return;
        }
        if (Configuration.MasterPeakMode && Configuration.PeakModeEnabled && IsPeakHour(DateTime.Now))
            forceNextPoke = true;
        nextActivityTime = DateTime.Now;
        lastScheduleTime = DateTime.Now;
    }

    public void SetOverlayVisible(bool visible)
    {
        if (Configuration.ShowCountdownOverlay == visible)
            return;
        Configuration.ShowCountdownOverlay = visible;
        SaveConfig();
    }

    public void SetOverlayPillPosition(double? x, double? y)
    {
        Configuration.OverlayPillX = x;
        Configuration.OverlayPillY = y;
        SaveConfig();
    }

    public void SetOverlayClockMode(bool clockMode)
    {
        if (Configuration.OverlayClockMode == clockMode)
            return;
        Configuration.OverlayClockMode = clockMode;
        SaveConfig();
    }

    public void ToggleOverlayClockMode() => SetOverlayClockMode(Configuration.OverlayClockMode == false);

    public OverlayCharSnapshot BuildOverlaySnapshot()
    {
        bool showTb = Configuration.MasterTrackBMode && Configuration.TrackBEnabled && Configuration.TrackBShowInOverlay;
        long? tbNextMs = (showTb && TrackBNextActivityTime != null)
            ? new DateTimeOffset(TrackBNextActivityTime.Value).ToUnixTimeMilliseconds()
            : null;
        long? tbAlertMs = (Configuration.MasterTrackBMode && Configuration.TrackBShowInOverlay && trackBAlertUntil != null && trackBAlertUntil.Value > DateTime.Now)
            ? new DateTimeOffset(trackBAlertUntil.Value).ToUnixTimeMilliseconds()
            : null;

        int bbCount = 0;
        string? bbLeadId = null;
        string? bbLeadTask = null;
        int bbCurRound = 0;
        int bbMaxRounds = 0;
        long? bbNextMs = null;

        if (Configuration.MasterBombardMode && Configuration.BombardShowInOverlay)
        {
            lock (bombardLock)
            {
                var active = bombardTasks
                    .Where(t => t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending)
                    .OrderBy(t => t.NextTriggerAt)
                    .ToList();
                bbCount = active.Count;
                if (active.Count > 0)
                {
                    var lead = active[0];
                    bbLeadId = lead.Id;
                    bbLeadTask = lead.TaskName;
                    bbCurRound = lead.CurrentRound;
                    bbMaxRounds = lead.MaxRounds;
                    bbNextMs = new DateTimeOffset(lead.NextTriggerAt).ToUnixTimeMilliseconds();
                }
            }
        }

        return new()
        {
            Name = CharacterName,
            StateCode = OverlayStateCode,
            StateText = ActivityStatus,
            NextMs = new DateTimeOffset(NextActivityTime).ToUnixTimeMilliseconds(),
            IntervalStartMs = new DateTimeOffset(lastScheduleTime).ToUnixTimeMilliseconds(),
            IntervalEndMs = new DateTimeOffset(NextActivityTime).ToUnixTimeMilliseconds(),
            SleepEndMs = SleepEndTime == null ? null : new DateTimeOffset(SleepEndTime.Value).ToUnixTimeMilliseconds(),
            SleepAwaitingUser = SleepAwaitingUser,
            WorkStep = CurrentWorkStep,
            WorkTotal = TotalWorkSteps,
            WorkTask = CurrentWorkTask,
            AwakeMs = AwakeTime == null ? null : new DateTimeOffset(AwakeTime.Value).ToUnixTimeMilliseconds(),
            TickAgeSeconds = TickAgeSeconds,
            ShowRing = Configuration.OverlayShowRing,
            ShowCharName = Configuration.OverlayShowCharName,
            ClockMode = Configuration.OverlayClockMode,
            ScalePercent = Configuration.OverlayScalePercent,
            OpacityPercent = Configuration.OverlayOpacityPercent,
            AvoidOtherWidgets = Configuration.OverlayAvoidOtherWidgets,
            FreeX = Configuration.OverlayPillX,
            FreeY = Configuration.OverlayPillY,
            TrackBNextMs = tbNextMs,
            TrackBTask = string.IsNullOrWhiteSpace(CurrentTrackBTask) ? Configuration.TrackBTaskName : CurrentTrackBTask,
            TrackBSourceLabel = CurrentTrackBSourceLabel,
            TrackBMode = CurrentTrackBMode,
            TrackBTriggeredCount = TrackBTriggeredCount,
            TrackBMaxTimes = CurrentTrackBMaxTimes,
            TrackBAlertUntilMs = tbAlertMs,
            TrackBToastText = trackBToastText,
            BombardActiveCount = bbCount,
            BombardLeadId = bbLeadId,
            BombardLeadTask = bbLeadTask,
            BombardCurrentRound = bbCurRound,
            BombardMaxRounds = bbMaxRounds,
            BombardNextMs = bbNextMs,
            GlobalPushPaused = isActiveEventsPaused,
            GlobalPushPauseReason = activeEventsPauseReason,
        };
    }

    #endregion

    #region 生命周期

    protected override Task OnAwake()
    {
        if (handlersBound == false)
        {
            ChatBot.ChatSent += OnChatSent;
            ChatBot.ChatSend += OnChatSend;
            ChatBot.ChatReceived += OnChatReceived;
            ChatBot.ChatFinishedAsync += OnChatFinishedAsync;
            handlersBound = true;
        }
        lastUserInteractionTime = DateTime.Now;
        nextActivityTime = DateTime.Now;
        lastScheduleTime = DateTime.Now;
        lastTickTime = DateTime.Now;
        CountdownOverlayManager.Register(this);
        return Task.CompletedTask;
    }

    protected override Task OnStart()
    {
        lastUserInteractionTime = DateTime.Now;
        nextActivityTime = DateTime.Now;
        lastScheduleTime = DateTime.Now;
        lastTickTime = DateTime.Now;
        awakeReminderTime = null;

        LoadTrackBState();
        LoadBombardState();
        SetupXmlHandlersAndPrompts();

        {
            OccupationMarker? occupationMarker = ChatBot.LanguageModel.GetThinkingRequester()?.Rent("程序启动");
            if (ChatBot.ChatHistory.All(content => content.Role != AuthorRole.Assistant))
            {
                interactor.ChatAsync("""
                                     角色已激活：
                                     这是你第一次苏醒，初来乍到这个陌生环境，学习利用上下文中的工具了解这个世界。
                                     此外最重要的一件事，就是现在用上你丰富的能力，先向用户华丽的打个招呼吧！
                                     """)
                    .ContinueWith(_ => occupationMarker?.Dispose());
            }
            else
            {
                interactor.ChatAsync($"程序已重启。{Configuration.StartPrompt}")
                    .ContinueWith(_ => occupationMarker?.Dispose());
            }
        }

        TryAutoFetchHolidays();
        return Task.CompletedTask;
    }

    void SetupXmlHandlersAndPrompts()
    {
        bool officialTimedTask = OfficialTimedTaskEnabled;
        var enabledFunctions = new XmlHandler(this).Functions
            .Where(f => IsModeFunctionAllowed(f.Name))
            .Where(f => officialTimedTask == false
                || (string.Equals(f.Name, "Awake", StringComparison.OrdinalIgnoreCase) == false
                    && string.Equals(f.Name, "Await", StringComparison.OrdinalIgnoreCase) == false))
            .ToList();

        if (officialTimedTask)
            Console.WriteLine($"[主动事件增强] 检测到官方「定时任务」插件已启用：[{CharacterName}] 本插件的 <Awake>/<Await> 不再注册");
        if (OfficialSystemEventEnabled)
            Console.WriteLine($"[主动事件增强] 警告：官方「主动事件」插件同时启用：[{CharacterName}] 建议只启用本插件");

        StringBuilder hard = new();
        hard.AppendLine("你拥有「主动事件增强」能力：可自主创建定时任务、灵活计时报点模式、第二主轨并行任务（Track B 自建/多开）、连环催办轰炸、专注学习与陪伴模式，并进入「工作模式」像专业 Agent 一样执行任务。");
        hard.AppendLine("当主人用自然语言表达需求时，主动调用本服务对应函数响应。触发词速查（仅列已开启模式）：");
        hard.AppendLine("- 「暂停主动事件/恢复主动事件」→ <PauseActiveEvents/> / <ResumeActiveEvents/>（主动冻结或恢复全部主动事件推送）");
        if (Configuration.MasterStudyMode)
            hard.AppendLine("- 「进入学习模式/开始学习/督导我学习」→ <EnterStudyMode/>（45+10黄金节律与专注阶梯退避）");
        if (Configuration.MasterTrackBMode)
            hard.AppendLine("- 「开启第二事件/第二主轨/多开模式/提醒喝水」→ <StartTrackB/> / <SwitchTrackBTask/>（自建或直接多开主报点/学习模式）");
        if (Configuration.MasterBombardMode)
            hard.AppendLine("- 「连续轰炸催办/一直催到回复」→ <StartBombard/>（高频连环催办，达升级轮数同时直推QQ+桌宠）");
        if (Configuration.MasterGameMode)
            hard.AppendLine("- 「进入游戏模式/陪我打游戏」→ 游戏陪伴");
        if (Configuration.MasterSleepMode)
            hard.AppendLine("- 「我要睡觉了/晚安/明天X点叫我」→ 睡眠");
        if (Configuration.MasterDndMode)
            hard.AppendLine("- 「别吵我/勿扰/安静点」→ 勿扰");
        if (Configuration.MasterCuteMode)
            hard.AppendLine("- 「开启撒娇」→ 撒娇");
        if (Configuration.MasterWorkMode)
            hard.AppendLine("- 明确工作任务（写代码/改文件/跑脚本/查资料/多步任务）→ 进入工作模式 <EnterWorkMode/>：先 <plan> 计划，每步 <WorkStepDone/> 推进，全部完成再汇报。不要跳过工作模式零散执行。");
        string hardRules = hard.ToString();

        StringBuilder detail = new();
        if (Configuration.MasterScheduledTask)
            detail.AppendLine("- 定时任务：循环任务按「每天/每周几 + 时分」触发；临时任务按「N分钟后」触发一次，触发后自动删除");
        detail.AppendLine("- 模式优先级：工作模式 > 睡眠 > 专注学习 > 峰谷 > 游戏陪伴 > 撒娇/勿扰");
        detail.AppendLine("- 主动事件开关：支持 <PauseActiveEvents/> / <ResumeActiveEvents/> 主动暂停或恢复所有主动事件推送（报点、定时任务、Track B 与连环催办）");
        if (Configuration.MasterStudyMode)
            detail.AppendLine("- 学习模式：45分钟专注+10分钟放风，专注阶梯退避，抓包分心调用 <ResetStudyFocus/> 清零紧逼，放风阶段豁免清零");
        if (Configuration.MasterSleepMode)
            detail.AppendLine("- 睡眠：到点自动睡醒；睡眠期间主人先发消息则直接醒来；开启「群聊静默」后睡眠期间群聊不回复、不打扰");
        if (officialTimedTask)
            detail.AppendLine("- 定时报时/等待由官方「定时任务」插件提供；日常提醒请用本插件的 <CreateScheduledTask>/<CreateOneTimeTask>");
        if (Configuration.MasterDndMode)
            detail.AppendLine("- 勿扰：自主活动但禁止 speak/qchat 等打扰标签，可按允许清单自娱自乐");
        if (Configuration.MasterPeakMode)
            detail.AppendLine("- 峰谷：高峰时段（默认北京时间9-12/14-18，周一至周五；节假日自动豁免）自动暂停自主活跃，空闲恢复");
        if (Configuration.MasterReportMode)
            detail.AppendLine("- 报点模式：支持指数退避/固定间隔/线性递增/自定义逗号序列/定点时刻表 5 种计时策略，及活跃时段窗与互动免重置开关");
        if (Configuration.MasterTrackBMode)
            detail.AppendLine("- 第二主轨（Track B）：完全对称自建任务库（CreateTrackBTask/SwitchTrackBTask/StartTrackB），支持一键多开主任务任意模式（如「默认」「学习模式」或自定义报点模式），并支持 Silent/Bubble/QQ/Poke 派发与持久化");
        if (Configuration.MasterBombardMode)
            detail.AppendLine("- 连环催办轰炸：StartBombard 按固定短间隔强催，达到 escalateRound 自动叠加 QQ 私聊与桌宠强提示，StopBombard/ClearAllBombard 终止");
        if (Configuration.MasterCuteMode)
            detail.AppendLine("- 撒娇：长时间无互动自动拉长间隔，避免空转烧 token");
        if (Configuration.MasterWorkMode)
            detail.AppendLine("- 工作模式：逐步执行时配合 Python、ProcessService、FileService、BrowserService、DeveloperTools、SkillService、BlackBoxSuiteModule 完成实际任务；卡住时用 <SkipWorkStep/> 跳过");
        string detailedRules = detail.ToString();

        string implicitNote = Configuration.ImplicitInjection
            ? "\n- 隐式注入已开启：需要调用本服务函数前，先调用 <systemeventboost/> 加载完整函数说明。"
            : "";

        XmlHandler xmlHandler = new("SystemEventBoost")
        {
            Description = "主动事件增强：定时任务、灵活计时报点、Track B第二主轨（自建/多开）、学习模式、连环催办与工作/陪伴模式控制。",
            Explanation = Configuration.ImplicitInjection ? detailedRules : null,
            Functions = enabledFunctions,
        };
        functionService.RegisterHandler(xmlHandler,
            Configuration.ImplicitInjection ? DocumentMode.Implicit : DocumentMode.Explicit,
            DestroyCancellationToken);

        if (Configuration.MasterWorkMode)
        {
            XmlHandler planHandler = new("SystemEventBoostPlan");
            planHandler.Functions.Add(new XmlFunction
            {
                Name = "plan",
                Mode = FunctionMode.Content,
                ContentName = "Content",
                Invoker = (_, _) => Task.CompletedTask,
            });
            functionService.RegisterHandlerWithoutDocument(planHandler, DestroyCancellationToken);
        }

        reportPromptPreInjected = Configuration.UpdatePromptPreInject
            && string.IsNullOrWhiteSpace(Configuration.UpdatePrompt) == false;
        string reportPromptInjection = reportPromptPreInjected
            ? $"\n\n【闲时行动建议】\n{Configuration.UpdatePrompt}"
            : "";

        if (Configuration.ImplicitInjection)
            interactor.Prompt(hardRules + implicitNote + reportPromptInjection);
        else
            interactor.Prompt(hardRules + detailedRules + reportPromptInjection);
    }

    protected override Task OnUpdate()
    {
        lastTickTime = DateTime.Now;
        TickSleep();
        TickWorkMode();
        TickAwakeReminder();
        TickScheduledTasks();
        TickBombard();
        TickTrackB();
        TickActivity();
        return Task.CompletedTask;
    }

    protected override async Task OnEnd()
    {
        try
        {
            SaveTrackBState();
            SaveBombardState();
            await interactor.ChatAsync($"程序关闭中。{Configuration.DestroyPrompt}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "发送关闭提示失败");
        }
    }

    protected override Task OnDestroy()
    {
        if (handlersBound)
        {
            ChatBot.ChatSent -= OnChatSent;
            ChatBot.ChatSend -= OnChatSend;
            ChatBot.ChatReceived -= OnChatReceived;
            ChatBot.ChatFinishedAsync -= OnChatFinishedAsync;
            handlersBound = false;
        }
        CountdownOverlayManager.Unregister(this);
        return Task.CompletedTask;
    }

    #endregion

    #region 系统事件接口（ISystemEventService）

    // 旧宿主（Alife.Client ≤ 5.6）的接口成员，保留以兼容老版本框架
    public void ResetTimer() => ResetScheduledWake();

    // Alife.Client 5.7 起接口成员由 ResetTimer 更名为 ResetScheduledWake，语义不变（清零连续次数 + 重排下次报点）
    public void ResetScheduledWake()
    {
        ResetScheduledWakeCore();
    }

    void ResetScheduledWakeCore()
    {
        if (IsSleeping)
            return;
        if (Configuration.ResetCountdownOnGroupMessage == false)
            return;
        if (lastTimerResetTime != default && (DateTime.Now - lastTimerResetTime).TotalMilliseconds < 800)
            return;

        lastTimerResetTime = DateTime.Now;
        lastResetSource = "群聊/私聊消息（QQ 插件）";
        lastUserInteractionTime = DateTime.Now;
        if (ShouldResetOnInteraction())
        {
            continuousTimerCount = 0;
            NextActivity();
        }
        HandleTrackBInteractionReset();
    }

    #endregion

    #region 事件处理

    void OnChatSent(string message)
    {
        bool isSilencedGroup = groupSilenceFlag;
        groupSilenceFlag = false;

        bool isPoke = message.Contains(ChatBot.PokeMessageTag);
        bool isGroup = IsGroupPokeMessage(message);

        if (isPoke && !isGroup)
            return;
        if (isSilencedGroup)
            return;

        if (isGroup)
        {
            ResetTimer();
            return;
        }

        lastUserInteractionTime = DateTime.Now;
        lastResetSource = "主人对话";
        lastTimerResetTime = DateTime.Now;
        if (ShouldResetOnInteraction() && Configuration.ResetCountdownOnUserMessage)
        {
            continuousTimerCount = 0;
            NextActivity();
        }
        HandleTrackBInteractionReset();

        if (IsSleeping || sleepWakePending)
        {
            EndSleepState();
            sleepWakePending = false;
        }
    }

    string OnChatSend(string message)
    {
        if (IsSleeping && Configuration.SleepSilentGroup && IsGroupPokeMessage(message))
        {
            groupSilenceFlag = true;
            return Configuration.SleepGroupSilencePrompt;
        }

        if (message.Contains(ChatBot.PokeMessageTag))
            return message;

        string wakePrompt = Configuration.SleepWakePrompt;
        bool alreadyAttached = string.IsNullOrWhiteSpace(wakePrompt) == false && message.Contains(wakePrompt);

        if (sleepWakePending && alreadyAttached == false)
        {
            sleepWakePending = false;
            EndSleepState();
            return AppendWakePrompt(message, wakePrompt);
        }

        if (alreadyAttached)
            sleepWakePending = false;

        if (IsSleeping)
        {
            EndSleepState();
            sleepWakePending = false;
            return AppendWakePrompt(message, wakePrompt);
        }

        return message;
    }

    static string AppendWakePrompt(string message, string? wakePrompt)
    {
        if (string.IsNullOrWhiteSpace(wakePrompt))
            return message;
        return $"{message}\n{wakePrompt.Trim()}";
    }

    void OnChatReceived(string content)
    {
        if (workPhase == WorkPhase.Planning)
        {
            workPlanBuffer.Append(content);
            if (workPlanBuffer.ToString().Contains("</plan>", StringComparison.OrdinalIgnoreCase))
            {
                TryParsePlan(workPlanBuffer.ToString());
                workPlanBuffer.Clear();
            }
        }
    }

    Task OnChatFinishedAsync(ChatContext chatContext)
    {
        if (workPhase == WorkPhase.Planning)
        {
            TryParsePlan(workPlanBuffer.ToString());
            workPlanBuffer.Clear();
        }
        return Task.CompletedTask;
    }

    static bool IsGroupPokeMessage(string message)
        => message.Contains(ChatBot.PokeMessageTag) && message.Contains("[群聊消息(");

    #endregion

    #region 工作模式调度

    void TickWorkMode()
    {
        switch (workPhase)
        {
            case WorkPhase.Planning:
                if ((DateTime.Now - workPhaseStartTime).TotalSeconds > Configuration.WorkPlanTimeoutSeconds)
                {
                    workPhaseStartTime = DateTime.Now;
                    interactor.Poke("(工作模式：尚未解析到有效计划。请重新用 <plan> 包裹的编号列表输出你的执行计划，如：<plan>1. 分析需求\n2. 编写代码\n3. 运行验证\n4. 汇报结果</plan>)");
                }
                break;

            case WorkPhase.Executing:
                if (workCurrentIndex < 0 || workCurrentIndex >= workSteps.Count)
                {
                    FinishWorkMode(autoReport: Configuration.WorkAutoReport);
                    return;
                }
                if ((DateTime.Now - workStepStartTime).TotalSeconds > Configuration.WorkStepTimeoutSeconds)
                {
                    workStepStartTime = DateTime.Now;
                    var step = workSteps[workCurrentIndex];
                    interactor.Poke($"(工作模式提醒：步骤{step.Index}/{workSteps.Count}「{step.Description}」已执行较长时间。若已完成请调用 <{nameof(WorkStepDone)}/> 继续下一步；若卡住请说明进度或调用 <{nameof(SkipWorkStep)}/> 跳过)");
                }
                break;
        }
    }

    void TryParsePlan(string output)
    {
        if (workPhase != WorkPhase.Planning)
            return;
        List<string> lines = ParsePlan(output);
        if (lines.Count == 0)
            return;

        workSteps.Clear();
        int max = Math.Max(1, Configuration.WorkMaxSteps);
        foreach (string desc in lines.Take(max))
        {
            workSteps.Add(new WorkStep
            {
                Index = workSteps.Count + 1,
                Description = desc,
                Status = WorkStepStatus.Pending,
            });
        }
        workPhase = WorkPhase.Executing;
        workCurrentIndex = -1;
        workPhaseStartTime = DateTime.Now;
        interactor.Poke($"(已解析计划，共 {workSteps.Count} 步，开始逐步执行)");
        AdvanceWorkStep();
    }

    static List<string> ParsePlan(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return [];
        var result = new List<string>();
        string body = output;
        int planStart = body.IndexOf("<plan>", StringComparison.OrdinalIgnoreCase);
        int planEnd = body.IndexOf("</plan>", StringComparison.OrdinalIgnoreCase);
        if (planStart >= 0 && planEnd > planStart)
            body = body.Substring(planStart + 6, planEnd - planStart - 6);

        foreach (string rawLine in body.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*(\d+[\.、\)\]\-]|[>\-•*])\s*(.*)$");
            if (!m.Success)
                continue;
            string cleaned = m.Groups[2].Value.Trim();
            if (cleaned.Length > 0 && cleaned != "</plan>" && cleaned != "<plan>")
                result.Add(cleaned);
        }
        return result;
    }

    void AdvanceWorkStep()
    {
        if (workPhase != WorkPhase.Executing)
            return;
        int next = -1;
        for (int i = workCurrentIndex + 1; i < workSteps.Count; i++)
        {
            if (workSteps[i].Status == WorkStepStatus.Pending)
            {
                next = i;
                break;
            }
        }
        if (next == -1)
        {
            FinishWorkMode(autoReport: Configuration.WorkAutoReport);
            return;
        }
        workCurrentIndex = next;
        var step = workSteps[next];
        step.Status = WorkStepStatus.Executing;
        step.StartedAt = DateTime.Now;
        workStepStartTime = DateTime.Now;
        nextActivityTime = DateTime.Now.AddSeconds(5);

        interactor.Poke($"""
            [工作模式] 步骤 {step.Index}/{workSteps.Count}：{step.Description}

            (请执行此步骤。完成本步后调用 <{nameof(WorkStepDone)}/> 进入下一步；若该步骤无法完成可调用 <{nameof(SkipWorkStep)}/> 跳过。可用工具：{Configuration.WorkInjectedTools})
            """);
    }

    void CompleteCurrentStep()
    {
        if (workPhase != WorkPhase.Executing)
            return;
        if (workCurrentIndex >= 0 && workCurrentIndex < workSteps.Count)
            workSteps[workCurrentIndex].Status = WorkStepStatus.Completed;
        AdvanceWorkStep();
    }

    void SkipCurrentStep()
    {
        if (workPhase != WorkPhase.Executing)
            return;
        if (workCurrentIndex >= 0 && workCurrentIndex < workSteps.Count)
            workSteps[workCurrentIndex].Status = WorkStepStatus.Skipped;
        AdvanceWorkStep();
    }

    void FinishWorkMode(bool autoReport)
    {
        if (workPhase == WorkPhase.None)
            return;
        int total = workSteps.Count;
        int done = workSteps.Count(s => s.Status == WorkStepStatus.Completed);
        string finishedTask = workTask;
        workPhase = WorkPhase.None;
        workSteps.Clear();
        workCurrentIndex = -1;
        nextActivityTime = DateTime.Now.AddSeconds(5);
        int cleaned = CleanWorkSessionTasks();

        if (autoReport)
            interactor.Poke($"(工作模式结束：任务「{finishedTask}」已完成 {done}/{total} 步"
                + $"{(cleaned > 0 ? $"，并清理了 {cleaned} 条本次会话创建的未触发临时任务" : "")}。请向主人简要汇报成果与遗留事项)");
    }

    int CleanWorkSessionTasks()
    {
        if (workSessionTaskIds.Count == 0)
            return 0;
        int removed = 0;
        if (Configuration.CleanWorkSessionTasksOnExit)
        {
            removed = Configuration.ScheduledTasks.RemoveAll(t => workSessionTaskIds.Contains(t.Id));
            if (removed > 0)
                SaveConfig();
        }
        workSessionTaskIds.Clear();
        return removed;
    }

    #endregion

    #region 定时任务调度

    void TickAwakeReminder()
    {
        if (isActiveEventsPaused)
            return;
        if (awakeReminderTime == null || DateTime.Now < awakeReminderTime)
            return;
        if (IsSleeping)
            return;
        string remark = awakeReminderRemark;
        awakeReminderTime = null;
        awakeReminderRemark = "";
        interactor.Poke($"AWake报点：{remark}");
    }

    void TickScheduledTasks()
    {
        if (Configuration.MasterScheduledTask == false || isActiveEventsPaused)
            return;

        bool dirty = false;
        List<ScheduledTask>? firedOneTime = null;
        foreach (ScheduledTask task in Configuration.ScheduledTasks)
        {
            if (task.Enabled == false || IsSleeping)
                continue;

            bool due = false;
            if (task.Type == ScheduledTaskType.Recurring)
            {
                DateTime now = DateTime.Now;
                string todayKey = now.ToString("yyyyMMdd");
                if (task.LastTriggerDate != todayKey && task.IsDayMatched(now.DayOfWeek))
                {
                    DateTime scheduled = now.Date.AddHours(task.Hour).AddMinutes(task.Minute);
                    if (now >= scheduled && now < scheduled.AddMinutes(30))
                    {
                        task.LastTriggerDate = todayKey;
                        due = true;
                        dirty = true;
                    }
                    else if (now >= scheduled.AddMinutes(30))
                    {
                        task.LastTriggerDate = todayKey;
                        dirty = true;
                    }
                }
            }
            else if (task.TriggerTimeUtc != null && DateTime.UtcNow >= task.TriggerTimeUtc.Value)
            {
                (firedOneTime ??= []).Add(task);
                due = true;
                dirty = true;
            }

            if (due)
                interactor.Poke(task.Type == ScheduledTaskType.OneTime
                    ? $"[定时任务:{task.Name}] {task.Message}\n(该临时任务已触发完成，已自动从任务列表移除，无需再手动删除)"
                    : $"[定时任务:{task.Name}] {task.Message}");
        }

        if (firedOneTime != null)
        {
            foreach (ScheduledTask fired in firedOneTime)
            {
                Configuration.ScheduledTasks.Remove(fired);
                workSessionTaskIds.Remove(fired.Id);
            }
        }
        if (dirty)
            SaveConfig();
    }

    #endregion

    #region Track B（第二主轨 · 自建任务库 & 多开主任务）

    static string NormalizeTrackBMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return "Poke";
        return mode.Trim().ToLowerInvariant() switch
        {
            "silent" or "静默" or "挂件" or "闪烁" or "静默模式" => "Silent",
            "bubble" or "气泡" or "桌宠" or "轻气泡" or "气泡模式" => "Bubble",
            "qq" or "private" or "私聊" or "qq私聊" or "私聊推送" => "QQ",
            _ => "Poke"
        };
    }

    static string? NormalizeBoundModeName(string? bound)
    {
        if (string.IsNullOrWhiteSpace(bound))
            return null;
        string s = bound.Trim();
        if (s is "__DEFAULT__" or "默认" or "官方" or "默认官方" or "默认官方报点")
            return "__DEFAULT__";
        if (s is "__STUDY__" or "学习模式" or "专注学习" or "专注学习模式")
            return "__STUDY__";
        return s;
    }

    static TimingMode ParseTimingMode(string? modeText, TimingMode fallback = TimingMode.Exponential)
    {
        if (string.IsNullOrWhiteSpace(modeText))
            return fallback;
        return modeText.Trim().ToLowerInvariant() switch
        {
            "fixed" or "固定" or "恒定" or "固定间隔" => TimingMode.Fixed,
            "linear" or "线性" or "线性递增" or "阶梯" => TimingMode.Linear,
            "sequence" or "seq" or "序列" or "自定义序列" => TimingMode.Sequence,
            "dailyclock" or "clock" or "daily" or "定点" or "时刻表" => TimingMode.DailyClock,
            "exponential" or "exp" or "指数" or "翻倍" or "指数退避" => TimingMode.Exponential,
            _ => fallback,
        };
    }

    TrackBTaskItem? GetActiveTrackBTaskItem()
    {
        if (string.IsNullOrWhiteSpace(Configuration.ActiveTrackBTaskName))
            return null;
        return Configuration.TrackBTasks.FirstOrDefault(t =>
            string.Equals(t.Name, Configuration.ActiveTrackBTaskName, StringComparison.OrdinalIgnoreCase));
    }

    (string TaskName, string? BoundMode, string TriggerMode, bool AutoLoop, int MaxTimes, TimingSpec Timing, string Prompt, bool ResetOnInteraction, string SourceLabel) ResolveTrackBEffective()
    {
        TrackBTaskItem? active = GetActiveTrackBTaskItem();
        string taskName = active != null && !string.IsNullOrWhiteSpace(active.Name)
            ? active.Name
            : (string.IsNullOrWhiteSpace(Configuration.TrackBTaskName) ? "自驱待办" : Configuration.TrackBTaskName);
        string? boundRaw = active != null ? active.BoundReportModeName : Configuration.TrackBBoundReportModeName;
        string? bound = NormalizeBoundModeName(boundRaw);
        bool followBound = active != null ? active.FollowBoundTiming : Configuration.TrackBFollowBoundTiming;
        string triggerMode = NormalizeTrackBMode(active != null ? active.TriggerMode : Configuration.TrackBTriggerMode);
        bool autoLoop = active != null ? active.AutoLoop : Configuration.TrackBAutoLoop;
        int maxTimes = Math.Max(0, active != null ? active.MaxTimes : Configuration.TrackBMaxTimes);
        bool resetOnInteract = active != null ? active.ResetOnInteraction : Configuration.TrackBResetOnInteraction;
        TimingSpec directSpec = active != null ? active.ToTimingSpec() : Configuration.TrackBDirectTimingSpec();
        string customPrompt = active != null && !string.IsNullOrWhiteSpace(active.Prompt) ? active.Prompt : Configuration.TrackBPrompt;

        string sourceLabel = "自建";
        string effectivePrompt = customPrompt;
        TimingSpec effectiveSpec = directSpec;

        if (!string.IsNullOrWhiteSpace(bound))
        {
            if (bound == "__DEFAULT__")
            {
                sourceLabel = "多开·官方默认";
                if (followBound)
                    effectiveSpec = Configuration.GlobalTimingSpec();
                if (string.IsNullOrWhiteSpace(active?.Prompt))
                    effectivePrompt = string.IsNullOrWhiteSpace(Configuration.UpdatePrompt)
                        ? "[第二主轨多开 · 默认报点] 请自主查看周围环境、新闻或做点有趣的事。"
                        : $"[第二主轨多开 · 默认报点]\n{Configuration.UpdatePrompt}";
            }
            else if (bound == "__STUDY__")
            {
                sourceLabel = "多开·学习模式";
                if (followBound)
                {
                    effectiveSpec = new TimingSpec
                    {
                        Mode = TimingMode.Linear,
                        IntervalSeconds = Math.Max(10, Configuration.StudyBaseIntervalSeconds),
                        StepSeconds = Math.Max(1, Configuration.StudyStepSeconds),
                        MaxIntervalSeconds = Math.Max(Configuration.StudyBaseIntervalSeconds, Configuration.StudyMaxIntervalSeconds),
                        RandomOffsetSeconds = 0,
                        MinIntervalFloor = 10,
                    };
                }
                if (string.IsNullOrWhiteSpace(active?.Prompt))
                    effectivePrompt = $"[第二主轨多开 · 专注学习督导]\n{Configuration.StudyPrompt}";
            }
            else
            {
                CustomReportMode? rm = Configuration.CustomReportModes.FirstOrDefault(m =>
                    string.Equals(m.Name, bound, StringComparison.OrdinalIgnoreCase));
                sourceLabel = rm != null ? $"多开·{rm.Name}" : $"多开·{bound}";
                if (rm != null)
                {
                    if (followBound)
                        effectiveSpec = rm.IndependentActivity ? rm.ToTimingSpec() : Configuration.GlobalTimingSpec();
                    if (string.IsNullOrWhiteSpace(active?.Prompt) && !string.IsNullOrWhiteSpace(rm.Prompt))
                        effectivePrompt = $"[第二主轨多开 · {rm.Name}]\n{rm.Prompt}";
                    if (rm.IndependentActivity && rm.ResetOnInteraction != null && active == null)
                        resetOnInteract = rm.ResetOnInteraction.Value;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(effectivePrompt))
            effectivePrompt = $"[系统] 第二主轨（Track B）触发：你当前正同时跟进「{taskName}」。请以轻量的一两句话汇报或提醒，不要打断主线程。";

        return (taskName, bound, triggerMode, autoLoop, maxTimes, effectiveSpec, effectivePrompt, resetOnInteract, sourceLabel);
    }

    void HandleTrackBInteractionReset()
    {
        if (Configuration.MasterTrackBMode == false || Configuration.TrackBEnabled == false)
            return;
        var eff = ResolveTrackBEffective();
        if (eff.ResetOnInteraction == false)
            return;
        (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
        TrackBTriggeredCount = 0;
        TrackBNextActivityTime = nextAt;
        SaveTrackBState();
    }

    void SyncTrackBFromConfigChange(SystemEventBoostServiceConfig old, SystemEventBoostServiceConfig value)
    {
        var eff = ResolveTrackBEffective();
        CurrentTrackBTask = eff.TaskName;
        CurrentTrackBSourceLabel = eff.SourceLabel;
        CurrentTrackBMode = eff.TriggerMode;
        CurrentTrackBMaxTimes = eff.MaxTimes;

        if (value.MasterTrackBMode && value.TrackBEnabled)
        {
            if (old.TrackBEnabled == false
                || !string.Equals(old.ActiveTrackBTaskName, value.ActiveTrackBTaskName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(old.TrackBBoundReportModeName, value.TrackBBoundReportModeName, StringComparison.OrdinalIgnoreCase)
                || old.TrackBTimingMode != value.TrackBTimingMode
                || old.TrackBIntervalSeconds != value.TrackBIntervalSeconds)
            {
                if (old.TrackBEnabled == false)
                    TrackBTriggeredCount = 0;
                (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount);
                TrackBNextActivityTime = nextAt;
            }
        }
        else
        {
            TrackBNextActivityTime = null;
        }
        SaveTrackBState();
    }

    void SaveTrackBState()
    {
        try
        {
            lock (trackBStateLock)
            {
                string path = TrackBStatePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var eff = ResolveTrackBEffective();
                var obj = new JsonObject
                {
                    ["Enabled"] = Configuration.TrackBEnabled,
                    ["ActiveTaskName"] = Configuration.ActiveTrackBTaskName,
                    ["TaskName"] = eff.TaskName,
                    ["BoundReportModeName"] = eff.BoundMode,
                    ["SourceLabel"] = eff.SourceLabel,
                    ["IntervalSeconds"] = Math.Clamp(eff.Timing.IntervalSeconds, 5, 86400),
                    ["AutoLoop"] = eff.AutoLoop,
                    ["Mode"] = eff.TriggerMode,
                    ["MaxTimes"] = eff.MaxTimes,
                    ["TriggeredCount"] = Math.Max(0, TrackBTriggeredCount),
                    ["NextTriggerAt"] = TrackBNextActivityTime?.ToString("O"),
                    ["UpdatedAt"] = DateTime.Now.ToString("O")
                };
                var opts = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, obj.ToJsonString(opts), Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "保存 Track B 状态文件失败");
        }
    }

    void LoadTrackBState()
    {
        var eff = ResolveTrackBEffective();
        CurrentTrackBTask = eff.TaskName;
        CurrentTrackBSourceLabel = eff.SourceLabel;
        CurrentTrackBMode = eff.TriggerMode;
        CurrentTrackBMaxTimes = eff.MaxTimes;

        try
        {
            string path = TrackBStatePath;
            if (!File.Exists(path))
            {
                if (Configuration.MasterTrackBMode && Configuration.TrackBEnabled)
                {
                    (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
                    TrackBNextActivityTime = nextAt;
                    SaveTrackBState();
                }
                return;
            }

            string json = File.ReadAllText(path, Encoding.UTF8);
            JsonObject? obj = JsonNode.Parse(json)?.AsObject();
            if (obj == null)
                return;

            bool enabled = obj["Enabled"]?.GetValue<bool>() ?? false;
            string? activeName = obj["ActiveTaskName"]?.GetValue<string>();
            string taskName = obj["TaskName"]?.GetValue<string>() ?? eff.TaskName;
            string? boundName = obj["BoundReportModeName"]?.GetValue<string>();
            int intervalSec = obj["IntervalSeconds"]?.GetValue<int>() ?? Configuration.TrackBIntervalSeconds;
            bool autoLoop = obj["AutoLoop"]?.GetValue<bool>() ?? Configuration.TrackBAutoLoop;
            string mode = NormalizeTrackBMode(obj["Mode"]?.GetValue<string>() ?? Configuration.TrackBTriggerMode);
            int maxTimes = Math.Max(0, obj["MaxTimes"]?.GetValue<int>() ?? Configuration.TrackBMaxTimes);
            int triggeredCount = Math.Max(0, obj["TriggeredCount"]?.GetValue<int>() ?? 0);
            string? nextAtStr = obj["NextTriggerAt"]?.GetValue<string>();

            if (enabled && Configuration.MasterTrackBMode)
            {
                Configuration.TrackBEnabled = true;
                if (!string.IsNullOrWhiteSpace(activeName))
                    Configuration.ActiveTrackBTaskName = activeName;
                if (!string.IsNullOrWhiteSpace(boundName))
                    Configuration.TrackBBoundReportModeName = boundName;
                Configuration.TrackBTaskName = taskName;
                Configuration.TrackBIntervalSeconds = Math.Clamp(intervalSec, 5, 86400);
                Configuration.TrackBAutoLoop = autoLoop;
                Configuration.TrackBTriggerMode = mode;
                Configuration.TrackBMaxTimes = maxTimes;

                eff = ResolveTrackBEffective();
                CurrentTrackBTask = eff.TaskName;
                CurrentTrackBSourceLabel = eff.SourceLabel;
                CurrentTrackBMode = eff.TriggerMode;
                CurrentTrackBMaxTimes = eff.MaxTimes;
                TrackBTriggeredCount = triggeredCount;

                if (!string.IsNullOrWhiteSpace(nextAtStr)
                    && DateTime.TryParse(nextAtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsedNext))
                {
                    TrackBNextActivityTime = parsedNext > DateTime.Now ? parsedNext : DateTime.Now.AddSeconds(4);
                }
                else
                {
                    (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount);
                    TrackBNextActivityTime = nextAt;
                }
            }
            else
            {
                Configuration.TrackBEnabled = false;
                TrackBNextActivityTime = null;
                TrackBTriggeredCount = 0;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载 Track B 状态文件失败");
        }
    }

    void TickTrackB()
    {
        if (isActiveEventsPaused)
            return;
        if (Configuration.MasterTrackBMode == false || Configuration.TrackBEnabled == false)
        {
            if (TrackBNextActivityTime != null)
                TrackBNextActivityTime = null;
            return;
        }
        if (IsSleeping)
            return;
        if (Configuration.TrackBSuppressInWorkMode && IsWorkModeActive)
            return;
        if (TrackBNextActivityTime == null)
        {
            var eff = ResolveTrackBEffective();
            CurrentTrackBTask = eff.TaskName;
            CurrentTrackBSourceLabel = eff.SourceLabel;
            CurrentTrackBMode = eff.TriggerMode;
            CurrentTrackBMaxTimes = eff.MaxTimes;
            (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount);
            TrackBNextActivityTime = nextAt;
            SaveTrackBState();
            return;
        }

        if (IsPeakSuppressedNow)
        {
            // 峰谷省资源：高峰时段第二主轨同样不触发，到点后按 5 分钟粒度顺延，谷时恢复后继续
            if (DateTime.Now >= TrackBNextActivityTime.Value)
                TrackBNextActivityTime = DateTime.Now.AddMinutes(5);
            return;
        }

        if (DateTime.Now >= TrackBNextActivityTime.Value)
            FireTrackB();
    }

    void FireTrackB()
    {
        var eff = ResolveTrackBEffective();
        CurrentTrackBTask = eff.TaskName;
        CurrentTrackBSourceLabel = eff.SourceLabel;
        CurrentTrackBMode = eff.TriggerMode;
        CurrentTrackBMaxTimes = eff.MaxTimes;

        TrackBTriggeredCount++;
        trackBLastFiredAt = DateTime.Now;
        trackBLastTaskName = eff.TaskName;

        bool reachedMax = eff.MaxTimes > 0 && TrackBTriggeredCount >= eff.MaxTimes;
        bool shouldStop = !eff.AutoLoop || reachedMax;

        if (shouldStop)
        {
            Configuration.TrackBEnabled = false;
            TrackBNextActivityTime = null;
            SaveConfig();
        }
        else
        {
            (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount);
            TrackBNextActivityTime = nextAt;
        }

        scheduleFingerprint = BuildScheduleFingerprint();
        SaveTrackBState();

        int alertSec = Math.Clamp(Configuration.TrackBAlertSeconds, 5, 300);
        string countTag = eff.MaxTimes > 0
            ? $"（{TrackBTriggeredCount}/{eff.MaxTimes}）"
            : (TrackBTriggeredCount > 1 ? $"（第{TrackBTriggeredCount}次）" : "");
        string endTag = shouldStop ? " · 已完结" : "";

        switch (eff.TriggerMode)
        {
            case "Silent":
                trackBAlertUntil = DateTime.Now.AddSeconds(alertSec);
                trackBToastText = null;
                break;

            case "Bubble":
                trackBAlertUntil = DateTime.Now.AddSeconds(alertSec);
                trackBToastText = $"提醒：{eff.TaskName}{countTag}{endTag}";
                _ = TryShowDeskPetBubbleAsync($"【{eff.TaskName}】时间到啦{countTag}{endTag}");
                break;

            case "QQ":
                trackBAlertUntil = DateTime.Now.AddSeconds(Math.Min(alertSec, 15));
                trackBToastText = $"已私聊 QQ 提醒：{eff.TaskName}{countTag}";
                _ = TrySendOwnerPrivateQQAsync($"[第二主轨 · {CharacterName}] {eff.TaskName}{countTag}{(shouldStop ? "（本次后已自动完结）" : "")}",
                    onFail: reason =>
                    {
                        trackBToastText = $"QQ未送达({reason})：{eff.TaskName}{countTag}";
                        interactor.Poke($"[第二主轨 QQ 未送达（{reason}），转为当前信道提醒] {eff.TaskName}{countTag}");
                    });
                break;

            default:
                trackBAlertUntil = DateTime.Now.AddSeconds(10);
                trackBToastText = null;
                string content = eff.Prompt.Replace("{task}", eff.TaskName);
                if (eff.MaxTimes > 0)
                    content += $"（当前第 {TrackBTriggeredCount}/{eff.MaxTimes} 次{(shouldStop ? "，已达上限将自动完结" : "")}）";
                if (!string.IsNullOrWhiteSpace(eff.BoundMode) && !content.Contains(eff.SourceLabel))
                    content = $"[{eff.SourceLabel}] {content}";
                interactor.Poke(content);
                break;
        }
    }

    public void ClearTrackBAlert()
    {
        trackBAlertUntil = null;
        trackBToastText = null;
    }

    public string SnoozeTrackBFromUi(int minutes) => SnoozeTrackBCore(minutes, fromUi: true);
    public string CompleteTrackBFromUi() => CompleteTrackBCore(remark: null, fromUi: true);

    public string SwitchTrackBFromUi(string? taskNameOrBoundMode)
    {
        if (string.IsNullOrWhiteSpace(taskNameOrBoundMode))
            return CompleteTrackBCore("手动关闭", fromUi: true);
        return ActivateTrackBTarget(taskNameOrBoundMode.Trim(), fromUi: true);
    }

    public void ResetTrackBStateFromUi()
    {
        TrackBTriggeredCount = 0;
        ClearTrackBAlert();
        var eff = ResolveTrackBEffective();
        if (Configuration.TrackBEnabled)
        {
            (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
            TrackBNextActivityTime = nextAt;
        }
        SaveTrackBState();
    }

    string ActivateTrackBTarget(string nameOrMode, bool fromUi)
    {
        if (Configuration.MasterTrackBMode == false)
        {
            if (!fromUi) interactor.Poke("(第二主轨总开关已关闭)");
            return "总开关已关闭";
        }

        TrackBTaskItem? item = Configuration.TrackBTasks.FirstOrDefault(t =>
            t.Enabled && string.Equals(t.Name, nameOrMode, StringComparison.OrdinalIgnoreCase));

        if (item != null)
        {
            Configuration.ActiveTrackBTaskName = item.Name;
            Configuration.TrackBEnabled = true;
            Configuration.TrackBTaskName = item.Name;
            Configuration.TrackBBoundReportModeName = item.BoundReportModeName;
            Configuration.TrackBTriggerMode = NormalizeTrackBMode(item.TriggerMode);
        }
        else
        {
            string? bound = NormalizeBoundModeName(nameOrMode);
            bool isMainMode = bound is "__DEFAULT__" or "__STUDY__"
                || Configuration.CustomReportModes.Any(m => m.Enabled && string.Equals(m.Name, bound, StringComparison.OrdinalIgnoreCase));

            if (isMainMode)
            {
                string displayName = bound == "__DEFAULT__" ? "默认官方报点" : (bound == "__STUDY__" ? "专注学习模式" : bound!);
                Configuration.ActiveTrackBTaskName = null;
                Configuration.TrackBEnabled = true;
                Configuration.TrackBBoundReportModeName = bound;
                Configuration.TrackBFollowBoundTiming = true;
                Configuration.TrackBTaskName = displayName;
                Configuration.TrackBTriggerMode = "Poke";
                Configuration.TrackBAutoLoop = true;
                Configuration.TrackBMaxTimes = 0;
            }
            else
            {
                if (!fromUi)
                    interactor.Poke($"(未找到启用的 Track B 自建任务或主报点模式「{nameOrMode}」，可先用 <CreateTrackBTask/> 创建)");
                return $"未找到「{nameOrMode}」";
            }
        }

        TrackBTriggeredCount = 0;
        ClearTrackBAlert();
        var eff = ResolveTrackBEffective();
        CurrentTrackBTask = eff.TaskName;
        CurrentTrackBSourceLabel = eff.SourceLabel;
        CurrentTrackBMode = eff.TriggerMode;
        CurrentTrackBMaxTimes = eff.MaxTimes;
        (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
        TrackBNextActivityTime = nextAt;

        scheduleFingerprint = BuildScheduleFingerprint();
        SaveConfig();
        SaveTrackBState();

        string msg = $"已开启 {eff.SourceLabel}：{eff.TaskName}（{eff.TriggerMode} · {TimingEngine.FormatSummary(eff.Timing)}）";
        if (!fromUi) interactor.Poke($"({msg})");
        return msg;
    }

    string SnoozeTrackBCore(int minutes, bool fromUi)
    {
        if (Configuration.MasterTrackBMode == false)
        {
            if (!fromUi) interactor.Poke("(第二主轨总开关已关闭)");
            return "总开关已关闭";
        }
        int mins = Math.Clamp(minutes, 1, 1440);
        DateTime now = DateTime.Now;
        bool recentlyFired = trackBLastFiredAt != null && (now - trackBLastFiredAt.Value).TotalMinutes <= 15;

        if (Configuration.TrackBEnabled)
        {
            TrackBNextActivityTime = (recentlyFired || TrackBNextActivityTime == null || TrackBNextActivityTime.Value <= now)
                ? now.AddMinutes(mins)
                : TrackBNextActivityTime.Value.AddMinutes(mins);
        }
        else if (!string.IsNullOrWhiteSpace(trackBLastTaskName) && recentlyFired)
        {
            Configuration.TrackBEnabled = true;
            TrackBNextActivityTime = now.AddMinutes(mins);
        }
        else
        {
            if (!fromUi) interactor.Poke("(当前没有运行中或刚触发的第二主轨任务，无法顺延)");
            return "无运行中任务";
        }

        ClearTrackBAlert();
        trackBLastFiredAt = null;
        scheduleFingerprint = BuildScheduleFingerprint();
        SaveConfig();
        SaveTrackBState();

        string nextStr = TrackBNextActivityTime!.Value.ToString("HH:mm:ss");
        if (!fromUi)
            interactor.Poke($"(已将第二主轨【{CurrentTrackBTask}】顺延 {mins} 分钟，下次提醒：{nextStr})");
        return $"已顺延至 {nextStr}";
    }

    string CompleteTrackBCore(string? remark, bool fromUi)
    {
        if (Configuration.TrackBEnabled == false && TrackBNextActivityTime == null)
        {
            if (!fromUi) interactor.Poke("(当前未运行第二主轨 Track B)");
            return "当前未运行";
        }

        string oldTask = CurrentTrackBTask;
        Configuration.TrackBEnabled = false;
        TrackBNextActivityTime = null;
        ClearTrackBAlert();
        scheduleFingerprint = BuildScheduleFingerprint();
        SaveConfig();
        SaveTrackBState();

        if (!fromUi)
        {
            interactor.Poke(string.IsNullOrWhiteSpace(remark)
                ? $"(第二主轨 Track B【{oldTask}】已完成并关闭)"
                : $"(第二主轨 Track B【{oldTask}】已完成并关闭：{remark})");
        }
        return $"已完结「{oldTask}」";
    }

    #endregion

    #region 连环催办轰炸（BombardMode）

    void SaveBombardState()
    {
        try
        {
            lock (bombardLock)
            {
                string path = BombardStatePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var opts = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                string json = JsonSerializer.Serialize(bombardTasks, opts);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "保存 Bombard 状态文件失败");
        }
    }

    void LoadBombardState()
    {
        try
        {
            string path = BombardStatePath;
            if (!File.Exists(path))
                return;
            string json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<BombardTaskItem>>(json);
            if (loaded == null)
                return;
            lock (bombardLock)
            {
                bombardTasks.Clear();
                foreach (var item in loaded)
                {
                    if (item.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending)
                    {
                        if (item.NextTriggerAt < DateTime.Now)
                            item.NextTriggerAt = DateTime.Now.AddSeconds(5);
                    }
                    bombardTasks.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载 Bombard 状态文件失败");
        }
    }

    void TickBombard()
    {
        if (Configuration.MasterBombardMode == false || IsSleeping || isActiveEventsPaused)
            return;

        List<BombardTaskItem>? dueList = null;
        lock (bombardLock)
        {
            DateTime now = DateTime.Now;
            foreach (var item in bombardTasks)
            {
                if (item.Status is not (BombardTaskStatus.Bombarding or BombardTaskStatus.Pending))
                    continue;
                if (now >= item.NextTriggerAt)
                    (dueList ??= []).Add(item);
            }
        }
        if (dueList == null || dueList.Count == 0)
            return;

        foreach (var item in dueList)
            FireBombardItem(item);
        SaveBombardState();
    }

    void FireBombardItem(BombardTaskItem item)
    {
        bool escalated;
        bool finished;
        int curRound;
        int maxRounds;
        string taskName;
        string customPrompt;

        lock (bombardLock)
        {
            item.Status = BombardTaskStatus.Bombarding;
            item.CurrentRound++;
            item.LastTriggeredAt = DateTime.Now;
            curRound = item.CurrentRound;
            maxRounds = item.MaxRounds;
            taskName = item.TaskName;
            customPrompt = string.IsNullOrWhiteSpace(item.Prompt) ? item.TaskName : item.Prompt!;
            escalated = item.EscalateRound > 0 && curRound >= item.EscalateRound;
            finished = maxRounds > 0 && curRound >= maxRounds;

            if (finished)
                item.Status = BombardTaskStatus.Exhausted;
            else
                item.NextTriggerAt = DateTime.Now.AddSeconds(Math.Clamp(item.IntervalSeconds, 5, 3600));
        }

        string roundBadge = maxRounds > 0 ? $"第 {curRound}/{maxRounds} 轮" : $"第 {curRound} 轮";
        string tailHint = finished
            ? "（已达最大轰炸轮数并结束）"
            : $"（若已达成请立即调用 <StopBombard taskId=\"{item.Id}\"/> 停止催办）";

        if (escalated)
        {
            _ = TryShowDeskPetBubbleAsync($"[紧急催办 {roundBadge}] {taskName}");
            _ = TrySendOwnerPrivateQQAsync($"[连环催办升级 · {CharacterName}] ({roundBadge}) {customPrompt}", null);
        }
        else
        {
            _ = TryShowDeskPetBubbleAsync($"[催办 {roundBadge}] {taskName}");
        }

        interactor.Poke($"[连环催办轰炸{(escalated ? "·双轨升级" : "")} | ID:{item.Id} | {roundBadge}] 目标：{taskName}\n提示：{customPrompt}\n{tailHint}");
    }

    public string StopBombardFromUi(string? id)
    {
        int count = 0;
        lock (bombardLock)
        {
            foreach (var t in bombardTasks)
            {
                if (t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending
                    && (string.IsNullOrWhiteSpace(id) || string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)))
                {
                    t.Status = BombardTaskStatus.Stopped;
                    t.ResolveReason = "面板手动停止";
                    count++;
                }
            }
        }
        if (count > 0) SaveBombardState();
        return count > 0 ? $"已停止 {count} 项" : "无活跃催办";
    }

    public string ClearAllBombardFromUi()
    {
        int count = 0;
        lock (bombardLock)
        {
            foreach (var t in bombardTasks)
            {
                if (t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending)
                {
                    t.Status = BombardTaskStatus.Stopped;
                    t.ResolveReason = "面板一键全停";
                    count++;
                }
            }
        }
        if (count > 0) SaveBombardState();
        return count > 0 ? $"已全停 {count} 项" : "无活跃催办";
    }

    #endregion

    #region 跨模块轻量派发（桌宠气泡 & QQ直推）

    async Task TryShowDeskPetBubbleAsync(string text)
    {
        try
        {
            var instances = ChatActivity?.Container?.Instances.ToList();
            if (instances == null || instances.Count == 0)
                return;

            object? deskPet = instances.FirstOrDefault(inst =>
                inst.GetType().FullName == "Alife.Function.DeskPet.Live2DDeskPet"
                || inst.GetType().GetInterfaces().Any(i => i.FullName == "Alife.Function.DeskPet.IDeskPet"));
            if (deskPet == null)
                return;

            MethodInfo? showMethod = deskPet.GetType().GetMethod("ShowSubtitle", BindingFlags.Public | BindingFlags.Instance);
            if (showMethod == null)
                return;

            object? ret = showMethod.Invoke(deskPet, [text]);
            if (ret is Task t)
                await t;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "调用桌宠 ShowSubtitle 轻气泡失败");
        }
    }

    async Task TrySendOwnerPrivateQQAsync(string qqText, Action<string>? onFail)
    {
        string failReason = "";
        try
        {
            var instances = ChatActivity?.Container?.Instances.ToList();
            object? qchat = instances?.FirstOrDefault(inst =>
                inst.GetType().FullName == "Alife.Function.QChat.QChatService"
                || inst.GetType().FullName == "QQSuite.Core.QChatService");
            if (qchat == null)
            {
                failReason = "未启用 QChatService";
            }
            else
            {
                Type qType = qchat.GetType();
                bool isConnected = (bool)(qType.GetProperty("IsConnected")?.GetValue(qchat) ?? false);
                object? qCfg = qType.GetProperty("Configuration")?.GetValue(qchat);
                long ownerId = qCfg != null ? (long)(qCfg.GetType().GetProperty("OwnerId")?.GetValue(qCfg) ?? 0L) : 0L;
                object? oneBotClient = qType.GetField("oneBotClient", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(qchat);

                if (!isConnected || oneBotClient == null)
                {
                    failReason = "QQ 未连接";
                }
                else if (ownerId <= 0)
                {
                    failReason = "未配置 OwnerId";
                }
                else
                {
                    MethodInfo? instSend = oneBotClient.GetType().GetMethod("SendPrivateMessage",
                        BindingFlags.Public | BindingFlags.Instance, null, [typeof(long), typeof(string)], null);
                    if (instSend != null)
                    {
                        object? ret = instSend.Invoke(oneBotClient, [ownerId, qqText]);
                        if (ret is Task t)
                            await t;
                        return;
                    }

                    Type? extType = qType.Assembly.GetType("Alife.Function.QChat.OneBotExtensions");
                    MethodInfo? extSend = extType?.GetMethod("SendPrivateMessage", BindingFlags.Public | BindingFlags.Static);
                    if (extSend != null)
                    {
                        object? ret = extSend.Invoke(null, [oneBotClient, ownerId, qqText]);
                        if (ret is Task t)
                            await t;
                        return;
                    }
                    failReason = "未找到 SendPrivateMessage";
                }
            }
        }
        catch (Exception ex)
        {
            failReason = ex.Message;
            logger.LogWarning(ex, "直推 QQ 私聊失败");
        }
        onFail?.Invoke(failReason);
    }

    #endregion

    #region 自主活跃调度（融合学习模式 + 灵活计时 + 各模式叠加）

    void TickSleep()
    {
        if (sleepUntil == null || DateTime.Now < sleepUntil.Value)
            return;
        sleepUntil = null;
        sleepWaitForUser = false;
        sleepWakePending = true;
        continuousTimerCount = 0;
        nextActivityTime = DateTime.Now;
        lastScheduleTime = DateTime.Now;
    }

    public void ToggleActiveEventsPause()
    {
        if (isActiveEventsPaused)
            ResumeActiveEventsInternal(silent: true);
        else
            PauseActiveEventsInternal("手动暂停", silent: true);
    }

    void PauseActiveEventsInternal(string reason, bool silent)
    {
        if (isActiveEventsPaused)
            return;
        isActiveEventsPaused = true;
        activeEventsPauseReason = string.IsNullOrWhiteSpace(reason) ? "手动暂停" : reason.Trim();
        if (silent == false)
            interactor.Poke($"(主动事件已暂停[{activeEventsPauseReason}]，周期报点、定时任务、Track B 与连环催办已全部冻结，随时调用 ResumeActiveEvents 恢复)");
    }

    void ResumeActiveEventsInternal(bool silent)
    {
        if (isActiveEventsPaused == false)
            return;
        isActiveEventsPaused = false;
        activeEventsPauseReason = "";
        // 暂停期间可能跨越了睡眠/峰谷/模式切换，恢复时按当前配置整体重排，而不是简单顺延
        ResetScheduling();
        if (silent == false)
            interactor.Poke("(主动事件已恢复，周期报点与定时任务调度已重新启动)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("主动暂停所有主动事件（周期报点、定时任务、Track B 第二主轨、定点报时与连环催办），直至调用 ResumeActiveEvents 恢复。")]
    public void PauseActiveEvents([Description("暂停原因（可选）")] string reason = "")
    {
        if (isActiveEventsPaused)
        {
            interactor.Poke("(主动事件当前已经是暂停状态了)");
            return;
        }
        PauseActiveEventsInternal(string.IsNullOrWhiteSpace(reason) ? "手动暂停" : reason, silent: false);
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("恢复已暂停的主动事件，重新启动周期报点与定时任务调度。")]
    public void ResumeActiveEvents()
    {
        if (isActiveEventsPaused == false)
        {
            interactor.Poke("(主动事件当前未暂停)");
            return;
        }
        ResumeActiveEventsInternal(silent: false);
    }

    void TickActivity()
    {
        if (scheduleFingerprint != BuildScheduleFingerprint())
            ResetScheduling();

        if (IsWorkModeActive)
        {
            nextActivityTime = DateTime.Now.AddSeconds(5);
            return;
        }
        if (IsSleeping)
        {
            nextActivityTime = DateTime.Now.AddSeconds(10);
            return;
        }
        if (isActiveEventsPaused)
        {
            nextActivityTime = DateTime.Now.AddSeconds(10);
            lastScheduleTime = DateTime.Now;
            return;
        }
        if (DateTime.Now < nextActivityTime && sleepWakePending == false)
            return;

        (TimeSpan interval, string? text) = ComposeActivity();

        if (sleepWakePending)
        {
            string wakeText = string.IsNullOrWhiteSpace(Configuration.SleepWakePrompt)
                ? "(已睡醒，恢复正常自主活动)"
                : Configuration.SleepWakePrompt.Trim();
            text = string.IsNullOrEmpty(text) ? wakeText : $"{wakeText}\n{text}";
        }

        if (string.IsNullOrEmpty(text))
        {
            nextActivityTime = DateTime.Now.Add(interval);
            lastScheduleTime = DateTime.Now;
            return;
        }
        if (functionService.IsIdle == false)
        {
            nextActivityTime = DateTime.Now.Add(interval);
            lastScheduleTime = DateTime.Now;
            return;
        }

        sleepWakePending = false;
        interactor.Poke(text);
        continuousTimerCount++;
        if (IsStudyModeActive && isStudyBreakPhase == false)
            studyFocusLevel++;

        (TimeSpan nextInterval, _) = ComposeActivity();
        nextActivityTime = DateTime.Now.Add(nextInterval);
        lastScheduleTime = DateTime.Now;
    }

    (TimeSpan Interval, string? Text) ComposeActivity()
    {
        if (IsStudyModeActive)
        {
            studyPhaseStartTime ??= DateTime.Now;
            int sessionMin = Configuration.StudySessionMinutes > 0 ? Configuration.StudySessionMinutes : 45;
            int breakMin = Configuration.StudyBreakMinutes > 0 ? Configuration.StudyBreakMinutes : 10;
            double elapsedMin = (DateTime.Now - studyPhaseStartTime.Value).TotalMinutes;

            if (isStudyBreakPhase)
            {
                int breakElapsed = (int)elapsedMin;
                int remainMin = Math.Max(0, breakMin - breakElapsed);
                StringBuilder breakSb = new("系统周期报点。");
                int breakInterval = Math.Max(30, Configuration.StudyBreakIntervalSeconds);
                if (elapsedMin >= breakMin)
                    breakSb.Append($"【放风结束】{breakMin}m 放风已满。请温和提醒收尾归座，归座后调用 <StartStudySession/> 开启新一轮专注冲刺");
                else
                    breakSb.Append($"【学习放风中】放风休整中（已休 {breakElapsed}/{breakMin}m，剩 {remainMin}m）。静默守护不打扰；若已提前归座看题，可调用 <StartStudySession/>");
                return (TimeSpan.FromSeconds(breakInterval), breakSb.ToString());
            }
            else
            {
                int baseInterval = Math.Max(10, Configuration.StudyBaseIntervalSeconds);
                int step = Math.Max(1, Configuration.StudyStepSeconds);
                int maxInterval = Math.Max(baseInterval, Configuration.StudyMaxIntervalSeconds);
                int studyInterval = Math.Min(maxInterval, baseInterval + studyFocusLevel * step);

                int focusElapsed = (int)elapsedMin;
                StringBuilder studySb = new("系统周期报点。");
                if (elapsedMin >= sessionMin)
                    studySb.Append($"【专注目标达成】本轮专注已满 {focusElapsed} 分钟（达成 {sessionMin} 分钟目标）！请热情肯定并提醒进入 {breakMin} 分钟放风，同时调用 <StartStudyBreak/> 转入放风阶段");
                else
                {
                    studySb.Append(Configuration.StudyPrompt);
                    studySb.Append($" (专注节律: {focusElapsed}/{sessionMin}m, 阶梯 Lv.{studyFocusLevel}, 巡检 {studyInterval}s)");
                }
                return (TimeSpan.FromSeconds(studyInterval), studySb.ToString());
            }
        }

        bool peakActive = IsPeakSuppressedNow;
        if (peakActive && forceNextPoke)
            forceNextPoke = false;
        else if (peakActive && (Configuration.PeakSuppressGameMode || IsGameModeActive == false))
            return (TimeSpan.FromMinutes(5), null);

        if (IsGameModeActive)
        {
            int gameInterval = Math.Max(10, Configuration.GamePokeIntervalSeconds);
            string gameText = Configuration.GamePrompt;
            if (IsDndActive)
                gameText += "\n" + GetDndText();
            return (TimeSpan.FromSeconds(gameInterval), gameText);
        }

        TimingSpec spec = GetActiveTimingSpec();
        (int intervalSec, DateTime nextAt) = TimingEngine.ComputeNext(spec, continuousTimerCount);

        StringBuilder sb = new();
        CustomReportMode? activeMode = GetActiveReportMode();
        if (reportPromptPreInjected && activeMode == null)
        {
            sb.AppendLine("系统周期报点(请参考【闲时行动建议】)");
        }
        else
        {
            sb.AppendLine("系统周期报点。");
            sb.AppendLine(GetActiveReportPrompt());
        }
        if (spec.Mode == TimingMode.Exponential && continuousTimerCount >= Math.Clamp(spec.MaxRetryCount, 0, 20))
            sb.Append(Configuration.MasterAwake
                ? $"(系统周期报点已达最大间隔时间，如果你想重新活跃一段时间，请使用<{nameof(Awake)}>来重置周期报点)"
                : "(系统周期报点已达最大间隔时间，与主人聊几句即可重新活跃)");

        int finalSec = intervalSec;
        if (IsCuteModeActive && IsDndActive == false)
        {
            int cuteInterval = Math.Max(20, Configuration.CuteMinIntervalSeconds);
            if ((DateTime.Now - lastUserInteractionTime).TotalSeconds > Configuration.CuteIdleThrottleSeconds)
                cuteInterval = Math.Max(cuteInterval, Configuration.CuteMinIntervalSeconds * 3);
            finalSec = Math.Min(finalSec, cuteInterval);
            sb.AppendLine(Configuration.CutePrompt);
        }
        if (IsDndActive)
        {
            finalSec = Math.Max(finalSec, Math.Max(10, spec.IntervalSeconds));
            sb.AppendLine(GetDndText());
        }

        TimeSpan span = finalSec != intervalSec
            ? TimeSpan.FromSeconds(Math.Max(5, finalSec))
            : (nextAt - DateTime.Now);
        if (span.TotalSeconds < 1)
            span = TimeSpan.FromSeconds(1);
        return (span, sb.ToString());
    }

    string? GetActiveReportPrompt()
    {
        string? prompt = GetActiveReportMode()?.Prompt;
        return string.IsNullOrWhiteSpace(prompt) ? Configuration.UpdatePrompt : prompt;
    }

    CustomReportMode? GetActiveReportMode() =>
        string.IsNullOrWhiteSpace(Configuration.ActiveReportModeName)
            ? null
            : Configuration.CustomReportModes.FirstOrDefault(
                m => m.Enabled && string.Equals(m.Name, Configuration.ActiveReportModeName, StringComparison.OrdinalIgnoreCase));

    TimingSpec GetActiveTimingSpec()
    {
        CustomReportMode? mode = GetActiveReportMode();
        if (mode is { IndependentActivity: true })
            return mode.ToTimingSpec();
        return Configuration.GlobalTimingSpec();
    }

    bool ShouldResetOnInteraction()
    {
        CustomReportMode? mode = GetActiveReportMode();
        if (mode is { IndependentActivity: true } && mode.ResetOnInteraction != null)
            return mode.ResetOnInteraction.Value;
        return true;
    }

    public string ActivityParamsText
    {
        get
        {
            CustomReportMode? mode = GetActiveReportMode();
            string scope = mode is { IndependentActivity: true } ? $"「{mode.Name}」独立" : "全局";
            return $"{scope} · {TimingEngine.FormatSummary(GetActiveTimingSpec())}";
        }
    }

    void NextActivity()
    {
        if (IsStudyModeActive)
        {
            (TimeSpan span, _) = ComposeActivity();
            nextActivityTime = DateTime.Now.Add(span);
            lastScheduleTime = DateTime.Now;
            return;
        }
        TimingSpec spec = GetActiveTimingSpec();
        (_, DateTime nextAt) = TimingEngine.ComputeNext(spec, continuousTimerCount);
        nextActivityTime = nextAt;
        lastScheduleTime = DateTime.Now;
    }

    void ApplyReportModeChange()
    {
        continuousTimerCount = 0;
        NextActivity();
    }

    /// <summary>当前是否处于「峰谷暂停自发活动」状态（节假日豁免与生效星期已在 IsPeakHour 内处理）</summary>
    internal bool IsPeakSuppressedNow =>
        Configuration.MasterPeakMode && Configuration.PeakModeEnabled && IsPeakHour(DateTime.Now);

    bool IsPeakHour(DateTime now)
    {
        DateTime bj = now.ToUniversalTime().AddHours(8);
        if (Configuration.PeakHolidayExempt && GetHolidayName(bj.Date) != null)
            return false;
        if ((Configuration.PeakDayBits & (1 << (int)bj.DayOfWeek)) == 0)
            return false;
        return Configuration.PeakHours.Any(range => range.Contains(bj.Hour));
    }

    string? GetHolidayName(DateTime bjDate) =>
        Configuration.PeakHolidays?.FirstOrDefault(r => r.Contains(bjDate))?.Name;

    public string? TodayHolidayName => GetHolidayName(DateTime.UtcNow.AddHours(8));

    public bool IsPeakExemptByHoliday =>
        Configuration.MasterPeakMode && Configuration.PeakModeEnabled
        && Configuration.PeakHolidayExempt && TodayHolidayName != null;

    #endregion

    #region AI函数：专注学习模式（含黑盒低头触发联动）

    public void SyncStudyModeTrigger(bool enable)
    {
        // 默认不碰其它插件的数据：只有用户在面板显式开启「联动黑盒低头抓包」后才读写
        if (Configuration.StudySyncBlackBox == false)
            return;
        try
        {
            if (string.IsNullOrWhiteSpace(CharacterName))
                return;
            string roleName = CharacterName;
            string triggerDir = Path.Combine(Alife.Foundation.AlifePath.StorageFolderPath, "BlackBox", "triggers");
            string triggerPath = Path.Combine(triggerDir, $"{roleName}.json");
            if (!File.Exists(triggerPath))
                return;

            if (File.Exists(triggerPath))
            {
                string json = File.ReadAllText(triggerPath);
                var node = JsonNode.Parse(json)?.AsArray();
                if (node != null)
                {
                    bool modified = false;
                    foreach (var item in node)
                    {
                        if (item is JsonObject obj)
                        {
                            string name = obj["Name"]?.GetValue<string>() ?? "";
                            string id = obj["Id"]?.GetValue<string>() ?? "";
                            if (name.Contains("学习模式低头30秒抓包") || id == "104d360f")
                            {
                                obj["Enabled"] = enable;
                                obj["Paused"] = !enable;
                                modified = true;
                            }
                        }
                    }
                    if (modified)
                    {
                        var opts = new JsonSerializerOptions
                        {
                            WriteIndented = true,
                            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                        };
                        File.WriteAllText(triggerPath, node.ToJsonString(opts));
                    }
                }
            }

            var engineType = Type.GetType("Alife.BlackBoxSuite.BlackBoxEngine, Alife.BlackBoxSuite")
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Alife.BlackBoxSuite.BlackBoxEngine")).FirstOrDefault(t => t != null);
            if (engineType != null)
            {
                var instance = engineType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (instance != null)
                {
                    var getRules = engineType.GetMethod("GetRoleRules", [typeof(string)]);
                    var setRules = engineType.GetMethods().FirstOrDefault(m => m.Name == "SetRoleRules");
                    if (getRules != null && setRules != null)
                    {
                        if (getRules.Invoke(instance, [roleName]) is System.Collections.IList rules)
                        {
                            foreach (var r in rules)
                            {
                                var rType = r.GetType();
                                string rName = rType.GetProperty("Name")?.GetValue(r) as string ?? "";
                                string rId = rType.GetProperty("Id")?.GetValue(r) as string ?? "";
                                if (rName.Contains("学习模式低头30秒抓包") || rId == "104d360f")
                                {
                                    rType.GetProperty("Enabled")?.SetValue(r, enable);
                                    rType.GetProperty("Paused")?.SetValue(r, !enable);
                                }
                            }
                            setRules.Invoke(instance, [roleName, rules]);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SyncStudyModeTrigger 动态同步低头规则异常");
        }
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("进入专注学习模式：以专注阶梯自适应退避算法进行高能督导巡检，并开启【45+10】黄金节律。当主人说「进入学习模式/开始学习/督导我学习」时使用。")]
    public void EnterStudyMode(
        [Description("初始基础巡检间隔（秒），默认30秒")] int baseInterval = 30,
        [Description("每轮专注递增秒数，默认50秒")] int stepSeconds = 50,
        [Description("最大退避间隔封顶（秒），默认230秒")] int maxInterval = 230,
        [Description("单轮专注目标时长（分钟），默认45分钟")] int sessionMinutes = 45,
        [Description("单轮放风休息时长（分钟），默认10分钟")] int breakMinutes = 10)
    {
        Configuration.StudyModeEnabled = true;
        SyncStudyModeTrigger(true);
        Configuration.StudyBaseIntervalSeconds = Math.Max(10, baseInterval);
        Configuration.StudyStepSeconds = Math.Max(1, stepSeconds);
        Configuration.StudyMaxIntervalSeconds = Math.Max(Configuration.StudyBaseIntervalSeconds, maxInterval);
        Configuration.StudySessionMinutes = Math.Max(1, sessionMinutes);
        Configuration.StudyBreakMinutes = Math.Max(1, breakMinutes);
        studyFocusLevel = 0;
        studyPhaseStartTime = DateTime.Now;
        isStudyBreakPhase = false;
        SaveConfig();
        nextActivityTime = DateTime.Now.AddSeconds(Configuration.StudyBaseIntervalSeconds);
        lastScheduleTime = DateTime.Now;
        interactor.Poke($"(已进入专注学习模式！节律 {Configuration.StudySessionMinutes}m+{Configuration.StudyBreakMinutes}m，巡检 {Configuration.StudyBaseIntervalSeconds}s +{Configuration.StudyStepSeconds}s 封顶 {Configuration.StudyMaxIntervalSeconds}s)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("转入学习放风休息阶段：开启10分钟放风计时，期间温和巡检免除清零紧逼。")]
    public void StartStudyBreak([Description("放风休息时长（分钟），默认10分钟")] int breakMinutes = 10)
    {
        Configuration.StudyModeEnabled = true;
        SyncStudyModeTrigger(false);
        Configuration.StudyBreakMinutes = Math.Max(1, breakMinutes);
        isStudyBreakPhase = true;
        studyPhaseStartTime = DateTime.Now;
        studyFocusLevel = 0;
        SaveConfig();
        int breakInterval = Math.Max(30, Configuration.StudyBreakIntervalSeconds);
        nextActivityTime = DateTime.Now.AddSeconds(breakInterval);
        lastScheduleTime = DateTime.Now;
        interactor.Poke($"(已转入学习放风休息阶段 {Configuration.StudyBreakMinutes} 分钟)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("开启新一轮学习专注阶段：重置专注计时与阶梯，开启心流冲刺。")]
    public void StartStudySession([Description("专注冲刺时长（分钟），默认45分钟")] int sessionMinutes = 45)
    {
        Configuration.StudyModeEnabled = true;
        SyncStudyModeTrigger(true);
        Configuration.StudySessionMinutes = Math.Max(1, sessionMinutes);
        isStudyBreakPhase = false;
        studyPhaseStartTime = DateTime.Now;
        studyFocusLevel = 0;
        SaveConfig();
        int baseSec = Math.Max(10, Configuration.StudyBaseIntervalSeconds);
        nextActivityTime = DateTime.Now.AddSeconds(baseSec);
        lastScheduleTime = DateTime.Now;
        interactor.Poke($"(已开启新一轮学习专注 {Configuration.StudySessionMinutes} 分钟，初始巡检 {baseSec}s)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("退出专注学习模式，恢复正常自主活动。")]
    public void ExitStudyMode()
    {
        if (Configuration.StudyModeEnabled == false)
        {
            interactor.Poke("(当前未处于学习模式)");
            return;
        }
        Configuration.StudyModeEnabled = false;
        SyncStudyModeTrigger(false);
        studyFocusLevel = 0;
        studyPhaseStartTime = null;
        isStudyBreakPhase = false;
        SaveConfig();
        ResetScheduling();
        interactor.Poke("(已退出专注学习模式，恢复日常模式)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("重置学习专注阶梯（分心惩罚）：将专注等级清零，恢复基础间隔极限紧逼巡检；放风阶段豁免。")]
    public void ResetStudyFocus([Description("清零原因（如：低头玩手机、发呆）")] string reason = "")
    {
        if (isStudyBreakPhase)
        {
            interactor.Poke("(当前处于放风休息阶段，暂不执行分心清零惩罚)");
            return;
        }
        studyFocusLevel = 0;
        int baseSec = Math.Max(10, Configuration.StudyBaseIntervalSeconds);
        nextActivityTime = DateTime.Now.AddSeconds(baseSec);
        lastScheduleTime = DateTime.Now;
        interactor.Poke(string.IsNullOrWhiteSpace(reason)
            ? $"(专注阶梯已清零，巡检重置为 {baseSec}s)"
            : $"(抓包警告：因「{reason}」专注阶梯已清零，巡检重置为 {baseSec}s！)");
    }

    #endregion

    #region AI函数：Track B 第二主轨（自建库 & 一键多开主任务模式）

    [XmlFunction(FunctionMode.OneShot)]
    [Description("创建一条可保存复用的第二主轨（Track B）任务：支持纯自建提醒，或直接多开主任务中的任意模式（如「默认」「学习模式」或自定义报点模式名称），且支持全部5种灵活计时策略。")]
    public void CreateTrackBTask(
        [Description("任务名称（如「喝水提醒」「副轨学习督学」）")] string name,
        [Description("多开主任务模式名：留空=纯自建任务；填「默认」=多开官方默认报点；填「学习模式」=多开专注学习；或填自定义报点模式名称")] string? bindReportMode = null,
        [Description("自定义提示词（自建任务必填；多开主模式时留空则直接复用主模式提示词）")] string prompt = "",
        [Description("触发方式：Silent / Bubble / QQ / Poke，默认 Poke")] string triggerMode = "Poke",
        [Description("计时策略：Exponential / Fixed / Linear / Sequence / DailyClock，默认 Fixed")] string timingMode = "Fixed",
        [Description("基础间隔（秒），Fixed/Linear/Exponential 时生效，默认 900")] int intervalSeconds = 900,
        [Description("线性步进秒数（Linear 时生效）")] int stepSeconds = 60,
        [Description("最大间隔封顶秒数（0=不封顶）")] int maxIntervalSeconds = 0,
        [Description("自定义时间序列（Sequence 时生效，如 \"60,180,600\" 或 \"1m,5m,15m\"）")] string? sequenceSeconds = null,
        [Description("定点时刻表（DailyClock 时生效，如 \"09:00,12:00,18:30\" 或 \":00,:30\"）")] string? clockTimes = null,
        [Description("活跃时段窗（如 \"08:00-23:00\"，留空=全天）")] string? activeTimeWindow = null,
        [Description("最大触发次数（0=不限）")] int maxTimes = 0,
        [Description("是否沿用被多开主模式自身的计时设置（仅 bindReportMode 非空时有效，默认 true）")] bool followBoundTiming = true)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            interactor.Poke("(创建 Track B 任务失败：名称不能为空)");
            return;
        }
        if (Configuration.TrackBTasks.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            interactor.Poke($"(已存在同名 Track B 任务「{name}」，可直接调用 <SwitchTrackBTask taskName=\"{name}\"/> 启动)");
            return;
        }

        string? bound = NormalizeBoundModeName(bindReportMode);
        TimingMode tm = ParseTimingMode(timingMode, TimingMode.Fixed);
        var item = new TrackBTaskItem
        {
            Name = name,
            BoundReportModeName = bound,
            FollowBoundTiming = followBoundTiming,
            Prompt = prompt.Trim(),
            TriggerMode = NormalizeTrackBMode(triggerMode),
            AutoLoop = maxTimes != 1,
            MaxTimes = Math.Max(0, maxTimes),
            TimingMode = tm,
            IntervalSeconds = Math.Max(5, intervalSeconds),
            StepSeconds = Math.Max(0, stepSeconds),
            MaxIntervalSeconds = Math.Max(0, maxIntervalSeconds),
            SequenceSeconds = string.IsNullOrWhiteSpace(sequenceSeconds) ? "300,600,900,1800" : sequenceSeconds.Trim(),
            ClockTimes = string.IsNullOrWhiteSpace(clockTimes) ? "10:00,15:00,20:00" : clockTimes.Trim(),
            ActiveTimeWindow = activeTimeWindow?.Trim() ?? "",
        };
        Configuration.TrackBTasks.Add(item);
        SaveConfig();
        interactor.Poke($"(已创建第二主轨任务「{name}」：{item.SummaryText}。可用 <SwitchTrackBTask taskName=\"{name}\"/> 随时并行激活)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("切换/启动第二主轨（Track B）：传入自建任务名，或直接传入「默认」「学习模式」或任意主报点模式名称一键多开并行；传空或「关闭」则停用第二主轨。")]
    public void SwitchTrackBTask([Description("自建 Track B 任务名，或要多开的主模式名（默认/学习模式/自定义报点模式名）；留空/关闭=停用")] string taskName = "")
    {
        string s = taskName.Trim();
        if (string.IsNullOrWhiteSpace(s) || s is "关闭" or "停止" or "off" or "none")
        {
            CompleteTrackBCore("指令关闭", fromUi: false);
            return;
        }
        ActivateTrackBTarget(s, fromUi: false);
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("列出第二主轨（Track B）自建任务库、可多开的主任务模式及当前并行状态。")]
    public void ListTrackBTasks()
    {
        StringBuilder sb = new();
        var eff = ResolveTrackBEffective();
        sb.AppendLine($"当前状态：{(Configuration.TrackBEnabled ? $"运行中 · {eff.SourceLabel} · {eff.TaskName}（{eff.TriggerMode}，下次 {TrackBNextActivityTime:HH:mm:ss}）" : "未运行")}");
        sb.AppendLine("可多开主模式：默认（官方报点）、学习模式（专注督导）"
            + (Configuration.CustomReportModes.Count > 0
                ? "、" + string.Join("、", Configuration.CustomReportModes.Where(m => m.Enabled).Select(m => m.Name))
                : ""));
        if (Configuration.TrackBTasks.Count == 0)
        {
            sb.AppendLine("自建任务库：暂无");
        }
        else
        {
            sb.AppendLine("自建任务库：");
            foreach (var t in Configuration.TrackBTasks)
            {
                bool active = Configuration.TrackBEnabled && string.Equals(Configuration.ActiveTrackBTaskName, t.Name, StringComparison.OrdinalIgnoreCase);
                sb.AppendLine($"{(active ? "●" : "○")} {t.Name}（{t.SummaryText}）");
            }
        }
        interactor.Poke(sb.ToString());
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("删除一条第二主轨（Track B）自建任务。")]
    public void RemoveTrackBTask([Description("要删除的任务名称")] string name)
    {
        name = name.Trim();
        var item = Configuration.TrackBTasks.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (item == null)
        {
            interactor.Poke($"(未找到 Track B 自建任务「{name}」)");
            return;
        }
        bool wasActive = Configuration.TrackBEnabled && string.Equals(Configuration.ActiveTrackBTaskName, item.Name, StringComparison.OrdinalIgnoreCase);
        Configuration.TrackBTasks.Remove(item);
        if (wasActive)
        {
            Configuration.ActiveTrackBTaskName = null;
            Configuration.TrackBEnabled = false;
            TrackBNextActivityTime = null;
        }
        SaveConfig();
        SaveTrackBState();
        interactor.Poke($"(已删除 Track B 自建任务「{item.Name}」)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("快速启动或更新第二主动事件（Track B 并行主轨）。支持 Silent/Bubble/QQ/Poke、多开主模式(bindReportMode)及任意计时策略。")]
    public void StartTrackB(
        [Description("第二主轨任务名或关注事项（如「喝水提醒」；若设了 bindReportMode 可留作显示名）")] string task,
        [Description("独立提醒间隔（分钟），默认沿用配置或15分钟")] int? intervalMinutes = null,
        [Description("是否自动循环触发，默认true")] bool? autoLoop = null,
        [Description("触发方式：Silent / Bubble / QQ / Poke")] string? mode = null,
        [Description("最大触发次数（0=不限）")] int? maxTimes = null,
        [Description("独立提醒间隔（秒，优先级高于分钟，最低5秒）")] int? intervalSeconds = null,
        [Description("可选：多开主任务模式名称（如「默认」「学习模式」或自定义报点模式名）")] string? bindReportMode = null)
    {
        if (Configuration.MasterTrackBMode == false)
        {
            interactor.Poke("(第二主轨总开关已关闭)");
            return;
        }
        if (string.IsNullOrWhiteSpace(task) && string.IsNullOrWhiteSpace(bindReportMode))
        {
            interactor.Poke("(任务名称或 bindReportMode 不能同时为空)");
            return;
        }

        Configuration.ActiveTrackBTaskName = null;
        Configuration.TrackBEnabled = true;
        Configuration.TrackBBoundReportModeName = NormalizeBoundModeName(bindReportMode);
        Configuration.TrackBFollowBoundTiming = string.IsNullOrWhiteSpace(bindReportMode) == false && intervalSeconds == null && intervalMinutes == null;
        Configuration.TrackBTaskName = string.IsNullOrWhiteSpace(task) ? (bindReportMode ?? "自驱待办").Trim() : task.Trim();

        if (intervalSeconds is > 0)
        {
            Configuration.TrackBTimingMode = TimingMode.Fixed;
            Configuration.TrackBIntervalSeconds = Math.Clamp(intervalSeconds.Value, 5, 86400);
        }
        else if (intervalMinutes is > 0)
        {
            Configuration.TrackBTimingMode = TimingMode.Fixed;
            Configuration.TrackBIntervalSeconds = Math.Clamp(intervalMinutes.Value * 60, 5, 86400);
        }

        if (autoLoop != null)
            Configuration.TrackBAutoLoop = autoLoop.Value;
        Configuration.TrackBTriggerMode = !string.IsNullOrWhiteSpace(mode)
            ? NormalizeTrackBMode(mode)
            : NormalizeTrackBMode(Configuration.TrackBTriggerMode);
        if (maxTimes != null)
            Configuration.TrackBMaxTimes = Math.Max(0, maxTimes.Value);

        TrackBTriggeredCount = 0;
        ClearTrackBAlert();
        var eff = ResolveTrackBEffective();
        CurrentTrackBTask = eff.TaskName;
        CurrentTrackBSourceLabel = eff.SourceLabel;
        CurrentTrackBMode = eff.TriggerMode;
        CurrentTrackBMaxTimes = eff.MaxTimes;
        (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
        TrackBNextActivityTime = nextAt;

        scheduleFingerprint = BuildScheduleFingerprint();
        SaveConfig();
        SaveTrackBState();
        interactor.Poke($"(已启动第二主轨 Track B：【{eff.TaskName}】({eff.SourceLabel})，模式={eff.TriggerMode}，节奏={TimingEngine.FormatSummary(eff.Timing)}，下次={nextAt:HH:mm:ss})");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("完成并关闭当前第二主动事件（Track B）。")]
    public void CompleteTrackB([Description("完成说明（可选）")] string? remark = null)
        => CompleteTrackBCore(remark, fromUi: false);

    [XmlFunction(FunctionMode.OneShot)]
    [Description("将当前第二主动事件（Track B）快捷顺延指定分钟数，立即重排挂件并持久化。")]
    public void SnoozeTrackB([Description("顺延分钟数（1~1440，默认10）")] int minutes = 10)
        => SnoozeTrackBCore(minutes, fromUi: false);

    [XmlFunction(FunctionMode.OneShot)]
    [Description("更新运行中第二主轨（Track B）的参数（名称/间隔/模式/次数/多开模式绑定）。")]
    public void UpdateTrackB(
        [Description("新任务名称")] string? task = null,
        [Description("新间隔分钟")] int? intervalMinutes = null,
        [Description("新模式：Silent/Bubble/QQ/Poke")] string? mode = null,
        [Description("新最大次数")] int? maxTimes = null,
        [Description("新间隔秒数")] int? intervalSeconds = null)
    {
        if (Configuration.TrackBEnabled == false)
        {
            interactor.Poke("(当前未运行第二主轨 Track B)");
            return;
        }
        TrackBTaskItem? active = GetActiveTrackBTaskItem();
        if (!string.IsNullOrWhiteSpace(task))
        {
            if (active != null) active.Name = task.Trim();
            Configuration.TrackBTaskName = task.Trim();
            if (active != null) Configuration.ActiveTrackBTaskName = active.Name;
        }
        if (intervalSeconds is > 0)
        {
            int sec = Math.Clamp(intervalSeconds.Value, 5, 86400);
            if (active != null) { active.IntervalSeconds = sec; active.FollowBoundTiming = false; }
            else { Configuration.TrackBIntervalSeconds = sec; Configuration.TrackBFollowBoundTiming = false; }
        }
        else if (intervalMinutes is > 0)
        {
            int sec = Math.Clamp(intervalMinutes.Value * 60, 5, 86400);
            if (active != null) { active.IntervalSeconds = sec; active.FollowBoundTiming = false; }
            else { Configuration.TrackBIntervalSeconds = sec; Configuration.TrackBFollowBoundTiming = false; }
        }
        if (!string.IsNullOrWhiteSpace(mode))
        {
            string m = NormalizeTrackBMode(mode);
            if (active != null) active.TriggerMode = m;
            Configuration.TrackBTriggerMode = m;
        }
        if (maxTimes != null)
        {
            int mx = Math.Max(0, maxTimes.Value);
            if (active != null) active.MaxTimes = mx;
            Configuration.TrackBMaxTimes = mx;
        }

        ClearTrackBAlert();
        var eff = ResolveTrackBEffective();
        CurrentTrackBTask = eff.TaskName;
        CurrentTrackBSourceLabel = eff.SourceLabel;
        CurrentTrackBMode = eff.TriggerMode;
        CurrentTrackBMaxTimes = eff.MaxTimes;
        (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount);
        TrackBNextActivityTime = nextAt;
        scheduleFingerprint = BuildScheduleFingerprint();
        SaveConfig();
        SaveTrackBState();
        interactor.Poke($"(Track B 已更新：【{eff.TaskName}】模式={eff.TriggerMode}，节奏={TimingEngine.FormatSummary(eff.Timing)})");
    }

    #endregion

    #region AI函数：连环催办轰炸（BombardMode）

    [XmlFunction(FunctionMode.OneShot)]
    [Description("启动连环催办轰炸（BombardMode）：按短间隔高频连续催办指定任务，达到 escalateRound 轮数时自动双轨升级直推 QQ 私聊 + 桌宠气泡，直到被 StopBombard 结束或打满轮数。")]
    public void StartBombard(
        [Description("催办任务名称（如「放下手机做真题」「立即抬头回话」）")] string task,
        [Description("每轮轰炸的专属催促话术（可选）")] string? prompt = null,
        [Description("每次轰炸间隔（秒，5~3600），留空用默认")] int? intervalSeconds = null,
        [Description("最大轰炸轮数（0=无限循环），留空用默认")] int? maxRounds = null,
        [Description("第几轮起升级为 QQ私聊 + 桌宠双轨强提示（0=不升级），留空用默认")] int? escalateRound = null)
    {
        if (Configuration.MasterBombardMode == false)
        {
            interactor.Poke("(连环催办轰炸总开关已关闭)");
            return;
        }
        task = task.Trim();
        if (string.IsNullOrWhiteSpace(task))
        {
            interactor.Poke("(催办任务名不能为空)");
            return;
        }

        int iv = Math.Clamp(intervalSeconds ?? Configuration.BombardDefaultIntervalSeconds, 5, 3600);
        int mr = Math.Max(0, maxRounds ?? Configuration.BombardDefaultMaxRounds);
        int er = Math.Max(0, escalateRound ?? Configuration.BombardDefaultEscalateRound);

        var item = new BombardTaskItem
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            TaskName = task,
            Prompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim(),
            IntervalSeconds = iv,
            MaxRounds = mr,
            EscalateRound = er,
            CurrentRound = 0,
            Status = BombardTaskStatus.Bombarding,
            CreatedAt = DateTime.Now,
            NextTriggerAt = DateTime.Now.AddSeconds(iv),
        };
        lock (bombardLock)
            bombardTasks.Insert(0, item);
        SaveBombardState();
        interactor.Poke($"(已启动连环催办轰炸 [ID:{item.Id}]：「{task}」，每 {iv}s 一轮，上限 {(mr > 0 ? mr + "轮" : "无限")}，第 {er} 轮双轨升级)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("停止指定的连环催办轰炸任务（按 taskId 或任务名关键词匹配）。当确认主人已执行目标行为时立即调用。")]
    public void StopBombard(
        [Description("轰炸任务 ID（优先）或名称关键词；留空则停止最新一条活跃催办")] string? taskId = null,
        [Description("停止原因/解决备注（可选）")] string? reason = null)
    {
        int stopped = 0;
        List<string> names = [];
        lock (bombardLock)
        {
            var actives = bombardTasks.Where(t => t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending).ToList();
            IEnumerable<BombardTaskItem> hits = string.IsNullOrWhiteSpace(taskId)
                ? actives.Take(1)
                : actives.Where(t => string.Equals(t.Id, taskId.Trim(), StringComparison.OrdinalIgnoreCase)
                    || t.TaskName.Contains(taskId.Trim(), StringComparison.OrdinalIgnoreCase));
            foreach (var h in hits)
            {
                h.Status = BombardTaskStatus.Resolved;
                h.ResolveReason = string.IsNullOrWhiteSpace(reason) ? "目标达成" : reason.Trim();
                stopped++;
                names.Add($"{h.TaskName}({h.Id})");
            }
        }
        if (stopped > 0)
            SaveBombardState();
        interactor.Poke(stopped > 0
            ? $"(已终止连环催办 {stopped} 项：{string.Join("、", names)})"
            : "(未找到匹配的活跃连环催办任务)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("列出当前所有活跃中的连环催办轰炸任务。")]
    public void ListBombardTasks()
    {
        var snap = GetBombardTasksSnapshot();
        var actives = snap.Where(t => t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending).ToList();
        if (actives.Count == 0)
        {
            interactor.Poke("(当前没有任何进行中的连环催办轰炸任务)");
            return;
        }
        StringBuilder sb = new($"当前进行中的连环催办 ({actives.Count} 项)：\n");
        foreach (var t in actives)
        {
            double rem = Math.Max(0, (t.NextTriggerAt - DateTime.Now).TotalSeconds);
            sb.AppendLine($"- [{t.Id}] {t.TaskName} | 轮次 {t.CurrentRound}/{(t.MaxRounds > 0 ? t.MaxRounds.ToString() : "∞")} | 每{t.IntervalSeconds}s | 下轮 {rem:0}s 后");
        }
        interactor.Poke(sb.ToString());
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("一键停止并清理全部正在进行的连环催办轰炸任务。")]
    public void ClearAllBombard()
    {
        int stopped = 0;
        lock (bombardLock)
        {
            foreach (var t in bombardTasks)
            {
                if (t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending)
                {
                    t.Status = BombardTaskStatus.Stopped;
                    t.ResolveReason = "AI 一键全部清空";
                    stopped++;
                }
            }
        }
        if (stopped > 0)
            SaveBombardState();
        interactor.Poke($"(已全部终止 {stopped} 项活跃连环催办任务)");
    }

    #endregion

    #region AI函数：游戏 / 睡眠 / 勿扰 / 撒娇 / 峰谷 / 间隔

    [XmlFunction(FunctionMode.OneShot)]
    [Description("进入游戏陪伴模式：以固定间隔主动查看屏幕游戏画面并陪伴主人。")]
    public void EnterGameMode([Description("Poke间隔（秒），默认60秒")] int intervalSeconds = 60)
    {
        Configuration.GameModeEnabled = true;
        Configuration.GamePokeIntervalSeconds = Math.Max(10, intervalSeconds);
        SaveConfig();
        nextActivityTime = DateTime.Now.AddSeconds(Math.Max(10, intervalSeconds));
        lastScheduleTime = DateTime.Now;
        interactor.Poke($"(已进入游戏陪伴模式，将每 {Configuration.GamePokeIntervalSeconds} 秒主动查看一次游戏画面陪伴主人)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("退出游戏陪伴模式。")]
    public void ExitGameMode()
    {
        Configuration.GameModeEnabled = false;
        SaveConfig();
        NextActivity();
        interactor.Poke("(已退出游戏陪伴模式，恢复常规活动节奏)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("进入睡眠模式：设定时间内不再主动活动，到点会自动睡醒。支持指定唤醒时间、指定时长、或等待主人发消息唤醒。")]
    public void GoSleep(
        [Description("唤醒时间：ISO-8601、\"2026-11-24 07:00\"、\"07:00\"、或 \"90m\"/\"2h\"")] string? wakeupTime = null,
        [Description("睡眠时长（分钟）")] int? durationMinutes = null,
        [Description("true=一直睡到主人发消息才唤醒（仅未给时间和时长时生效）")] bool waitForUser = false)
    {
        DateTime? wake = ParseWakeupTime(wakeupTime);
        bool invalidTime = string.IsNullOrWhiteSpace(wakeupTime) == false && wake == null;
        if (wake == null && durationMinutes is > 0)
            wake = DateTime.Now.AddMinutes(durationMinutes.Value);

        bool usedDefaultDuration = false;
        if (wake == null && waitForUser == false)
        {
            wake = DateTime.Now.AddHours(Configuration.SleepDefaultHours).AddMinutes(Configuration.SleepDefaultMinutes);
            usedDefaultDuration = true;
        }
        if (wake != null && wake.Value <= DateTime.Now)
            wake = DateTime.Now.AddSeconds(2);
        if (workPhase != WorkPhase.None)
            FinishWorkMode(autoReport: false);

        sleepWaitForUser = wake == null;
        sleepUntil = wake;
        sleepWakePending = false;
        nextActivityTime = DateTime.Now.AddSeconds(10);

        StringBuilder sb = new();
        sb.Append(sleepWaitForUser
            ? "(已进入睡眠模式，将保持安静，直到主人发来消息才恢复。"
            : $"(已进入睡眠模式，将在 {sleepUntil:yyyy-MM-dd HH:mm} 自动睡醒。");
        sb.Append("睡眠期间不会主动打扰，群聊消息也会静默处理)");
        if (invalidTime)
            sb.Append(usedDefaultDuration
                ? $"\n(注意：唤醒时间「{wakeupTime}」无法识别，已改用默认睡眠时长)"
                : $"\n(注意：唤醒时间「{wakeupTime}」无法识别，已改为等待主人发消息唤醒)");
        interactor.Poke(sb.ToString());
    }

    static DateTime? ParseWakeupTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        var match = System.Text.RegularExpressions.Regex.Match(text, @"^(?:(\d+)\s*h)?\s*(?:(\d+)\s*m)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success && (match.Groups[1].Success || match.Groups[2].Success))
        {
            int hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0;
            int minutes = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
            if (hours + minutes > 0)
                return DateTime.Now.AddHours(hours).AddMinutes(minutes);
        }
        if (int.TryParse(text, out int bareMinutes) && bareMinutes > 0)
            return DateTime.Now.AddMinutes(bareMinutes);
        if (DateTime.TryParseExact(text, ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime timeOnly))
        {
            DateTime today = DateTime.Today.Add(timeOnly.TimeOfDay);
            return today > DateTime.Now ? today : today.AddDays(1);
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime parsed)
            || DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out parsed))
            return parsed;
        return null;
    }

    void EndSleepState()
    {
        sleepUntil = null;
        sleepWaitForUser = false;
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("立即唤醒，恢复正常自主活动。")]
    public void WakeUp() => WakeUp(silent: false);

    [XmlFunction(FunctionMode.OneShot)]
    [Description("开启勿扰模式：自主活动但不打扰主人（禁止使用speak/qchat等打扰标签）。")]
    public void EnableDoNotDisturb([Description("允许AI自主做的事，逗号分隔")] string? actions = null)
    {
        Configuration.DndModeEnabled = true;
        if (string.IsNullOrWhiteSpace(actions) == false)
            Configuration.DndAllowedActions = actions.Trim();
        SaveConfig();
        interactor.Poke($"(已开启勿扰模式。可自主做：{Configuration.DndAllowedActions}，绝不打扰主人)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("关闭勿扰模式。")]
    public void DisableDoNotDisturb()
    {
        Configuration.DndModeEnabled = false;
        SaveConfig();
        NextActivity();
        interactor.Poke("(已关闭勿扰模式，可以正常打扰主人了)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("开启撒娇模式：更粘人主动找主人，活跃间隔压缩到最短。")]
    public void EnableCuteMode([Description("最短活跃间隔（秒），不得低于20")] int? minIntervalSeconds = null)
    {
        Configuration.CuteModeEnabled = true;
        if (minIntervalSeconds != null)
            Configuration.CuteMinIntervalSeconds = Math.Max(20, minIntervalSeconds.Value);
        SaveConfig();
        nextActivityTime = DateTime.Now.AddSeconds(Configuration.CuteMinIntervalSeconds);
        lastScheduleTime = DateTime.Now;
        interactor.Poke($"(已开启撒娇模式，最短活跃间隔 {Configuration.CuteMinIntervalSeconds} 秒)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("关闭撒娇模式。")]
    public void DisableCuteMode()
    {
        Configuration.CuteModeEnabled = false;
        SaveConfig();
        NextActivity();
        interactor.Poke("(已关闭撒娇模式)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("切换DeepSeek峰谷模式：高峰时段自动停止自主活跃。")]
    public void SetPeakMode(bool enabled)
    {
        Configuration.PeakModeEnabled = enabled;
        SaveConfig();
        NextActivity();
        interactor.Poke(enabled ? "(已开启峰谷模式)" : "(已关闭峰谷模式)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("自主调整基础活跃间隔（秒），最短5秒；若当前自定义模式开启了独立计时则调整该模式。")]
    public void SetActiveInterval([Description("间隔秒数，不得低于5")] int intervalSeconds)
    {
        int seconds = Math.Max(5, intervalSeconds);
        CustomReportMode? mode = GetActiveReportMode();
        if (mode is { IndependentActivity: true })
        {
            mode.IntervalSeconds = seconds;
            SaveConfig();
            ApplyReportModeChange();
            interactor.Poke($"(已将报点模式「{mode.Name}」的基础间隔调整为 {seconds} 秒)");
            return;
        }
        Configuration.UpdateInterval = seconds;
        SaveConfig();
        NextActivity();
        interactor.Poke($"(已将活跃间隔调整为 {seconds} 秒)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("灵活设置全局默认报点计时策略（支持 Exponential指数 / Fixed固定 / Linear线性 / Sequence序列 / DailyClock定点时刻表，以及活跃时段窗与互动免重置开关）。")]
    public void SetGlobalTiming(
        [Description("计时策略：Exponential / Fixed / Linear / Sequence / DailyClock")] string timingMode = "Exponential",
        [Description("基础间隔（秒，最低5秒）")] int? intervalSeconds = null,
        [Description("随机偏移（秒）")] int? randomOffsetSeconds = null,
        [Description("指数倍数（Exponential 时生效）")] int? intervalMultiplier = null,
        [Description("最大翻倍次数（Exponential 时生效）")] int? maxRetryCount = null,
        [Description("每轮递增秒数（Linear 时生效）")] int? stepSeconds = null,
        [Description("最大间隔封顶秒数（0=不封顶）")] int? maxIntervalSeconds = null,
        [Description("逗号时间序列（Sequence 时生效，如 \"30,60,180,300\" 或 \"1m,5m,15m\"）")] string? sequenceSeconds = null,
        [Description("序列到末尾是否从头循环（Sequence 时生效）")] bool? sequenceLoop = null,
        [Description("定点时刻表（DailyClock 时生效，如 \"08:30,12:00,18:00\" 或 \":00,:30\"）")] string? clockTimes = null,
        [Description("允许活跃时间窗（如 \"08:00-23:00\"，留空清空限制）")] string? activeTimeWindow = null,
        [Description("互动时是否重置倒计时（默认true；设为false则不因聊天打断报点节奏）")] bool? resetOnInteraction = null)
    {
        Configuration.UpdateTimingMode = ParseTimingMode(timingMode, Configuration.UpdateTimingMode);
        if (intervalSeconds is > 0) Configuration.UpdateInterval = Math.Max(5, intervalSeconds.Value);
        if (randomOffsetSeconds != null) Configuration.UpdateRandomOffset = Math.Max(0, randomOffsetSeconds.Value);
        if (intervalMultiplier is > 0) Configuration.UpdateIntervalMultiplier = Math.Max(1, intervalMultiplier.Value);
        if (maxRetryCount != null) Configuration.UpdateMaxRetryCount = Math.Clamp(maxRetryCount.Value, 0, 20);
        if (stepSeconds != null) Configuration.UpdateStepSeconds = Math.Max(0, stepSeconds.Value);
        if (maxIntervalSeconds != null) Configuration.UpdateMaxIntervalSeconds = Math.Max(0, maxIntervalSeconds.Value);
        if (sequenceSeconds != null) Configuration.UpdateSequenceSeconds = sequenceSeconds.Trim();
        if (sequenceLoop != null) Configuration.UpdateSequenceLoop = sequenceLoop.Value;
        if (clockTimes != null) Configuration.UpdateClockTimes = clockTimes.Trim();
        if (activeTimeWindow != null) Configuration.UpdateActiveTimeWindow = activeTimeWindow.Trim();
        if (resetOnInteraction != null) Configuration.ResetCountdownOnUserMessage = resetOnInteraction.Value;

        SaveConfig();
        ApplyReportModeChange();
        interactor.Poke($"(全局周期报点计时策略已更新：{TimingEngine.FormatSummary(Configuration.GlobalTimingSpec())})");
    }

    #endregion

    #region AI函数：报点模式（支持 5 种灵活计时策略）

    [XmlFunction(FunctionMode.OneShot)]
    [Description("创建自定义报点模式：替换周期报点提示词，并支持独立配置 Exponential/Fixed/Linear/Sequence/DailyClock 五种灵活计时策略、活跃时段窗与互动免重置。")]
    public void CreateReportMode(
        [Description("模式名称")] string name,
        [Description("周期报点提示词")] string prompt,
        [Description("独立基础间隔（秒，最低5秒）；传了计时参数即自动开启独立机制")] int? intervalSeconds = null,
        [Description("随机偏移（秒）")] int? randomOffsetSeconds = null,
        [Description("指数倍数")] int? intervalMultiplier = null,
        [Description("最大翻倍次数")] int? maxRetryCount = null,
        [Description("计时策略：Exponential / Fixed / Linear / Sequence / DailyClock")] string? timingMode = null,
        [Description("线性步进秒数（Linear 时生效）")] int? stepSeconds = null,
        [Description("最大间隔封顶秒数（0=不封顶）")] int? maxIntervalSeconds = null,
        [Description("逗号序列（Sequence 时生效，如 \"30,60,180,300\"）")] string? sequenceSeconds = null,
        [Description("序列到末项是否循环")] bool? sequenceLoop = null,
        [Description("定点时刻表（DailyClock 时生效，如 \"09:00,14:00\"）")] string? clockTimes = null,
        [Description("允许活跃时间窗（如 \"08:00-23:00\"）")] string? activeTimeWindow = null,
        [Description("互动时是否重置倒计时（留空跟随全局，false=不重置）")] bool? resetOnInteraction = null)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            interactor.Poke("(创建报点模式失败：名称不能为空)");
            return;
        }
        if (Configuration.CustomReportModes.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            interactor.Poke($"(已存在同名报点模式「{name}」，可用 <{nameof(SetReportModeActivity)}/> 调整)");
            return;
        }

        CustomReportMode mode = new() { Name = name, Prompt = prompt.Trim() };
        bool independent = intervalSeconds is > 0
            || randomOffsetSeconds != null || intervalMultiplier != null || maxRetryCount != null
            || !string.IsNullOrWhiteSpace(timingMode) || stepSeconds != null || maxIntervalSeconds != null
            || !string.IsNullOrWhiteSpace(sequenceSeconds) || sequenceLoop != null
            || !string.IsNullOrWhiteSpace(clockTimes) || !string.IsNullOrWhiteSpace(activeTimeWindow)
            || resetOnInteraction != null;

        if (independent)
        {
            mode.IndependentActivity = true;
            mode.TimingMode = ParseTimingMode(timingMode, TimingMode.Exponential);
            mode.IntervalSeconds = Math.Max(5, intervalSeconds ?? Configuration.UpdateInterval);
            mode.RandomOffsetSeconds = Math.Max(0, randomOffsetSeconds ?? Configuration.UpdateRandomOffset);
            mode.IntervalMultiplier = Math.Max(1, intervalMultiplier ?? Configuration.UpdateIntervalMultiplier);
            mode.MaxRetryCount = Math.Clamp(maxRetryCount ?? Configuration.UpdateMaxRetryCount, 0, 20);
            mode.StepSeconds = Math.Max(0, stepSeconds ?? 30);
            mode.MaxIntervalSeconds = Math.Max(0, maxIntervalSeconds ?? 0);
            if (!string.IsNullOrWhiteSpace(sequenceSeconds)) mode.SequenceSeconds = sequenceSeconds.Trim();
            if (sequenceLoop != null) mode.SequenceLoop = sequenceLoop.Value;
            if (!string.IsNullOrWhiteSpace(clockTimes)) mode.ClockTimes = clockTimes.Trim();
            if (!string.IsNullOrWhiteSpace(activeTimeWindow)) mode.ActiveTimeWindow = activeTimeWindow.Trim();
            mode.ResetOnInteraction = resetOnInteraction;
        }

        Configuration.CustomReportModes.Add(mode);
        SaveConfig();
        interactor.Poke($"(已创建报点模式「{name}」：{mode.ActivityText}。可用 <{nameof(SwitchReportMode)}/> 切换)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("调整已有自定义报点模式的独立计时机制与策略（5种模式全支持）。")]
    public void SetReportModeActivity(
        [Description("报点模式名称")] string name,
        [Description("是否启用独立活跃机制")] bool independent,
        [Description("基础间隔（秒）")] int intervalSeconds = 90,
        [Description("随机偏移（秒）")] int randomOffsetSeconds = 30,
        [Description("指数倍数")] int intervalMultiplier = 3,
        [Description("最大翻倍次数")] int maxRetryCount = 4,
        [Description("计时策略：Exponential / Fixed / Linear / Sequence / DailyClock")] string? timingMode = null,
        [Description("线性步进秒数")] int? stepSeconds = null,
        [Description("最大间隔封顶秒数")] int? maxIntervalSeconds = null,
        [Description("自定义逗号序列")] string? sequenceSeconds = null,
        [Description("序列是否循环")] bool? sequenceLoop = null,
        [Description("定点时刻表")] string? clockTimes = null,
        [Description("允许活跃时间窗")] string? activeTimeWindow = null,
        [Description("互动时是否重置（null跟随全局）")] bool? resetOnInteraction = null)
    {
        name = name.Trim();
        CustomReportMode? mode = Configuration.CustomReportModes.FirstOrDefault(
            m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (mode == null)
        {
            interactor.Poke($"(未找到报点模式「{name}」)");
            return;
        }

        mode.IndependentActivity = independent;
        if (independent)
        {
            if (!string.IsNullOrWhiteSpace(timingMode))
                mode.TimingMode = ParseTimingMode(timingMode, mode.TimingMode);
            mode.IntervalSeconds = Math.Max(5, intervalSeconds);
            mode.RandomOffsetSeconds = Math.Max(0, randomOffsetSeconds);
            mode.IntervalMultiplier = Math.Max(1, intervalMultiplier);
            mode.MaxRetryCount = Math.Clamp(maxRetryCount, 0, 20);
            if (stepSeconds != null) mode.StepSeconds = Math.Max(0, stepSeconds.Value);
            if (maxIntervalSeconds != null) mode.MaxIntervalSeconds = Math.Max(0, maxIntervalSeconds.Value);
            if (!string.IsNullOrWhiteSpace(sequenceSeconds)) mode.SequenceSeconds = sequenceSeconds.Trim();
            if (sequenceLoop != null) mode.SequenceLoop = sequenceLoop.Value;
            if (!string.IsNullOrWhiteSpace(clockTimes)) mode.ClockTimes = clockTimes.Trim();
            if (activeTimeWindow != null) mode.ActiveTimeWindow = activeTimeWindow.Trim();
            if (resetOnInteraction != null) mode.ResetOnInteraction = resetOnInteraction;
        }
        SaveConfig();
        if (string.Equals(Configuration.ActiveReportModeName, mode.Name, StringComparison.OrdinalIgnoreCase))
            ApplyReportModeChange();

        interactor.Poke($"(已更新报点模式「{mode.Name}」：{mode.ActivityText})");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("切换周期报点模式：切换到指定自定义模式，或传「默认/官方」切回默认官方报点。")]
    public void SwitchReportMode([Description("报点模式名称；传「默认」「官方」或留空切回官方")] string modeName = "")
    {
        modeName = modeName.Trim();
        if (string.IsNullOrWhiteSpace(modeName)
            || string.Equals(modeName, "默认", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeName, "官方", StringComparison.OrdinalIgnoreCase))
        {
            Configuration.ActiveReportModeName = null;
            SaveConfig();
            ApplyReportModeChange();
            interactor.Poke($"(已切换为默认官方报点，活跃机制：{ActivityParamsText})");
            return;
        }

        CustomReportMode? mode = Configuration.CustomReportModes.FirstOrDefault(
            m => m.Enabled && string.Equals(m.Name, modeName, StringComparison.OrdinalIgnoreCase));
        if (mode == null)
        {
            interactor.Poke($"(未找到启用的报点模式「{modeName}」)");
            return;
        }
        Configuration.ActiveReportModeName = mode.Name;
        SaveConfig();
        ApplyReportModeChange();
        interactor.Poke($"(已切换报点模式为「{mode.Name}」，活跃机制：{ActivityParamsText}：{mode.Prompt})");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("列出所有报点模式及其灵活计时策略。")]
    public void ListReportModes()
    {
        StringBuilder sb = new();
        string globalText = TimingEngine.FormatSummary(Configuration.GlobalTimingSpec());
        bool activeIsDefault = string.IsNullOrWhiteSpace(Configuration.ActiveReportModeName)
            || Configuration.CustomReportModes.All(m => !string.Equals(m.Name, Configuration.ActiveReportModeName, StringComparison.OrdinalIgnoreCase));
        sb.AppendLine(activeIsDefault ? $"● 默认官方报点（当前，{globalText}）" : $"○ 默认官方报点（{globalText}）");
        foreach (CustomReportMode mode in Configuration.CustomReportModes)
        {
            bool active = string.Equals(mode.Name, Configuration.ActiveReportModeName, StringComparison.OrdinalIgnoreCase);
            sb.AppendLine($"{(active ? "●" : "○")} {mode.Name}，{mode.ActivityText}{(mode.Enabled ? "" : "（已停用）")}：{mode.Prompt}");
        }
        interactor.Poke(sb.ToString());
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("删除自定义报点模式。")]
    public void RemoveReportMode([Description("要删除的报点模式名称")] string name)
    {
        name = name.Trim();
        CustomReportMode? mode = Configuration.CustomReportModes.FirstOrDefault(
            m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (mode == null)
        {
            interactor.Poke($"(未找到报点模式「{name}」)");
            return;
        }
        Configuration.CustomReportModes.Remove(mode);
        bool wasActive = string.Equals(Configuration.ActiveReportModeName, mode.Name, StringComparison.OrdinalIgnoreCase);
        if (wasActive)
            Configuration.ActiveReportModeName = null;
        SaveConfig();
        if (wasActive)
            ApplyReportModeChange();
        else
            NextActivity();
        interactor.Poke($"(已删除报点模式「{mode.Name}」{(wasActive ? "，已回退默认官方" : "")})");
    }

    #endregion

    #region AI函数：定时任务

    [XmlFunction(FunctionMode.OneShot)]
    [Description("创建一条循环定时任务：每天（或指定星期几）在固定时分触发。")]
    public void CreateScheduledTask(
        [Description("任务名称")] string name,
        [Description("触发内容")] string message,
        [Description("触发小时（0-23）")] int hour,
        [Description("触发分钟（0-59）")] int minute,
        [Description("星期几（1=周一...7=周日，留空=每天）")] string? daysOfWeek = null)
    {
        int bits = ParseDayBits(daysOfWeek);
        Configuration.ScheduledTasks.Add(new ScheduledTask
        {
            Name = name,
            Message = message,
            Type = ScheduledTaskType.Recurring,
            Hour = hour,
            Minute = minute,
            RecurringDayBits = bits,
        });
        SaveConfig();
        string daysText = bits == 0 ? "每天" : DayBitsText(bits);
        interactor.Poke($"(已创建循环任务「{name}」：{daysText} {hour:00}:{minute:00} 触发。触发内容：{message})");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("创建一条临时定时任务：N分钟后触发一次，触发后自动删除。")]
    public void CreateOneTimeTask(
        [Description("任务名称")] string name,
        [Description("触发内容")] string message,
        [Description("多少分钟后触发")] int afterMinutes)
    {
        afterMinutes = Math.Max(1, afterMinutes);
        ScheduledTask task = new()
        {
            Name = name,
            Message = message,
            Type = ScheduledTaskType.OneTime,
            TriggerTimeUtc = DateTime.UtcNow.AddMinutes(afterMinutes),
        };
        Configuration.ScheduledTasks.Add(task);
        if (IsWorkModeActive)
            workSessionTaskIds.Add(task.Id);
        SaveConfig();
        interactor.Poke($"(已创建临时任务「{name}」：{afterMinutes} 分钟后触发，触发后自动删除。触发内容：{message})");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("删除一条定时任务（按名称删除）。")]
    public void RemoveScheduledTask([Description("要删除的任务名称")] string name)
    {
        name = name.Trim();
        int removed = Configuration.ScheduledTasks.RemoveAll(t => t.Name == name);
        if (removed == 0)
        {
            interactor.Poke($"(未找到名为「{name}」的定时任务)");
            return;
        }
        SaveConfig();
        interactor.Poke($"(已删除 {removed} 条名为「{name}」的定时任务)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("列出当前所有定时任务。")]
    public void ListScheduledTasks()
    {
        var tasks = Configuration.ScheduledTasks.Where(t => t.Enabled).ToList();
        if (tasks.Count == 0)
        {
            interactor.Poke("(当前没有任何定时任务)");
            return;
        }
        interactor.Poke("当前定时任务：\n" + string.Join("\n", tasks.Select(t => $"- {t.Display} | {t.Message}")));
    }

    #endregion

    #region AI函数：官方基础机制（与官方TimedTask冲突时自动让出）

    [XmlFunction(FunctionMode.OneShot)]
    [Description("设置定点报时并重置报点节奏")]
    public void Awake([Description("报时时间")] DateTime time, [Description("备注")] string remark = "")
    {
        awakeReminderTime = time;
        awakeReminderRemark = remark;
        continuousTimerCount = 0;
        NextActivity();
        interactor.Poke($"已在 {time} 设置事件");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("等待几秒再继续")]
    public async Task Await([Description("等待秒数")] int second, CancellationToken cancellationToken)
    {
        if (second > 60)
            throw new Exception($"不支持等待超过60秒，长时间等待请使用<{nameof(Awake)}>模拟");
        await Task.Delay(second * 1000, cancellationToken);
        interactor.Poke("AWait已完成");
    }

    #endregion

    #region AI函数：工作模式

    [XmlFunction(FunctionMode.OneShot)]
    [Description("进入工作模式：当主人下达具体工作任务（写代码/改文件/跑脚本/查资料等）时使用。先列计划再逐步执行。")]
    public void EnterWorkMode([Description("工作任务描述")] string task)
    {
        if (Configuration.WorkModeEnabled == false || Configuration.MasterWorkMode == false)
        {
            interactor.Poke("(工作模式未启用，将按普通方式协助你)");
            return;
        }
        if (IsSleeping)
        {
            interactor.Poke("(当前处于睡眠模式，无法进入工作模式，需先调用 WakeUp 唤醒)");
            return;
        }
        if (workPhase != WorkPhase.None)
        {
            interactor.Poke($"(当前已在工作模式：{workTask}，步骤 {CurrentWorkStep}/{TotalWorkSteps}。可调用 AbortWorkMode 放弃当前任务再重新开始)");
            return;
        }

        workTask = task;
        workPhase = WorkPhase.Planning;
        workSteps.Clear();
        workCurrentIndex = -1;
        workPlanBuffer.Clear();
        workPhaseStartTime = DateTime.Now;
        nextActivityTime = DateTime.Now.AddSeconds(5);

        interactor.Poke($"""
            [已进入工作模式] 任务：{task}

            请先分析任务，并用 <plan> 标签输出编号执行计划（最多 {Configuration.WorkMaxSteps} 步），格式如下：
            <plan>
            1. 第一步做什么
            2. 第二步做什么
            ...
            </plan>
            输出计划后系统会自动逐步引导你执行。可用工具：{Configuration.WorkInjectedTools}
            """);
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("工作模式专用：标记当前步骤已完成，推进到下一步。")]
    public void WorkStepDone() => CompleteCurrentStep();

    [XmlFunction(FunctionMode.OneShot)]
    [Description("工作模式专用：跳过当前无法完成的步骤，继续下一步。")]
    public void SkipWorkStep() => SkipCurrentStep();

    [XmlFunction(FunctionMode.OneShot)]
    [Description("查看当前工作模式的计划和各步骤完成进度。")]
    public void ListWorkPlan()
    {
        if (workPhase == WorkPhase.None)
        {
            interactor.Poke("(当前不在工作模式中)");
            return;
        }
        StringBuilder sb = new($"[工作模式 · {workPhase}] 任务：{workTask}\n");
        foreach (var s in workSteps)
        {
            string icon = s.Status switch
            {
                WorkStepStatus.Completed => "[完成]",
                WorkStepStatus.Executing => "[执行中]",
                WorkStepStatus.Skipped => "[跳过]",
                WorkStepStatus.Failed => "[失败]",
                _ => "[待办]",
            };
            sb.AppendLine($"{icon} {s.Index}. {s.Description}");
        }
        interactor.Poke(sb.ToString());
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("暂停当前工作模式，保留进度。")]
    public void PauseWorkMode()
    {
        if (workPhase is WorkPhase.Planning or WorkPhase.Executing)
        {
            workPhase = WorkPhase.Paused;
            interactor.Poke("(工作模式已暂停，进度已保留。随时调用 ResumeWorkMode 恢复)");
        }
        else
            interactor.Poke("(当前没有正在执行的工作任务)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("恢复已暂停的工作模式，继续当前步骤。")]
    public void ResumeWorkMode()
    {
        if (workPhase == WorkPhase.Paused)
        {
            workPhase = WorkPhase.Executing;
            workStepStartTime = DateTime.Now;
            interactor.Poke("(工作模式已恢复，继续当前步骤)");
        }
        else
            interactor.Poke("(工作模式未被暂停)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("中止当前工作模式：放弃剩余步骤，立即结束。")]
    public void AbortWorkMode()
    {
        if (workPhase == WorkPhase.None)
        {
            interactor.Poke("(当前未在工作模式中)");
            return;
        }
        FinishWorkMode(autoReport: false);
        interactor.Poke("(工作模式已中止，剩余步骤放弃)");
    }

    [XmlFunction(FunctionMode.OneShot)]
    [Description("手动跳转到指定工作步骤（从 1 开始）。")]
    public void SetWorkStep([Description("要跳转到的步骤序号")] int stepIndex)
    {
        if (workPhase != WorkPhase.Executing)
        {
            interactor.Poke("(当前不在工作模式执行阶段)");
            return;
        }
        if (stepIndex < 1 || stepIndex > workSteps.Count)
        {
            interactor.Poke($"(步骤序号无效，当前共 {workSteps.Count} 步)");
            return;
        }
        if (workCurrentIndex >= 0 && workCurrentIndex < workSteps.Count && workSteps[workCurrentIndex].Status == WorkStepStatus.Executing)
            workSteps[workCurrentIndex].Status = WorkStepStatus.Skipped;

        workCurrentIndex = stepIndex - 1;
        workSteps[workCurrentIndex].Status = WorkStepStatus.Executing;
        workSteps[workCurrentIndex].StartedAt = DateTime.Now;
        workStepStartTime = DateTime.Now;
        interactor.Poke($"(已跳转到步骤{stepIndex}：{workSteps[workCurrentIndex].Description})");
    }

    #endregion

    #region 内部工具与指纹

    void WakeUp(bool silent)
    {
        if (IsSleeping == false && sleepWakePending == false)
            return;
        EndSleepState();
        sleepWakePending = false;
        nextActivityTime = DateTime.Now.AddSeconds(5);
        if (silent == false)
            interactor.Poke(Configuration.SleepWakePrompt?.Trim() ?? "(已睡醒，恢复正常自主活动)");
    }

    bool IsModeFunctionAllowed(string functionName)
    {
        string name = functionName.ToLowerInvariant();
        return name switch
        {
            "enterstudymode" or "startstudybreak" or "startstudysession"
                or "exitstudymode" or "resetstudyfocus" => Configuration.MasterStudyMode,
            "createtrackbtask" or "switchtrackbtask" or "listtrackbtasks" or "removetrackbtask"
                or "starttrackb" or "completetrackb" or "snoozetrackb" or "updatetrackb" => Configuration.MasterTrackBMode,
            "startbombard" or "stopbombard" or "listbombardtasks" or "clearallbombard" => Configuration.MasterBombardMode,
            "entergamemode" or "exitgamemode" => Configuration.MasterGameMode,
            "gosleep" or "wakeup" => Configuration.MasterSleepMode,
            "enabledonotdisturb" or "disabledonotdisturb" => Configuration.MasterDndMode,
            "enablecutemode" or "disablecutemode" => Configuration.MasterCuteMode,
            "setpeakmode" => Configuration.MasterPeakMode,
            "enterworkmode" or "workstepdone" or "skipworkstep" or "listworkplan"
                or "pauseworkmode" or "resumeworkmode" or "abortworkmode" or "setworkstep" => Configuration.MasterWorkMode,
            "createreportmode" or "switchreportmode" or "listreportmodes" or "removereportmode"
                or "setreportmodeactivity" => Configuration.MasterReportMode,
            "createscheduledtask" or "createonetimetask" or "removescheduledtask" or "listscheduledtasks" => Configuration.MasterScheduledTask,
            "setactiveinterval" or "setglobaltiming" => Configuration.MasterInterval,
            "awake" or "await" => Configuration.MasterAwake,
            _ => true,
        };
    }

    string GetDndText()
    {
        string text = Configuration.DndPokeText;
        if (string.IsNullOrWhiteSpace(Configuration.DndAllowedActions) == false)
            text += $"\n(你可以自主做这些事：{Configuration.DndAllowedActions})";
        return text;
    }

    static int ParseDayBits(string? daysOfWeek)
    {
        if (string.IsNullOrWhiteSpace(daysOfWeek))
            return 0;
        int bits = 0;
        foreach (string part in daysOfWeek.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out int day) && day >= 1 && day <= 7)
                bits |= 1 << (day % 7);
        }
        return bits;
    }

    static string DayBitsText(int bits)
    {
        string[] names = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
        var days = Enumerable.Range(0, 7).Where(i => (bits & (1 << i)) != 0).Select(i => names[i]);
        return string.Join("、", days);
    }

    void ResetScheduling()
    {
        scheduleFingerprint = BuildScheduleFingerprint();
        continuousTimerCount = 0;
        if (IsSleeping)
        {
            nextActivityTime = DateTime.Now.AddSeconds(10);
            lastScheduleTime = DateTime.Now;
            return;
        }
        if (sleepWakePending)
        {
            nextActivityTime = DateTime.Now;
            lastScheduleTime = DateTime.Now;
            return;
        }
        if (IsWorkModeActive)
        {
            nextActivityTime = DateTime.Now.AddSeconds(5);
            lastScheduleTime = DateTime.Now;
            return;
        }
        (TimeSpan interval, _) = ComposeActivity();
        nextActivityTime = DateTime.Now.Add(interval);
        lastScheduleTime = DateTime.Now;
    }

    static bool SchedulingConfigChanged(SystemEventBoostServiceConfig a, SystemEventBoostServiceConfig b)
    {
        return a.UpdateTimingMode != b.UpdateTimingMode
            || a.UpdateInterval != b.UpdateInterval
            || a.UpdateRandomOffset != b.UpdateRandomOffset
            || a.UpdateIntervalMultiplier != b.UpdateIntervalMultiplier
            || a.UpdateMaxRetryCount != b.UpdateMaxRetryCount
            || a.UpdateStepSeconds != b.UpdateStepSeconds
            || a.UpdateMaxIntervalSeconds != b.UpdateMaxIntervalSeconds
            || !string.Equals(a.UpdateSequenceSeconds, b.UpdateSequenceSeconds, StringComparison.Ordinal)
            || a.UpdateSequenceLoop != b.UpdateSequenceLoop
            || !string.Equals(a.UpdateClockTimes, b.UpdateClockTimes, StringComparison.Ordinal)
            || !string.Equals(a.UpdateActiveTimeWindow, b.UpdateActiveTimeWindow, StringComparison.Ordinal)
            || a.UpdateActiveDayBits != b.UpdateActiveDayBits
            || !string.Equals(a.ActiveReportModeName, b.ActiveReportModeName, StringComparison.Ordinal)
            || ReportModesChanged(a.CustomReportModes, b.CustomReportModes)
            || a.MasterStudyMode != b.MasterStudyMode || a.StudyModeEnabled != b.StudyModeEnabled
            || a.StudyBaseIntervalSeconds != b.StudyBaseIntervalSeconds
            || a.StudyStepSeconds != b.StudyStepSeconds
            || a.StudyMaxIntervalSeconds != b.StudyMaxIntervalSeconds
            || a.MasterTrackBMode != b.MasterTrackBMode || a.TrackBEnabled != b.TrackBEnabled
            || !string.Equals(a.ActiveTrackBTaskName, b.ActiveTrackBTaskName, StringComparison.Ordinal)
            || !string.Equals(a.TrackBBoundReportModeName, b.TrackBBoundReportModeName, StringComparison.Ordinal)
            || a.TrackBTimingMode != b.TrackBTimingMode
            || a.TrackBIntervalSeconds != b.TrackBIntervalSeconds
            || !string.Equals(a.TrackBTriggerMode, b.TrackBTriggerMode, StringComparison.Ordinal)
            || a.MasterGameMode != b.MasterGameMode || a.GameModeEnabled != b.GameModeEnabled
            || a.GamePokeIntervalSeconds != b.GamePokeIntervalSeconds
            || a.MasterCuteMode != b.MasterCuteMode || a.CuteModeEnabled != b.CuteModeEnabled
            || a.CuteMinIntervalSeconds != b.CuteMinIntervalSeconds
            || a.MasterDndMode != b.MasterDndMode || a.DndModeEnabled != b.DndModeEnabled
            || a.MasterPeakMode != b.MasterPeakMode || a.PeakModeEnabled != b.PeakModeEnabled
            || a.PeakSuppressGameMode != b.PeakSuppressGameMode
            || a.PeakDayBits != b.PeakDayBits
            || a.PeakHolidayExempt != b.PeakHolidayExempt
            || PeakHoursChanged(a.PeakHours, b.PeakHours)
            || HolidaysChanged(a.PeakHolidays, b.PeakHolidays);
    }

    string BuildScheduleFingerprint()
    {
        TimingSpec spec = GetActiveTimingSpec();
        CustomReportMode? mode = GetActiveReportMode();
        StringBuilder sb = new();
        sb.Append(TimingEngine.FormatSummary(spec)).Append(';').Append(spec.ActiveDayBits).Append(';')
          .Append(GetActiveReportPrompt()).Append(';')
          .Append(mode?.Name).Append(',').Append(mode?.IndependentActivity).Append(',').Append(mode?.ResetOnInteraction).Append(';')
          .Append(Configuration.MasterStudyMode).Append(',').Append(Configuration.StudyModeEnabled).Append(',')
          .Append(Configuration.StudyBaseIntervalSeconds).Append(',').Append(Configuration.StudyStepSeconds).Append(',')
          .Append(Configuration.StudyMaxIntervalSeconds).Append(',')
          .Append(Configuration.MasterTrackBMode).Append(',').Append(Configuration.TrackBEnabled).Append(',')
          .Append(Configuration.ActiveTrackBTaskName).Append(',').Append(Configuration.TrackBBoundReportModeName).Append(',')
          .Append(Configuration.TrackBTimingMode).Append(',').Append(Configuration.TrackBIntervalSeconds).Append(',')
          .Append(Configuration.MasterGameMode).Append(',').Append(Configuration.GameModeEnabled).Append(',')
          .Append(Configuration.GamePokeIntervalSeconds).Append(',')
          .Append(Configuration.MasterCuteMode).Append(',').Append(Configuration.CuteModeEnabled).Append(',')
          .Append(Configuration.CuteMinIntervalSeconds).Append(',')
          .Append(Configuration.MasterDndMode).Append(',').Append(Configuration.DndModeEnabled).Append(',')
          .Append(Configuration.MasterPeakMode).Append(',').Append(Configuration.PeakModeEnabled).Append(',')
          .Append(Configuration.PeakSuppressGameMode).Append(',').Append(Configuration.PeakDayBits).Append(',')
          .Append(Configuration.PeakHolidayExempt).Append(';');
        foreach (TimeRange range in Configuration.PeakHours ?? [])
            sb.Append(range.StartHour).Append('-').Append(range.EndHour).Append(',');
        sb.Append(';');
        foreach (HolidayRange holiday in Configuration.PeakHolidays ?? [])
            sb.Append(holiday.Start.Ticks).Append('-').Append(holiday.End.Ticks).Append(',');
        return sb.ToString();
    }

    static bool ReportModesChanged(List<CustomReportMode>? a, List<CustomReportMode>? b)
    {
        if (a == null || b == null) return a != b;
        if (a.Count != b.Count) return true;
        for (int i = 0; i < a.Count; i++)
        {
            CustomReportMode x = a[i], y = b[i];
            if (x.Name != y.Name || x.Enabled != y.Enabled
                || x.IndependentActivity != y.IndependentActivity
                || x.TimingMode != y.TimingMode
                || x.IntervalSeconds != y.IntervalSeconds
                || x.RandomOffsetSeconds != y.RandomOffsetSeconds
                || x.IntervalMultiplier != y.IntervalMultiplier
                || x.MaxRetryCount != y.MaxRetryCount
                || x.StepSeconds != y.StepSeconds
                || x.MaxIntervalSeconds != y.MaxIntervalSeconds
                || x.SequenceSeconds != y.SequenceSeconds
                || x.SequenceLoop != y.SequenceLoop
                || x.ClockTimes != y.ClockTimes
                || x.ActiveTimeWindow != y.ActiveTimeWindow
                || x.ActiveDayBits != y.ActiveDayBits
                || x.ResetOnInteraction != y.ResetOnInteraction)
                return true;
        }
        return false;
    }

    static bool HolidaysChanged(List<HolidayRange>? a, List<HolidayRange>? b)
    {
        if (a == null || b == null) return a != b;
        if (a.Count != b.Count) return true;
        for (int i = 0; i < a.Count; i++)
            if (a[i].Start != b[i].Start || a[i].End != b[i].End) return true;
        return false;
    }

    static bool PeakHoursChanged(List<TimeRange>? a, List<TimeRange>? b)
    {
        if (a == null || b == null) return a != b;
        if (a.Count != b.Count) return true;
        for (int i = 0; i < a.Count; i++)
            if (a[i].StartHour != b[i].StartHour || a[i].EndHour != b[i].EndHour) return true;
        return false;
    }

    void TryAutoFetchHolidays()
    {
        if (Configuration.PeakHolidayAutoFetch == false) return;
        int year = DateTime.UtcNow.AddHours(8).Year;
        if (Configuration.PeakHolidayFetchedYear >= year) return;
        _ = Task.Run(() => FetchHolidaysAsync(year));
    }

    public async Task<bool> FetchHolidaysAsync(int year)
    {
        try
        {
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(6) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Alife-SystemEventBoost/5.1.0");
            string json = await client.GetStringAsync($"https://timor.tech/api/holiday/year/{year}");
            Dictionary<string, HolidayRange> fetched = ParseHolidayJson(json);
            if (fetched.Count == 0) return false;
            List<HolidayRange> merged = (Configuration.PeakHolidays ?? []).Where(h => h.Builtin == false).ToList();
            merged.AddRange(fetched.Values);
            merged.Sort((x, y) => x.Start.CompareTo(y.Start));
            Configuration.PeakHolidays = merged;
            Configuration.PeakHolidayFetchedYear = year;
            SaveConfig();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "节假日在线校准失败");
            return false;
        }
    }

    static Dictionary<string, HolidayRange> ParseHolidayJson(string json)
    {
        Dictionary<string, HolidayRange> result = [];
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("holiday", out JsonElement holiday) == false
            || holiday.ValueKind != JsonValueKind.Object)
            return result;

        List<(string Name, DateTime Date)> days = [];
        foreach (JsonProperty prop in holiday.EnumerateObject())
        {
            JsonElement item = prop.Value;
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("holiday", out JsonElement holidayFlag) == false || holidayFlag.ValueKind != JsonValueKind.True) continue;
            string name = item.TryGetProperty("name", out JsonElement nameElement) ? nameElement.GetString() ?? "节假日" : "节假日";
            string? dateText = item.TryGetProperty("date", out JsonElement dateElement) ? dateElement.GetString() : prop.Name;
            if (dateText == null || DateTime.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date) == false) continue;
            days.Add((name, date.Date));
        }

        foreach (IGrouping<string, (string Name, DateTime Date)> group in days.GroupBy(d => d.Name))
        {
            List<DateTime> sorted = group.Select(d => d.Date).OrderBy(d => d).ToList();
            DateTime start = sorted[0], prev = sorted[0];
            for (int i = 1; i < sorted.Count; i++)
            {
                DateTime cur = sorted[i];
                if ((cur - prev).TotalDays > 1)
                {
                    result[$"{group.Key}-{start:yyyyMMdd}"] = new HolidayRange { Start = start, End = prev, Name = group.Key, Builtin = true };
                    start = cur;
                }
                prev = cur;
            }
            result[$"{group.Key}-{start:yyyyMMdd}"] = new HolidayRange { Start = start, End = prev, Name = group.Key, Builtin = true };
        }
        return result;
    }

    void SaveConfig()
    {
        try
        {
            configurationSystem.SetConfiguration(typeof(SystemEventBoostService), Configuration, Character?.StorageKey ?? "");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "保存 SystemEventBoost 配置失败");
        }
    }

    #endregion
}
