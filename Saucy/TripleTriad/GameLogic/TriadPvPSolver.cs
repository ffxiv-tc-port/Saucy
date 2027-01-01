using System;
using System.Collections.Generic;
using System.Linq;
namespace Saucy.TripleTriad.GameLogic;

/// <summary>交給背景的盤面：全部是複本或建好就不再改的物件，以「自己＝藍方」表示。</summary>
internal sealed class TriadPvPSolveRequest
{
    public required TriadGameSimulationState State { get; init; }
    public required TriadGameSimulation Simulation { get; init; }

    /// <summary>對手還可能拿著的牌（選拔候選的每種組合，合計最多 15 張）；空的＝直接用 <see cref="State"/> 裡的對手牌。</summary>
    public IReadOnlyList<TriadDeckInstanceManual> Scenarios { get; init; } = [];

    /// <summary>對手落點只考慮這些牌（<see cref="TriadDeckInstanceScreen"/> 的索引位元）：純粹猜的牌不拿來說「對手會出這張」。</summary>
    public int ReplyCardMask { get; init; }
}

internal sealed record TriadPvPReply(int CardIdx, TriadCard Card, int BoardIdx);

internal sealed record TriadPvPSolveResult(int CardIdx, int BoardIdx, float WinChance, bool ReplyDone, TriadPvPReply? Reply)
{
    public bool HasMove => CardIdx >= 0 && BoardIdx >= 0;
}

/// <summary>PvP 出牌提示的求解。只在背景工作裡呼叫、同時只有一件在用；只碰 <see cref="TriadPvPSolveRequest"/> 與自己的求解器。</summary>
internal sealed class TriadPvPSolver
{
    private const int SingleRollouts = 2000;
    private const int ScenarioRollouts = 300;
    private const int ReplyRollouts = 200;
    private const int BoardSize = TriadGameSimulationState.boardSizeSq;

    private RolloutAgent? agent;
    private TriadGameSolver? solver;

    public void Solve(TriadPvPSolveRequest request, Func<bool> isStale, Action<TriadPvPSolveResult> publish)
    {
        if (agent == null || solver == null)
        {
            agent = new();
            solver = new(agent);
        }

        agent.IsStale = isStale;
        solver.simulation = request.Simulation;

        var (cardIdx, boardIdx, winChance) = FindMove(request, isStale);
        if (isStale())
        {
            return;
        }

        // 遊戲指定了要出的牌（秩序／混亂）時只接受那一張。
        if (cardIdx >= 0 && request.State.forcedCardIdx >= 0)
        {
            cardIdx = request.State.forcedCardIdx;
        }

        var move = new TriadPvPSolveResult(cardIdx, boardIdx, winChance, false, null);
        publish(move);
        var reply = move.HasMove ? FindBestReply(request, cardIdx, boardIdx, isStale) : null;
        publish(move with { ReplyDone = true, Reply = reply });
    }

    private (int CardIdx, int BoardIdx, float WinChance) FindMove(TriadPvPSolveRequest request, Func<bool> isStale)
    {
        if (request.Scenarios.Count > 0)
        {
            agent!.Rollouts = ScenarioRollouts;
            var scores = new float[TriadDeckInstance.maxAvailableCards * BoardSize];
            var winChance = 0f;
            foreach (var opponentDeck in request.Scenarios)
            {
                if (isStale())
                {
                    return (-1, -1, 0);
                }

                // 複製建構子會帶著 forcedCardIdx：每個情境都受同一張指定牌限制。
                var state = new TriadGameSimulationState(request.State) { deckRed = opponentDeck.CreateCopy() };
                if (solver!.FindNextMove(state, out var card, out var board, out var result))
                {
                    scores[(card * BoardSize) + board] += result.score;
                    winChance += result.winChance;
                }
            }

            var best = -1;
            for (var idx = 0; idx < scores.Length; idx++)
            {
                if (scores[idx] > (best < 0 ? 0 : scores[best]))
                {
                    best = idx;
                }
            }

            if (best >= 0)
            {
                return (best / BoardSize, best % BoardSize, winChance / request.Scenarios.Count);
            }
        }

        agent!.Rollouts = SingleRollouts;
        return solver!.FindNextMove(request.State, out var cardIdx, out var boardIdx, out var single)
            ? (cardIdx, boardIdx, single.winChance)
            : (-1, -1, 0);
    }

    // 先放下建議的那張，再逐一試對手的每個回應，取「自己之後最好也只剩最差結果」的那一個。
    private TriadPvPReply? FindBestReply(TriadPvPSolveRequest request, int cardIdx, int boardIdx, Func<bool> isStale)
    {
        agent!.Rollouts = ReplyRollouts;
        var simulation = request.Simulation;

        // forcedCardIdx 是自己這一手的指定牌：輪到對手、以及之後自己的下一手都不受它限制。
        var afterMove = new TriadGameSimulationState(request.State);
        var replyCards = request.ReplyCardMask;
        if (request.Scenarios.Count > 0)
        {
            afterMove.deckRed = MergeScenarios(request.Scenarios);
            replyCards = afterMove.deckRed.availableCardMask;
        }

        simulation.PlaceCard(afterMove, cardIdx, afterMove.deckBlue, ETriadCardOwner.Blue, boardIdx);
        afterMove.forcedCardIdx = -1;
        if (afterMove.state != ETriadGameState.InProgressRed)
        {
            return null;
        }

        solver!.FindAvailableActions(afterMove, out var boardMask, out var cardMask);
        cardMask &= replyCards;
        TriadPvPReply? best = null;
        var bestForMe = SolverResult.Zero;
        for (var card = 0; card < TriadDeckInstance.maxAvailableCards; card++)
        {
            if ((cardMask & (1 << card)) == 0 || afterMove.deckRed.GetCard(card) is not { } cardOb)
            {
                continue;
            }

            for (var board = 0; board < BoardSize; board++)
            {
                if ((boardMask & (1 << board)) == 0)
                {
                    continue;
                }

                if (isStale())
                {
                    return null;
                }

                var state = new TriadGameSimulationState(afterMove);
                simulation.PlaceCard(state, card, state.deckRed, ETriadCardOwner.Red, board);
                solver.FindNextMove(state, out _, out _, out var mine);
                if (best == null || bestForMe.IsBetterThan(mine))
                {
                    best = new(card, cardOb, board);
                    bestForMe = mine;
                }
            }
        }

        return best;
    }

    // 還分不出是哪一副時，對手的回應從所有可能的牌裡找；每副都有的是確定牌，其餘當未知池。
    private static TriadDeckInstanceManual MergeScenarios(IReadOnlyList<TriadDeckInstanceManual> scenarios)
    {
        var all = scenarios.SelectMany(scenario => scenario.deck.knownCards).Distinct().ToList();
        var certain = all.Where(card => scenarios.All(scenario => scenario.deck.knownCards.Contains(card))).ToList();
        return new(new TriadDeck(certain, [.. all.Except(certain)]));
    }

    /// <summary>
    /// 和即時求解同一套搜尋與亂數種子，只把隨機對局改成在這條執行緒上依序跑：
    /// 原本那段會查棋盤視窗來決定執行緒數，背景執行緒不該碰遊戲視窗。
    /// </summary>
    private sealed class RolloutAgent : TriadGameAgentCarloTheExplorer
    {
        private readonly TriadGameAgentRandom player = new(null, 0);
        private readonly TriadRecycledSimulationState game = new();

        public int Rollouts { get; set; } = SingleRollouts;
        public Func<bool> IsStale { get; set; } = static () => false;

        protected override SolverResult FindWinningProbability(TriadGameSolver solver, TriadGameSimulationState gameState)
        {
            if (IsStale())
            {
                return SolverResult.Zero;
            }

            var worker = solver.CreateWorkerCopy();
            var wins = 0;
            var draws = 0;
            for (var idx = 0; idx < Rollouts; idx++)
            {
                game.CopyFrom(gameState);
                player.Initialize(worker, sessionSeed + idx);
                worker.RunSimulation(game, player, player);
                wins += game.state == ETriadGameState.BlueWins ? 1 : 0;
                draws += game.state == ETriadGameState.BlueDraw ? 1 : 0;
            }

            return new(1.0f * wins / Rollouts, 1.0f * draws / Rollouts, 1);
        }
    }
}
