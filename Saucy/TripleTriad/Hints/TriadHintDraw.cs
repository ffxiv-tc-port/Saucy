using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 出牌提示的共用畫法：手牌與落點各一個外框、一條連線、落點一個實心點（不填色）。
/// 呼叫端負責當幀重取 addon 並檢查索引範圍；節點找不到就不畫。
/// </summary>
internal static unsafe class TriadHintDraw
{
    /// <param name="redHand">要出的牌在右側（紅方）手牌；對玩家牌局自己是紅方時才會是 true。</param>
    public static void DrawMove(AddonTripleTriad* addon, int cardIdx, int boardIdx, Vector4 rgba, bool redHand = false)
    {
        if (TryGetRect(HandCard(addon, redHand, cardIdx), out var card) && TryGetRect(addon->Board[boardIdx].CardDropControl, out var slot))
        {
            Connect(card, slot, 3f, rgba);
        }
    }

    /// <summary>對手的應對：牌在手上看得到就連線，只知道是哪張（還沒翻開）就只框落點。</summary>
    public static void DrawReply(AddonTripleTriad* addon, bool redHand, int cardIdx, int boardIdx, Vector4 rgba)
    {
        if (!TryGetRect(addon->Board[boardIdx].CardDropControl, out var slot))
        {
            return;
        }

        if (cardIdx < 5 && TryGetRect(HandCard(addon, redHand, cardIdx), out var card))
        {
            Connect(card, slot, 2f, rgba);
        }
        else
        {
            Outline(slot, 2f, rgba);
        }
    }

    /// <summary>螢幕座標的外框（不填色）。</summary>
    public static void DrawOutline(Vector2 pos, Vector2 size, Vector4 rgba) => Outline((pos, size), 3f, rgba);

    private static AtkComponentBase* HandCard(AddonTripleTriad* addon, bool redHand, int cardIdx) =>
        redHand ? addon->RedDeck[cardIdx].CardDropControl : addon->BlueDeck[cardIdx].CardDropControl;

    private static void Connect((Vector2 Pos, Vector2 Size) from, (Vector2 Pos, Vector2 Size) to, float thickness, Vector4 rgba)
    {
        var scaled = Scale(thickness);
        var color = ImGui.GetColorU32(rgba);
        var target = to.Pos + (to.Size / 2);
        var drawList = ImGui.GetForegroundDrawList();
        Outline(from, thickness, rgba);
        Outline(to, thickness, rgba);
        drawList.AddLine(from.Pos + (from.Size / 2), target, color, scaled);
        drawList.AddCircleFilled(target, scaled * 2.5f, color);
    }

    private static void Outline((Vector2 Pos, Vector2 Size) rect, float thickness, Vector4 rgba) =>
        ImGui.GetForegroundDrawList().AddRect(rect.Pos, rect.Pos + rect.Size, ImGui.GetColorU32(rgba), 4f, ImDrawFlags.None, Scale(thickness));

    private static float Scale(float thickness) => thickness * ImGui.GetFontSize() / 16;

    private static bool TryGetRect(AtkComponentBase* component, out (Vector2 Pos, Vector2 Size) rect)
    {
        rect = default;
        if (component == null || component->OwnerNode == null)
        {
            return false;
        }

        var (pos, size) = GUINodeUtils.GetNodePosAndSize(&component->OwnerNode->AtkResNode);
        rect = (ImGuiHelpers.MainViewport.Pos + pos, size);
        return true;
    }
}
