using Lumina.Excel;
using Saucy.Framework;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using GoldSaucerTalk = Lumina.Excel.Sheets.GoldSaucerTalk;

namespace Saucy.JumboCactpot;

/// <summary>仙人仙彩發放員、獎品兌換員的對話頁與確認框文字對照（GoldSaucerTalk）。</summary>
/// <remarks>只依賴 Lumina 與 BCL：離線驗收直接編譯這個檔。比對走 <see cref="GameTextTemplate"/>：兩邊去掉換行與空白後整句相同，不做子字串比對。</remarks>
internal sealed class JumboCactpotTexts
{
    /// <summary>發放員說「抽選結果已經公佈了！請先去獎品兌換員那裡兌換獎品吧。」＝上一期還沒領獎，這次不開選單。</summary>
    public const uint ClaimFirstRow = 103;

    /// <summary>領獎時每張之間的確認框「要繼續進行交換嗎？」。</summary>
    public const uint ClaimContinueRow = 491;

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

    public JumboCactpotTexts(ExcelSheet<GoldSaucerTalk>? sheet)
    {
        talkTemplates = new Regex?[KnownTalkRows.Length];
        for (var i = 0; i < KnownTalkRows.Length; i++)
        {
            talkTemplates[i] = sheet?.GetRowOrDefault(KnownTalkRows[i].Row) is { } row ? GameTextTemplate.Build(row.Unknown0) : null;
        }

        claimContinue = sheet?.GetRowOrDefault(ClaimContinueRow) is { } yesno ? GameTextTemplate.Build(yesno.Unknown0) : null;
    }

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
