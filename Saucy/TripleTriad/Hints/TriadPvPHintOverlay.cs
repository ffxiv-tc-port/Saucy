using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 對玩家（或判斷不出對手）的牌局只畫出牌提示：用自己的盤面記憶與背景求解器，刻意不碰 <c>TriadRun</c> 的出牌狀態，
/// 也不呼叫任何會按遊戲視窗的方法——自動落子只認 <see cref="TriadOpponentGate"/> 放行的 NPC 牌局。
/// 開關關閉、或對手已證明是 NPC 時什麼都不做。對手未公開的牌是手填或猜的，提示可能不準。
/// </summary>
internal static partial class TriadPvPHintOverlay
{
    private enum HintPhase
    {
        Inactive,
        WaitingForTurn,
        UnreadableCard,
        Solving,
        Solved,
        Failed
    }

    private static readonly Vector4 MoveColor = new(1f, 0.85f, 0.2f, 1f);
    private static readonly Vector4 ReplyColor = new(1f, 0.45f, 0.4f, 0.55f);

    private static readonly TriadHintWorker<TriadPvPSolveResult> Worker = new();
    private static readonly TriadPvPSolver Solver = new();

    private static TriadGameScreenMemory? memory;
    private static TriadNpc? opponent;
    private static int manualCardCount;
    private static List<TriadCard>? ownDeck;
    private static List<List<TriadCard>> draftDecks = [];
    private static int draftDecksLeft;
    private static UIStateTriadGame? lastState;
    private static HintPhase phase;
    private static TriadSeat seat;
    private static bool? manualSeatIsRed;
    private static TriadPvPSolveResult? result;
    private static TriadCard? moveCard;
    private static (TriadSeat Seat, int ManualCards, int DraftDecks)? loggedSetup;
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
                SetPhase(HintPhase.Inactive);
                lastState = null;
                return;
            }

            TakeResult();
            var state = uiReaderGame.currentState;
            if (state != null && !ReferenceEquals(state, lastState))
            {
                lastState = state;
                OnBoardChanged(state);
            }
        }
        catch (Exception ex)
        {
            SetPhase(HintPhase.Failed);
            LogFailure(ex);
        }
    }

    /// <summary>棋盤關閉、開關關閉或插件卸載：進行中的求解作廢，這一局的記憶（含手動對調）全部丟掉。</summary>
    public static void Reset()
    {
        SetPhase(HintPhase.Inactive);
        ForgetOpponent();
        ownDeck = null;
        seat = default;
        manualSeatIsRed = null;
        loggedSetup = null;
    }

    /// <summary>手填的對手牌組改了：下一幀用新的牌組重算這個盤面。</summary>
    public static void ForgetOpponent()
    {
        memory = null;
        opponent = null;
        lastState = null;
    }

    private static void SwapSeat()
    {
        manualSeatIsRed = !seat.IsRed;
        ForgetOpponent();
    }

    private static void SetPhase(HintPhase next)
    {
        phase = next;
        result = null;
        moveCard = null;
        Worker.Invalidate();
    }

    private static void TakeResult()
    {
        if (!Worker.TryTake(out var solved, out var failure))
        {
            return;
        }

        if (failure != null)
        {
            SetPhase(HintPhase.Failed);
            LogFailure(failure);
            return;
        }

        result = solved;
        phase = HintPhase.Solved;
        moveCard = solved is { HasMove: true } ? memory?.deckBlue.GetCard(solved.CardIdx) : null;
    }

    private static void OnBoardChanged(UIStateTriadGame state)
    {
        var newSeat = TriadSeat.Resolve(state, Svc.Objects.LocalPlayer?.Name.TextValue, manualSeatIsRed, seat);
        if (newSeat.IsRed != seat.IsRed)
        {
            memory = null;
            opponent = null;
            ownDeck = null;
        }

        seat = newSeat;
        var ownView = seat.ToOwnView(state);
        if (!TriadTurnState.CanBlueAct(ownView.move, ownView.isPlayerTurn) ||
            (TriadTurnState.IsBoardPickPhase(ownView.move) && ownView.turnBannerVisible))
        {
            SetPhase(HintPhase.WaitingForTurn);
            return;
        }

        var parseCtx = new GameUIParser();
        var screen = ownView.ToTriadScreenState(parseCtx);
        if (parseCtx.HasErrors || HasUnreadableCard(ownView, screen))
        {
            SetPhase(HintPhase.UnreadableCard);
            return;
        }

        memory ??= new();
        if (opponent == null)
        {
            // 第一次輪到自己時手上還是完整的五張，用來認出這一局是不是剛讀到的大賽候選。
            ownDeck ??= [.. screen.blueDeck.Where(card => card != null)];
            draftDecks = TriadTournamentDecks.DecksForMatch(ownDeck);
            var manualCards = draftDecks.Count > 0 ? [] : TriadPvPOpponentDeck.ManualCards();
            manualCardCount = manualCards.Count;
            opponent = TriadPvPOpponentDeck.Create(manualCards,
                screen.blueDeck.Concat(screen.redDeck).Concat(screen.board).Where(card => card != null));
        }

        // 盤面沒變但提示被清掉過（例如回合橫幅又閃了一次）時要重算，不能只看記憶有沒有差異。
        if (memory.OnNewScan(screen, opponent) == TriadGameScreenMemory.EUpdateFlags.None &&
            phase is HintPhase.Solving or HintPhase.Solved)
        {
            return;
        }

        var remaining = DraftDecksLeft(screen);
        draftDecksLeft = remaining.Count;
        LogSetup(state);
        var simulation = new TriadGameSimulation();
        simulation.DeepCopyModifiersFrom(memory.gameSolver.simulation);
        var request = new TriadPvPSolveRequest
        {
            State = new(memory.gameState),
            Simulation = simulation,
            Scenarios = [.. remaining.Select(cards => new TriadDeckInstanceManual(new TriadDeck(cards)))],
            ReplyCardMask = (1 << (memory.deckRed.cards.Length + opponent.Deck.knownCards.Count)) - 1
        };
        SetPhase(HintPhase.Solving);
        Worker.Submit(job => Solver.Solve(request, () => job.IsStale, job.Publish));
    }

    // 對手的手牌全部公開時就照畫面算，不需要猜卡組。
    private static List<List<TriadCard>> DraftDecksLeft(TriadBoardScanner.GameState screen)
    {
        var hidden = TriadCardDB.Get().hiddenCard;
        if (draftDecks.Count == 0 || !screen.redDeck.Contains(hidden))
        {
            return [];
        }

        var played = TriadTournamentDecks.PlayedByOpponent(screen.board.Where(card => card != null), ownDeck!, screen.blueDeck.Where(card => card != null));
        return TriadTournamentDecks.Remaining(draftDecks, played, [.. screen.redDeck.Where(card => card != null && card != hidden)]);
    }

    // 認不出的卡會被解析成「沒有牌」，拿去算會得到看似正常的錯誤提示。
    private static bool HasUnreadableCard(UIStateTriadGame state, TriadBoardScanner.GameState screen)
    {
        return Missing(state.blueDeck, screen.blueDeck) || Missing(state.redDeck, screen.redDeck) || Missing(state.board, screen.board);

        static bool Missing(UIStateTriadCard[] read, TriadCard[] parsed) =>
            read.Where((card, idx) => card.isPresent && parsed[idx] == null).Any();
    }

    private static void LogSetup(UIStateTriadGame state)
    {
        var setup = (seat, manualCardCount, draftDecks.Count);
        if (loggedSetup == setup)
        {
            return;
        }

        loggedSetup = setup;
        Svc.Log.Information($"[TriadPvPHintOverlay] 座位={(seat.IsRed ? "紅" : "藍")} 依據={seat.Basis} 手填對手牌={manualCardCount} 大賽候選={draftDecks.Count} " +
                            $"move={state.move} isPlayerTurn={state.isPlayerTurn} PvP鈕={state.isPvP} 規則=[{string.Join(",", state.rules)}]");
    }

    private static void LogFailure(Exception ex)
    {
        if (!tickFailureLogged)
        {
            tickFailureLogged = true;
            Svc.Log.Warning(ex, "[TriadPvPHintOverlay] 出牌提示計算失敗，這次載入不再記錄");
        }
    }

    public static unsafe void Draw()
    {
        try
        {
            if (!C.TriadPvPMoveHint || phase == HintPhase.Inactive || !TriadLocalClientStructs.TryGetBoard(out var addon))
            {
                return;
            }

            if (result is { CardIdx: >= 0 and <= 4, BoardIdx: >= 0 and <= 8 } move)
            {
                if (move.Reply is { } reply)
                {
                    TriadHintDraw.DrawReply(addon, !seat.IsRed, reply.CardIdx, reply.BoardIdx, ReplyColor);
                }

                TriadHintDraw.DrawMove(addon, move.CardIdx, move.BoardIdx, MoveColor, seat.IsRed);
            }

            DrawPanel(&addon->AtkUnitBase);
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
}
