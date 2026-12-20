using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
namespace Saucy.TripleTriad;

/// <summary>
/// 使用者自己拖卡（或點一下拿起卡）時，自動出牌讓位。
/// 為什麼：棋盤的拖放結束事件用「拖起時記下的手牌序號」查卡組、不查範圍；自動出牌換回合時遊戲把序號重設成 -1，
/// 使用者這時放開＝讀到卡組外的記憶體（AVE，攔不到）。
/// 訊號＝<see cref="AtkStage"/> 拖放管理器的 <c>IsDragging</c>（CS 成員）；拿不到一律當成「可能在拖」、不出牌。
/// 放開後：盤面或手牌有變＝使用者出了牌，等回合交出去再依盤面重算；沒變＝等一小段時間再照原本的步出牌。
/// </summary>
internal static unsafe class TriadManualDragYield
{
    private static readonly DragYieldGate Gate = new();
    private static bool chatNoticeShownThisMatch;
    private static bool signalFailureLogged;

    public static void ResetForNewMatch()
    {
        Gate.Reset();
        chatNoticeShownThisMatch = false;
    }

    /// <summary>棋盤開著時每幀呼叫（不論輪到誰）；回 true＝這一幀不准送出牌。</summary>
    public static bool ShouldHold(AddonTripleTriad* addon, bool blueCanAct)
    {
        if (!TryReadIsDragging(out var dragging))
        {
            if (!signalFailureLogged)
            {
                signalFailureLogged = true;
                Svc.Log.Information("[Saucy] 九宮幻卡：讀不到拖放狀態（AtkStage 為 0 或位址解不出），當成可能在拖，自動出牌暫停");
            }

            if (!chatNoticeShownThisMatch)
            {
                NotifyOnce("Cannot tell whether a card is being dragged; auto-play is paused to avoid a game crash.".Loc());
            }

            return true;
        }

        switch (Gate.Step(dragging, ReadOccupancy(addon), blueCanAct, Environment.TickCount64))
        {
            case DragYieldGate.Outcome.Pass:
                return false;

            case DragYieldGate.Outcome.DragStarted:
                Svc.Log.Information("[Saucy] 九宮幻卡：偵測到拖曳中，自動出牌暫停");
                if (!chatNoticeShownThisMatch)
                {
                    NotifyOnce("You are dragging a card; auto-play is paused. It will re-check the board after you let go.".Loc());
                }

                return true;

            case DragYieldGate.Outcome.UserPlayed:
                Svc.Log.Information("[Saucy] 九宮幻卡：拖曳結束後盤面有變（你出了牌），等回合交出去再重算");
                TriadRun.InvalidatePendingMoveCalc();
                return true;

            case DragYieldGate.Outcome.ResumedUnchanged:
                Svc.Log.Information("[Saucy] 九宮幻卡：拖曳結束、盤面沒變，恢復自動出牌");
                return false;

            case DragYieldGate.Outcome.TurnPassTimedOut:
                Svc.Log.Information($"[Saucy] 九宮幻卡：出牌後 {DragYieldGate.WaitTurnPassMaxMs / 1000} 秒仍沒換回合，回到平常判斷");
                return false;

            default:
                return true;
        }
    }

    private static bool TryReadIsDragging(out bool dragging)
    {
        dragging = false;
        AtkStage* stage;
        try
        {
            stage = AtkStage.Instance();
        }
        catch (InvalidOperationException)
        {
            // CS 解不出靜態位址時擲這個（受管理例外），不是 AVE。
            return false;
        }

        if (stage == null)
        {
            return false;
        }

        dragging = stage->DragDropManager.IsDragging;
        return true;
    }

    /// <summary>棋盤 9 格＋藍方 5 張手牌的「有卡」位元；只拿來比前後是否相同。</summary>
    private static int ReadOccupancy(AddonTripleTriad* addon)
    {
        var bits = 0;
        for (var i = 0; i < 9; i++)
        {
            if (addon->Board[i].HasCard)
            {
                bits |= 1 << i;
            }
        }

        for (var i = 0; i < 5; i++)
        {
            if (addon->BlueDeck[i].HasCard)
            {
                bits |= 1 << (9 + i);
            }
        }

        return bits;
    }

    private static void NotifyOnce(string localized)
    {
        chatNoticeShownThisMatch = true;
        Svc.Chat.Print("[Saucy] " + localized);
    }
}

/// <summary>
/// <see cref="TriadManualDragYield"/> 的純狀態機（不碰遊戲、不寫 log），拆出來是為了離線探針能直接驅動。
/// 契約：回傳 <see cref="Outcome.Pass"/>／<see cref="Outcome.ResumedUnchanged"/>／<see cref="Outcome.TurnPassTimedOut"/> 才准出牌，其餘一律不准。
/// </summary>
internal sealed class DragYieldGate
{
    internal enum Outcome { Pass, Hold, DragStarted, UserPlayed, ResumedUnchanged, TurnPassTimedOut }

    private enum Phase { Idle, Dragging, Settling, WaitTurnPass }

    // 放開後到「確定沒出牌」的等待，涵蓋使用者出牌後伺服器回應換回合的延遲。
    internal const long SettleMs = 1500;
    // 出了牌卻一直沒換回合（伺服器拒收之類）就不再等；不會因此重送，要重算出新步才會出牌。
    internal const long WaitTurnPassMaxMs = 15000;

    private Phase phase;
    private int occupancyBeforeDrag = -1;
    private long phaseSinceMs;

    internal void Reset()
    {
        phase = Phase.Idle;
        occupancyBeforeDrag = -1;
    }

    internal Outcome Step(bool dragging, int occupancy, bool blueCanAct, long nowMs)
    {
        if (dragging)
        {
            if (phase == Phase.Dragging)
            {
                return Outcome.Hold;
            }

            phase = Phase.Dragging;
            phaseSinceMs = nowMs;
            return Outcome.DragStarted;
        }

        var outcome = Outcome.Pass;
        switch (phase)
        {
            case Phase.Dragging:
                phase = Phase.Settling;
                phaseSinceMs = nowMs;
                return Outcome.Hold;

            case Phase.Settling:
                if (occupancyBeforeDrag >= 0 && occupancy != occupancyBeforeDrag)
                {
                    phase = Phase.WaitTurnPass;
                    phaseSinceMs = nowMs;
                    return Outcome.UserPlayed;
                }

                if (nowMs - phaseSinceMs < SettleMs)
                {
                    return Outcome.Hold;
                }

                outcome = Outcome.ResumedUnchanged;
                break;

            case Phase.WaitTurnPass:
                if (blueCanAct && nowMs - phaseSinceMs < WaitTurnPassMaxMs)
                {
                    return Outcome.Hold;
                }

                outcome = blueCanAct ? Outcome.TurnPassTimedOut : Outcome.Pass;
                break;
        }

        phase = Phase.Idle;
        occupancyBeforeDrag = occupancy;
        return outcome;
    }
}
