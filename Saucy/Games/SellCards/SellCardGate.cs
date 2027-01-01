using System;
using System.Collections.Generic;

namespace Saucy.SellCards;

/// <summary>不能替使用者送出這張卡的原因。<see cref="None"/>＝可以送。</summary>
internal enum SellBlock
{
    None,
    OptionOff,
    WindowClosed,
    Busy,
    BagUnreadable,
    DecksUnreadable,
    WindowUnreadable,
    NotListed,
    InDeck,
    BelowKeep
}

/// <summary>判斷一張卡能不能送出要看的全部條件；都在按下的同一幀取得。</summary>
internal readonly record struct SellGateInput(
    bool OptionEnabled,
    bool WindowOpen,
    bool Busy,
    bool BagReadable,
    bool DecksReadable,
    bool WindowReadable,
    bool Listed,
    bool InDeck,
    int Held,
    int KeepAtLeast);

/// <summary>「能不能送出」的判斷。純函式：不碰遊戲、設定與服務。讀不到資料一律不送。</summary>
internal static class SellCardGate
{
    public static SellBlock Evaluate(in SellGateInput input)
    {
        if (!input.OptionEnabled)
        {
            return SellBlock.OptionOff;
        }

        if (!input.WindowOpen)
        {
            return SellBlock.WindowClosed;
        }

        if (input.Busy)
        {
            return SellBlock.Busy;
        }

        if (!input.BagReadable)
        {
            return SellBlock.BagUnreadable;
        }

        if (!input.DecksReadable)
        {
            return SellBlock.DecksUnreadable;
        }

        if (!input.WindowReadable)
        {
            return SellBlock.WindowUnreadable;
        }

        if (!input.Listed)
        {
            return SellBlock.NotListed;
        }

        if (input.InDeck)
        {
            return SellBlock.InDeck;
        }

        return input.Held > Math.Max(0, input.KeepAtLeast) ? SellBlock.None : SellBlock.BelowKeep;
    }

    public static string Describe(SellBlock block, int keepAtLeast) => block switch
    {
        SellBlock.None => string.Empty,
        SellBlock.OptionOff => "「送出」按鈕的選項沒有開。",
        SellBlock.WindowClosed => "遊戲的「幻卡回收」視窗沒有開著。",
        SellBlock.Busy => "遊戲的回收確認框還開著（或正在等它跳出來），請先把那一張處理完。",
        SellBlock.BagUnreadable => "讀不到背包，不知道你有幾張，所以不送。",
        SellBlock.DecksUnreadable => "讀不到你的牌組，不知道這張卡有沒有在用，所以不送。",
        SellBlock.WindowUnreadable => "讀不到「幻卡回收」視窗的清單，不知道會送出哪一張，所以不送。",
        SellBlock.NotListed => "「幻卡回收」視窗的清單裡找不到這張卡（在鞍囊裡的要先拿出來；超過 40 種時只讀得到最後一頁）。",
        SellBlock.InDeck => "這張卡在你的牌組裡，所以不替你送。要回收請在遊戲視窗自己點。",
        SellBlock.BelowKeep => $"背包裡的張數沒有超過「每種卡至少保留」的 {keepAtLeast} 張。",
        _ => "未知原因，所以不送。"
    };
}

/// <summary>「幻卡回收」視窗清單上的一列。<see cref="Index"/>＝送出時要帶的列號，同一種卡分好幾疊時各佔一列。</summary>
internal readonly record struct SellWindowRow(int Index, uint ItemId);

/// <summary>「幻卡回收」視窗讀到的內容。<see cref="Total"/>＝清單總列數，<see cref="Rows"/> 只有讀得到的那一頁。</summary>
internal sealed record SellWindow(uint Total, List<SellWindowRow> Rows);

/// <summary>「幻卡回收」視窗 AtkValues 的解讀。</summary>
/// <remarks>
/// 版面：[1] 總列數、[2] 這一頁的起始列、[3] 這一頁的列數，之後每 40 格一欄；[164+i] 道具編號。
/// 遊戲每 40 列刷新一次同一塊，留下的只有最後一頁，所以超過 40 列時前面的列讀不到。
/// [204+i] 是遊戲的「已收錄」欄，不是牌組用卡。
/// </remarks>
internal static class SellWindowLayout
{
    public const int PageSize = 40;
    public const int TotalIndex = 1;
    public const int PageStartIndex = 2;
    public const int PageCountIndex = 3;
    public const int ItemIdBase = 164;
    public const int MinValueCount = 245;

    /// <param name="readUInt">讀一格無號整數；型別不是 UInt 要回 null。</param>
    /// <returns>讀得到的列；版面對不上回 null（不是空清單）。</returns>
    public static SellWindow? Parse(int valueCount, Func<int, uint?> readUInt)
    {
        if (valueCount < MinValueCount ||
            readUInt(TotalIndex) is not { } total ||
            readUInt(PageStartIndex) is not { } start ||
            readUInt(PageCountIndex) is not { } count ||
            count > PageSize || start > total || count > total - start)
        {
            return null;
        }

        var rows = new List<SellWindowRow>((int)count);
        for (var i = 0; i < (int)count; i++)
        {
            if (readUInt(ItemIdBase + i) is not { } itemId || itemId == 0)
            {
                return null;
            }

            rows.Add(new SellWindowRow((int)start + i, itemId));
        }

        return new SellWindow(total, rows);
    }
}

/// <summary>送出前拿視窗與遊戲內部清單核對的結果；只有 <see cref="Match"/> 可以送。</summary>
internal enum SellTargetCheck
{
    AgentUnreadable,
    CountMismatch,
    RowOutOfRange,
    ListUnreadable,
    ItemMismatch,
    Match
}

/// <summary>確認「送出這個列號」真的會選到這張卡。純函式：實際讀取由呼叫端傳入。</summary>
/// <remarks>
/// 遊戲用列號直接索引內部清單、不檢查範圍，所以列號錯了會崩潰。視窗的總列數與道具編號就是從內部清單抄過去的，
/// 兩邊對不上＝清單正在更新，或改版後欄位搬了家，一律不送。
/// </remarks>
internal static class SellTargetGate
{
    /// <param name="agentTotal">內部清單的總列數；讀不到是 null。</param>
    /// <param name="readOrder">列號 → 資料序號；總列數核對過才會呼叫。</param>
    /// <param name="readItemId">資料序號 → 道具編號；資料序號在範圍內才會呼叫。</param>
    public static SellTargetCheck Verify(uint windowTotal, SellWindowRow row, uint? agentTotal,
        Func<uint, uint?> readOrder, Func<uint, uint?> readItemId)
    {
        if (agentTotal is not { } total)
        {
            return SellTargetCheck.AgentUnreadable;
        }

        if (total != windowTotal)
        {
            return SellTargetCheck.CountMismatch;
        }

        if (row.Index < 0 || (uint)row.Index >= total)
        {
            return SellTargetCheck.RowOutOfRange;
        }

        if (readOrder((uint)row.Index) is not { } entry || entry >= total || readItemId(entry) is not { } itemId)
        {
            return SellTargetCheck.ListUnreadable;
        }

        return itemId == row.ItemId ? SellTargetCheck.Match : SellTargetCheck.ItemMismatch;
    }
}
