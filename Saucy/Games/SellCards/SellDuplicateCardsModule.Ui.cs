using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Linq;
using System.Numerics;
using TcUiKit;

namespace Saucy.SellCards;

public sealed unsafe partial class SellDuplicateCardsModule
{
    /// <summary>「幻卡回收」視窗開著時才出現的小視窗。</summary>
    private void DrawOverlay()
    {
        if (GetExchangeAddon() == null)
        {
            windowOpen = false;
            windowRows = null;
            return;
        }

        ImGui.SetNextWindowSize(new Vector2(TcUi.Px(520f), TcUi.Px(380f)), ImGuiCond.FirstUseEver);
        // ImGui.Begin 必須無條件配對 End（收合時 Begin 回 false 也一樣）。
        var open = ImGui.Begin("重複幻卡一覽###SaucySellCards", ImGuiWindowFlags.None);
        try
        {
            if (open)
            {
                DrawCardList();
            }
        }
        finally
        {
            ImGui.End();
        }
    }

    /// <summary>重複幻卡清單；設定頁與小視窗共用。只在模組啟用時呼叫。</summary>
    internal void DrawCardList()
    {
        Refresh();
        if (!inventory.BagReadable)
        {
            SaucyTheme.TextWarning("背包：?（還沒登入，或讀不到）");
            return;
        }

        var keep = KeepAtLeast;
        var extras = inventory.Cards.Where(x => x.Total > keep).ToList();

        DrawDataNotes();
        if (extras.Count == 0)
        {
            SaucyTheme.TextMuted($"沒有超過 {keep} 張的幻卡。");
        }
        else
        {
            DrawTable(extras, keep);
            var cards = extras.Sum(x => Math.Max(0, x.Bag - keep));
            var mgp = extras.Sum(x => (long)Math.Max(0, x.Bag - keep) * x.Value);
            ImGui.TextUnformatted($"背包可回收合計：{cards} 張，約 {mgp:N0} 金碟幣");
            TcUi.HoverTip("只算背包裡超過「每種卡至少保留」的張數。鞍囊裡的卡要先拿到背包才能回收。");
        }

        if (lastResult.Length == 0)
        {
            return;
        }

        if (lastResultIsProblem)
        {
            SaucyTheme.TextWarning(lastResult);
        }
        else
        {
            SaucyTheme.TextMuted(lastResult);
        }
    }

    private void DrawDataNotes()
    {
        if (!inventory.SaddlebagLoaded)
        {
            SaucyTheme.TextMuted("鞍囊：?");
            TcUi.HoverTip("這次登入還沒打開過陸行鳥鞍囊，裡面有沒有幻卡不知道。在遊戲裡打開一次就會列出來。");
        }

        if (!inventory.DecksReadable)
        {
            SaucyTheme.TextWarning("牌組：?");
            TcUi.HoverTip("讀不到你的幻卡牌組，所以沒辦法標出牌組用卡，也不會替你送出。");
        }

        if (windowOpen && windowRows == null)
        {
            SaucyTheme.TextWarning("「幻卡回收」視窗的清單：?");
            TcUi.HoverTip("視窗開著但內容讀不出來，所以不會替你送出。請在遊戲視窗自己點。");
        }
    }

    private void DrawTable(System.Collections.Generic.List<SellCard> cards, int keep)
    {
        var showSend = C.SellCardsSendButton;
        using var table = ImRaii.Table("##SellCardsTable", showSend ? 7 : 6,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY, new Vector2(0, TcUi.Px(240f)));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("卡片", ImGuiTableColumnFlags.WidthStretch, 0.38f);
        ImGui.TableSetupColumn("背包", ImGuiTableColumnFlags.WidthStretch, 0.1f);
        ImGui.TableSetupColumn("鞍囊", ImGuiTableColumnFlags.WidthStretch, 0.1f);
        ImGui.TableSetupColumn("可回收", ImGuiTableColumnFlags.WidthStretch, 0.12f);
        ImGui.TableSetupColumn("單張", ImGuiTableColumnFlags.WidthStretch, 0.14f);
        ImGui.TableSetupColumn("小計", ImGuiTableColumnFlags.WidthStretch, 0.16f);
        if (showSend)
        {
            ImGui.TableSetupColumn("##send", ImGuiTableColumnFlags.WidthFixed, TcUi.Px(48f));
        }

        ImGui.TableHeadersRow();
        foreach (var card in cards)
        {
            var extra = Math.Max(0, card.Bag - keep);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawName(card);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(card.Bag.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(card.Saddlebag?.ToString() ?? "?");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(extra.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{card.Value:N0}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(long)extra * card.Value:N0}");
            if (showSend)
            {
                ImGui.TableNextColumn();
                DrawSendButton(card, extra);
            }
        }
    }

    private static void DrawName(SellCard card)
    {
        var inDeck = !string.IsNullOrEmpty(card.Decks);
        if (!inDeck && card.Recorded)
        {
            ImGui.TextUnformatted(card.Name);
            return;
        }

        SaucyTheme.TextWarning(card.Name + (inDeck ? " · 牌組" : string.Empty) + (card.Recorded ? string.Empty : " · 未收錄"));
        if (!TcUi.Hovered())
        {
            return;
        }

        TcUi.Tooltip((inDeck ? $"第 {card.Decks} 組牌組用到這張卡。" : string.Empty) +
                     (card.Recorded ? string.Empty : "幻卡列表還沒收錄這張卡，請先使用一張再回收多的。"));
    }

    private void DrawSendButton(SellCard card, int extra)
    {
        var block = BlockFor(card);
        using (ImRaii.Disabled(block != SellBlock.None))
        {
            if (ImGui.SmallButton($"送出##{card.ItemId}"))
            {
                pendingItemId = card.ItemId;
            }
        }

        if (!TcUi.Hovered())
        {
            return;
        }

        TcUi.Tooltip(block == SellBlock.None
            ? $"在「幻卡回收」視窗點選「{card.Name}」，叫出遊戲的回收確認框。\n" +
              $"張數和「回收」由你自己按；要留下 {KeepAtLeast} 張的話最多選 {extra} 張。\n" +
              "按一次只處理這一種卡，不會自動接著送下一張。"
            : SellCardGate.Describe(block, KeepAtLeast));
    }
}
