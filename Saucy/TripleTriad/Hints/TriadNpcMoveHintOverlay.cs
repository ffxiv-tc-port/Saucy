using System;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 對手已證明是 NPC 的牌局，把 Saucy 自己算好的下一步（<c>TriadRun.move*</c>，自動出牌關著也會算）畫在棋盤上。
/// 只讀那幾個欄位、不呼叫 <c>TriadRun</c> 的方法，也不按任何遊戲視窗；判定不是 NPC（玩家或判斷不出）就不畫，
/// 那種牌局歸 <see cref="TriadPvPHintOverlay"/>。
/// </summary>
internal static class TriadNpcMoveHintOverlay
{
    private static readonly Vector4 HintColor = new(0.35f, 0.9f, 0.45f, 1f);

    private static bool opponentIsNpc;
    private static bool tickFailureLogged;
    private static bool drawFailureLogged;

    /// <summary>每幀在棋盤讀取器更新後呼叫：記下這一幀閘門是否判定為 NPC。</summary>
    public static void Tick()
    {
        try
        {
            opponentIsNpc = C.TriadMoveHint &&
                            TriadUiState.IsBoardVisible() &&
                            TriadOpponentGate.ObserveBoard() == TriadOpponentVerdict.Npc;
        }
        catch (Exception ex)
        {
            opponentIsNpc = false;
            if (!tickFailureLogged)
            {
                tickFailureLogged = true;
                Svc.Log.Warning(ex, "[TriadNpcMoveHintOverlay] NPC 判定失敗，這次載入不再記錄");
            }
        }
    }

    public static unsafe void Draw()
    {
        try
        {
            if (!C.TriadMoveHint || !opponentIsNpc || !TriadRun.hasMove)
            {
                return;
            }

            var cardIdx = TriadRun.moveCardIdx;
            var boardIdx = TriadRun.moveBoardIdx;
            if (cardIdx is < 0 or > 4 || boardIdx is < 0 or > 8 || !TriadLocalClientStructs.TryGetBoard(out var addon))
            {
                return;
            }

            TriadHintDraw.DrawMove(addon, cardIdx, boardIdx, HintColor);
        }
        catch (Exception ex)
        {
            if (!drawFailureLogged)
            {
                drawFailureLogged = true;
                Svc.Log.Warning(ex, "[TriadNpcMoveHintOverlay] NPC 出牌提示繪製失敗，這次載入不再記錄");
            }
        }
    }
}
