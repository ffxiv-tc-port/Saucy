using System;
using System.Collections.Generic;
namespace Saucy.FinerMiner;

/// <summary>
/// 礦脈探索的落點解題器：純運算，不碰遊戲。目標是 0～100 的一個整數位置，每挖一次回 0～3 級手感。
/// 手感分級取自台服 GoldSaucerArcadeMachine 表礦脈列（距離 0..1／2..7／8..14／其餘），每級耐久傷害 0／1／4／10、耐久 10（同表推定）。
/// 候選＝和所有觀測矛盾最少的位置集合（分級或傷害推錯時也不會變成空集合）。
/// 選點：剩 1～2 次時精確算「這條礦脈挖得完」的機率取最大；否則選讓剩餘候選期望最少的點（會挖完的結果算 0）。
/// </summary>
internal sealed class OreSolver
{
    internal const int MinPosition = 0;
    internal const int MaxPosition = 100;
    internal const int FullDurability = 10;

    private static readonly int[] DamageByResult = [0, 1, 4, 10];

    private readonly List<(int Position, int Result)> observations = [];

    internal int ObservedCount => observations.Count;

    internal static int ResultFor(int distance) => distance <= 1 ? 3 : distance <= 7 ? 2 : distance <= 14 ? 1 : 0;

    internal static int DamageOf(int result) => DamageByResult[Math.Clamp(result, 0, 3)];

    internal void Reset() => observations.Clear();

    internal void Record(int position, int result)
    {
        if (position is >= MinPosition and <= MaxPosition && result is >= 0 and <= 3)
        {
            observations.Add((position, result));
        }
    }

    internal List<int> Candidates()
    {
        var best = int.MaxValue;
        var list = new List<int>();
        for (var target = MinPosition; target <= MaxPosition; target++)
        {
            var mismatches = 0;
            foreach (var (position, result) in observations)
            {
                if (ResultFor(Math.Abs(position - target)) != result)
                {
                    mismatches++;
                }
            }

            if (mismatches < best)
            {
                best = mismatches;
                list.Clear();
            }

            if (mismatches == best)
            {
                list.Add(target);
            }
        }

        return list;
    }

    /// <param name="durability">礦脈剩餘耐久（伺服器回報或畫面量表；不知道就傳 <see cref="FullDurability"/>）。</param>
    /// <param name="swingsLeft">這條礦脈還能挖幾次（含這一次）。</param>
    internal int Next(int durability, int swingsLeft)
    {
        var hp = durability is > 0 and <= FullDurability ? durability : FullDurability;
        var candidates = Candidates();
        var median = candidates[candidates.Count / 2];
        return swingsLeft <= 2
            ? BestByBreakChance(candidates, hp, Math.Max(1, swingsLeft), median)
            : BestBySplit(candidates, hp, median);
    }

    private static int BestBySplit(List<int> candidates, int hp, int median)
    {
        var bestGuess = median;
        var bestCost = double.MaxValue;
        var bestBreaks = -1;
        var counts = new int[4];
        for (var guess = MinPosition; guess <= MaxPosition; guess++)
        {
            Array.Clear(counts);
            foreach (var target in candidates)
            {
                counts[ResultFor(Math.Abs(guess - target))]++;
            }

            var cost = 0.0;
            var breaks = 0;
            for (var result = 0; result < 4; result++)
            {
                if (DamageByResult[result] >= hp)
                {
                    breaks += counts[result];
                }
                else
                {
                    cost += (double)counts[result] * counts[result];
                }
            }

            if (cost < bestCost || (cost == bestCost && (breaks > bestBreaks ||
                (breaks == bestBreaks && Math.Abs(guess - median) < Math.Abs(bestGuess - median)))))
            {
                bestGuess = guess;
                bestCost = cost;
                bestBreaks = breaks;
            }
        }

        return bestGuess;
    }

    private static int BestByBreakChance(List<int> candidates, int hp, int swingsLeft, int median)
    {
        var bestGuess = median;
        var bestValue = -1.0;
        for (var guess = MinPosition; guess <= MaxPosition; guess++)
        {
            var value = BreakValue(candidates, guess, hp, swingsLeft);
            if (value > bestValue || (value == bestValue && Math.Abs(guess - median) < Math.Abs(bestGuess - median)))
            {
                bestGuess = guess;
                bestValue = value;
            }
        }

        return bestGuess;
    }

    /// <summary>挖 <paramref name="guess"/> 之後、之後都挑最好的點時，能挖完的候選個數（期望值×候選數）。</summary>
    private static double BreakValue(List<int> candidates, int guess, int hp, int swingsLeft)
    {
        var groups = new List<int>?[4];
        foreach (var target in candidates)
        {
            var result = ResultFor(Math.Abs(guess - target));
            (groups[result] ??= []).Add(target);
        }

        var value = 0.0;
        for (var result = 0; result < 4; result++)
        {
            var group = groups[result];
            if (group == null)
            {
                continue;
            }

            if (DamageByResult[result] >= hp)
            {
                value += group.Count;
            }
            else if (swingsLeft > 1)
            {
                value += BestBreakCount(group, hp - DamageByResult[result]);
            }
        }

        return value;
    }

    /// <summary>只剩一次時，挑最好的點能挖完幾個候選。</summary>
    private static int BestBreakCount(List<int> candidates, int hp)
    {
        var best = 0;
        for (var guess = MinPosition; guess <= MaxPosition; guess++)
        {
            var count = 0;
            foreach (var target in candidates)
            {
                if (DamageByResult[ResultFor(Math.Abs(guess - target))] >= hp)
                {
                    count++;
                }
            }

            best = Math.Max(best, count);
        }

        return best;
    }
}
