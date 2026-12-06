using Dalamud.Game.ClientState.Conditions;
using ECommons.GameHelpers;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Saucy.Framework;
using Saucy.Framework.GoldSaucer;
using Saucy.IPC;
using Saucy.MiniCactpot;
using Saucy.TripleTriad;
using System;
using System.Numerics;
using GoldSaucerTalk = Lumina.Excel.Sheets.GoldSaucerTalk;

namespace Saucy.JumboCactpot;

/// <summary>
/// 抵達仙人仙彩發放員之後的接手：跟發放員對話、在「要做什麼？」選單選「參加仙人仙彩有獎競猜」，購票面板一開就結束。
/// 號碼由 <see cref="JumboCactpotModule"/> 填；發放員的對話交給使用者的 YesAlready 或使用者自己。
/// 三種開始方式：<see cref="GoldSaucerNavigator"/> 抵達、剛被導航（vnavmesh 路徑在發放員 8 米內結束）帶到旁邊站定（<see cref="MiniCactpotArrivalPolicy"/>）——
/// 這兩種看 <see cref="Configuration.JumboCactpotAutoTalkOnArrival"/>；使用者自己開始跟發放員對話（每段對話最多一次，只負責選單，先倒數讓你改選）
/// 看 <see cref="Configuration.PickJoinWhenYouTalk"/>。後兩種你一移動就停，不追著發放員走。
/// </summary>
/// <remarks>
/// 契約：只在 framework 執行緒呼叫；物件與視窗每幀重查，跨幀只留位址做等值比較，從不解參。
/// 🔴 唯一送出的視窗輸入是那扇 SelectString 的「參加」，而且只按「Saucy 請 YesAlready 暫停 SelectString 選項之後才出現」的那一扇，按的那一刻仍在暫停期間內：
/// YesAlready 只在選單 setup 當下判斷要不要選，TextAdvance 只碰跳過過場的確認框，Questionable 只在跑任務時選任務名。
/// 問不到 YesAlready 就交給使用者自己選；一趟只選一次，之後再出現的選單一律不碰。<see cref="JumboCactpotHalt"/> 關著時三種都不開始。
/// </remarks>
internal static unsafe class JumboCactpotAutoTalk
{
    private const string InputAddonName = "LotteryWeeklyInput";

    /// <summary>GoldSaucerTalk：發放員的「要做什麼？」選單，Unknown1 是第一個選項「參加仙人仙彩有獎競猜」。</summary>
    private const uint BrokerMenuTalkRow = 105;

    private const string InteractThrottleKey = "Saucy.JumboCactpotAutoTalk.Interact";
    private const string LogTag = "JumboCactpotAutoTalk";
    private const int MaxInteractAttempts = 3;
    private const float ApproachRange = 2f;

    /// <summary>問不到遊戲的互動範圍判定時，退回用這個水平距離判斷。</summary>
    private const float FallbackInteractRange = 3f;

    private const float BrokerSearchRadius = 15f;

    /// <summary>導航在啟動這一趟的同一幀才停下路徑；先站穩再互動。</summary>
    private static readonly TimeSpan ArrivalSettle = TimeSpan.FromMilliseconds(500);

    /// <summary>選單出現後先等它填好再選。</summary>
    private static readonly TimeSpan MenuSettle = TimeSpan.FromMilliseconds(600);

    /// <summary>你自己開口時，選單出現後等這麼久才替你選；這段時間你可以自己選別的。</summary>
    private static readonly TimeSpan OwnTalkCountdown = TimeSpan.FromSeconds(3);

    /// <summary>倒數期間水平位移超過這個值＝你動了，退開。</summary>
    private const float OwnTalkMoveTolerance = 0.5f;

    /// <summary>vnavmesh 路徑結束後這段時間內在發放員旁站定，才算「被帶路到這裡」。</summary>
    private const long NavLedWindowMs = 5000;

    /// <summary>每次請 YesAlready 暫停 SelectString 選項的長度。</summary>
    private static readonly TimeSpan MenuClaim = TimeSpan.FromSeconds(5);

    /// <summary>選過之後同一扇選單在這段時間內不再碰；過了還在才重試。</summary>
    private static readonly TimeSpan MenuRetry = TimeSpan.FromMilliseconds(1500);

    private static readonly TimeSpan InteractResponseWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FindBrokerTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EngageTimeout = TimeSpan.FromSeconds(30);

    /// <summary>發放員有回應之後這麼久都沒開出購票面板，就當成對話或選單沒人處理。</summary>
    private static readonly TimeSpan NoPanelTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan IdleEnd = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromMinutes(5);

    /// <summary>站定接手時最多替你走近這麼遠（水平米）；更遠就不是「站在發放員旁」。</summary>
    private const float PassiveApproachMaxDistance = MiniCactpotArrivalPolicy.NearDistance + 1f;

    private const long ArrivalCheckIntervalMs = 200;
    private const long ArrivalErrorBackoffMs = 30_000;

    private static readonly ConditionFlag[] ArrivalBusyFlags =
    [
        ConditionFlag.Occupied, ConditionFlag.Occupied30, ConditionFlag.OccupiedInEvent, ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.Occupied33, ConditionFlag.OccupiedInCutSceneEvent, ConditionFlag.Occupied38, ConditionFlag.Occupied39,
        ConditionFlag.OccupiedSummoningBell, ConditionFlag.WatchingCutscene, ConditionFlag.WatchingCutscene78, ConditionFlag.InCombat
    ];

    private static readonly MiniCactpotArrivalPolicy Arrival = new();
    private static Session? session;
    private static string? joinOptionText;
    private static long nextArrivalCheckMs;
    private static bool watchErrorLogged;

    /// <summary>這段跟發放員的對話已經處理過（接手過，或判斷過不接手）；對話結束才清。</summary>
    private static bool conversationHandled;

    /// <summary>載入後第一次 Tick 已把 <see cref="conversationHandled"/> 對齊現況：載入時正在進行的對話不歸 Saucy。</summary>
    private static bool watchPrimed;

    // 「剛被導航帶到發放員旁」：vnavmesh 由動轉停的那次取樣記下時刻與離發放員的距離；Saucy 自己的移動不算。
    private static bool navWasMoving;
    private static bool navMoveWasSaucys;
    private static long navEndedMs;
    private static float navEndDistance = float.NaN;

    private enum StartKind : byte
    {
        Navigation,
        StoodNearby,
        TalkedYourself
    }

    public static bool IsActive => session != null;

    /// <summary>已在地化的一行狀態；閒置時是空字串。</summary>
    public static string StatusText => session?.Status ?? string.Empty;

    /// <summary>導航抵達仙人仙彩發放員時呼叫。設定沒開就什麼都不做（維持「只移動、選中 NPC」）。</summary>
    public static void OnArrived()
    {
        if (!C.JumboCactpotAutoTalkOnArrival)
        {
            return;
        }

        if (!IsModuleActive())
        {
            Svc.Chat.Print("[Saucy] " + "The Jumbo Cactpot module is not enabled, so this trip only walked there without talking.".Loc());
            return;
        }

        if (JumboCactpotHalt.IsActive)
        {
            JumboCactpotHalt.NoteBlocked("在導航抵達後跟發放員對話");
            return;
        }

        Begin(StartKind.Navigation);
        Log($"抵達發放員，開始自動對話（{GoldSaucerEventTracker.DescribeWeeklyTickets()}）");
    }

    private static Session Begin(StartKind kind)
    {
        var now = DateTime.UtcNow;
        Arrival.Disarm();
        ResetNavLed();
        var s = new Session
        {
            Kind = kind,
            StartedUtc = now,
            LastActivityUtc = now,
            WaitingSinceUtc = now,
            Status = "Jumbo Cactpot: talking to the broker...".Loc()
        };
        session = s;
        return s;
    }

    public static void Cancel(bool announce = true)
    {
        Arrival.Disarm();
        if (session is not { } s)
        {
            return;
        }

        Release(s);
        Log("取消");
        if (announce)
        {
            Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot auto-talk cancelled.".Loc());
        }
    }

    public static void Tick()
    {
        if (!watchPrimed)
        {
            watchPrimed = true;
            conversationHandled = SafeInBrokerConversation();
            if (conversationHandled)
            {
                Log("載入時已經在跟發放員對話，這段對話不接手");
            }
        }

        if (session is not { } s)
        {
            TickWatch();
            return;
        }

        if (InBrokerConversation())
        {
            conversationHandled = true;
        }

        Arrival.Disarm();
        try
        {
            TickSession(s, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            // 只接得到受管理例外；停在這裡，免得每幀重擲、連帶跳過同一個 RunBot 裡後面的自動化。
            Svc.Log.Error(ex, $"[{LogTag}] 例外，已停止");
            Stop(s, "an unexpected error occurred".Loc());
        }
    }

    /// <summary>沒有進行中的一趟時：看你是不是自己開始跟發放員對話、或走到發放員旁站定。出錯就退避、只記一次。</summary>
    private static void TickWatch()
    {
        try
        {
            if (InBrokerConversation())
            {
                if (!conversationHandled)
                {
                    conversationHandled = true;
                    ObserveTalkStart();
                }

                return;
            }

            conversationHandled = false;
            var nowMs = Environment.TickCount64;
            if (nowMs < nextArrivalCheckMs)
            {
                return;
            }

            nextArrivalCheckMs = nowMs + ArrivalCheckIntervalMs;
            ObserveArrival(nowMs);
        }
        catch (Exception ex)
        {
            nextArrivalCheckMs = Environment.TickCount64 + ArrivalErrorBackoffMs;
            if (!watchErrorLogged)
            {
                watchErrorLogged = true;
                Svc.Log.Error(ex, $"[{LogTag}] 判斷是否要接手時發生例外，30 秒後重試（之後的同類錯誤不再記）");
            }
        }
    }

    private static bool InBrokerConversation() =>
        GoldSaucerVenue.InSaucer &&
        (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.OccupiedInEvent]) &&
        Svc.Targets.Target?.BaseId == GoldSaucerVenue.JumboCactpotBrokerId;

    /// <summary>判斷不了就當成「在對話中」：寧可這段對話不接手。</summary>
    private static bool SafeInBrokerConversation()
    {
        try
        {
            return InBrokerConversation();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{LogTag}] 載入時判斷是否正在跟發放員對話失敗，當成正在對話");
            return true;
        }
    }

    private static bool KnownAllBought() =>
        GoldSaucerEventTracker.TryGetJumboTicketsBought(out var bought, out _, out _) && bought >= Configuration.JumboCactpotTicketsPerWeek;

    /// <summary>你自己開始跟發放員對話：只接手選單（不送互動）。選單要在 YesAlready 讓開之後才出現，所以第一幀就先認領；
    /// 選單出現後先在聊天欄倒數（<see cref="OwnTalkCountdown"/>），讓你有機會自己選別的。</summary>
    private static void ObserveTalkStart()
    {
        if (!C.PickJoinWhenYouTalk() || !IsModuleActive())
        {
            return;
        }

        if (JumboCactpotHalt.IsActive)
        {
            JumboCactpotHalt.NoteBlocked("在你自己跟發放員對話時替你選「參加」");
            return;
        }

        if (KnownAllBought())
        {
            Log("你開始跟發放員對話，但本週三張已知買完，不替你選選單");
            return;
        }

        // 選單已經開著＝它 setup 時 YesAlready 沒被請暫停，不能確定只有 Saucy 會選。
        if (SelectStringHelper.TryGetVisibleSelectString(out _))
        {
            Log("接手前發放員選單就已經開著（例如插件剛重新載入），這段對話交給你自己選");
            return;
        }

        var s = Begin(StartKind.TalkedYourself);
        s.Engaged = true;
        s.Claim.Renew(DateTime.UtcNow);
        Log($"你自己開始跟發放員對話，選單出現後倒數 {OwnTalkCountdown.TotalSeconds:0} 秒再替你選「參加」（{GoldSaucerEventTracker.DescribeWeeklyTickets()}）");
    }

    /// <summary>不經 Saucy 導航、但剛被別的導航（vnavmesh 路徑，例如別的插件帶路）帶到發放員旁站定時接手；
    /// 規則同仙人微彩（<see cref="MiniCactpotArrivalPolicy"/>），只是站在附近就算，不在互動距離內會替你走近一次。
    /// 自己走過去站著不算：那種情況等你開口，交給「自己對話」那條路。</summary>
    private static void ObserveArrival(long nowMs)
    {
        if (!C.JumboCactpotAutoTalkOnArrival || !GoldSaucerVenue.InSaucer || !IsModuleActive())
        {
            Arrival.Reset();
            ResetNavLed();
            return;
        }

        // 城內傳送的讀取畫面：保留狀態，傳送前後的位置差才看得出「離開過」。
        if (!Player.Available || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            return;
        }

        var player = Player.Position;
        var broker = ObjectHelper.FindNearestByBaseId(GoldSaucerVenue.JumboCactpotBrokerId);
        var distance = broker == null ? float.NaN : GoldSaucerVenue.HorizontalDistance(player, broker.Position);
        var near = broker != null && distance <= MiniCactpotArrivalPolicy.NearDistance;
        var navLed = TrackNavLed(nowMs, distance);
        var busy = near && IsArrivalBusy();
        var moving = near && IsArrivalMoving();
        var decision = Arrival.Decide(nowMs, player, distance, near && navLed, busy, moving, KnownAllBought(), out var note);
        switch (note)
        {
            case MiniCactpotArrivalPolicy.Note.KnownZero:
                Log("站定在發放員旁，但本週三張已知買完，不自動對話");
                break;
            case MiniCactpotArrivalPolicy.Note.Busy:
                Log("在發放員旁時正在對話、事件或選單中（多半是你自己先開始了），這次靠近不以「站定」接手");
                break;
            case MiniCactpotArrivalPolicy.Note.OutOfInteractRange:
                Log($"在發放員旁站定（{distance:0.0} 米），但不是剛被導航帶來，不以「站定」接手；你開口跟發放員對話時由「自己對話」那條路處理");
                break;
        }

        if (decision != MiniCactpotArrivalPolicy.Decision.Fire)
        {
            return;
        }

        if (JumboCactpotHalt.IsActive)
        {
            JumboCactpotHalt.NoteBlocked("在帶路站定後跟發放員對話");
            return;
        }

        Begin(StartKind.StoodNearby);
        Log($"剛被導航帶到發放員旁站定（{distance:0.0} 米，不是經由 Saucy 導航），開始自動對話（{GoldSaucerEventTracker.DescribeWeeklyTickets()}）");
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: you were just guided next to the broker, so Saucy is talking to them. Move to cancel.".Loc());
    }

    /// <summary>每次取樣呼叫：vnavmesh 由動轉停時記下時刻與離發放員的距離。回傳「剛被導航帶到發放員 8 米內」。</summary>
    /// <remarks>Saucy 自己的移動（金碟導航、仙人微彩、GATE、九宮幻卡）不算：金碟導航抵達發放員另有 <see cref="OnArrived"/>，其他目的地不是發放員。</remarks>
    private static bool TrackNavLed(long nowMs, float brokerDistance)
    {
        if (Vnavmesh.IsMoving())
        {
            navWasMoving = true;
            navMoveWasSaucys |= SaucyMovementActive();
        }
        else if (navWasMoving)
        {
            navWasMoving = false;
            navEndedMs = navMoveWasSaucys ? 0 : nowMs;
            navEndDistance = brokerDistance;
            navMoveWasSaucys = false;
            if (navEndedMs != 0 && brokerDistance <= MiniCactpotArrivalPolicy.NearDistance)
            {
                Log($"導航路徑在發放員旁結束（{brokerDistance:0.0} 米）");
            }
        }

        return navEndedMs != 0 && nowMs - navEndedMs <= NavLedWindowMs && navEndDistance <= MiniCactpotArrivalPolicy.NearDistance;
    }

    private static void ResetNavLed()
    {
        navWasMoving = false;
        navMoveWasSaucys = false;
        navEndedMs = 0;
        navEndDistance = float.NaN;
    }

    private static bool SaucyMovementActive() =>
        GoldSaucerNavigator.IsActive || MiniCactpotAutoPlay.IsActive || GateScheduleAutomation.IsCoordinatorRunActive ||
        GateScheduleAutomation.IsReturningAfterGate || TriadMapNavigation.IsNavigationActive;

    private static bool IsArrivalBusy()
    {
        foreach (var flag in ArrivalBusyFlags)
        {
            if (Svc.Condition[flag])
            {
                return true;
            }
        }

        return TalkHelper.IsVisible() || SelectYesnoHelper.IsVisible() || SelectStringHelper.IsNpcListMenuVisible() || IsInputVisible();
    }

    /// <summary>角色還在被帶著走、你按著移動鍵，或現在不能互動：都還不算站定。</summary>
    private static bool IsArrivalMoving() =>
        GoldSaucerNavigator.IsActive || MiniCactpotAutoPlay.IsActive || Vnavmesh.IsMoving() || Lifestream.IsBusyNow() ||
        GoldSaucerNavigator.IsManualMovementRequested() || !Player.Interactable || Player.IsAnimationLocked;

    private static void TickSession(Session s, DateTime now)
    {
        if (Svc.Condition[ConditionFlag.BetweenAreas] || !Player.Available)
        {
            return;
        }

        if (!GoldSaucerVenue.InSaucer)
        {
            Stop(s, "you left the Gold Saucer".Loc());
            return;
        }

        if (!IsModuleActive())
        {
            Stop(s, "the Jumbo Cactpot module was disabled".Loc());
            return;
        }

        if (Svc.Condition[ConditionFlag.InCombat])
        {
            Stop(s, "you are in combat".Loc());
            return;
        }

        if (now - s.StartedUtc > OverallTimeout)
        {
            Stop(s, "it timed out".Loc());
            return;
        }

        if (IsInputVisible())
        {
            Finish(s);
            return;
        }

        var targetingBroker = Svc.Targets.Target?.BaseId == GoldSaucerVenue.JumboCactpotBrokerId;
        var menuVisible = TickMenu(s, targetingBroker, now);
        if (session != s)
        {
            return;
        }

        // 對話與確認框只看有沒有開著，從不按：那是使用者的 YesAlready 或使用者自己的事。
        var talkVisible = TalkHelper.IsVisible();
        var yesnoVisible = SelectYesnoHelper.IsVisible();
        var occupied = Svc.Condition[ConditionFlag.OccupiedInQuestEvent];

        if (!s.Engaged)
        {
            // 還沒送出互動時的 OccupiedInQuestEvent 是玩家自己的別件事，不算發放員有回應。
            var brokerWindow = targetingBroker && (menuVisible || talkVisible || yesnoVisible);
            if (!brokerWindow && !(s.InteractAttempts > 0 && occupied))
            {
                TickApproachAndInteract(s, now);
                return;
            }

            s.Engaged = true;
            s.WaitingSinceUtc = now;
            Log("發放員有回應；對話交給 YesAlready 或使用者，Saucy 只在選單出現時選「參加」");
        }

        // 選單在發放員的開場對話之後才出現，對話可能由使用者自己慢慢按：
        // 還沒選到之前，對話或選單開著就持續認領，選單 setup 與 Saucy 按下去的那一刻都在 YesAlready 讓開的期間內。
        if (!s.JoinPicked && targetingBroker && (talkVisible || menuVisible))
        {
            s.Claim.Renew(now);
        }

        if (menuVisible || talkVisible || yesnoVisible || occupied)
        {
            s.LastActivityUtc = now;
            if (now - s.WaitingSinceUtc >= NoPanelTimeout)
            {
                StopUnanswered(s, menuVisible, talkVisible, yesnoVisible);
                return;
            }

            s.Status = "Jumbo Cactpot: talking to the broker...".Loc();
            return;
        }

        if (now - s.LastActivityUtc >= IdleEnd)
        {
            EndWithoutPanel(s);
        }
    }

    private static void TickApproachAndInteract(Session s, DateTime now)
    {
        if (s.NavOwned && !Vnavmesh.IsMoving())
        {
            s.NavOwned = false;
        }

        // 使用者自己動了就讓位：不重送靠近路徑，停手 2 秒再接續一次；讓位太久就停下這一趟。
        switch (s.Steer.Tick(ownsPath: s.NavOwned, busy: false, out var paused))
        {
            case ManualSteerYield.Result.Hold when s.Passive && s.Steer.Yielding:
                Stop(s, "manual movement detected".Loc());
                return;
            case ManualSteerYield.Result.Hold:
                s.Status = "Jumbo Cactpot: paused while you move on your own...".Loc();
                return;
            case ManualSteerYield.Result.Resumed:
                s.StartedUtc += paused;
                s.Approaching = false;
                break;
            case ManualSteerYield.Result.GaveUp:
                Stop(s, "manual movement detected".Loc());
                return;
        }

        if (now - s.StartedUtc > EngageTimeout)
        {
            Stop(s, "the broker did not respond".Loc());
            return;
        }

        var broker = ObjectHelper.FindNearestByBaseId(GoldSaucerVenue.JumboCactpotBrokerId, BrokerSearchRadius);
        if (broker == null)
        {
            if (now - s.StartedUtc > FindBrokerTimeout)
            {
                Stop(s, "the Jumbo Cactpot broker could not be found nearby".Loc());
            }

            return;
        }

        var inRange = InteractRangeCheck.IsWithinRange(broker, LogTag) ??
                      GoldSaucerVenue.HorizontalDistance(Player.Position, broker.Position) <= FallbackInteractRange;
        if (!inRange && s.Passive && GoldSaucerVenue.HorizontalDistance(Player.Position, broker.Position) > PassiveApproachMaxDistance)
        {
            // 不是你按導航叫它去的：不追著發放員走。
            Stop(s, "no longer within talking range of the broker".Loc());
            return;
        }

        if (!inRange)
        {
            TickApproach(s, broker.Position);
            return;
        }

        s.Approaching = false;
        StopOwnApproach(s);

        if (now - s.StartedUtc < ArrivalSettle ||
            !Player.Interactable || Player.IsAnimationLocked || Svc.Condition[ConditionFlag.OccupiedInQuestEvent])
        {
            return;
        }

        if (s.LastInteractUtc is { } last && now - last < InteractResponseWait)
        {
            return;
        }

        if (s.InteractAttempts >= MaxInteractAttempts)
        {
            Stop(s, "the broker did not respond".Loc());
            return;
        }

        s.Status = "Jumbo Cactpot: talking to the broker...".Loc();

        // 先選中發放員（這一步不互動），選中之後才認領選單、真的送出互動。
        if (Svc.Targets.Target?.Address != broker.Address)
        {
            ObjectHelper.TryInteractWithObject(broker, InteractThrottleKey);
            return;
        }

        s.Claim.Renew(now);

        // 回 true 只代表「這一幀送出了互動」；InteractWithObject 的回傳值沒有語意，成敗看有沒有視窗出來。
        if (ObjectHelper.TryInteractWithObject(broker, InteractThrottleKey))
        {
            s.InteractAttempts++;
            s.LastInteractUtc = now;
            Log($"對發放員送出互動（第 {s.InteractAttempts} 次）");
        }
    }

    /// <summary>只靠近一次：路徑自己停了還搆不到就停；使用者接手造成的停下由讓位處理，停手後才再靠近一次。</summary>
    private static void TickApproach(Session s, Vector3 brokerPosition)
    {
        s.Status = "Jumbo Cactpot: moving closer to the broker...".Loc();
        if (Vnavmesh.IsMoving())
        {
            return;
        }

        if (!Vnavmesh.IsInstalled || s.Approaching)
        {
            Stop(s, "could not get within talking range of the broker".Loc());
            return;
        }

        s.Approaching = true;
        Log("不在互動範圍內，往發放員靠近");
        s.NavOwned = Vnavmesh.TryMoveTo(brokerPosition, false, ApproachRange);
    }

    private static void StopOwnApproach(Session s)
    {
        if (!s.NavOwned)
        {
            return;
        }

        s.NavOwned = false;
        if (Vnavmesh.IsMoving())
        {
            Vnavmesh.StopOwnPath();
        }
    }

    /// <summary>發放員的「要做什麼？」選單：只在 Saucy 認領過的那一扇上選「參加」，一趟只選一次。回傳選單是否可見。</summary>
    private static bool TickMenu(Session s, bool targetingBroker, DateTime now)
    {
        if (!SelectStringHelper.TryGetVisibleSelectString(out var menu))
        {
            if (s.CountdownFrom != null && !s.JoinPicked)
            {
                StepBack(s, "you picked something yourself or closed the menu".Loc(), "倒數中選單關了（你自己選了別的或關掉）");
                return false;
            }

            s.Menu = null;
            s.MenuPicked = null;
            return false;
        }

        var address = (nint)menu;
        if (s.Menu is not { } seen || seen.Address != address)
        {
            if (s.CountdownFrom != null && !s.JoinPicked)
            {
                StepBack(s, "you picked something yourself or closed the menu".Loc(), "倒數中換了一扇選單");
                return true;
            }

            s.Menu = new Sighting(address, now);
            if (s.Kind == StartKind.TalkedYourself && !s.JoinPicked && s.Claim.Covers(now))
            {
                StartCountdown(s);
            }

            return true;
        }

        if (s.CountdownFrom is { } from && !s.JoinPicked &&
            GoldSaucerVenue.HorizontalDistance(Player.Position, from) > OwnTalkMoveTolerance)
        {
            StepBack(s, "you moved".Loc(), "倒數中你移動了");
            return true;
        }

        var settle = s.Kind == StartKind.TalkedYourself ? OwnTalkCountdown : MenuSettle;
        if (!targetingBroker || now - seen.SinceUtc < settle)
        {
            return true;
        }

        // 選過之後只對同一扇、而且它一直沒關掉才重試；關掉後再出現的選單一律交給使用者。
        if (s.JoinPicked &&
            (s.MenuPicked is not { } picked || picked.Address != address || now - picked.SinceUtc < MenuRetry))
        {
            return true;
        }

        if (!s.Claim.Covers(seen.SinceUtc) || !s.Claim.IsActiveAt(now))
        {
            s.CountdownFrom = null;
            if (!s.MenuYieldLogged)
            {
                s.MenuYieldLogged = true;
                Log(s.Claim.Covers(seen.SinceUtc)
                    ? "YesAlready 的選單暫停已過期又續不上，按下去那一刻不能確定只有 Saucy 會選，交給你自己選"
                    : "這扇選單不是在 YesAlready 讓開之後才出現的，不能確定只有 Saucy 會選，交給你自己選");
                Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: the automatic menu pick did not start (reason: ??). Please pick \"join\" yourself.".Loc(
                    "Saucy could not make sure YesAlready would not pick it at the same time".Loc()));
            }

            return true;
        }

        var joinText = GetJoinOptionText();
        switch (SelectStringHelper.TrySelectStringEntryByText(menu, joinText, out var entries))
        {
            case SelectStringHelper.MenuPick.Selected:
                s.MenuPicked = new Sighting(address, now);
                s.JoinPicked = true;
                Log($"在發放員選單選「{joinText}」");
                break;
            case SelectStringHelper.MenuPick.NotFound:
                Log($"發放員選單裡找不到「{joinText}」，選項：{entries}");
                Stop(s, "the join option is not in the broker's menu, please choose it yourself".Loc());
                break;
        }

        return true;
    }

    private static bool IsInputVisible()
    {
        var addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(InputAddonName).Address;
        return addon != null && addon->IsVisible;
    }

    private static bool IsModuleActive() =>
        C.IsModuleEnabled(ModuleNames.JumboCactpot) &&
        global::Saucy.Saucy.ModuleManager?.GetModule<JumboCactpotModule>()?.IsEnabled == true;

    /// <summary>選單裡「參加」那一項的文字；讀不到是空字串，那就永遠比不中（不猜索引）。</summary>
    private static string GetJoinOptionText() => joinOptionText ??=
        Svc.Data.GetExcelSheet<GoldSaucerTalk>()?.GetRowOrDefault(BrokerMenuTalkRow)?.Unknown1.ExtractText().Trim() ?? string.Empty;

    private static void StopUnanswered(Session s, bool menuVisible, bool talkVisible, bool yesnoVisible)
    {
        if (ClaimFirst(s))
        {
            StopClaimFirst(s);
            return;
        }

        Log($"{NoPanelTimeout.TotalSeconds:0} 秒內沒有開出購票面板：選單={menuVisible}、對話={talkVisible}、確認框={yesnoVisible}、已選參加={s.JoinPicked}");
        Stop(s, menuVisible && !s.JoinPicked
            ? "the broker's menu was not answered, please pick the join option yourself".Loc()
            : "the broker's dialog was not advanced; check your YesAlready / TextAdvance rules or press it yourself".Loc());
    }

    private static void Finish(Session s)
    {
        Release(s);
        Log("購票面板已開啟，號碼交給仙人仙彩模組，這一趟結束");
        Svc.Chat.Print("[Saucy] " + (C.JumboCactpotAutoConfirmPurchase && !JumboCactpotHalt.IsActive
            ? "Jumbo Cactpot: the ticket panel is open; the module fills in the number and, because \"Auto-confirm purchase\" is on, Saucy also confirms the purchase (spends MGP).".Loc()
            : "Jumbo Cactpot: the ticket panel is open; the module fills in the number and you confirm the purchase.".Loc()));
    }

    /// <summary>你自己開口時：選單出現、開始倒數，聊天欄先講好幾秒後會選什麼、怎麼取消。</summary>
    private static void StartCountdown(Session s)
    {
        s.CountdownFrom = Player.Position;
        var seconds = OwnTalkCountdown.TotalSeconds.ToString("0");
        Log($"發放員選單出現，倒數 {seconds} 秒後替你選「參加」；期間你選別的、選單關了或你移動就退開");
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: Saucy will pick \"join\" in ?? seconds. To choose something else, just pick it yourself.".Loc(seconds));
    }

    /// <summary>倒數期間你自己動手了：這一趟結束、不選，聊天欄說一聲。</summary>
    private static void StepBack(Session s, string chatReason, string logReason)
    {
        Release(s);
        Log($"退開，不替你選「參加」：{logReason}");
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: Saucy stepped back and did not pick \"join\" (??).".Loc(chatReason));
    }

    private static void EndWithoutPanel(Session s)
    {
        if (ClaimFirst(s))
        {
            StopClaimFirst(s);
            return;
        }

        Release(s);
        Log($"對話結束但沒有開出購票面板（已選參加={s.JoinPicked}；{GoldSaucerEventTracker.DescribeWeeklyTickets()}）");
        Svc.Chat.Print("[Saucy] " + (s.JoinPicked
            ? "Jumbo Cactpot: the dialog ended without a ticket panel (this week's three may already be bought, or not enough MGP).".Loc()
            : "Jumbo Cactpot: the dialog ended before the join option was picked.".Loc()));
    }

    /// <summary>這一趟發放員說過「請先去獎品兌換員兌換」（由 <see cref="JumboCactpotTrail"/> 認出）：上一期還沒領獎時發放員不開選單。</summary>
    private static bool ClaimFirst(Session s) => JumboCactpotTrail.ClaimFirstSeenUtc is { } seen && seen >= s.StartedUtc;

    private static void StopClaimFirst(Session s)
    {
        Release(s);
        Log("發放員說上一期還沒兌換，這次不能買：請先到獎品兌換員領獎，再回來找發放員");
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: the broker says last drawing's tickets have not been claimed yet. Claim them at the prize exchange first, then come back to buy.".Loc());
    }

    private static void Stop(Session s, string reason)
    {
        Release(s);
        Log($"停止：{reason}");
        Svc.Chat.PrintError("[Saucy] " + "Jumbo Cactpot auto-talk stopped: ??.".Loc(reason));
    }

    /// <summary>結束這一趟；只收回自己發起的移動。</summary>
    private static void Release(Session s)
    {
        if (session == s)
        {
            session = null;
        }

        StopOwnApproach(s);
    }

    private static void Log(string message) => Svc.Log.Information($"[{LogTag}] {message}");

    /// <param name="Address">只做等值比較的視窗位址，從不解參。</param>
    private readonly record struct Sighting(nint Address, DateTime SinceUtc);

    private sealed class Session
    {
        /// <summary>這一趟已經靠近過一次（只靠近一次的閘門）；路徑是不是自己的看 <see cref="NavOwned"/>。</summary>
        public bool Approaching;

        public StartKind Kind;

        /// <summary>不是從導航開始的：一移動就停、不追著發放員走。</summary>
        public bool Passive => Kind != StartKind.Navigation;

        /// <summary>vnavmesh 現在走的是這一趟自己送的靠近路徑：送路徑成功才設，vnavmesh 停了就清。</summary>
        public bool NavOwned;
        public readonly ManualSteerYield Steer = new("仙人仙彩接手靠近發放員");

        /// <summary>認領的是 YesAlready 的 SelectString 選項。</summary>
        public readonly BrokerMenuClaim Claim = new(MenuClaim, YesAlready.TryPauseSelectString, Log);
        public bool Engaged;
        public int InteractAttempts;
        public bool JoinPicked;
        public DateTime LastActivityUtc;
        public DateTime? LastInteractUtc;
        public Sighting? Menu;

        /// <summary>你自己開口的這一趟開始倒數時的位置；null＝沒在倒數（或不是你自己開口的）。</summary>
        public Vector3? CountdownFrom;
        public Sighting? MenuPicked;
        public bool MenuYieldLogged;
        public DateTime StartedUtc;
        public string Status = string.Empty;
        public DateTime WaitingSinceUtc;
    }
}
