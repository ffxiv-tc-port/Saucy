using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using ECommons.GameHelpers;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Saucy.Framework;
using Saucy.IPC;
using System;
using static ECommons.GenericHelpers;

namespace Saucy.JumboCactpot;

/// <summary>
/// 仙人仙彩「自動領獎」（<see cref="Configuration.JumboCactpotAutoClaim"/>）：你自己跟獎品兌換員對話時，
/// 開獎結果視窗（LotteryWeeklyRewardList）按「關閉」、「要繼續進行交換嗎？」按「是」。判斷在 <see cref="JumboClaimFlow"/>。
/// </summary>
/// <remarks>
/// 契約：只在 framework 執行緒、由 <see cref="JumboCactpotModule"/> 呼叫；視窗每幀照名字重找，跨幀只留位址做等值比較、從不解參。
/// 🔴 確認框照自動確認購買的做法：PreSetup 認出是「要繼續」才請 YesAlready 暫停，問不到就不按。
/// 刻意不請任何插件讓開開獎結果視窗：艦隊裡沒有別的插件會按它（YesAlready 只處理購票面板）。不找 NPC、不走過去、不翻對話頁。
/// </remarks>
internal static unsafe class JumboCactpotAutoClaim
{
    private const string RewardListAddonName = "LotteryWeeklyRewardList";

    /// <summary>開獎結果視窗唯一的按鈕（台服 .uld 根節點 49，文字 Addon 9315「關閉」）。</summary>
    private const uint CloseButtonNodeId = 49;

    private const string LogTag = "JumboCactpotAutoClaim";

    private static JumboClaimFlow flow = new();
    private static bool broken;

    public static bool IsActive => flow.Active;

    public static void Tick(long now, bool inSaucer)
    {
        if (broken)
        {
            return;
        }

        try
        {
            TickCore(now, inSaucer);
        }
        catch (Exception ex)
        {
            Fail(ex, "每幀判斷");
        }
    }

    private static void TickCore(long now, bool inSaucer)
    {
        var inConversation = inSaucer &&
                             (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.OccupiedInEvent]) &&
                             Svc.Targets.Target?.BaseId == JumboCactpotTrail.PrizeExchangeId;
        nint reward = 0, yesnoAddress = 0;
        var isContinue = false;
        if (inConversation)
        {
            reward = (nint)FindRewardList(0);
            if (SelectYesnoHelper.TryGetVisible(out var yesno))
            {
                yesnoAddress = (nint)yesno;
                isContinue = JumboCactpotTrail.Texts.IsClaimContinue(SelectYesnoHelper.GetPrompt(yesno));
            }
        }

        var position = Player.Available ? Player.Position : new System.Numerics.Vector3(float.NaN);
        var action = flow.Update(new JumboClaimFlow.Frame(
            now, inConversation, C.JumboCactpotAutoClaim, JumboCactpotHalt.IsActive,
            position.X, position.Z, reward, yesnoAddress, isContinue));
        if (flow.TakeHaltBlocked())
        {
            JumboCactpotHalt.NoteBlocked("在你自己跟獎品兌換員對話時替你領獎");
        }

        switch (action)
        {
            case JumboClaimFlow.Action.CloseRewardList:
                var result = TryClose(flow.RewardListAddress, out var detail);
                flow.MarkRewardClose(now, result, detail);
                break;
            case JumboClaimFlow.Action.PressContinue:
                // 按前照名字重找同一位址、再比一次內文：認領之後這一扇可能已換成別的確認框。
                if (SelectYesnoHelper.TryGetVisibleAt(flow.ClaimedYesno, out var claimed) &&
                    JumboCactpotTrail.Texts.IsClaimContinue(SelectYesnoHelper.GetPrompt(claimed)) &&
                    SelectYesnoHelper.PressYes(claimed))
                {
                    flow.MarkContinuePressed();
                }

                break;
        }

        Flush();
    }

    public static void OnYesnoPreSetup(AddonEvent type, AddonArgs args)
    {
        if (broken || args is not AddonSetupArgs setup)
        {
            return;
        }

        try
        {
            var address = setup.Addon.Address;
            var isContinue = flow.InConversation && JumboCactpotTrail.Texts.IsClaimContinue(SelectYesnoHelper.ReadSetupPrompt(setup));
            if (isContinue)
            {
                JumboCactpotTrail.NoteClaimContinueSetup();
            }

            if (flow.OnYesnoSetup(address, isContinue, C.JumboCactpotAutoClaim, JumboCactpotHalt.IsActive))
            {
                flow.OnContinuePause(address, Environment.TickCount64, YesAlready.TryPauseSelectYesno(JumboClaimFlow.ContinuePauseMs));
            }

            Flush();
        }
        catch (Exception ex)
        {
            Fail(ex, "確認框 PreSetup");
        }
    }

    /// <summary>急停：結束這一趟（急停自己會提示）。</summary>
    public static void Cancel(string why)
    {
        flow.Abort(why, Environment.TickCount64);
        Flush();
    }

    /// <summary>模組停用：結束這一趟並重新開始判斷；之後重新啟用時正在進行的對話不接手。</summary>
    public static void Reset()
    {
        flow.Abort("仙人仙彩模組停用", Environment.TickCount64);
        Flush();
        flow = new JumboClaimFlow();
    }

    private static JumboClaimFlow.CloseResult TryClose(nint expected, out string detail)
    {
        detail = string.Empty;
        var addon = FindRewardList(expected);
        if (addon == null)
        {
            return JumboClaimFlow.CloseResult.NotYet;
        }

        var button = addon->GetComponentButtonById(CloseButtonNodeId);
        if (button == null || button->AtkResNode == null)
        {
            detail = $"節點 {CloseButtonNodeId} 不是按鈕";
            return JumboClaimFlow.CloseResult.ButtonMissing;
        }

        var label = button->ButtonTextNode != null ? button->ButtonTextNode->NodeText.GetText() : string.Empty;
        if (!JumboCactpotTrail.Texts.IsRewardListCloseLabel(label))
        {
            detail = $"節點 {CloseButtonNodeId} 的字是「{label}」，不是表上的「關閉」";
            return JumboClaimFlow.CloseResult.ButtonMissing;
        }

        if (!button->AtkResNode->IsVisible() || !AddonButton.IsEnabledSafe(button) ||
            !AddonPressGuard.TryBeginPress(RewardListAddonName, addon))
        {
            return JumboClaimFlow.CloseResult.NotYet;
        }

        return AddonButton.TryClick(addon, button) ? JumboClaimFlow.CloseResult.Pressed : JumboClaimFlow.CloseResult.NotYet;
    }

    /// <param name="address">0＝第一個可見且就緒的；否則只認這個位址。</param>
    private static AtkUnitBase* FindRewardList(nint address)
    {
        for (var i = 1; i < 100; i++)
        {
            var addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(RewardListAddonName, i).Address;
            if (addon == null)
            {
                return null;
            }

            if ((address == 0 || (nint)addon == address) && addon->IsVisible && IsAddonReady(addon))
            {
                return addon;
            }
        }

        return null;
    }

    private static void Flush()
    {
        foreach (var line in flow.Diagnostics)
        {
            Svc.Log.Information($"[{LogTag}] {line}");
        }

        flow.Diagnostics.Clear();
        foreach (var n in flow.Notices)
        {
            Svc.Chat.Print("[Saucy] " + (n.StepBack
                ? "Jumbo Cactpot: auto-claim stepped back for the rest of this conversation (??).".Loc(ReasonText(n.Why))
                : "Jumbo Cactpot: auto-claim did not press ?? (reason: ??). Please press it yourself.".Loc(
                    n.What == JumboClaimFlow.Target.RewardList ? "\"Close\" on the results window".Loc() : "\"Yes\" on \"continue exchanging?\"".Loc(),
                    ReasonText(n.Why))));
        }

        flow.Notices.Clear();
    }

    private static string ReasonText(JumboClaimFlow.Reason why) => why switch
    {
        JumboClaimFlow.Reason.YesAlreadyNotAsked => "YesAlready could not be asked to stay out of it".Loc(),
        JumboClaimFlow.Reason.NotPressedInTime => "it was not pressed in time".Loc(),
        JumboClaimFlow.Reason.CloseButtonMissing => "the Close button could not be recognised".Loc(),
        JumboClaimFlow.Reason.CloseDidNotWork => "the window stayed open after pressing Close".Loc(),
        JumboClaimFlow.Reason.Moved => "you moved".Loc(),
        _ => "the option was turned off".Loc()
    };

    /// <summary>只接得到受管理例外：停用到下次載入、只記一次，免得每幀重擲連帶跳過同一幀的填號碼。</summary>
    private static void Fail(Exception ex, string where)
    {
        broken = true;
        Svc.Log.Error(ex, $"[{LogTag}] {where}出錯，自動領獎停用到下次載入（不影響填號碼）");
        Svc.Chat.PrintError("[Saucy] " + "Jumbo Cactpot auto-claim hit an error and is off until the plugin reloads. Please close the windows yourself.".Loc());
    }
}
