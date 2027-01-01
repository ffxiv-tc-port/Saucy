using System;
using System.Collections.Generic;
using System.Linq;
namespace Saucy.TripleTriad.Hints;

/// <summary>對玩家牌局的對手牌組假設：手填的牌當成確定會出的牌，不足五張用一組隨機的強卡池補。</summary>
internal static class TriadPvPOpponentDeck
{
    public const int MaxKnownCards = 5;

    // 求解器一副牌最多 15 張：畫面 5 格 ＋ 手填與卡池合計 10 張。
    private const int MaxModeledCards = 10;
    private const float StrengthBias = 1.5f;

    public static List<TriadCard> ManualCards() =>
        [.. C.TriadPvpOpponentCardIds.Distinct().Select(id => TriadCardDB.Get().FindById(id)).OfType<TriadCard>()
            .Where(card => card.IsValid()).Take(MaxKnownCards)];

    /// <summary>卡池規則照上游 Saucy 的通用對手：一張 5 星、一張 4 星，其餘 3 星以下，依卡片強度加權抽，避開看得到的牌。</summary>
    public static TriadNpc Create(IReadOnlyCollection<TriadCard> known, IEnumerable<TriadCard> visible)
    {
        var pool = new List<TriadCard>();
        if (known.Count < MaxKnownCards)
        {
            var excluded = visible.Concat(known).Select(card => card.Id).ToHashSet();
            var candidates = TriadCardDB.Get().cards.OfType<TriadCard>()
                .Where(card => card.IsValid() && card.Id > 0 && !excluded.Contains(card.Id))
                .ToList();
            var random = new Random();
            pool.AddRange(PickWeighted(candidates.Where(card => card.Rarity == ETriadCardRarity.Legendary), 1, random));
            pool.AddRange(PickWeighted(candidates.Where(card => card.Rarity == ETriadCardRarity.Epic), 1, random));
            pool.AddRange(PickWeighted(candidates.Where(card => card.Rarity <= ETriadCardRarity.Rare),
                MaxModeledCards - known.Count - pool.Count, random));
        }

        return new(-1, [], [], new TriadDeck([.. known], pool)) { Name = "PvP" };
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
