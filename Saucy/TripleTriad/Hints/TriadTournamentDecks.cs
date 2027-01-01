using System.Collections.Generic;
using System.Linq;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 九宮幻卡大賽「選拔」的候選卡片：3 組、每組 3 選 1，前兩組一選 2 張、最後一組 1 張；雙方從同一批候選組成五張。
/// 選牌視窗讀完整時存進設定，之後的對局拿來推對手可能的卡組。
/// </summary>
internal static class TriadTournamentDecks
{
    public static readonly int[] CardsPerOption = [2, 2, 1];
    public const int OptionsPerGroup = 3;

    public static bool HasFullShape(List<List<List<int>>> groups) =>
        groups.Count == CardsPerOption.Length &&
        groups.Select((group, idx) => group.Count == OptionsPerGroup &&
                                      group.All(option => option.Count == CardsPerOption[idx] && option.All(id => id > 0))).All(ok => ok);

    /// <summary>形狀不對或任何一張查不到卡片資料＝null，不做部分結果。</summary>
    public static List<List<List<TriadCard>>>? ToCards(List<List<List<int>>> groups)
    {
        if (!HasFullShape(groups))
        {
            return null;
        }

        var cards = groups.Select(group => group.Select(option =>
            option.Select(id => TriadCardDB.Get().FindById(id)).OfType<TriadCard>().Where(card => card.IsValid()).ToList()).ToList()).ToList();
        return cards.SelectMany(group => group).Zip(groups.SelectMany(group => group), (read, ids) => read.Count == ids.Count).All(ok => ok)
            ? cards
            : null;
    }

    /// <summary>
    /// 存下的候選是不是這一局的：自己的五張（看到幾張算幾張）要能由候選各選一組湊出來，容許差一張（交換規則）。
    /// 不是就回空清單，免得拿上一場大賽的候選去猜。
    /// </summary>
    public static List<List<TriadCard>> DecksForMatch(IReadOnlyCollection<TriadCard> ownDeck)
    {
        if (ownDeck.Count < 3 || ToCards(C.TriadTournamentGroups) is not { } groups)
        {
            return [];
        }

        var decks = TriadTournamentSolver.Combine(groups)
            .Select(pick => pick.SelectMany((option, group) => groups[group][option]).ToList()).ToList();
        return decks.Any(deck => ownDeck.Count(deck.Contains) >= ownDeck.Count - 1) ? decks : [];
    }

    /// <summary>對手還可能拿著的牌，每種卡組一份：出過或已公開的候選卡必須在裡面，出過的從剩餘手牌拿掉。</summary>
    public static List<List<TriadCard>> Remaining(List<List<TriadCard>> decks, IReadOnlyCollection<TriadCard> played, IReadOnlyCollection<TriadCard> shown)
    {
        var seen = played.Concat(shown).Where(card => decks.Any(deck => deck.Contains(card))).ToList();
        return [.. decks.Where(deck => seen.All(deck.Contains))
            .Select(deck => deck.Where(card => !played.Contains(card)).Concat(shown.Where(card => !deck.Contains(card))).ToList())
            .Where(deck => deck.Count > 0)];
    }

    /// <summary>棋盤上由對手出的牌＝盤面扣掉自己已經出的；看持有者不準，因為牌會被翻面。</summary>
    public static List<TriadCard> PlayedByOpponent(IEnumerable<TriadCard> board, IEnumerable<TriadCard> ownDeck, IEnumerable<TriadCard> ownHand)
    {
        var played = board.ToList();
        var hand = ownHand.ToList();
        foreach (var card in ownDeck.Where(card => !hand.Remove(card)))
        {
            played.Remove(card);
        }

        return played;
    }
}
