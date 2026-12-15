using Lumina.Excel;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;
using Saucy.Framework;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using GoldSaucerTalk = Lumina.Excel.Sheets.GoldSaucerTalk;
using LuminaAddon = Lumina.Excel.Sheets.Addon;

namespace Saucy.JumboCactpot;

/// <summary>仙人仙彩發放員、獎品兌換員的對話頁與確認框文字對照（GoldSaucerTalk）。</summary>
/// <remarks>只依賴 Lumina 與 BCL：離線驗收直接編譯這個檔。比對走 <see cref="GameTextTemplate"/>：兩邊去掉換行與空白後整句相同，不做子字串比對。</remarks>
internal sealed class JumboCactpotTexts
{
    /// <summary>發放員說「抽選結果已經公佈了！請先去獎品兌換員那裡兌換獎品吧。」＝上一期還沒領獎，這次不開選單。</summary>
    public const uint ClaimFirstRow = 103;

    /// <summary>領獎時每張之間的確認框「要繼續進行交換嗎？」。</summary>
    public const uint ClaimContinueRow = 491;

    /// <summary>上一張買成之後的「要不要再買一次？／價格是 N 金碟幣。」。</summary>
    public const uint BuyAgainRow = 490;

    /// <summary>Addon：購買確認框「確定要以 N 金碟幣的價格購買 NNNN 號仙人仙彩嗎？［所持金碟幣：N］」。</summary>
    public const uint PurchaseConfirmAddonRow = 9276;

    /// <summary>Addon：開獎結果視窗（LotteryWeeklyRewardList）唯一一顆按鈕（節點 49）的文字「關閉」。</summary>
    public const uint RewardListCloseAddonRow = 9315;

    public static readonly (uint Row, string Label)[] KnownTalkRows =
    [
        (33, "可以兌換了，接著公佈抽選結果"),
        (113, "可以兌換了，接著公佈抽選結果"),
        (ClaimFirstRow, "上一期已開獎但還沒兌換：發放員要你先去獎品兌換員兌換，這次不能買"),
        (104, "上一期已過兌換時間，彩券被回收"),
        (48, "錯過兌換時間，彩券被回收"),
        (111, "身上沒有可兌換的仙人仙彩"),
        (112, "這一期還沒公佈中選號碼"),
        (32, "背包滿了，要先整理才能領獎"),
        (81, "開獎後立刻兌換有額外獎勵的說明"),
        (101, "這一期開賣中"),
        (489, "這一期開賣中，寫著還能再買幾次"),
        (105, "發放員問要做什麼（選單）")
    ];

    private readonly Regex?[] talkTemplates;
    private readonly Regex? claimContinue;
    private readonly Regex? purchaseConfirm;
    private readonly Regex? buyAgain;
    private readonly string rewardListClose;

    public JumboCactpotTexts(ExcelSheet<GoldSaucerTalk>? sheet, ExcelSheet<LuminaAddon>? addon)
    {
        talkTemplates = new Regex?[KnownTalkRows.Length];
        for (var i = 0; i < KnownTalkRows.Length; i++)
        {
            talkTemplates[i] = sheet?.GetRowOrDefault(KnownTalkRows[i].Row) is { } row ? GameTextTemplate.Build(row.Unknown0) : null;
        }

        claimContinue = sheet?.GetRowOrDefault(ClaimContinueRow) is { } yesno ? GameTextTemplate.Build(yesno.Unknown0) : null;
        buyAgain = sheet?.GetRowOrDefault(BuyAgainRow) is { } again ? GameTextTemplate.Build(again.Unknown0) : null;
        purchaseConfirm = addon?.GetRowOrDefault(PurchaseConfirmAddonRow) is { } confirm ? BuildPurchaseTemplate(confirm.Text) : null;
        rewardListClose = addon?.GetRowOrDefault(RewardListCloseAddonRow) is { } close ? GameTextTemplate.Normalize(close.Text.ExtractText()) : string.Empty;
    }

    /// <summary>按鈕上的字整句等於表上的「關閉」；表讀不到時永遠是 false（自動領獎就不按）。</summary>
    public bool IsRewardListCloseLabel(string label) =>
        rewardListClose.Length > 0 && GameTextTemplate.Normalize(label) == rewardListClose;

    /// <summary>購買確認框的樣板建不出來（表上有其他巨集）時是 false，自動確認購買就永遠不按。</summary>
    public bool HasPurchaseConfirmTemplate => purchaseConfirm != null && buyAgain != null;

    /// <summary>建得出樣板的列數（含名字或條件式巨集的列建不出來，那幾列永遠比不中）。</summary>
    public int TemplateCount
    {
        get
        {
            var n = 0;
            foreach (var t in talkTemplates)
            {
                n += t != null ? 1 : 0;
            }

            return n;
        }
    }

    /// <summary>任何一個文字節點整句等於表上某一列就算比中；回 0＝沒有比中。</summary>
    public uint MatchTalk(IReadOnlyList<string> nodeTexts)
    {
        foreach (var text in nodeTexts)
        {
            var normalized = GameTextTemplate.Normalize(text);
            if (normalized.Length == 0)
            {
                continue;
            }

            for (var i = 0; i < talkTemplates.Length; i++)
            {
                if (talkTemplates[i]?.IsMatch(normalized) == true)
                {
                    return KnownTalkRows[i].Row;
                }
            }
        }

        return 0;
    }

    public bool IsClaimContinue(string prompt) => claimContinue?.IsMatch(GameTextTemplate.Normalize(prompt)) == true;

    public bool IsBuyAgain(string prompt) => buyAgain?.IsMatch(GameTextTemplate.Normalize(prompt)) == true;

    /// <summary>是購買確認框，而且號碼巨集（Digit）那一段正是 <paramref name="number"/>；只比那一段，金額裡剛好含這串數字也不算。</summary>
    public bool IsPurchaseConfirmFor(string prompt, int number)
    {
        if (purchaseConfirm?.Match(GameTextTemplate.Normalize(prompt)) is not { Success: true } m)
        {
            return false;
        }

        var digits = m.Groups[NumberGroup];
        return digits.Success && int.TryParse(digits.ValueSpan, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var shown) &&
               shown == number;
    }

    private const string NumberGroup = "number";

    /// <summary>同 <see cref="GameTextTemplate.Build"/>，另外接受補零的號碼巨集（Digit，購買確認框的 NNNN 號），擷取成 <see cref="NumberGroup"/>；
    /// 其他巨集、或 Digit 不只一個（分不出哪個是號碼）時照樣不建。</summary>
    private static Regex? BuildPurchaseTemplate(ReadOnlySeString row)
    {
        var pattern = new StringBuilder(@"\A");
        var hasFixedText = false;
        var hasNumber = false;
        foreach (var payload in row)
        {
            if (payload.Type == ReadOnlySePayloadType.Text)
            {
                var literal = GameTextTemplate.Normalize(Encoding.UTF8.GetString(payload.Body.Span));
                if (literal.Length > 0)
                {
                    pattern.Append(Regex.Escape(literal));
                    hasFixedText = true;
                }

                continue;
            }

            if (payload.Type != ReadOnlySePayloadType.Macro)
            {
                return null;
            }

            switch (payload.MacroCode)
            {
                case MacroCode.NewLine:
                    break;
                case MacroCode.Num:
                case MacroCode.Kilo:
                    pattern.Append("[0-9,]+");
                    break;
                case MacroCode.Digit when !hasNumber:
                    hasNumber = true;
                    pattern.Append("(?<").Append(NumberGroup).Append(">[0-9]+)");
                    break;
                default:
                    return null;
            }
        }

        return hasFixedText && hasNumber ? new Regex(pattern.Append(@"\z").ToString(), RegexOptions.CultureInvariant) : null;
    }

    public static string LabelOf(uint row)
    {
        foreach (var (r, label) in KnownTalkRows)
        {
            if (r == row)
            {
                return label;
            }
        }

        return string.Empty;
    }
}
