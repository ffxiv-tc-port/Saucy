using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

/// <summary>出牌提示的共用畫法：手牌與落點各一個外框、一條連線、落點一個實心點（不填色）。</summary>
internal static unsafe class TriadHintDraw
{
    /// <summary>呼叫端負責當幀重取 <paramref name="addon"/> 並檢查索引範圍；節點找不到就不畫。</summary>
    public static void DrawMove(AddonTripleTriad* addon, int cardIdx, int boardIdx, Vector4 rgba)
    {
        var cardNode = OwnerNode(addon->BlueDeck[cardIdx].CardDropControl);
        var slotNode = OwnerNode(addon->Board[boardIdx].CardDropControl);
        if (cardNode == null || slotNode == null)
        {
            return;
        }

        var origin = ImGuiHelpers.MainViewport.Pos;
        var (cardPos, cardSize) = GUINodeUtils.GetNodePosAndSize(cardNode);
        var (slotPos, slotSize) = GUINodeUtils.GetNodePosAndSize(slotNode);
        var thickness = 3f * ImGui.GetFontSize() / 16;
        var color = ImGui.GetColorU32(rgba);
        var drawList = ImGui.GetForegroundDrawList();
        drawList.AddRect(origin + cardPos, origin + cardPos + cardSize, color, 4f, ImDrawFlags.None, thickness);
        drawList.AddRect(origin + slotPos, origin + slotPos + slotSize, color, 4f, ImDrawFlags.None, thickness);
        drawList.AddLine(origin + cardPos + (cardSize / 2), origin + slotPos + (slotSize / 2), color, thickness);
        drawList.AddCircleFilled(origin + slotPos + (slotSize / 2), thickness * 2.5f, color);
    }

    private static AtkResNode* OwnerNode(AtkComponentBase* component) =>
        component == null || component->OwnerNode == null ? null : &component->OwnerNode->AtkResNode;
}
