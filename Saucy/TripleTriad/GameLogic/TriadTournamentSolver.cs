using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Saucy.TripleTriad.GameLogic;

/// <param name="Options">每一組建議選第幾個（從 0 起）。</param>
internal sealed record TriadTournamentPick(int[] Options, float WinChance);

/// <summary>
/// 大賽選牌：自己與對手都從同樣幾組候選各選一個，把每種卡組對上每種卡組各打一批隨機對局，取平均最好的。
/// 在背景執行緒跑，只碰傳進來的複本。
/// </summary>
internal static class TriadTournamentSolver
{
    private const int GamesPerPair = 200;

    public static TriadTournamentPick? Solve(IReadOnlyList<IReadOnlyList<IReadOnlyList<TriadCard>>> groups, TriadGameSimulation simulation,
        Func<bool> isStale)
    {
        var picks = Combine(groups);
        var decks = picks.Select(pick => new TriadDeck(pick.SelectMany((option, group) => groups[group][option]))).ToList();
        var solver = new TriadGameSolver(new TriadGameAgentRandom(null, 0)) { simulation = simulation };
        var random = new TriadSeededRandom();
        var game = new TriadRecycledSimulationState();
        TriadTournamentPick? best = null;
        var bestScore = -1;
        for (var mine = 0; mine < decks.Count; mine++)
        {
            var wins = 0;
            var draws = 0;
            foreach (var opponent in decks)
            {
                if (isStale())
                {
                    return null;
                }

                for (var idx = 0; idx < GamesPerPair; idx++)
                {
                    // 每種卡組用同一串亂數比較；先後手各半。
                    random.Reseed(idx);
                    var state = solver.RestartSimulation(game, decks[mine], opponent,
                        idx % 2 == 0 ? ETriadGameState.InProgressBlue : ETriadGameState.InProgressRed);
                    PlayRandomly(solver, state, random);
                    wins += state.state == ETriadGameState.BlueWins ? 1 : 0;
                    draws += state.state == ETriadGameState.BlueDraw ? 1 : 0;
                }
            }

            var score = (wins * 2) + draws;
            if (score > bestScore)
            {
                bestScore = score;
                best = new(picks[mine], 1f * wins / (decks.Count * GamesPerPair));
            }
        }

        return best;
    }

    /// <summary>每一組各選一個的所有組合（每項是各組選第幾個）。</summary>
    public static List<int[]> Combine<T>(IReadOnlyList<IReadOnlyList<T>> groups) =>
        groups.Aggregate(new List<int[]> { Array.Empty<int>() },
            (picks, group) => [.. picks.SelectMany(pick => Enumerable.Range(0, group.Count).Select(option => (int[])[.. pick, option]))]);

    // 共用的亂數代理挑牌不看規則限制（秩序／混亂），也偏向前面的牌；這裡從可出的牌裡平均挑。
    private static void PlayRandomly(TriadGameSolver solver, TriadGameSimulationState state, TriadSeededRandom random)
    {
        while (state.state is ETriadGameState.InProgressBlue or ETriadGameState.InProgressRed)
        {
            solver.FindAvailableActions(state, out var boardMask, out var cardMask);
            if (boardMask == 0 || cardMask == 0)
            {
                return;
            }

            var card = TriadGameAgentRandom.PickRandomBitFromMask(cardMask, random.Next(BitOperations.PopCount((uint)cardMask)));
            var board = TriadGameAgentRandom.PickRandomBitFromMask(boardMask, random.Next(BitOperations.PopCount((uint)boardMask)));
            var isBlue = state.state == ETriadGameState.InProgressBlue;
            solver.simulation.PlaceCard(state, card, isBlue ? state.deckBlue : state.deckRed,
                isBlue ? ETriadCardOwner.Blue : ETriadCardOwner.Red, board);
        }
    }
}
