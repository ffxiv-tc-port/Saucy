using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.UI;
using Saucy.Framework;
using ECommons.LanguageHelpers;
using System;
namespace Saucy.TripleTriad;

internal enum TriadOpponentVerdict
{
    Unknown,
    Npc,
    PvP
}

/// <summary>
/// 九宮幻卡所有自動動作（選牌組、接受報名、落子、再戰）的共用閘門：對手已證明是 NPC 且沒有 PvP 跡象才放行，判不出來＝不自動。
/// 證明來源：報名窗或棋盤紅方的文字「完整名字」命中 NPC 資料庫；同一段流程（報名→選牌組→棋盤→結算→再戰）沿用前一步的結論。
/// PvP 跡象（任一即擋）：棋盤 PvP 鈕可見、目前目標是玩家角色。
/// 流程視窗全部消失超過 <see cref="FlowResetMs"/> 就丟掉沿用的結論。只存位址當實例識別碼，從不解參。
/// </summary>
internal static class TriadOpponentGate
{
    private const long FlowResetMs = 5000;
    private const long SettleMs = 1500;
    private const long NpcDialogueFreshMs = 5000;

    private enum Phase
    {
        None,
        Registration,
        DeckSelect,
        Board,
        Result
    }

    private static long lastFlowUiMs = long.MinValue / 2;
    private static TriadNpc? flowNpc;
    private static TriadOpponentVerdict flowVerdict;
    private static string flowBasis = "";

    private static Phase phase;
    private static nint phaseAddr;
    private static long phaseSinceMs;

    private static UIStateTriadGame? lastNameState;
    private static TriadNpc? boardNameNpc;
    private static bool boardSearchedAfterSettle;
    private static bool boardLogged;
    private static bool boardSeenInSegment;
    private static bool segmentChatShown;
    private static bool segmentPrepLogged;

    private static long lastNpcDialogueMs = long.MinValue / 2;
    private static string targetNameChecked = "";
    private static long targetCheckedMs = long.MinValue / 2;
    private static TriadNpc? targetNpc;
    private static nint yesnoReportedAddr;

    private static TriadOpponentVerdict verdict;
    private static string basis = "";

    /// <summary>自動動作前呼叫：有九宮幻卡流程視窗且對手沒被證明是 NPC 時回 true（＝這一幀什麼都不按）。</summary>
    public static bool BlocksAutomation()
    {
        var current = Evaluate(out var decided, out var settled);
        if (current == Phase.None)
        {
            return false;
        }

        var blocks = verdict != TriadOpponentVerdict.Npc;
        if (current == Phase.Board)
        {
            // 沿用的 NPC 讓第一幀就能出牌，但 log 等名字讀到（或等待窗結束）再寫，依據才完整。
            if (!boardLogged && (settled || boardNameNpc != null || verdict == TriadOpponentVerdict.PvP))
            {
                boardLogged = true;
                Svc.Log.Information($"[TriadOpponentGate] 棋盤開局：判定 {Describe(verdict)}｜{basis}｜{(blocks ? "不自動出牌" : "自動出牌")}");
            }
        }
        else if (blocks && decided && !segmentPrepLogged)
        {
            segmentPrepLogged = true;
            Svc.Log.Information($"[TriadOpponentGate] {PhaseName(current)}：判定 {Describe(verdict)}｜{basis}｜不自動操作");
        }

        if (blocks && decided && !segmentChatShown)
        {
            segmentChatShown = true;
            Svc.Chat.Print("[Saucy] " + (verdict == TriadOpponentVerdict.PvP
                ? "Triple Triad: the opponent is a player, so this match will not be played automatically.".Loc()
                : "Triple Triad: cannot confirm the opponent is an NPC, so this match will not be played automatically.".Loc()));
        }

        return blocks;
    }

    /// <summary>每幀呼叫：NPC 對話（Talk／NPC 選單）開著且目標是幻卡 NPC 時記下時間；沒有幻卡確認框時重置確認框的提示狀態。</summary>
    public static unsafe void ObserveDialogue()
    {
        if (!SelectYesnoHelper.TryGetTriadYesno(out _))
        {
            yesnoReportedAddr = 0;
        }

        if ((TalkHelper.IsVisible() || SelectStringHelper.IsNpcListMenuVisible()) && ResolveTargetNpc(out _) != null)
        {
            lastNpcDialogueMs = Environment.TickCount64;
        }
    }

    /// <summary>
    /// 按九宮幻卡確認框「是」之前呼叫：目標（或軟目標）是完整名字命中的幻卡 NPC、不是玩家，且 Talk 開著或剛跟它開過對話才放行。
    /// 玩家發來的挑戰框不經過 NPC 對話，所以就算目標還停在剛對戰完的 NPC 也不放行。擋下時每個確認框記一行 Information、聊天欄提示一次；不看 PvP 提示開關。
    /// </summary>
    public static unsafe bool AllowsTriadYesno(AddonSelectYesno* yesno)
    {
        var npc = ResolveTargetNpc(out var desc);
        var talkOpen = TalkHelper.IsVisible();
        var fresh = talkOpen || Environment.TickCount64 - lastNpcDialogueMs <= NpcDialogueFreshMs;
        if (npc != null && fresh)
        {
            return true;
        }

        if ((nint)yesno != yesnoReportedAddr)
        {
            yesnoReportedAddr = (nint)yesno;
            Svc.Log.Information($"[TriadOpponentGate] 九宮幻卡確認框：{desc}｜Talk 開著：{YesNo(talkOpen)}｜{NpcDialogueFreshMs / 1000} 秒內跟幻卡 NPC 開過對話：{YesNo(fresh)}｜不自動按「是」");
            Svc.Chat.Print("[Saucy] " + "Triple Triad: cannot confirm this challenge prompt comes from an NPC, so it will not be accepted automatically.".Loc());
        }

        return false;
    }

    // 同一幀讀完就丟、不保存目標物件；沒命中的名字隔 1 秒才重查，避免對話中每幀掃 NPC 表。
    private static TriadNpc? ResolveTargetNpc(out string desc)
    {
        var obj = Svc.Targets.Target ?? Svc.Targets.SoftTarget;
        if (obj == null)
        {
            desc = "沒有目標";
            return null;
        }

        if (obj is IPlayerCharacter || obj.ObjectKind == ObjectKind.Player)
        {
            desc = "目標是玩家";
            return null;
        }

        if (obj.ObjectKind != ObjectKind.EventNpc)
        {
            desc = $"目標種類 {obj.ObjectKind}";
            return null;
        }

        var name = obj.Name.TextValue;
        var now = Environment.TickCount64;
        if (name != targetNameChecked || (targetNpc == null && now - targetCheckedMs > 1000))
        {
            targetNameChecked = name;
            targetCheckedMs = now;
            targetNpc = TriadNpcDB.Get().FindExactName(name);
        }

        desc = targetNpc != null ? $"目標完整名字命中 {targetNpc.Name}" : "目標名字沒命中幻卡 NPC";
        return targetNpc;
    }

    /// <summary>棋盤上的判定（不寫 log、不提示）；沒有棋盤回 <see cref="TriadOpponentVerdict.Unknown"/>。給出牌提示用。</summary>
    public static TriadOpponentVerdict ObserveBoard() =>
        Evaluate(out _, out _) == Phase.Board ? verdict : TriadOpponentVerdict.Unknown;

    private static unsafe Phase Evaluate(out bool decided, out bool settled)
    {
        decided = false;
        settled = false;
        var now = Environment.TickCount64;
        var current = Phase.None;
        nint addr = 0;
        if (TriadLocalClientStructs.TryGetBoard(out var board))
        {
            current = Phase.Board;
            addr = (nint)board;
        }
        else if (TriadLocalClientStructs.TryGetRequest(out var request))
        {
            current = Phase.Registration;
            addr = (nint)request;
        }
        else if (TriadLocalClientStructs.TryGetResult(out var result))
        {
            current = Phase.Result;
            addr = (nint)result;
        }
        else if (TriadLocalClientStructs.TryGetSelDeck(out var selDeck))
        {
            current = Phase.DeckSelect;
            addr = (nint)selDeck;
        }

        if (now - lastFlowUiMs > FlowResetMs)
        {
            ResetFlow();
        }

        if (current == Phase.None)
        {
            phase = Phase.None;
            phaseAddr = 0;
            return Phase.None;
        }

        lastFlowUiMs = now;
        if (current != phase || addr != phaseAddr)
        {
            if (current == Phase.Board && (phase != Phase.Board || addr != phaseAddr))
            {
                if (boardSeenInSegment)
                {
                    segmentChatShown = false;
                    segmentPrepLogged = false;
                }

                boardSeenInSegment = true;
                boardLogged = false;
                boardNameNpc = null;
                boardSearchedAfterSettle = false;
                lastNameState = null;
            }

            phase = current;
            phaseAddr = addr;
            phaseSinceMs = now;
        }

        var targetIsPlayer = Svc.Targets.Target is IPlayerCharacter;
        settled = now - phaseSinceMs >= SettleMs;
        switch (current)
        {
            case Phase.Board:
                EvaluateBoard(targetIsPlayer, settled);
                break;
            case Phase.Registration:
                EvaluateRegistration(targetIsPlayer, settled);
                break;
            default:
                verdict = targetIsPlayer ? TriadOpponentVerdict.PvP : flowNpc != null ? TriadOpponentVerdict.Npc : flowVerdict;
                basis = $"沿用：{(flowBasis.Length > 0 ? flowBasis : "這段流程沒有判定過")}｜目標是玩家：{YesNo(targetIsPlayer)}";
                break;
        }

        decided = verdict != TriadOpponentVerdict.Unknown || settled;
        return current;
    }

    private static void EvaluateBoard(bool targetIsPlayer, bool settled)
    {
        // 名字只在開局等待窗內（加窗後一次）比對：自動出牌時每幀都換新 state，不設限會變成每幀掃整份 NPC 表。
        var state = uiReaderGame.currentState;
        if (state != null && boardNameNpc == null && !ReferenceEquals(state, lastNameState) && (!settled || !boardSearchedAfterSettle))
        {
            lastNameState = state;
            boardSearchedAfterSettle = settled;
            foreach (var text in state.redPlayerDesc)
            {
                if (TriadNpcDB.Get().FindExactName(text) is { } npc)
                {
                    boardNameNpc = npc;
                    break;
                }
            }
        }

        var pvpButton = state?.isPvP ?? false;
        var source = state == null ? "棋盤還沒讀到" :
            state.redNameFromPanel ? $"名字區讀到 {state.redPlayerDesc.Count} 段" : $"名字區讀不到，後備 {state.redPlayerDesc.Count} 段";
        var match = boardNameNpc != null ? $"完整名字命中 {boardNameNpc.Name}" : "完整名字沒命中";
        var carried = flowNpc != null ? $"沿用 {flowNpc.Name}（{flowBasis}）" : "沒有可沿用的 NPC";

        if (pvpButton || targetIsPlayer)
        {
            verdict = TriadOpponentVerdict.PvP;
        }
        else if (boardNameNpc != null)
        {
            verdict = TriadOpponentVerdict.Npc;
        }
        else if (flowNpc != null)
        {
            verdict = TriadOpponentVerdict.Npc;
        }
        else
        {
            verdict = TriadOpponentVerdict.Unknown;
        }

        basis = $"PvP 鈕：{(pvpButton ? "可見" : "不可見")}｜目標是玩家：{YesNo(targetIsPlayer)}｜紅方：{source}，{match}｜{carried}";
        Carry(verdict == TriadOpponentVerdict.Npc ? boardNameNpc ?? flowNpc : null, settled, boardNameNpc != null ? "棋盤名字" : flowBasis);
    }

    private static void EvaluateRegistration(bool targetIsPlayer, bool settled)
    {
        // 報名窗讀取器還沒接上這個實例前，cachedState.npc 可能是上一個報名窗留下的名字。
        var name = uiReaderPrep.HasMatchRequestUI ? uiReaderPrep.cachedState.npc : "";
        var npc = TriadNpcDB.Get().FindExactName(name);
        verdict = targetIsPlayer ? TriadOpponentVerdict.PvP : npc != null ? TriadOpponentVerdict.Npc : TriadOpponentVerdict.Unknown;
        var nameDesc = npc != null ? $"完整名字命中 {npc.Name}" :
            string.IsNullOrWhiteSpace(name) ? "名字沒讀到" : $"讀到 {name.Length} 字但完整名字沒命中";
        basis = $"報名窗：{nameDesc}｜目標是玩家：{YesNo(targetIsPlayer)}";
        Carry(verdict == TriadOpponentVerdict.Npc ? npc : null, settled, "報名窗名字");
    }

    // 結論未定（Unknown 且還在等畫面讀完）時保留沿用值，不提早清掉。
    private static void Carry(TriadNpc? npc, bool settled, string source)
    {
        if (verdict == TriadOpponentVerdict.Unknown && !settled)
        {
            return;
        }

        flowNpc = npc;
        flowVerdict = verdict;
        flowBasis = npc != null ? source : "";
    }

    private static void ResetFlow()
    {
        flowNpc = null;
        flowVerdict = TriadOpponentVerdict.Unknown;
        flowBasis = "";
        boardSeenInSegment = false;
        segmentChatShown = false;
        segmentPrepLogged = false;
        boardLogged = false;
        boardNameNpc = null;
        boardSearchedAfterSettle = false;
        lastNameState = null;
    }

    private static string Describe(TriadOpponentVerdict v) => v switch
    {
        TriadOpponentVerdict.Npc => "NPC",
        TriadOpponentVerdict.PvP => "PvP",
        _ => "不明"
    };

    private static string PhaseName(Phase p) => p switch
    {
        Phase.Registration => "報名窗",
        Phase.DeckSelect => "選牌組",
        Phase.Result => "結算",
        _ => "棋盤"
    };

    private static string YesNo(bool value) => value ? "是" : "否";
}
