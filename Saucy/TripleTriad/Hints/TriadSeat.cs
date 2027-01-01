using System;
using System.Collections.Generic;
using System.Linq;
namespace Saucy.TripleTriad.Hints;

internal enum TriadSeatBasis
{
    /// <summary>沒有任何依據，先當藍方（單人牌局與已知的對玩家牌局都是藍方）。</summary>
    Guess,
    TurnLock,
    HiddenCards,
    PlayerName,
    Manual
}

/// <summary>自己坐在棋盤的哪一方。只給出牌提示用：判錯時提示會指到對方的牌，不影響任何自動操作。</summary>
internal readonly record struct TriadSeat(bool IsRed, TriadSeatBasis Basis)
{
    public bool IsCertain => Basis >= TriadSeatBasis.HiddenCards;

    public static TriadSeat Resolve(UIStateTriadGame state, string? localName, bool? manualIsRed, TriadSeat previous)
    {
        if (manualIsRed is { } manual)
        {
            return new(manual, TriadSeatBasis.Manual);
        }

        // 名字區讀不到時那份清單是整個視窗的文字（也會有自己的名字），不能當依據。
        if (state.redNameFromPanel && !string.IsNullOrEmpty(localName) &&
            state.redPlayerDesc.Any(text => text.Contains(localName, StringComparison.Ordinal)))
        {
            return new(true, TriadSeatBasis.PlayerName);
        }

        var blueHidden = state.blueDeck.Any(card => card.IsHidden);
        var redHidden = state.redDeck.Any(card => card.IsHidden);
        if (blueHidden != redHidden)
        {
            return new(blueHidden, TriadSeatBasis.HiddenCards);
        }

        if (previous.Basis != TriadSeatBasis.Guess && previous.Basis != TriadSeatBasis.Manual)
        {
            return previous;
        }

        // 輪到自己時只有自己的手牌不是灰的。
        var blueOpen = HasPlayableCard(state.blueDeck);
        return state.move != 0 && blueOpen != HasPlayableCard(state.redDeck)
            ? new(!blueOpen, TriadSeatBasis.TurnLock)
            : new(false, TriadSeatBasis.Guess);
    }

    /// <summary>以「自己＝藍方」重寫的盤面複本；藍方直接用原物件，紅方不改動讀取器手上的那一份。</summary>
    public UIStateTriadGame ToOwnView(UIStateTriadGame state) => !IsRed
        ? state
        : new()
        {
            blueDeck = FlipAll(state.redDeck),
            redDeck = FlipAll(state.blueDeck),
            board = FlipAll(state.board),
            rules = state.rules,
            redPlayerDesc = [],
            move = state.move,
            isPvP = state.isPvP,
            isPlayerTurn = state.move != 0,
            turnBannerVisible = state.turnBannerVisible
        };

    private static bool HasPlayableCard(IEnumerable<UIStateTriadCard> hand) =>
        hand.Any(card => card.isPresent && !card.IsHidden && !card.isLocked);

    private static UIStateTriadCard[] FlipAll(UIStateTriadCard[] cards) => [.. cards.Select(Flip)];

    private static UIStateTriadCard Flip(UIStateTriadCard card) => new()
    {
        isPresent = card.isPresent,
        isLocked = card.isLocked,
        owner = card.owner switch { 1 => 2, 2 => 1, _ => card.owner },
        numU = card.numU,
        numL = card.numL,
        numD = card.numD,
        numR = card.numR,
        rarity = card.rarity,
        type = card.type,
        texturePath = card.texturePath
    };
}
