using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using ECommons.LanguageHelpers;
using Saucy.TripleTriad.Hints;
using System;
using System.Linq;
namespace Saucy.TripleTriad;

/// <summary>手填對玩家牌局的對手牌組；改了就讓提示用新的牌組重算。</summary>
internal static class TriadPvpOpponentDeckUi
{
    private static string search = "";

    public static void Draw()
    {
        using var indent = ImRaii.PushIndent();
        var cardIds = C.TriadPvpOpponentCardIds;
        ImGui.Text("Opponent cards you know: ??/??".Loc(cardIds.Count, TriadPvPOpponentDeck.MaxKnownCards));
        ImGui.SameLine();
        ImGuiComponents.HelpMarker(
            ("Optional. Enter the cards you expect this opponent to play; the rest is guessed. " +
            "The list is kept until you clear it, so clear it when you face someone else.").Loc());

        for (var idx = 0; idx < cardIds.Count; idx++)
        {
            using var id = ImRaii.PushId(idx);
            var name = TriadCardDB.Get().FindById(cardIds[idx])?.Name;
            if (ImGui.SmallButton("Remove".Loc()))
            {
                cardIds.RemoveAt(idx);
                OnChanged();
                break;
            }

            ImGui.SameLine();
            ImGui.Text(string.IsNullOrEmpty(name) ? $"? (#{cardIds[idx]})" : name);
        }

        if (cardIds.Count < TriadPvPOpponentDeck.MaxKnownCards)
        {
            DrawAddCard();
        }

        if (cardIds.Count > 0 && ImGui.Button("Clear opponent cards".Loc()))
        {
            cardIds.Clear();
            OnChanged();
        }
    }

    private static void DrawAddCard()
    {
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 14);
        using var combo = ImRaii.Combo("##SaucyPvpOpponentCard", "Add a card...".Loc(), ImGuiComboFlags.HeightLarge);
        if (!combo)
        {
            return;
        }

        if (ImGui.IsWindowAppearing())
        {
            search = "";
            ImGui.SetKeyboardFocusHere();
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##search", "Search by card name".Loc(), ref search, 64);
        foreach (var card in TriadCardDB.Get().cards.OfType<TriadCard>())
        {
            if (card.Id <= 0 || !card.IsValid() || string.IsNullOrEmpty(card.Name) || C.TriadPvpOpponentCardIds.Contains(card.Id) ||
                !card.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ImGui.Selectable($"{card.Name}  ★{(int)card.Rarity + 1}##{card.Id}"))
            {
                C.TriadPvpOpponentCardIds.Add(card.Id);
                OnChanged();
            }
        }
    }

    private static void OnChanged()
    {
        C.Save();
        TriadPvPHintOverlay.ForgetOpponent();
    }
}
