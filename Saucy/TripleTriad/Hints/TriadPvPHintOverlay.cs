using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 對玩家（或判斷不出對手）的牌局只畫出牌提示：用自己的盤面記憶與解算器，刻意不碰 <c>TriadRun</c> 的出牌狀態，
/// 也不呼叫任何會按遊戲視窗的方法——自動落子只認 <see cref="TriadOpponentGate"/> 放行的 NPC 牌局。
/// 開關關閉、或對手已證明是 NPC 時什麼都不做。對手未公開的牌用一組隨機的強卡池代替，提示可能不準。
/// </summary>
internal static class TriadPvPHintOverlay
{
    private const int UnknownPoolSize = 10;
    private const float StrengthBias = 1.5f;

    private static TriadGameScreenMemory? memory;
    private static TriadNpc? opponent;
    private static UIStateTriadGame? lastState;
    private static int hintCardIdx = -1;
    private static int hintBoardIdx = -1;
    private static bool tickFailureLogged;
    private static bool drawFailureLogged;

    public static void Tick()
    {
        try
        {
            if (!C.TriadPvPMoveHint || !TriadUiState.IsBoardVisible())
            {
                Reset();
                return;
            }

            if (TriadOpponentGate.ObserveBoard() == TriadOpponentVerdict.Npc)
            {
                ClearHint();
                return;
            }

            var state = uiReaderGame.currentState;
            if (state == null || ReferenceEquals(state, lastState))
            {
                return;
            }

            lastState = state;
            if (!TriadTurnState.CanBlueAct(state.move, state.isPlayerTurn) ||
                (TriadTurnState.IsBoardPickPhase(state.move) && state.turnBannerVisible))
            {
                ClearHint();
                return;
            }

            var parseCtx = new GameUIParser();
            var screen = state.ToTriadScreenState(parseCtx);
            if (parseCtx.HasErrors)
            {
                ClearHint();
                return;
            }

            memory ??= new TriadGameScreenMemory();
            opponent ??= CreateOpponent(state, parseCtx);
            if (memory.OnNewScan(screen, opponent) == TriadGameScreenMemory.EUpdateFlags.None)
            {
                return;
            }

            if (memory.deckBlue == null || memory.gameState == null || memory.gameSolver == null)
            {
                ClearHint();
                return;
            }

            memory.gameSolver.FindNextMove(memory.gameState, out var cardIdx, out var boardIdx, out _);
            var forced = memory.gameState.forcedCardIdx;
            hintCardIdx = forced >= 0 ? forced : cardIdx;
            hintBoardIdx = cardIdx < 0 ? -1 : boardIdx;
        }
        catch (Exception ex)
        {
            ClearHint();
            if (!tickFailureLogged)
            {
                tickFailureLogged = true;
                Svc.Log.Warning(ex, "[TriadPvPHintOverlay] 出牌提示計算失敗，這次載入不再記錄");
            }
        }
    }

    public static unsafe void Draw()
    {
        try
        {
            if (!C.TriadPvPMoveHint || hintCardIdx is < 0 or > 4 || hintBoardIdx is < 0 or > 8 ||
                !TriadLocalClientStructs.TryGetBoard(out var addon))
            {
                return;
            }

            var cardNode = OwnerNode(addon->BlueDeck[hintCardIdx].CardDropControl);
            var slotNode = OwnerNode(addon->Board[hintBoardIdx].CardDropControl);
            if (cardNode == null || slotNode == null)
            {
                return;
            }

            var origin = ImGuiHelpers.MainViewport.Pos;
            var (cardPos, cardSize) = GUINodeUtils.GetNodePosAndSize(cardNode);
            var (slotPos, slotSize) = GUINodeUtils.GetNodePosAndSize(slotNode);
            var thickness = 3f * ImGui.GetFontSize() / 16;
            var color = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.2f, 1f));
            var drawList = ImGui.GetForegroundDrawList();
            drawList.AddRect(origin + cardPos, origin + cardPos + cardSize, color, 4f, ImDrawFlags.None, thickness);
            drawList.AddRect(origin + slotPos, origin + slotPos + slotSize, color, 4f, ImDrawFlags.None, thickness);
            drawList.AddLine(origin + cardPos + (cardSize / 2), origin + slotPos + (slotSize / 2), color, thickness);
            drawList.AddCircleFilled(origin + slotPos + (slotSize / 2), thickness * 2.5f, color);
        }
        catch (Exception ex)
        {
            if (!drawFailureLogged)
            {
                drawFailureLogged = true;
                Svc.Log.Warning(ex, "[TriadPvPHintOverlay] 出牌提示繪製失敗，這次載入不再記錄");
            }
        }
    }

    private static unsafe FFXIVClientStructs.FFXIV.Component.GUI.AtkResNode* OwnerNode(
        FFXIVClientStructs.FFXIV.Component.GUI.AtkComponentBase* component) =>
        component == null || component->OwnerNode == null ? null : &component->OwnerNode->AtkResNode;

    private static void ClearHint()
    {
        hintCardIdx = -1;
        hintBoardIdx = -1;
    }

    private static void Reset()
    {
        ClearHint();
        memory = null;
        opponent = null;
        lastState = null;
    }

    // 卡池規則照上游 Saucy 的通用對手：一張 5 星、一張 4 星，其餘 3 星以下，依卡片強度加權抽，避開盤面上看得到的牌。
    private static TriadNpc CreateOpponent(UIStateTriadGame state, GameUIParser parseCtx)
    {
        var excluded = new HashSet<int>();
        foreach (var card in state.blueDeck.Concat(state.redDeck).Concat(state.board))
        {
            if (card?.ToTriadCard(parseCtx) is { } parsed)
            {
                excluded.Add(parsed.Id);
            }
        }

        var candidates = TriadCardDB.Get().cards
            .Where(card => card != null && card.IsValid() && card.Id > 0 && !excluded.Contains(card.Id))
            .Cast<TriadCard>()
            .ToList();
        var random = new Random();
        var pool = new List<TriadCard>(UnknownPoolSize);
        pool.AddRange(PickWeighted(candidates.Where(card => card.Rarity == ETriadCardRarity.Legendary), 1, random));
        pool.AddRange(PickWeighted(candidates.Where(card => card.Rarity == ETriadCardRarity.Epic), 1, random));
        pool.AddRange(PickWeighted(candidates.Where(card => card.Rarity <= ETriadCardRarity.Rare), UnknownPoolSize - pool.Count, random));
        return new TriadNpc(-1, [], [], [.. pool.Select(card => card.Id)]) { Name = "PvP" };
    }

    private static List<TriadCard> PickWeighted(IEnumerable<TriadCard> source, int count, Random random)
    {
        var remaining = source.Select(card => (card, weight: Math.Pow(Math.Max(card.OptimizerScore, 0.001f), StrengthBias))).ToList();
        var picked = new List<TriadCard>(count);
        while (picked.Count < count && remaining.Count > 0)
        {
            var roll = random.NextDouble() * remaining.Sum(entry => entry.weight);
            var index = 0;
            for (; index < remaining.Count - 1; index++)
            {
                roll -= remaining[index].weight;
                if (roll <= 0)
                {
                    break;
                }
            }

            picked.Add(remaining[index].card);
            remaining.RemoveAt(index);
        }

        return picked;
    }
}
