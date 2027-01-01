using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static ECommons.GenericHelpers;
namespace Saucy.TripleTriad.Hints;

/// <param name="Groups">[組][選項][卡片 ID]；讀不到的卡片不在清單裡，要用 <see cref="TriadTournamentDecks.HasFullShape"/> 判斷完整。</param>
/// <param name="Rules">規則欄讀不到時是 null。</param>
internal sealed record TriadTournamentRead(List<List<List<int>>> Groups, List<string>? Rules);

/// <summary>
/// 大賽選牌視窗的唯讀讀取。每次都由名稱重取視窗並從頭走節點；每一層先查節點型別與數量才往下走，對不上就當沒讀到。
/// 節點配置照 TriadBuddy 的版面。
/// </summary>
internal static unsafe class TriadTournamentReader
{
    private const string AddonName = "TripleTriadPickUpDeckSelect";
    private const uint RuleNodeId = 3;
    private const int CardIconNodeIdx = 3;

    private static readonly uint[][] OptionNodeIds = [[11, 12, 13], [25, 26, 27], [39, 40, 41]];
    private static readonly int[][] CardNodeIdx = [[5, 6], [5, 6], [4]];

    public static bool IsOpen() => TryGetWindow(out _);

    public static TriadTournamentRead? Read()
    {
        if (!TryGetWindow(out var addon))
        {
            return null;
        }

        var groups = new List<List<List<int>>>();
        for (var group = 0; group < OptionNodeIds.Length; group++)
        {
            var options = new List<List<int>>();
            foreach (var nodeId in OptionNodeIds[group])
            {
                options.Add(ReadOption(addon->GetNodeById(nodeId), CardNodeIdx[group]));
            }

            groups.Add(options);
        }

        return new(groups, ReadRules(addon));
    }

    public static bool TryGetOptionRect(int group, int option, out Vector2 pos, out Vector2 size)
    {
        pos = size = default;
        if (!TryGetWindow(out var addon))
        {
            return false;
        }

        var node = addon->GetNodeById(OptionNodeIds[group][option]);
        if (node == null)
        {
            return false;
        }

        (pos, size) = GUINodeUtils.GetNodePosAndSize(node);
        pos += ImGuiHelpers.MainViewport.Pos;
        return true;
    }

    private static bool TryGetWindow(out AtkUnitBase* addon) =>
        TryGetAddonByName(AddonName, out addon) && IsAddonReady(addon) && addon->IsVisible;

    private static List<int> ReadOption(AtkResNode* option, int[] cardNodeIdx)
    {
        var cards = new List<int>();
        foreach (var idx in cardNodeIdx)
        {
            var icon = ChildAt(ChildAt(option, idx), CardIconNodeIdx);
            if (TriadCardDB.Get().FindByTexture(GUINodeUtils.GetNodeTexturePath(icon) ?? "") is { Id: > 0 } card)
            {
                cards.Add(card.Id);
            }
        }

        return cards;
    }

    // 只有元件節點（Type >= 1000）才有 Component；不是就不往下讀。
    private static AtkResNode* ChildAt(AtkResNode* node, int idx)
    {
        if (node == null || (int)node->Type < 1000)
        {
            return null;
        }

        var component = ((AtkComponentNode*)node)->Component;
        return component == null || component->UldManager.NodeList == null || idx >= component->UldManager.NodeListCount
            ? null
            : component->UldManager.NodeList[idx];
    }

    // 規則欄是「規則1/規則2\n\t規則3」。
    private static List<string>? ReadRules(AtkUnitBase* addon)
    {
        if (GUINodeUtils.GetNodeText(addon->GetNodeById(RuleNodeId)) is not { } text)
        {
            return null;
        }

        return [.. text.Split(['/', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }
}
