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
/// <see cref="JumboCactpotHalt"/> 關著時不武裝、不認領、已認領的交還；任何沒按的情況都聊天欄提示（每次進金碟遊樂園一次）。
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

    /// <summary>等不到確認框之後，它晚到時還要提示「請自己按」的期間。</summary>
    private const long AutoConfirmLateMs = 30_000;

    private AutoStep armedStep;
    private long armedUntil;
    private int armedNumber;
    private AutoStep lateStep;
    private long lateUntil;
    private nint claimedYesno;
    private AutoStep claimedStep;
    private long claimedUntil;
    private bool handBackNoticed;

    /// <summary>清掉武裝、晚到等待與認領（不按任何視窗）。急停、模組停用、離開金碟遊樂園時呼叫。</summary>
    internal void ResetAutoConfirm()
    {
        armedStep = AutoStep.None;
        lateStep = AutoStep.None;
        claimedYesno = 0;
        claimedStep = AutoStep.None;
        handBackNoticed = false;
    }

    /// <summary>要在送出號碼<b>之前</b>呼叫：確認框可能在同一次送出裡就 setup。</summary>
    private void ArmPurchaseConfirm(int number, long now)
    {
        if (!C.JumboCactpotAutoConfirmPurchase)
        {
            return;
        }

        if (JumboCactpotHalt.IsActive)
        {
            JumboCactpotHalt.NoteBlocked("自動確認購買");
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
        lateStep = AutoStep.None;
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

        var now = System.Environment.TickCount64;
        if (armedStep == AutoStep.None)
        {
            NoticeLateArrival(setup, now);
            return;
        }

        if (!C.JumboCactpotAutoConfirmPurchase || JumboCactpotHalt.IsActive)
        {
            Log($"等{Label(armedStep)}時選項被關掉或急停，Saucy 不接手");
            armedStep = AutoStep.None;
            return;
        }

        if (now >= armedUntil)
        {
            ExpireArm(now);
            NoticeLateArrival(setup, now);
            return;
        }

        var step = armedStep;
        var prompt = SelectYesnoHelper.ReadSetupPrompt(setup);
        if (!IsExpected(step, prompt))
        {
            // 等的時候冒出別的確認框：狀況不明，這一張整個交還，不再等預期的那一扇。
            armedStep = AutoStep.None;
            Log($"等{Label(step)}時出現的確認框不是預期的那一扇：{prompt.ReplaceLineEndings(" ")}");
            HandBack(step, "a different confirmation appeared".Loc(), "出現的確認框內文對不上");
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
            if (armedStep != AutoStep.None || lateStep != AutoStep.None || claimedYesno != 0 || handBackNoticed)
            {
                ResetAutoConfirm();
            }

            return;
        }

        if (armedStep != AutoStep.None && (!C.JumboCactpotAutoConfirmPurchase || JumboCactpotHalt.IsActive))
        {
            Log($"等{Label(armedStep)}時選項被關掉或急停，Saucy 不接手");
            armedStep = AutoStep.None;
        }
        else if (armedStep != AutoStep.None && now >= armedUntil)
        {
            ExpireArm(now);
        }

        if (lateStep != AutoStep.None && now >= lateUntil)
        {
            lateStep = AutoStep.None;
        }

        if (claimedYesno == 0)
        {
            return;
        }

        var step = claimedStep;
        var halted = JumboCactpotHalt.IsActive;
        if (!C.JumboCactpotAutoConfirmPurchase || halted || now >= claimedUntil)
        {
            var stillOpen = SelectYesnoHelper.TryGetVisible(out var open) && (nint)open == claimedYesno;
            claimedYesno = 0;
            if (stillOpen)
            {
                HandBack(step,
                         halted ? "emergency stop".Loc() : C.JumboCactpotAutoConfirmPurchase ? "it was not pressed in time".Loc() : "the option was turned off".Loc(),
                         halted ? "急停" : C.JumboCactpotAutoConfirmPurchase ? "期限內沒按下去" : "選項被關掉");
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
        }
        else
        {
            Log("Saucy 已按下「要不要再買一次？」的「是」");
            LastAction = "已自動回答「要不要再買一次？」";
        }
    }

    /// <summary>武裝到期還沒看到確認框：購買確認聊天欄提示一次；「要不要再買一次？」第三張之後本來就不出現，只寫 log。
    /// 之後 <see cref="AutoConfirmLateMs"/> 內它才出現，Saucy 不按、提示請你自己按。</summary>
    private void ExpireArm(long now)
    {
        var step = armedStep;
        armedStep = AutoStep.None;
        lateStep = step;
        lateUntil = now + AutoConfirmLateMs;
        if (step == AutoStep.Purchase)
        {
            HandBack(step, "it did not appear within 5 seconds".Loc(), "5 秒內沒看到購買確認框");
        }
        else
        {
            Log($"5 秒內沒看到{Label(step)}（買完本週第三張時本來就不出現），不再等");
        }
    }

    private void NoticeLateArrival(AddonSetupArgs setup, long now)
    {
        if (lateStep == AutoStep.None || now >= lateUntil)
        {
            return;
        }

        var step = lateStep;
        if (!IsExpected(step, SelectYesnoHelper.ReadSetupPrompt(setup)))
        {
            return;
        }

        lateStep = AutoStep.None;
        HandBack(step, "it appeared after Saucy stopped waiting".Loc(), "確認框在等待期限之後才出現");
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
