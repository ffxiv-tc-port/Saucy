using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using ECommons.LanguageHelpers;
using Saucy.Framework;
using Saucy.IPC;

namespace Saucy.JumboCactpot;

/// <summary>「自動確認購買」：只在 <see cref="Configuration.JumboCactpotAutoConfirmPurchase"/> 勾了時，替使用者按 Saucy 剛填的那個號碼的購買確認，
/// 以及接著的「要不要再買一次？」。</summary>
/// <remarks>
/// 契約：只在 framework 執行緒呼叫；跨幀只留確認框位址做等值比較，按前照名字重找。
/// 🔴 YesAlready 在確認框 PostSetup 當下判斷要不要按，所以在 PreSetup 認出是預期的那一扇才請它暫停；問不到就不按，聊天欄提示一次。
/// 「要不要再買一次？」只在上一張是 Saucy 自動確認的情況下才按，使用者自己按的那張之後不接手。
/// </remarks>
public unsafe partial class JumboCactpotModule
{
    private enum AutoStep : byte
    {
        None,
        Purchase,
        BuyAgain
    }

    /// <summary>填好號碼（或按下購買確認）之後，等下一扇確認框出現的期限。</summary>
    private const long AutoConfirmArmMs = 5000;

    /// <summary>請 YesAlready 暫停是／否確認框的長度，也是認領之後最晚要按下去的期限。</summary>
    private const int AutoConfirmPauseMs = 5000;

    private AutoStep armedStep;
    private long armedUntil;
    private int armedNumber;
    private nint claimedYesno;
    private AutoStep claimedStep;
    private long claimedUntil;
    private bool armedMismatchLogged;
    private bool handBackNoticed;

    private void ResetAutoConfirm()
    {
        armedStep = AutoStep.None;
        claimedYesno = 0;
        claimedStep = AutoStep.None;
        armedMismatchLogged = false;
        handBackNoticed = false;
    }

    private void ArmPurchaseConfirm(int number, long now)
    {
        if (!C.JumboCactpotAutoConfirmPurchase)
        {
            return;
        }

        if (!JumboCactpotTrail.Texts.HasPurchaseConfirmTemplate)
        {
            HandBack(AutoStep.Purchase, "the confirmation text could not be read from the game data".Loc(), "讀不到購買確認框的表文字");
            return;
        }

        armedStep = AutoStep.Purchase;
        armedNumber = number;
        armedUntil = now + AutoConfirmArmMs;
        armedMismatchLogged = false;
    }

    private void OnYesnoPreSetup(AddonEvent type, AddonArgs args)
    {
        if (args is not AddonSetupArgs setup)
        {
            return;
        }

        var address = setup.Addon.Address;
        if (address != 0 && address == claimedYesno)
        {
            claimedYesno = 0; // 同一位址又開了一扇＝認領的那扇已經不在了
        }

        if (armedStep == AutoStep.None)
        {
            return;
        }

        var now = System.Environment.TickCount64;
        if (now >= armedUntil || !C.JumboCactpotAutoConfirmPurchase)
        {
            armedStep = AutoStep.None;
            return;
        }

        var step = armedStep;
        var prompt = SelectYesnoHelper.ReadSetupPrompt(setup);
        if (!IsExpected(step, prompt))
        {
            if (!armedMismatchLogged)
            {
                armedMismatchLogged = true;
                Log($"等{Label(step)}時出現的確認框不是預期的那一扇，Saucy 不接手：{prompt.ReplaceLineEndings(" ")}");
            }

            return;
        }

        armedStep = AutoStep.None;
        if (!YesAlready.TryPauseSelectYesno(AutoConfirmPauseMs))
        {
            HandBack(step, "YesAlready could not be asked to stay out of it".Loc(), "無法確認 YesAlready 不會同時按");
            return;
        }

        claimedYesno = address;
        claimedStep = step;
        claimedUntil = now + AutoConfirmPauseMs;
        Log($"認出{Label(step)}，確定 YesAlready 不會按（已暫停、沒啟用或沒載入），由 Saucy 按「是」");
    }

    private void TickAutoConfirm(long now, bool inSaucer)
    {
        if (!inSaucer)
        {
            if (armedStep != AutoStep.None || claimedYesno != 0 || handBackNoticed)
            {
                ResetAutoConfirm();
            }

            return;
        }

        if (claimedYesno == 0)
        {
            return;
        }

        var step = claimedStep;
        if (!C.JumboCactpotAutoConfirmPurchase || now >= claimedUntil)
        {
            var stillOpen = SelectYesnoHelper.TryGetVisible(out var open) && (nint)open == claimedYesno;
            claimedYesno = 0;
            if (stillOpen)
            {
                HandBack(step, C.JumboCactpotAutoConfirmPurchase ? "it was not pressed in time".Loc() : "the option was turned off".Loc(),
                         C.JumboCactpotAutoConfirmPurchase ? "期限內沒按下去" : "選項被關掉");
            }
            else
            {
                Log($"{Label(step)}在 Saucy 按之前就關了（你或別人回答了），不再接手");
            }

            return;
        }

        if (!SelectYesnoHelper.TryGetVisibleAt(claimedYesno, out var yesno))
        {
            return;
        }

        if (!IsExpected(step, SelectYesnoHelper.GetPrompt(yesno)))
        {
            Log($"認領的確認框內文已不是{Label(step)}，Saucy 不按");
            claimedYesno = 0;
            return;
        }

        if (!SelectYesnoHelper.PressYes(yesno))
        {
            return; // 防重按守衛或還在變動：下一幀再試，期限到了就交還
        }

        claimedYesno = 0;
        if (step == AutoStep.Purchase)
        {
            Log($"Saucy 已按下 {armedNumber:D4} 號的購買確認「是」（扣金碟幣）");
            LastAction = $"已自動確認購買 {armedNumber:D4} 號";
            armedStep = AutoStep.BuyAgain;
            armedUntil = now + AutoConfirmArmMs;
            armedMismatchLogged = false;
        }
        else
        {
            Log("Saucy 已按下「要不要再買一次？」的「是」");
            LastAction = "已自動回答「要不要再買一次？」";
        }
    }

    private bool IsExpected(AutoStep step, string prompt) => step switch
    {
        AutoStep.Purchase => JumboCactpotTrail.Texts.IsPurchaseConfirmFor(prompt, armedNumber),
        AutoStep.BuyAgain => JumboCactpotTrail.Texts.IsBuyAgain(prompt),
        _ => false
    };

    /// <summary>自動確認退回手動：log 每次都寫，聊天欄每次進金碟遊樂園只提示一次。</summary>
    private void HandBack(AutoStep step, string chatReason, string logReason)
    {
        Log($"自動確認購買沒有按{Label(step)}（{logReason}），交給你自己按");
        if (handBackNoticed)
        {
            return;
        }

        handBackNoticed = true;
        var what = step == AutoStep.BuyAgain ? "\"buy another?\"".Loc() : "the purchase confirmation".Loc();
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot: auto-confirm did not press ?? (reason: ??). Please press it yourself.".Loc(what, chatReason));
    }

    private static string Label(AutoStep step) => step == AutoStep.BuyAgain ? "「要不要再買一次？」" : "購買確認框";
}
