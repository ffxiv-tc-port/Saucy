using Dalamud.Configuration;
using ECommons.Configuration;
using Newtonsoft.Json;
using Saucy.JumboCactpot;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
namespace Saucy;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public const int ConfigVersionBackgroundCpuCores = 1;

    public const int GameRecommendedDeckIndex = -2;
    public ObservableCollection<string> EnabledModules =
    [
        "AnyWayTheWindBlows", "LeapOfFaith", "AirForceOne", "SliceIsRight", "Cliffhanger"
    ];

    public bool UseSimmedDeck { get; set; } = true;

    public bool AlwaysBuildOptimizedDeck { get; set; } = true;

    public bool SkipOptimizedDeckForBeatenOrCompletedNpcs { get; set; } = false;

    public bool PauseOptimizedDeckBuildWhileQuestionable { get; set; } = false;

    public bool UseCachedOptimizedDeckIfAvailable { get; set; } = false;
    public bool ShowOptimizerChatSpam { get; set; } = true;

    public Dictionary<int, long> TriadOptimizedDeckBuiltUtcTicksByNpcId { get; set; } = [];

    public int SelectedDeckIndex { get; set; } = -1;

    [JsonIgnore]
    public TriadRunMode TriadRunMode { get; set; } = TriadRunMode.None;

    public int TriadMatchCount { get; set; } = 1;

    public bool LogOutAfterTriadRun { get; set; }

    public Stats Stats { get; set; } = new();

    [JsonIgnore]
    public Stats SessionStats { get; set; } = new();

    [JsonIgnore]
    public DateTime SessionStartTime { get; set; } = DateTime.UtcNow;

    public bool PlaySound { get; set; } = false;

    /// <summary>幻卡對戰獲勝時，透過 IPC 請 TataruPraise 念一句「中獎」（每贏一場叫一次）。
    /// 對方沒安裝就什麼都不會發生，也不影響任何自動化流程。</summary>
    public bool TriadWinTataruPraise { get; set; } = true;

    public string SelectedSound { get; set; } = "Moogle";
    public bool OnlyUnobtainedCards { get; set; } = true;
    public bool OpenAutomatically { get; set; } = true;

    public bool SaucyThemeEnabled { get; set; } = false;

    public bool ShowAllDescriptions { get; set; } = false;

    public bool CollectionUiEnabled { get; set; } = true;

    [JsonProperty("BackgroundWorkCpuCores")]
    public int DeckOptimizerMaxThreads { get; set; }

    public int DeckOptimizerTimeoutMinutes { get; set; } = 5;

    [JsonProperty("CpuUsagePercent")]
    private int LegacyCpuUsagePercent { get; set; } = 100;

    public TriadCollectionSettings TriadCollection { get; set; } = new();

    public GoldSaucerGateSettings GoldSaucerGates { get; set; } = new();

    public bool PauseForAutoRetainer { get; set; }

    /// <summary>仙人微彩：一張完成關窗後自動確認「購買下一張」，把當日彩券一次完成。
    /// 只在 MiniCactpot 模組啟用時生效。</summary>
    public bool MiniCactpotAutoPlayAgain { get; set; } = true;

    /// <summary>仙人微彩：抵達仙人微彩發放員後（導航抵達，或不論怎麼走到旁邊站定），自動對話並在選單選「參加」；對話與購票確認交給 YesAlready 或使用者，Saucy 不按。
    /// 只在 MiniCactpot 模組啟用時生效；其他導航目的地一律只移動不對話。</summary>
    public bool MiniCactpotAutoTalkOnArrival { get; set; } = false;

    /// <summary>仙人微彩：當天彩券確定打完（剩 0 張）時，請 Questionable 開始友好部族日常；每個角色每個遊戲日最多一次。
    /// 只在 MiniCactpot 模組啟用時生效；Questionable 那邊要先勾要做的部族。</summary>
    public bool MiniCactpotStartQuestionableAlliedDailies { get; set; } = false;

    /// <summary>仙人微彩：兩次點擊之間的最短間隔（毫秒）。
    /// 🔴 金碟遊樂園的自動化是伺服器看得見的行為，「看起來像人在操作」本身就有價值。
    /// 下限刻意留在 <see cref="MiniCactpotMinClickIntervalMs"/>，明顯慢於同類外掛的 100 ms —— 不要為了快把節奏壓到極限。</summary>
    public int MiniCactpotClickIntervalMs { get; set; } = 800;

    /// <summary>仙人微彩：全部翻開後，等開獎動畫與派彩數字跑完再關窗的時間（毫秒）。</summary>
    public int MiniCactpotCloseDelayMs { get; set; } = 1600;

    public const int MiniCactpotMinClickIntervalMs = 400;
    public const int MiniCactpotMaxClickIntervalMs = 5000;
    public const int MiniCactpotMaxCloseDelayMs = 10000;

    /// <summary>仙人微彩：這一張的派彩達到 <see cref="MiniCactpotJackpotThresholdMgp"/> 時，
    /// 透過 IPC 請 TataruPraise 念一句「中獎」。對方沒安裝就什麼都不會發生。</summary>
    public bool MiniCactpotJackpotTataruPraise { get; set; } = true;

    /// <summary>仙人微彩：要請塔塔露提醒的派彩門檻（金碟幣）。
    /// 📌 派彩表最小的非零值是 36、最大是 10000，所以滑桿就夾在這兩個真實值之間——
    /// 設成 <see cref="MiniCactpotJackpotMinThresholdMgp"/> 等於「中任何獎都念」。</summary>
    public int MiniCactpotJackpotThresholdMgp { get; set; } = 1000;

    public const int MiniCactpotJackpotMinThresholdMgp = 36;
    public const int MiniCactpotJackpotMaxThresholdMgp = 10000;

    /// <summary>仙人仙彩：號碼來源。false（預設）＝每次隨機、true＝固定使用
    /// <see cref="JumboCactpotFixedNumber"/>。只在 JumboCactpot 模組啟用時生效。</summary>
    public bool JumboCactpotUseFixedNumber { get; set; } = false;

    /// <summary>仙人仙彩：固定號碼（0000-9999）。</summary>
    public int JumboCactpotFixedNumber { get; set; } = 0;

    public const int JumboCactpotMaxNumber = 9999;

    /// <summary>仙人仙彩：每週可購買的張數。三張各自指定號碼時，設定陣列就是這個長度。</summary>
    public const int JumboCactpotTicketsPerWeek = 3;

    /// <summary>仙人仙彩：指定號碼模式下，三張是不是各自用不同號碼。
    /// false（預設）＝三張都用 <see cref="JumboCactpotFixedNumber"/>；
    /// true＝依「本次進場的第幾張」取用 <see cref="JumboCactpotTicketNumbers"/> 對應的那一格，
    /// 那一格沒有指定號碼就該張隨機。只在 <see cref="JumboCactpotUseFixedNumber"/> 為 true 時生效。</summary>
    public bool JumboCactpotPerTicketNumbers { get; set; } = false;

    /// <summary>仙人仙彩：三張彩券各自的號碼設定。
    /// 🔴 不要直接索引這個陣列——長度與元素非 null 由
    /// <see cref="JumboCactpotNumberPlan.Normalize"/> 保證，取用一律走它。</summary>
    public JumboCactpotTicketNumber[] JumboCactpotTicketNumbers { get; set; } =
        [new(), new(), new()];

    /// <summary>仙人仙彩：替使用者跟發放員對話並在選單選「參加仙人仙彩有獎競猜」。兩種情況開始：導航抵達發放員、
    /// 剛被導航（vnavmesh 路徑，例如別的插件帶路）帶到發放員旁站定；號碼由本模組填，發放員的對話交給 YesAlready 或使用者。
    /// 使用者自己開口的情況由 <see cref="JumboCactpotPickJoinWhenYouTalk"/> 管。
    /// 只在 JumboCactpot 模組啟用時生效。false（預設）＝維持只移動、選中 NPC。成員名不改：改了既有設定會重置。</summary>
    public bool JumboCactpotAutoTalkOnArrival { get; set; } = false;

    /// <summary>仙人仙彩：使用者自己開始跟發放員對話時，也替他在選單選「參加」（選單出現後先在聊天欄倒數，期間他選別的、選單關了或移動就退開）。
    /// null（預設）＝跟著 <see cref="JumboCactpotAutoTalkOnArrival"/>，沿用拆出這個選項之前的行為；使用者勾或取消過一次就各自獨立。
    /// 只在 JumboCactpot 模組啟用時生效；讀值一律走 <see cref="PickJoinWhenYouTalk"/>。</summary>
    public bool? JumboCactpotPickJoinWhenYouTalk { get; set; } = null;

    public bool PickJoinWhenYouTalk() => JumboCactpotPickJoinWhenYouTalk ?? JumboCactpotAutoTalkOnArrival;

    /// <summary>仙人仙彩：Saucy 填好號碼後，也替使用者按該張的購買確認（扣金碟幣）與接著的「要不要再買一次？」。
    /// 只按 Saucy 剛填的那個號碼的確認框，按前在確認框 PreSetup 請 YesAlready 暫停是／否確認框，問不到就不按。false（預設）＝使用者自己按。</summary>
    public bool JumboCactpotAutoConfirmPurchase { get; set; } = false;

    /// <summary>仙人仙彩：使用者自己跟獎品兌換員對話時，開獎結果視窗按「關閉」、「要繼續進行交換嗎？」按「是」。
    /// 不找 NPC、不走過去；確認框按前在 PreSetup 請 YesAlready 暫停，問不到就不按。false（預設）＝使用者自己按。</summary>
    public bool JumboCactpotAutoClaim { get; set; } = false;

    /// <summary>重複幻卡交換：安全線。只有持有數超過這個值的卡才會被列為「可賣」，
    /// 確保每種卡（含牌組用的那張）至少留這麼多張。預設 1。只在 SellDuplicateCards 模組啟用時生效。</summary>
    public int SellCardsKeepAtLeast { get; set; } = 1;

    public const int SellCardsMaxKeepAtLeast = 10;

    /// <summary>孤樹無援（陸行鳥廣場伐木機台）自動遊玩設定。只在 OutOnALimb 模組啟用時生效。</summary>
    public OutOnALimb.LimbSettings OutOnALimb { get; set; } = new();

    /// <summary>礦脈探索（陸行鳥廣場採礦機台）自動遊玩設定。只在 FinerMiner 模組啟用時生效。</summary>
    public FinerMiner.OreSettings FinerMiner { get; set; } = new();

    public int Version { get; set; }

    public void MigrateToBackgroundCpuCores()
    {
        if (Version < ConfigVersionBackgroundCpuCores)
        {
            if (DeckOptimizerMaxThreads <= 0)
            {
                var pct = Math.Clamp(LegacyCpuUsagePercent, 10, 100);
                DeckOptimizerMaxThreads = pct >= 100
                    ? 0
                    : Math.Max(1, Environment.ProcessorCount * pct / 100);
            }
            else
            {
                DeckOptimizerMaxThreads = ClampDeckOptimizerMaxThreads(DeckOptimizerMaxThreads);
            }

            Version = ConfigVersionBackgroundCpuCores;
        }
        else
        {
            DeckOptimizerMaxThreads = ClampDeckOptimizerMaxThreads(DeckOptimizerMaxThreads);
        }
    }

    public static int ClampDeckOptimizerMaxThreads(int threads) =>
        Math.Clamp(threads, 0, Environment.ProcessorCount);

    /// <summary>每次載入都跑：7.25 前以舊中間點寫法存下的 NPC 名統計改成新寫法。回傳改寫的鍵數。</summary>
    public int NormalizeNpcNameKeys() => NpcNameText.NormalizeCountKeys(ref Stats.NPCsPlayed);

    public bool IsModuleEnabled(string moduleName) => EnabledModules.Contains(moduleName);

    public void SetModuleEnabled(string moduleName, bool enabled)
    {
        if (enabled)
        {
            if (!EnabledModules.Contains(moduleName))
            {
                EnabledModules.Add(moduleName);
            }
        }
        else
        {
            EnabledModules.Remove(moduleName);
        }
    }

    public void UpdateStats(Action<Stats> updateAction)
    {
        updateAction(Stats);
        updateAction(SessionStats);
    }

    public void Save() => EzConfig.Save();
}

[Serializable]
public class GoldSaucerGateSettings
{
    public bool WindBlowsAutoMovement { get; set; } = true;
    public bool LeapOfFaithAutoMovement { get; set; }
    public float LeapOfFaithJumpIntervalSeconds { get; set; } = 1.2f;

    /// <summary>登高跳跳樂預算路線：沒有可用的現成路線圖時現場讀碰撞計算。預設關；目前介面不提供、執行期也不讀（記憶體寫入計畫待裁）。</summary>
    public bool LeapOfFaithRouteLiveCapture { get; set; }

    /// <summary>登高跳跳樂：入場後等 <see cref="LeapOfFaithQuickExitDelaySeconds"/> 秒，用副本選單的「退出任務」直接退出（拿最低獎勵）。預設關。</summary>
    public bool LeapOfFaithQuickExit { get; set; }

    /// <summary>入場後等幾秒才退出；固定秒數，夾在 0～<see cref="LeapOfFaithQuickExitMaxDelaySeconds"/>。</summary>
    public int LeapOfFaithQuickExitDelaySeconds { get; set; } = 10;

    public const int LeapOfFaithQuickExitMaxDelaySeconds = 60;

    /// <summary>登高跳跳樂與 Air Force One 副本結束（含提早退出）後的金碟幣結算視窗，出現 2 秒後替你關閉；只在對應模組啟用時生效。</summary>
    public bool GateRewardWindowAutoClose { get; set; } = true;

    public bool CliffhangerAutoMovement { get; set; }

    /// <summary>炸彈避讓圈半徑（像素，距離 20 米時）。</summary>
    public float? AirForceBombCircleRadius { get; set; } = AirForceBombCircleDefault;

    /// <summary>目標標靶圈半徑（像素，距離 20 米時）。</summary>
    public float? AirForceTargetCircleRadius { get; set; } = AirForceTargetCircleDefault;

    /// <summary>同一個畫面點（40 像素內）兩次開槍的最短間隔（毫秒），夾在 100～2000。</summary>
    public int AirForceSamePointShotIntervalMs { get; set; } = 500;

    public const int AirForceSamePointShotIntervalMinMs = 100;
    public const int AirForceSamePointShotIntervalMaxMs = 2000;

    /// <summary>新安裝的值＝拆欄位前共用半徑出廠值 134 的＋10／－10（與拆欄位時新安裝寫進設定檔的值相同）。</summary>
    public const float AirForceBombCircleDefault = 144f;
    public const float AirForceTargetCircleDefault = 124f;
    public const float AirForceBombCircleMin = 40f;
    public const float AirForceTargetCircleMin = 20f;
    public const float AirForceCircleMax = 500f;

    /// <summary>設定檔裡是 null（手改過）時用出廠值，不讓載入失敗。</summary>
    public float BombCircleRadius() => AirForceBombCircleRadius ?? AirForceBombCircleDefault;

    public float TargetCircleRadius() => AirForceTargetCircleRadius ?? AirForceTargetCircleDefault;
    public float CliffhangerBombBlastRadiusGuess { get; set; } = 2.6f;
    public float CliffhangerBombDisplaySeconds { get; set; } = 2.3f;

    // Each overlay draws its own full-screen ImGui window every frame — drawing all of them at
    // once (esp. the platform markers/planes, which can be hundreds of points) measurably drops
    // FPS. Split into independent toggles so each can be turned off without losing the others.
    public bool LeapOfFaithShowPlatformMarkers { get; set; } = true;
    public bool LeapOfFaithShowOwnTrail { get; set; }
    public bool LeapOfFaithShowOtherPlayerTrails { get; set; }
    public bool LeapOfFaithShowTargetPointer { get; set; } = true;
    public bool CliffhangerShowOwnTrail { get; set; }
    public bool CliffhangerShowBombBlastCircles { get; set; } = true;
    public bool AirForceShowPredictionCircles { get; set; } = true;

    // Registration NPC positions are never guessed/hardcoded: the user targets the real NPC in-game once and hits a
    // "record" button, which stores whatever they had targeted. These defaults are the user's own recorded spots.
    public GateNpcSpot AirForceNpcSpot { get; set; } = new()
    {
        Recorded = true, X = -57.8622f, Y = 3.29f, Z = -65.3993f, DataId = 1016306, NpcName = "仙人掌怪導覽員"
    };
    public bool AirForceNpcAutoNavigate { get; set; } = true;
    public GateNpcSpot WindBlowsNpcSpot { get; set; } = new()
    {
        Recorded = true, X = 77.59336f, Y = -5.0000005f, Z = -69.821f, DataId = 1010476, NpcName = "傲慢的咒術士"
    };
    public bool WindBlowsNpcAutoNavigate { get; set; } = true;
    public GateNpcSpot SliceIsRightNpcSpot { get; set; } = new()
    {
        Recorded = true, X = 77.89336f, Y = -5.000001f, Z = -69.821f, DataId = 1031796, NpcName = "保鑣的小弟"
    };
    public bool SliceIsRightNpcAutoNavigate { get; set; } = true;

    // Once actually inside Slice is Right, the fight itself is handled by BossModReborn — Saucy
    // only needs to walk the player to the field boundary/starting spot first, then hand off. A
    // separate spot from SliceIsRightNpcSpot above (that one's the pre-GATE registration NPC,
    // outside the instance; this one is a position INSIDE the GATE itself).
    public GateNpcSpot SliceIsRightStartSpot { get; set; } = new()
    {
        Recorded = true, X = 70.34072f, Y = -4.4730473f, Z = -50.693813f, DataId = 0, NpcName = "場地邊界"
    };
    public bool SliceIsRightStartAutoNavigate { get; set; } = true;

    // Cliffhanger's registration NPC actually appears at two different spots (confirmed by user),
    // so unlike the single-spot GateNpcSpot fields above this needs a user-managed list — same
    // add/delete pattern as EventCoordinatorSpots, never guessed.
    public List<GateNpcSpot> CliffhangerNpcSpots { get; set; } =
    [
        new() { Recorded = true, X = -17.27307f, Y = 3.2837293f, Z = -83.23351f, DataId = 1010473, NpcName = "束手無策的女性" },
        new() { Recorded = true, X = 49.60059f, Y = 3.9997206f, Z = 45.0887f, DataId = 1010447, NpcName = "束手無策的少女" }
    ];
    public bool CliffhangerNpcAutoNavigate { get; set; } = true;

    // Sparse, user-marked route: start, each jump takeoff point, and the end — walked in order, letting
    // vnavmesh handle the actual walking between marked points (real navmesh coverage confirmed
    // for this GATE) and only taking precise steering control at a jump point. Much more precise than
    // deriving jump timing/direction from a dense auto-recording.
    public List<CliffhangerRouteWaypoint> CliffhangerRoute { get; set; } = [];
    public bool CliffhangerRouteAutoNavigate { get; set; } = true;

    // 3-point unit test for jump mechanics (Debug tab): the pre-jump approach start, the actual jump takeoff
    // point, and where the NEXT segment should start after landing — enough to isolate and tune one jump
    // segment at a time without touching the real route.
    public CliffhangerJumpTestSpot CliffhangerJumpTestStart { get; set; } = new();
    public CliffhangerJumpTestSpot CliffhangerJumpTestJump { get; set; } = new();
    public CliffhangerJumpTestSpot CliffhangerJumpTestNextStart { get; set; } = new();

    public bool AutoOpenUiOnGateJoin { get; set; } = true;

    // Event Coordinator NPCs ("活動解說員") teleport the player to whichever area has the next
    // GATE — there are several of them scattered around the Gold Saucer, so unlike the single
    // per-GATE registration spots above, this is a user-managed list (add/delete freely), never
    // guessed. Defaults promoted from the user's own recorded list.
    public List<GateNpcSpot> EventCoordinatorSpots { get; set; } =
    [
        new() { Recorded = true, X = 44.174805f, Y = -5.000001f, Z = -16.678162f, DataId = 1011093, NpcName = "活動解說員" },
        new() { Recorded = true, X = 21.530457f, Y = 3.9997296f, Z = 39.902344f, DataId = 1011080, NpcName = "活動解說員" },
        new() { Recorded = true, X = -12.527649f, Y = 3.2546434f, Z = -73.16705f, DataId = 1011084, NpcName = "活動解說員" }
    ];
    public bool EventCoordinatorAutoNavigate { get; set; } = true;

    // One auto-register switch per GATE (instead of a single toggle for every supported GATE), so e.g.
    // Cliffhanger auto-register can stay on while WindBlows is turned off.
    public bool AirForceAutoJoin { get; set; } = true;
    public bool WindBlowsAutoJoin { get; set; } = true;
    public bool SliceIsRightAutoJoin { get; set; } = true;
    public bool CliffhangerAutoJoin { get; set; }

    /// <summary>這個 GATE 結束後（拿到獎勵或被淘汰都算）離開場地、走回最近的已記錄活動解說員，交回排程等下一個 GATE。
    /// 只走過去、不對話；只在對應的 GATE 模組啟用時生效。預設跟同一個 GATE 的自動參加一樣開著。</summary>
    public bool WindBlowsReturnToCoordinatorAfterGate { get; set; } = true;

    /// <inheritdoc cref="WindBlowsReturnToCoordinatorAfterGate"/>
    public bool SliceIsRightReturnToCoordinatorAfterGate { get; set; } = true;

    /// <summary>搶救小雛鳥大作戰：自動報名互動之後（對話結束）就走回最近的已記錄活動解說員等下一場；
    /// 開著搶救小雛鳥大作戰自動移動（讓 Saucy 代玩）時改成這場結束後走回。只走過去、不對話；只在該模組啟用時生效。</summary>
    public bool CliffhangerReturnToCoordinator { get; set; } = true;

    // Persisted (not just an in-memory static flag) so a plugin reload mid-window doesn't forget
    // "already handled this window" and immediately search for/walk to the same NPC again.
    public long LastCoordinatorHandledUtcTicks { get; set; }

    /// <summary>跟活動解說員對話後確定被傳送走的時刻；落在目前的 :55／:15／:35 時段內＝這個時段不再找活動解說員。</summary>
    public long LastCoordinatorTeleportUtcTicks { get; set; }
    public long LastJoinHandledUtcTicks { get; set; }
}

[Serializable]
public class GateNpcSpot
{
    public bool Recorded { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public uint DataId { get; set; }
    public string NpcName { get; set; } = "";
}

[Serializable]
public class CliffhangerJumpTestSpot
{
    public bool Recorded { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
}

[Serializable]
public class CliffhangerRouteWaypoint
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public bool IsJumpPoint { get; set; }
    public string Label { get; set; } = "";
}
