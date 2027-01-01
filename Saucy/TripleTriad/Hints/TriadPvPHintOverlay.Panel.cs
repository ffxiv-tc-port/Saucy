using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

internal static partial class TriadPvPHintOverlay
{
    private const ImGuiWindowFlags PanelFlags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar |
                                                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav |
                                                ImGuiWindowFlags.NoSavedSettings;

    private static readonly string[] BoardSlotNames =
        ["top left", "top", "top right", "left", "center", "right", "bottom left", "bottom", "bottom right"];

    private static unsafe void DrawPanel(AtkUnitBase* addon)
    {
        if (addon->RootNode == null)
        {
            return;
        }

        // 貼在棋盤左下；棋盤靠近畫面底部時往上收，免得面板跑到畫面外。拖開之後維持到這局結束。
        var viewport = ImGuiHelpers.MainViewport;
        var (pos, size) = GUINodeUtils.GetNodePosAndSize(addon->RootNode);
        var maxTop = viewport.Size.Y - (ImGui.GetFrameHeightWithSpacing() * 5.5f);
        ImGui.SetNextWindowPos(viewport.Pos + new Vector2(pos.X, Math.Min(pos.Y + size.Y, maxTop)), ImGuiCond.Appearing);
        if (ImGui.Begin("##SaucyTriadPvPHint", PanelFlags))
        {
            DrawSeatLine();
            DrawMoveLine();
            DrawReplyLine();
            DrawDeckLine();
        }

        ImGui.End();
    }

    private static void DrawSeatLine()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.Text((seat.IsRed ? "You are red" : "You are blue").Loc() + (seat.IsCertain ? "" : " (?)"));
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(SeatBasisText().Loc());
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Swap sides".Loc()))
        {
            SwapSeat();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Use this when the hint points at the opponent's cards. It lasts until this match ends and only changes the hint.".Loc());
        }
    }

    private static string SeatBasisText() => seat.Basis switch
    {
        TriadSeatBasis.Manual => "You picked this side yourself.",
        TriadSeatBasis.PlayerName => "Your name is on the red side.",
        TriadSeatBasis.HiddenCards => "The other side has face-down cards.",
        TriadSeatBasis.TurnLock => "Guessed from which hand is playable right now.",
        _ => "Cannot tell which side you are on, so blue is assumed."
    };

    private static void DrawMoveLine()
    {
        switch (phase)
        {
            case HintPhase.WaitingForTurn:
                ImGui.TextDisabled("Waiting for the opponent".Loc());
                break;
            case HintPhase.UnreadableCard:
                ImGui.TextDisabled("Cannot recognize a card on screen, so there is no suggestion".Loc());
                break;
            case HintPhase.Solving:
                ImGui.TextDisabled("Calculating...".Loc());
                break;
            case HintPhase.Solved when result is { HasMove: true } move:
                using (ImRaii.PushColor(ImGuiCol.Text, MoveColor))
                {
                    ImGui.Text("Suggested: ?? → ?? (about ??% to win)".Loc(
                        moveCard?.Name ?? "?", BoardSlotNames[move.BoardIdx].Loc(), (int)MathF.Round(move.WinChance * 100)));
                }

                break;
            default:
                ImGui.TextDisabled("Could not calculate a suggestion".Loc());
                break;
        }
    }

    private static void DrawReplyLine()
    {
        if (phase != HintPhase.Solved || result is not { HasMove: true } move)
        {
            return;
        }

        if (!move.ReplyDone)
        {
            ImGui.TextDisabled("Opponent's best answer: calculating...".Loc());
        }
        else if (move.Reply is { } reply)
        {
            ImGui.Text("Opponent's best answer: ?? → ??".Loc(reply.Card.Name, BoardSlotNames[reply.BoardIdx].Loc()));
        }
        else
        {
            ImGui.TextDisabled("Opponent's best answer: ? (no known opponent cards)".Loc());
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("The answer that hurts you most if you play the suggested move. Only face-up cards, cards you entered and tournament draft cards are considered.".Loc());
        }
    }

    private static void DrawDeckLine()
    {
        if (draftDecks.Count > 0)
        {
            ImGui.TextDisabled(draftDecksLeft > 0
                ? "Opponent deck: drafted from this tournament's cards, ?? possible decks left".Loc(draftDecksLeft)
                : "Opponent deck: drafted from this tournament's cards".Loc());
            return;
        }

        ImGui.TextDisabled(manualCardCount > 0
            ? "Opponent deck: ?? cards you entered".Loc(manualCardCount)
            : "Opponent deck: unknown, guessed with strong cards".Loc());
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("You can enter the opponent's cards in Saucy's settings, under the player-match hint option.".Loc());
        }
    }
}
