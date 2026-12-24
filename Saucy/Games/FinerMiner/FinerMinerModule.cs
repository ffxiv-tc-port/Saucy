using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Saucy.Framework;
using Saucy.OutOnALimb;
using System;
using System.Collections.Generic;
using static ECommons.GenericHelpers;
namespace Saucy.FinerMiner;

/// <summary>
/// 礦脈探索（Finer Miner，陸行鳥廣場的採礦機台）自動遊玩。
/// 介面版只讀畫面上本來就看得到的資料、只按畫面上本來就有的按鈕（不送封包）：力量表 <c>MiniGameAimg</c>、挖掘畫面 <c>MiniGameMiner</c>、
/// 指針 <c>NumberArrayData[104].IntArray[0]</c>、每次挖掘的系統訊息手感（Addon 9706–9709）。
/// 力量表與孤樹無援共用：只在附近認出礦脈探索機台、附近沒有孤樹無援機台、砍樹畫面沒開時才按，兩個模組不會同幀按同一扇。
/// 刻意不做：翻倍確認框與連續遊玩（交給使用者）；要整串自動請用直送（<c>FinerMinerModule.Direct.cs</c>）。
/// </summary>
public unsafe partial class FinerMinerModule : Module
{
    /// <summary>挖掘鈕（MinerGame.uld；孤樹無援 BotanistGame.uld 的同位按鈕是 24）。</summary>
    private const uint DigButtonId = 21;

    /// <summary>Addon 表手感句，依序對應結果 0～3。文字與孤樹無援那組逐字相同，只能判多準、判不出哪台。</summary>
    private static readonly uint[] FeedbackRows = [9706, 9707, 9708, 9709];

    private const string DigThrottleKey = "Saucy.FinerMiner.Dig";
    private const string AimgThrottleKey = "Saucy.FinerMiner.PowerMeter";
    private const string MachineDiagThrottleKey = "Saucy.FinerMiner.MachineDiag";
    private const string BoardDumpThrottleKey = "Saucy.FinerMiner.BoardDump";
    private const string ChatDiagThrottleKey = "Saucy.FinerMiner.ChatDiag";

    private const int DigThrottleMs = 600;
    private const int AimgThrottleMs = 1000;

    /// <summary>力量表放寬階梯（毫秒，從指針開始動算起）：先只收離邊界有餘裕的、再收目標格、再收次寬一格、最後哪一格都收（每局都花金碟幣，不可卡住不停表）。</summary>
    private const int PreciseWindowMs = 1500;

    private const int AnyInZoneMs = 3000;
    private const int WidenZoneMs = 4500;

    private const long FeedbackTimeoutMs = 6000;

    private readonly OreSolver solver = new();
    private Dictionary<string, int>? feedbackText;

    private int? pendingCursor;
    private long pendingSinceMs;
    private int? nextTarget;
    private int? lastMinerCursor;
    private uint? lastState;
    private uint? lastSwingsLeft;

    private bool powerMeterClicked;
    private int? lastAimgCursor;
    private long? aimgLiveSinceMs;

    public override string Name => "Finer Miner";

    public string LastAction { get; private set; } = "等待礦脈探索機台畫面";

    public string SolverSummary
    {
        get
        {
            if (solver.ObservedCount == 0)
            {
                return "這條礦脈還沒有任何回饋";
            }

            var candidates = solver.Candidates();
            return $"這條礦脈已挖 {solver.ObservedCount} 次，剩 {candidates.Count} 個可能位置（{candidates[0]}～{candidates[^1]}）";
        }
    }

    private static OreSettings Cfg => C.FinerMiner;

    public override void Enable()
    {
        SubscribeUpdate(OnUpdate);
        RegisterDirectYieldListeners();
        Svc.Chat.ChatMessageHandled += OnChatMessage;
        Svc.Chat.ChatMessageUnhandled += OnChatMessage;
        ResetRound();
        directPhase = DirectPhase.Off;
        LastAction = "等待礦脈探索機台畫面";
    }

    public override void Disable()
    {
        UnsubscribeUpdate();
        UnregisterDirectYieldListeners();
        Svc.Chat.ChatMessageHandled -= OnChatMessage;
        Svc.Chat.ChatMessageUnhandled -= OnChatMessage;
        ResetRound();
        AbandonDirect("模組停用");
        LastAction = "未啟用";
    }

    private void ResetRound()
    {
        solver.Reset();
        pendingCursor = null;
        nextTarget = null;
        lastMinerCursor = null;
        lastState = null;
        lastSwingsLeft = null;
        powerMeterClicked = false;
        lastAimgCursor = null;
        aimgLiveSinceMs = null;
    }

    private void OnUpdate(IFramework framework)
    {
        // 直送執行中整段跳過介面版：按力量表或挖掘鈕都會讓遊戲自己送帶待回旗標的事件，和直送打架。
        if (DirectRunning)
        {
            RunDirect();
            return;
        }

        if (!C.IsModuleEnabled(ModuleNames.FinerMiner) || !Player.Available || !IsScreenReady())
        {
            return;
        }

        var aimg = LimbBoard.TryGetAddon(LimbBoard.AimgAddon);
        var miner = LimbBoard.TryGetAddon(LimbBoard.MinerAddon);
        if (aimg == null && miner == null)
        {
            if (lastState != null || powerMeterClicked || pendingCursor != null)
            {
                ResetRound();
                LastAction = "等待礦脈探索機台畫面";
            }

            return;
        }

        DumpBoardDiagnostics(aimg, miner);
        RunPowerMeter(aimg);
        RunDigging(miner);
    }

    private void RunPowerMeter(AtkUnitBase* addon)
    {
        if (addon == null)
        {
            powerMeterClicked = false;
            lastAimgCursor = null;
            aimgLiveSinceMs = null;
            return;
        }

        if (powerMeterClicked || !Cfg.AutoPowerMeter)
        {
            return;
        }

        if (LimbBoard.IsBotanistOpen || LimbMachine.IsNearLimbMachine() || !OreMachine.IsNearOreMachine())
        {
            if (EzThrottler.Throttle(MachineDiagThrottleKey, 5000))
            {
                Svc.Log.Information("[FinerMiner] 力量表不碰：附近沒認出礦脈探索機台，或附近有孤樹無援機台（力量表畫面兩台共用）");
                LastAction = "力量表由你自己停（沒認出礦脈探索機台）";
            }

            return;
        }

        var cursor = LimbBoard.ReadCursor();
        if (cursor == null ||
            (!LimbBoard.TryGetPowerZones(addon, out var zones) && !LimbBoard.TryGetPowerZonesFromNodes(addon, out zones)))
        {
            return;
        }

        if (lastAimgCursor is { } previous)
        {
            var delta = Math.Abs(cursor.Value - previous);
            if (delta > 0 && delta <= LimbBoard.CursorScale / 4)
            {
                aimgLiveSinceMs ??= Environment.TickCount64;
            }
        }

        lastAimgCursor = cursor.Value;

        // 指針還停在待命位置（落在最窄那格裡）就不動作，否則放寬階梯會在還沒開始掃時按下去。
        if (aimgLiveSinceMs == null)
        {
            return;
        }

        var waited = Environment.TickCount64 - aimgLiveSinceMs.Value;
        var wanted = Math.Clamp((int)Cfg.Difficulty, 0, zones.Length - 1);
        var acceptTo = waited >= AnyInZoneMs ? Math.Min(wanted + 1, zones.Length - 1) : wanted;
        var landed = -1;
        for (var i = wanted; i <= acceptTo && landed < 0; i++)
        {
            if (zones[i].Contains(cursor.Value))
            {
                landed = i;
            }
        }

        for (var i = 0; waited >= WidenZoneMs && i < zones.Length && landed < 0; i++)
        {
            if (zones[i].Contains(cursor.Value))
            {
                landed = i;
            }
        }

        if (landed < 0)
        {
            return;
        }

        var hit = zones[landed];
        var margin = Math.Clamp(hit.Width / 6, 1, 400);
        if (waited < PreciseWindowMs && (cursor.Value <= hit.LowExclusive + margin || cursor.Value > hit.HighInclusive - margin))
        {
            return;
        }

        if (OutOnALimbModule.TryClickButton(LimbBoard.AimgAddon, addon, LimbBoard.AimgStopButtonId(addon), AimgThrottleKey, AimgThrottleMs))
        {
            powerMeterClicked = true;
            var landedName = (LimbDifficulty)Math.Clamp(landed, 0, 2);
            LastAction = $"力量表停在 {landedName}（想要 {Cfg.Difficulty}）";
            Svc.Log.Information($"[FinerMiner] 力量表停在 {cursor.Value}：落在 {landedName}（寬度 {hit.Width}），想要 {Cfg.Difficulty}，等了 {waited} 毫秒");
        }
    }

    private void RunDigging(AtkUnitBase* addon)
    {
        if (addon == null)
        {
            lastMinerCursor = null;
            return;
        }

        var swingsLeft = LimbBoard.ReadSwingsLeft(addon);
        if (swingsLeft != null && lastSwingsLeft != null && swingsLeft.Value > lastSwingsLeft.Value)
        {
            solver.Reset();
            pendingCursor = null;
            nextTarget = null;
            Svc.Log.Information($"[FinerMiner] 換下一條礦脈（剩餘次數 {lastSwingsLeft.Value}→{swingsLeft.Value}），解題器重來");
        }

        lastSwingsLeft = swingsLeft ?? lastSwingsLeft;

        var state = LimbBoard.ReadState(addon);
        if (state == null)
        {
            return;
        }

        if (state.Value == LimbBoard.StatePlayerTurn)
        {
            if (lastState != LimbBoard.StatePlayerTurn)
            {
                HandleTurnStart(addon, swingsLeft);
            }

            TryDig(addon);
        }

        lastState = state;
    }

    private void HandleTurnStart(AtkUnitBase* addon, uint? swingsLeft)
    {
        nextTarget = null;
        lastMinerCursor = null;
        if (pendingCursor != null && Environment.TickCount64 - pendingSinceMs > FeedbackTimeoutMs)
        {
            Svc.Log.Information($"[FinerMiner] 刻度 {pendingCursor.Value} 挖下去 {FeedbackTimeoutMs / 1000} 秒沒收到手感訊息，這次不算");
            pendingCursor = null;
        }

        if (!OreMachine.IsNearOreMachine())
        {
            LastAction = "沒有出手（附近沒認出礦脈探索機台）";
            return;
        }

        var durability = LimbBoard.ReadGauge(addon) ?? OreSolver.FullDurability;
        var left = swingsLeft is { } value and > 0 ? (int)value : 3;
        nextTarget = solver.Next(durability, left);
        Svc.Log.Information($"[FinerMiner] 輪到你：剩餘次數 {swingsLeft?.ToString() ?? "?"}、耐久 {durability}、已挖 {solver.ObservedCount} 次，下一次瞄 {nextTarget}");
    }

    private void TryDig(AtkUnitBase* addon)
    {
        if (nextTarget == null)
        {
            return;
        }

        var cursor = LimbBoard.ReadCursor();
        if (cursor == null)
        {
            return;
        }

        var targetRaw = LimbBoard.ToRawScale(nextTarget.Value);
        var toleranceRaw = Math.Clamp(Cfg.Tolerance, 1, 4) * (LimbBoard.CursorScale / 100);
        var inside = Math.Abs(cursor.Value - targetRaw) < toleranceRaw;
        var crossed = HasCrossed(lastMinerCursor, cursor.Value, targetRaw);
        lastMinerCursor = cursor.Value;
        if (!inside && !crossed)
        {
            return;
        }

        if (!OutOnALimbModule.TryClickButton(LimbBoard.MinerAddon, addon, DigButtonId, DigThrottleKey, DigThrottleMs))
        {
            return;
        }

        var display = LimbBoard.ToDisplayScale(cursor.Value);
        pendingCursor = display;
        pendingSinceMs = Environment.TickCount64;
        LastAction = $"挖掘於刻度 {display}（目標 {nextTarget.Value}）";
        Svc.Log.Information($"[FinerMiner] 挖掘於刻度 {display}（目標 {nextTarget.Value}、{(crossed ? "掃過" : "落在容許範圍內")}）");
        nextTarget = null;
    }

    /// <summary>兩幀之間指針有沒有掃過目標（折返或重設的大跳躍不算）。</summary>
    private static bool HasCrossed(int? previous, int current, int target)
    {
        if (previous == null)
        {
            return false;
        }

        var low = Math.Min(previous.Value, current);
        var high = Math.Max(previous.Value, current);
        return high - low <= LimbBoard.CursorScale / 4 && target >= low && target <= high;
    }

    private void DumpBoardDiagnostics(AtkUnitBase* aimg, AtkUnitBase* miner)
    {
        if (!Cfg.LogBoardDiagnostics || !EzThrottler.Throttle(BoardDumpThrottleKey, 1000))
        {
            return;
        }

        var cursor = LimbBoard.ReadCursor()?.ToString() ?? "?";
        if (miner != null)
        {
            Svc.Log.Information($"[FinerMiner][diag] cursor={cursor} miner {LimbBoard.DumpAtkValues(miner)}");
        }

        if (aimg != null)
        {
            Svc.Log.Information($"[FinerMiner][diag] cursor={cursor} aimg {LimbBoard.DumpAtkValues(aimg)}");
        }
    }

    /// <summary>手感回饋：挖掘畫面開著、剛挖過、內容正好是四句手感之一才採信（不比對頻道代碼）。</summary>
    private void OnChatMessage(XivChatType type, int timestamp, SeString sender, SeString message)
    {
        try
        {
            if (pendingCursor == null || !LimbBoard.IsMinerOpen)
            {
                return;
            }

            var text = message.TextValue.Replace(" ", string.Empty);
            if (text.Length == 0)
            {
                return;
            }

            var table = feedbackText ??= BuildFeedbackTable();
            if (!table.TryGetValue(text, out var result))
            {
                if (EzThrottler.Throttle(ChatDiagThrottleKey, 3000))
                {
                    Svc.Log.Information($"[FinerMiner] 挖掘後收到認不出的訊息：type={(int)type} text={text}");
                }

                return;
            }

            var cursor = pendingCursor.Value;
            pendingCursor = null;
            solver.Record(cursor, result);
            LastAction = $"刻度 {cursor} 的手感：{HitPowerText.Of((HitPower)(result + 1))}";
            Svc.Log.Information($"[FinerMiner] 刻度 {cursor} 的手感 {result}，這條礦脈已挖 {solver.ObservedCount} 次");
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[FinerMiner] 讀手感訊息失敗");
        }
    }

    private static Dictionary<string, int> BuildFeedbackTable()
    {
        var table = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sheet = Svc.Data.GetExcelSheet<Addon>();
        for (var result = 0; result < FeedbackRows.Length; result++)
        {
            var text = sheet?.GetRowOrDefault(FeedbackRows[result])?.Text.ExtractText().Replace(" ", string.Empty);
            if (!string.IsNullOrEmpty(text))
            {
                table.TryAdd(text, result);
            }
        }

        Svc.Log.Information($"[FinerMiner] 手感句對照表：{table.Count}/{FeedbackRows.Length} 句");
        return table;
    }
}
