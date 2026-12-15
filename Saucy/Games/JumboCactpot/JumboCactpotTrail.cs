using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Saucy.Framework;
using Saucy.Framework.GoldSaucer;
using System;
using ECommons.LanguageHelpers;
using System.Collections.Generic;
using static ECommons.GenericHelpers;
using GoldSaucerTalk = Lumina.Excel.Sheets.GoldSaucerTalk;
using LuminaAddon = Lumina.Excel.Sheets.Addon;

namespace Saucy.JumboCactpot;

/// <summary>
/// 仙人仙彩的診斷足跡：跟仙人仙彩發放員或獎品兌換員對話期間，把每一頁對話、選單、確認框、開獎結果視窗的出現與關閉寫成 Information，
/// 並寫出「這一扇由誰按」。只看不按，讓實機一跑就看得出流程停在哪、在等誰。
/// </summary>
/// <remarks>
/// 契約：只在 framework 執行緒、由 <see cref="JumboCactpotModule"/> 每幀呼叫；視窗每幀重查，跨幀只留位址做等值比較、從不解參。
/// 不在對話中時只讀兩個 Condition 旗標就返回。
/// </remarks>
internal static unsafe class JumboCactpotTrail
{
    /// <summary>ENpcResident：獎品兌換員（CustomTalk CmnGscWeeklyLotUnlockTalk，仙人仙彩領獎）。</summary>
    public const uint PrizeExchangeId = 1010451;

    private const string RewardListAddonName = "LotteryWeeklyRewardList";

    private static JumboCactpotTexts? texts;

    private static bool broken;
    private static uint npc;
    private static long startedMs;
    private static int talkToken;
    private static nint menuAddress;
    private static long menuSinceMs;
    private static nint yesnoAddress;
    private static long yesnoSinceMs;
    private static string yesnoLabel = string.Empty;
    private static nint rewardAddress;
    private static long rewardSinceMs;
    private static bool panelVisible;
    private static int menus;
    private static int panels;
    private static int confirms;
    private static int buyAgains;
    private static int claimContinues;
    private static int claimContinueSetups;
    private static bool autoTalkSeen;
    private static bool menuHintShown;

    /// <summary>最後一次看到發放員說 <see cref="JumboCactpotTexts.ClaimFirstRow"/> 的時刻（<see cref="DateTime.UtcNow"/>）。</summary>
    public static DateTime? ClaimFirstSeenUtc { get; private set; }

    public static void Reset()
    {
        if (npc != 0)
        {
            End(Environment.TickCount64, "模組停用或離開金碟遊樂園");
        }
    }

    /// <summary>自己吞掉例外：診斷出錯不能連帶讓模組那一幀不填號碼；出錯一次就停用到重新載入。</summary>
    public static void Tick(JumboCactpotModule module, long now, bool inSaucer, bool panelOpen)
    {
        if (broken)
        {
            return;
        }

        try
        {
            TickCore(module, now, inSaucer, panelOpen);
        }
        catch (Exception ex)
        {
            broken = true;
            npc = 0;
            Svc.Log.Error(ex, "[JumboCactpotTrail] 仙人仙彩診斷足跡出錯，已停用到下次載入（不影響填號碼）");
        }
    }

    private static void TickCore(JumboCactpotModule module, long now, bool inSaucer, bool panelOpen)
    {
        var occupied = inSaucer &&
                       (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.OccupiedInEvent]);
        if (!occupied)
        {
            if (npc != 0)
            {
                End(now, "對話結束");
            }

            return;
        }

        if (npc == 0)
        {
            var target = Svc.Targets.Target?.BaseId ?? 0;
            if (target != GoldSaucerVenue.JumboCactpotBrokerId && target != PrizeExchangeId)
            {
                return;
            }

            Begin(target, now);
        }

        autoTalkSeen |= JumboCactpotAutoTalk.IsActive;
        TickTalk();
        TickMenu(now);
        TickYesno(module, now);
        TickRewardList(now);
        if (panelOpen != panelVisible)
        {
            panelVisible = panelOpen;
            if (panelOpen)
            {
                panels++;
            }

            Log(panelOpen ? "購票面板開啟（號碼由仙人仙彩模組填）" : "購票面板關閉");
        }
    }

    private static void Begin(uint target, long now)
    {
        npc = target;
        startedMs = now;
        talkToken = 0;
        menuAddress = 0;
        yesnoAddress = 0;
        rewardAddress = 0;
        panelVisible = false;
        menus = panels = confirms = buyAgains = claimContinues = claimContinueSetups = 0;
        autoTalkSeen = false;
        menuHintShown = false;
        Log($"開始跟{NpcLabel}對話；{GoldSaucerEventTracker.DescribeWeeklyTickets()}");
    }

    private static void End(long now, string why)
    {
        Log($"{why}（{NpcLabel}，{Seconds(now - startedMs)}）：選單 {menus} 次、購票面板 {panels} 次、購買確認 {confirms} 次、" +
            $"「要不要再買一次？」{buyAgains} 次、「要繼續進行交換嗎？」{claimContinues} 次（實際開出 {claimContinueSetups} 次，差的是顯示前就被回答掉的）");
        npc = 0;
    }

    /// <summary>「要繼續進行交換嗎？」的 PreSetup：在 PostSetup 當下就被 YesAlready 按掉的那幾扇，每幀輪詢看不到。</summary>
    public static void NoteClaimContinueSetup()
    {
        if (npc == PrizeExchangeId)
        {
            claimContinueSetups++;
        }
    }

    private static void TickTalk()
    {
        if (!TryGetVisibleAddon("Talk", out var talk) || !TryReadTalk(talk, out var token, out var nodeTexts))
        {
            talkToken = 0;
            return;
        }

        if (token == talkToken)
        {
            return;
        }

        talkToken = token;
        if (nodeTexts.Count == 0)
        {
            return;
        }

        var row = Texts.MatchTalk(nodeTexts);
        if (row == JumboCactpotTexts.ClaimFirstRow)
        {
            ClaimFirstSeenUtc = DateTime.UtcNow;
        }

        Log(row != 0
            ? $"對話頁（GoldSaucerTalk {row}）：{JumboCactpotTexts.LabelOf(row)}"
            : $"對話頁（未對照）：{Truncate(string.Join("｜", nodeTexts), 60)}");
    }

    private static void TickMenu(long now)
    {
        var address = SelectStringHelper.TryGetVisibleSelectString(out var menu) ? (nint)menu : 0;
        if (address == menuAddress)
        {
            return;
        }

        if (menuAddress != 0)
        {
            Log($"選單關閉（開了 {Seconds(now - menuSinceMs)}）");
        }

        menuAddress = address;
        menuSinceMs = now;
        if (address == 0)
        {
            return;
        }

        menus++;
        if (npc != GoldSaucerVenue.JumboCactpotBrokerId)
        {
            Log("選單出現（不是發放員的選單，Saucy 不選）");
            return;
        }

        Log($"發放員選單出現：{MenuOwner()}");
        if (!autoTalkSeen && !menuHintShown)
        {
            // 自動對話接手過的對話由它自己提示；這裡只管「整段對話都沒有自動對話」。
            menuHintShown = true;
            var reason = JumboCactpotHalt.IsActive
                ? "Jumbo Cactpot automation is on emergency stop".Loc()
                : C.PickJoinWhenYouTalk()
                    ? "no automatic talk took over this conversation (this week's three are known to be bought, or it was just cancelled)".Loc()
                    : "\"Also pick join when you talk to the broker yourself\" is off".Loc();
            Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: the automatic menu pick did not start (reason: ??). Please pick \"join\" yourself.".Loc(reason));
        }
    }

    private static void TickYesno(JumboCactpotModule module, long now)
    {
        var address = SelectYesnoHelper.TryGetVisible(out var yesno) ? (nint)yesno : 0;
        if (address == yesnoAddress)
        {
            return;
        }

        if (yesnoAddress != 0)
        {
            Log($"{yesnoLabel}關閉（開了 {Seconds(now - yesnoSinceMs)}）");
        }

        yesnoAddress = address;
        yesnoSinceMs = now;
        if (address == 0)
        {
            return;
        }

        switch (module.ClassifyYesno())
        {
            case JumboPanelFlow.YesnoKind.PurchaseConfirm:
                confirms++;
                yesnoLabel = "購買確認框";
                Log(C.JumboCactpotAutoConfirmPurchase
                    ? "購買確認框出現（扣金碟幣）：「自動確認購買」開著，只有 Saucy 剛填號碼、而且確定 YesAlready 讓開時才由 Saucy 按「是」"
                    : "購買確認框出現（扣金碟幣）：「自動確認購買」沒開，等你按「是」或「否」");
                break;
            case JumboPanelFlow.YesnoKind.BuyAgain:
                buyAgains++;
                yesnoLabel = "「要不要再買一次？」";
                Log(C.JumboCactpotAutoConfirmPurchase
                    ? "「要不要再買一次？」出現（上一張已買成）：上一張是 Saucy 自動確認的才由 Saucy 按「是」，否則等你或 YesAlready 回答"
                    : "「要不要再買一次？」出現（上一張已買成）：Saucy 不按，等你或 YesAlready 回答");
                break;
            default:
                if (Texts.IsClaimContinue(SelectYesnoHelper.GetPrompt(yesno)))
                {
                    claimContinues++;
                    yesnoLabel = "「要繼續進行交換嗎？」";
                    Log(JumboCactpotAutoClaim.IsActive
                        ? "「要繼續進行交換嗎？」出現（領獎，每張之間一次）：自動領獎進行中，Saucy 認領到就按「是」"
                        : "「要繼續進行交換嗎？」出現（領獎，每張之間一次）：Saucy 不按，等你或 YesAlready 回答");
                }
                else
                {
                    yesnoLabel = "確認框";
                    Log("確認框出現（不是仙人仙彩購買或領獎的確認框）");
                }

                break;
        }
    }

    private static void TickRewardList(long now)
    {
        var address = TryGetVisibleAddon(RewardListAddonName, out var list) ? (nint)list : 0;
        if (address == rewardAddress)
        {
            return;
        }

        if (rewardAddress != 0)
        {
            Log($"開獎結果視窗關閉（開了 {Seconds(now - rewardSinceMs)}）");
        }

        rewardAddress = address;
        rewardSinceMs = now;
        if (address != 0)
        {
            Log(JumboCactpotAutoClaim.IsActive ? "開獎結果視窗出現：自動領獎進行中，由 Saucy 按「關閉」" : "開獎結果視窗出現：Saucy 不按，等你關閉");
        }
    }

    /// <summary>發放員選單由誰選：自動對話進行中由它選（它自己會記選了沒有）；否則交給使用者，並寫出為什麼沒有自動對話。</summary>
    private static string MenuOwner() => JumboCactpotAutoTalk.IsActive
        ? "自動對話進行中，由它選「參加」"
        : $"Saucy 不選，交給你自己選（{AutoTalkState()}）";

    private static string AutoTalkState()
    {
        if (JumboCactpotAutoTalk.IsActive)
        {
            return "進行中";
        }

        if (JumboCactpotHalt.IsActive)
        {
            return "沒在跑——仙人仙彩自動化急停中";
        }

        return C.PickJoinWhenYouTalk()
            ? "沒在跑——這段對話沒有被接手（本週三張已知買完、接手前選單就開著，或剛被取消）"
            : "沒在跑——「自己跟發放員對話時也替你選『參加』」沒勾";
    }

    private static string NpcLabel => npc == PrizeExchangeId ? "獎品兌換員" : "仙人仙彩發放員";

    /// <summary>可見且就緒的第一個同名實例。</summary>
    private static bool TryGetVisibleAddon(string name, out AtkUnitBase* addon)
    {
        for (var i = 1; i < 100; i++)
        {
            addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(name, i).Address;
            if (addon == null)
            {
                return false;
            }

            if (addon->IsVisible && IsAddonReady(addon))
            {
                return true;
            }
        }

        addon = null;
        return false;
    }

    /// <summary>把 Talk 所有文字節點的原始位元組壓成指紋；指紋變了才解碼成文字（剝掉 payload）。</summary>
    private static bool TryReadTalk(AtkUnitBase* talk, out int token, out List<string> nodeTexts)
    {
        token = 0;
        nodeTexts = NoTexts;
        if (talk->UldManager.LoadedState != AtkLoadState.Loaded || talk->UldManager.NodeList == null)
        {
            return false;
        }

        var hash = unchecked((int)2166136261);
        var bytes = 0;
        for (var i = 0; i < talk->UldManager.NodeListCount; i++)
        {
            var node = talk->UldManager.NodeList[i];
            if (node == null || node->Type != NodeType.Text || !((AtkTextNode*)node)->NodeText.StringPtr.HasValue)
            {
                continue;
            }

            foreach (var b in ((AtkTextNode*)node)->NodeText.AsSpan())
            {
                hash = unchecked((hash ^ b) * 16777619);
                bytes++;
            }
        }

        if (bytes == 0)
        {
            return false;
        }

        token = hash == 0 ? 1 : hash;
        if (token == talkToken)
        {
            return true;
        }

        nodeTexts = [];
        for (var i = 0; i < talk->UldManager.NodeListCount; i++)
        {
            var node = talk->UldManager.NodeList[i];
            if (node != null && node->Type == NodeType.Text && ((AtkTextNode*)node)->NodeText.StringPtr.HasValue)
            {
                nodeTexts.Add(((AtkTextNode*)node)->NodeText.GetText());
            }
        }

        return true;
    }

    internal static JumboCactpotTexts Texts => texts ??= new JumboCactpotTexts(Svc.Data.GetExcelSheet<GoldSaucerTalk>(), Svc.Data.GetExcelSheet<LuminaAddon>());

    private static readonly List<string> NoTexts = [];

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string Seconds(long ms) => $"{ms / 1000.0:0.0} 秒";

    private static void Log(string message) => Svc.Log.Information($"[JumboCactpotTrail] {message}");
}
