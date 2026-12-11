using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Saucy.Framework;
using Saucy.IPC;
using System;
namespace Saucy.OutOnALimb;

/// <summary>
/// 孤樹無援會按的三種視窗（遊玩確認框、挑戰翻倍確認框、機台的開始選單）先請 YesAlready 讓開。
/// 本檔契約：只在視窗 PreSetup 認出「這一扇是 Saucy 接下來會按的」才請 YesAlready 暫停並記下位址；
/// 按的時候只按記下的那一扇。認不出、或問不到 YesAlready＝不記，Saucy 不按（交給 YesAlready 或玩家），不會同幀兩邊一起按。
/// 位址只做等值比較，從不解參；同一位址再次 PreSetup＝記下的那扇已不在，先清掉。只在 framework 執行緒呼叫。
/// 直送執行中例外：自己剛戳過機台後開的選單／確認框一律請 YesAlready 讓開、Saucy 也不按；選單請不動＝直送不開始。
/// </summary>
public unsafe partial class OutOnALimbModule
{
    private enum YieldKind : byte
    {
        None,
        PlayConfirm,
        DoubleDown
    }

    /// <summary>請 YesAlready 暫停的長度：它只在 PostSetup 判斷一次，只要涵蓋 PreSetup 到它排進去的按鈕步驟。</summary>
    private const int YieldMs = 2000;

    /// <summary>自己戳機台後這麼久內出現的選單，才算是自己叫出來的。</summary>
    private const long MenuExpectMs = 5000;

    private nint claimedYesno;
    private YieldKind claimedYesnoKind;
    private nint claimedMenu;

    /// <summary>上一次真的送出機台互動的時刻（<see cref="Environment.TickCount64"/>）；0＝這次啟用後還沒有。</summary>
    private long lastMachineInteractMs;

    private void RegisterYieldListeners()
    {
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, SelectYesnoHelper.AddonName, OnYesnoPreSetup);
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, SelectStringHelper.SelectStringAddonName, OnSelectStringPreSetup);
    }

    private void UnregisterYieldListeners()
    {
        Svc.AddonLifecycle.UnregisterListener(OnYesnoPreSetup);
        Svc.AddonLifecycle.UnregisterListener(OnSelectStringPreSetup);
        ForgetClaims();
    }

    private void ForgetClaims()
    {
        claimedYesno = nint.Zero;
        claimedYesnoKind = YieldKind.None;
        claimedMenu = nint.Zero;
        lastMachineInteractMs = 0;
    }

    private void OnYesnoPreSetup(AddonEvent type, AddonArgs args)
    {
        if (args is not AddonSetupArgs setup)
        {
            return;
        }

        var address = setup.Addon.Address;
        if (address != nint.Zero && address == claimedYesno)
        {
            claimedYesno = nint.Zero;
            claimedYesnoKind = YieldKind.None;
        }

        // 直送不按任何視窗，只請 YesAlready 別替使用者按掉開局時跳出的確認框。
        if (address != nint.Zero && IsDirectMenuWindow())
        {
            YesAlready.TryPauseSelectYesno(YieldMs);
            return;
        }

        var kind = ClassifySetupYesno(setup, out var prompt);
        if (kind == YieldKind.None && prompt != null && AutoReplayRunning)
        {
            Svc.Log.Information($"[OutOnALimb] 連續遊玩中出現的確認框開窗時認不出來，不請 YesAlready 讓開、Saucy 也不按：{Flatten(prompt)}");
        }

        if (kind == YieldKind.None || address == nint.Zero)
        {
            return;
        }

        var what = kind == YieldKind.PlayConfirm ? "遊玩確認框" : "挑戰翻倍確認框";
        if (!YesAlready.TryPauseSelectYesno(YieldMs))
        {
            HandBack(what);
            return;
        }

        claimedYesno = address;
        claimedYesnoKind = kind;
        Svc.Log.Information($"[OutOnALimb] 認出{what}，確定 YesAlready 不會按（已暫停、沒啟用或沒載入），由 Saucy 判斷要不要按");
    }

    // 只在 Saucy 接下來確實會判斷要不要按的情況下才讀內文：連續遊玩開著（遊玩確認），或自動續戰開著而且砍伐畫面開著（翻倍）。
    private YieldKind ClassifySetupYesno(AddonSetupArgs setup, out string? prompt)
    {
        prompt = null;
        var botanistOpen = LimbBoard.IsBotanistOpen;
        var replay = AutoReplayRunning && Cfg.AutoReplay && !botanistOpen;
        var doubleDown = Cfg.AutoContinue && botanistOpen;
        if (!replay && !doubleDown)
        {
            return YieldKind.None;
        }

        prompt = SelectYesnoHelper.ReadSetupPrompt(setup);
        if (SelectYesnoHelper.LooksLikeArcadeDoubleDownText(prompt))
        {
            return doubleDown ? YieldKind.DoubleDown : YieldKind.None;
        }

        return replay && LimbMachine.PromptMentionsMachine(prompt) && LimbPrompt.LooksLikePlayConfirm(prompt)
            ? YieldKind.PlayConfirm
            : YieldKind.None;
    }

    private void OnSelectStringPreSetup(AddonEvent type, AddonArgs args)
    {
        if (args is not AddonSetupArgs setup)
        {
            return;
        }

        var address = setup.Addon.Address;
        if (address != nint.Zero && address == claimedMenu)
        {
            claimedMenu = nint.Zero;
        }

        if (address != nint.Zero && IsDirectMenuWindow())
        {
            ClaimDirectSelectString();
            return;
        }

        if (address == nint.Zero || !AutoReplayRunning || !Cfg.AutoReplay || LimbBoard.IsBotanistOpen ||
            lastMachineInteractMs == 0 || Environment.TickCount64 - lastMachineInteractMs > MenuExpectMs)
        {
            return;
        }

        if (!YesAlready.TryPauseSelectString(YieldMs))
        {
            HandBack("機台選單");
            return;
        }

        claimedMenu = address;
        Svc.Log.Information("[OutOnALimb] 剛戳過機台後出現的選單：確定 YesAlready 不會選（已暫停、沒啟用或沒載入），由 Saucy 判斷要不要選");
    }

    private void HandBack(string what)
    {
        LastAction = $"無法確認 YesAlready 不會按{what}，交給它或你自己按";
        Svc.Log.Information($"[OutOnALimb] 認出{what}，但無法確認 YesAlready 不會按，Saucy 不按（交給 YesAlready 或你自己按）");
    }

    /// <summary>按確認框前：只有 PreSetup 記下的那一扇、而且種類相同才可以按。</summary>
    private bool IsClaimedYesno(nint address, YieldKind kind) =>
        address != nint.Zero && address == claimedYesno && claimedYesnoKind == kind;

    private void ConsumeYesnoClaim()
    {
        claimedYesno = nint.Zero;
        claimedYesnoKind = YieldKind.None;
    }
}
