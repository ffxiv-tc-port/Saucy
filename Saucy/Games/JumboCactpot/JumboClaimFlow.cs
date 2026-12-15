using System;
using System.Collections.Generic;

namespace Saucy.JumboCactpot;

/// <summary>
/// 仙人仙彩「自動領獎」的判斷：使用者自己跟獎品兌換員對話的這一趟裡，開獎結果視窗出現就按「關閉」、「要繼續進行交換嗎？」按「是」。
/// 純邏輯、不碰遊戲；呼叫端每幀餵 <see cref="Frame"/>，照回傳的 <see cref="Action"/> 去按，按完回報結果。
/// </summary>
/// <remarks>
/// 契約：只在 framework 執行緒用；位址只做等值比較。每扇開獎結果視窗最多按一次「關閉」；確認框只按在 PreSetup 認領、而且 YesAlready 讓開的那一扇。
/// 一趟＝一段對話：對話結束、急停、選項關掉或你移動就結束；載入時已在進行的對話不接手。
/// </remarks>
internal sealed class JumboClaimFlow
{
    public enum Action
    {
        None,
        CloseRewardList,
        PressContinue
    }

    public enum CloseResult
    {
        Pressed,
        NotYet,
        ButtonMissing
    }

    public enum Target
    {
        RewardList,
        Continue
    }

    public enum Reason
    {
        YesAlreadyNotAsked,
        NotPressedInTime,
        CloseButtonMissing,
        CloseDidNotWork,
        Moved,
        OptionOff
    }

    /// <param name="StepBack">true＝這一趟就此結束（<paramref name="What"/> 不用）；false＝只有這一扇不按。</param>
    public readonly record struct Notice(Target What, Reason Why, bool StepBack);

    /// <param name="InConversation">在金碟遊樂園、事件中、而且選中的是獎品兌換員。</param>
    /// <param name="RewardList">可見且就緒的開獎結果視窗位址，沒有是 0。</param>
    /// <param name="Yesno">可見且就緒的確認框位址，沒有是 0；<paramref name="YesnoIsContinue"/> 是它的內文比對結果。</param>
    /// <param name="PlayerX">角色水平座標；讀不到給 NaN（不判移動）。</param>
    public readonly record struct Frame(
        long Now,
        bool InConversation,
        bool OptionOn,
        bool Halted,
        float PlayerX,
        float PlayerZ,
        nint RewardList,
        nint Yesno,
        bool YesnoIsContinue);

    /// <summary>開獎結果視窗就緒後等這麼久才按「關閉」。</summary>
    public const long RewardSettleMs = 800;

    /// <summary>按了「關閉」之後這麼久視窗還在，就交給你自己關。</summary>
    public const long RewardCloseTimeoutMs = 3000;

    /// <summary>認領的確認框出現後等這麼久才按「是」。</summary>
    public const long ContinueSettleMs = 500;

    /// <summary>請 YesAlready 暫停是／否確認框的長度，也是認領之後最晚要按下去的期限。</summary>
    public const int ContinuePauseMs = 5000;

    /// <summary>水平位移超過這個值＝你動了。</summary>
    public const float MoveTolerance = 0.5f;

    private bool primed;
    private bool conversationSeen;
    private bool haltBlocked;
    private bool handBackNoticed;
    private float startX;
    private float startZ;
    private long startedMs;
    private long lastNow;

    private nint rewardAddress;
    private long rewardSinceMs;
    private long rewardPressedMs;
    private bool rewardDone;

    private nint claimedYesno;
    private long claimedMs;
    private bool claimedSeen;

    private int closed;
    private int answered;
    private int userClosed;
    private int userAnswered;

    public bool Active { get; private set; }

    /// <summary>上一幀是不是在跟獎品兌換員對話（PreSetup 用來決定要不要讀確認框內文）。</summary>
    public bool InConversation { get; private set; }

    /// <summary>給呼叫端寫進 log 的診斷（Information），由呼叫端取走後清空。</summary>
    public List<string> Diagnostics { get; } = [];

    /// <summary>給呼叫端印到聊天欄的退回提示，由呼叫端取走後清空；每一趟最多一則。</summary>
    public List<Notice> Notices { get; } = [];

    /// <summary>急停擋下一次接手（呼叫端照急停閘門的規則提示）；取一次就清掉。</summary>
    public bool TakeHaltBlocked()
    {
        var b = haltBlocked;
        haltBlocked = false;
        return b;
    }

    public Action Update(in Frame f)
    {
        lastNow = f.Now;
        InConversation = f.InConversation;
        if (!primed)
        {
            primed = true;
            conversationSeen = f.InConversation;
            if (conversationSeen)
            {
                Diagnostics.Add("載入時已經在跟獎品兌換員對話，這段對話不接手");
            }
        }

        if (!f.InConversation)
        {
            if (Active)
            {
                End("對話結束");
            }

            conversationSeen = false;
            return Action.None;
        }

        if (!conversationSeen)
        {
            conversationSeen = true;
            TryStart(f);
        }

        if (!Active)
        {
            return Action.None;
        }

        if (f.Halted)
        {
            End("急停");
            return Action.None;
        }

        if (!f.OptionOn)
        {
            StepBack(Reason.OptionOff, "你關掉了「自動領獎」");
            return Action.None;
        }

        if (!float.IsNaN(f.PlayerX) && !float.IsNaN(startX) &&
            MathF.Sqrt(((f.PlayerX - startX) * (f.PlayerX - startX)) + ((f.PlayerZ - startZ) * (f.PlayerZ - startZ))) > MoveTolerance)
        {
            StepBack(Reason.Moved, "你移動了");
            return Action.None;
        }

        var yes = TickContinue(f);
        var close = TickRewardList(f);
        return yes != Action.None ? yes : close;
    }

    private void TryStart(in Frame f)
    {
        if (!f.OptionOn)
        {
            return;
        }

        if (f.Halted)
        {
            haltBlocked = true;
            return;
        }

        if (f.RewardList != 0)
        {
            Diagnostics.Add("接手前開獎結果視窗就已經開著，這段對話交給你自己");
            return;
        }

        Active = true;
        startedMs = f.Now;
        startX = f.PlayerX;
        startZ = f.PlayerZ;
        handBackNoticed = false;
        rewardAddress = 0;
        rewardDone = false;
        claimedYesno = 0;
        closed = answered = userClosed = userAnswered = 0;
        Diagnostics.Add("你自己開始跟獎品兌換員對話，自動領獎接手：開獎結果視窗出現就按「關閉」、「要繼續進行交換嗎？」按「是」；對話內容的翻頁仍交給你或 YesAlready");
    }

    /// <summary>確認框 PreSetup：回 true＝呼叫端要請 YesAlready 暫停，再把結果交給 <see cref="OnContinuePause"/>。</summary>
    public bool OnYesnoSetup(nint address, bool isContinue, bool optionOn, bool halted)
    {
        if (address != 0 && address == claimedYesno)
        {
            ForgetClaim("同一位址又開了一扇，認領的那扇已經不在了");
        }

        if (!Active || !isContinue)
        {
            return false;
        }

        if (halted || !optionOn)
        {
            Diagnostics.Add("「要繼續進行交換嗎？」出現時急停中或選項已關，不認領");
            return false;
        }

        return true;
    }

    public void OnContinuePause(nint address, long now, bool paused)
    {
        if (!Active)
        {
            return;
        }

        if (!paused)
        {
            HandBack(Target.Continue, Reason.YesAlreadyNotAsked, "無法確認 YesAlready 不會同時按");
            return;
        }

        claimedYesno = address;
        claimedMs = now;
        claimedSeen = false;
        Diagnostics.Add("認出「要繼續進行交換嗎？」，確定 YesAlready 不會按（已暫停、沒啟用或沒載入），由 Saucy 按「是」");
    }

    private Action TickContinue(in Frame f)
    {
        if (claimedYesno == 0)
        {
            return Action.None;
        }

        var visible = f.Yesno == claimedYesno;
        if (f.Now - claimedMs >= ContinuePauseMs)
        {
            if (visible)
            {
                HandBack(Target.Continue, Reason.NotPressedInTime, "期限內沒按下去");
                claimedYesno = 0;
            }
            else
            {
                ForgetClaim(claimedSeen ? "在 Saucy 按之前就關了（你或別人回答了）" : "期限內一直沒看到它出現");
            }

            return Action.None;
        }

        if (!visible)
        {
            if (claimedSeen)
            {
                userAnswered++;
                ForgetClaim("在 Saucy 按之前就關了（你或別人回答了）");
            }

            return Action.None;
        }

        claimedSeen = true;
        if (!f.YesnoIsContinue)
        {
            ForgetClaim("認領的確認框內文已不是「要繼續進行交換嗎？」，Saucy 不按");
            return Action.None;
        }

        return f.Now - claimedMs >= ContinueSettleMs ? Action.PressContinue : Action.None;
    }

    /// <summary>呼叫端按下「是」成功之後呼叫。</summary>
    public void MarkContinuePressed()
    {
        if (claimedYesno == 0)
        {
            return;
        }

        claimedYesno = 0;
        answered++;
        Diagnostics.Add($"Saucy 已按下「要繼續進行交換嗎？」的「是」（這一趟第 {answered} 次）");
    }

    /// <summary>給呼叫端在按之前核對：要按的確認框位址。</summary>
    public nint ClaimedYesno => claimedYesno;

    private Action TickRewardList(in Frame f)
    {
        if (f.RewardList != rewardAddress)
        {
            if (rewardAddress != 0 && rewardPressedMs != 0)
            {
                Diagnostics.Add($"開獎結果視窗已關閉（Saucy 按「關閉」後 {(f.Now - rewardPressedMs) / 1000.0:0.0} 秒）");
            }
            else if (rewardAddress != 0)
            {
                userClosed++;
                Diagnostics.Add(rewardDone ? "開獎結果視窗已關閉（交給你之後你自己關的）" : "開獎結果視窗在 Saucy 按之前就關了（你自己關的）");
            }

            rewardAddress = f.RewardList;
            rewardSinceMs = f.Now;
            rewardPressedMs = 0;
            rewardDone = false;
            if (rewardAddress != 0)
            {
                Diagnostics.Add($"開獎結果視窗出現，{RewardSettleMs / 1000.0:0.0} 秒後由 Saucy 按「關閉」");
            }
        }

        if (rewardAddress == 0 || rewardDone)
        {
            return Action.None;
        }

        if (rewardPressedMs != 0)
        {
            if (f.Now - rewardPressedMs >= RewardCloseTimeoutMs)
            {
                rewardDone = true;
                HandBack(Target.RewardList, Reason.CloseDidNotWork, $"按了「關閉」{RewardCloseTimeoutMs / 1000} 秒後視窗仍在");
            }

            return Action.None;
        }

        return f.Now - rewardSinceMs >= RewardSettleMs ? Action.CloseRewardList : Action.None;
    }

    /// <summary>呼叫端對 <see cref="RewardListAddress"/> 試按「關閉」之後回報。</summary>
    public void MarkRewardClose(long now, CloseResult result, string detail)
    {
        if (rewardAddress == 0 || rewardDone || rewardPressedMs != 0)
        {
            return;
        }

        switch (result)
        {
            case CloseResult.Pressed:
                rewardPressedMs = now;
                closed++;
                Diagnostics.Add($"Saucy 已按下開獎結果視窗的「關閉」（這一趟第 {closed} 次）");
                break;
            case CloseResult.ButtonMissing:
                rewardDone = true;
                HandBack(Target.RewardList, Reason.CloseButtonMissing, $"找不到「關閉」按鈕（{detail}）");
                break;
        }
    }

    /// <summary>給呼叫端在按之前核對：要關的開獎結果視窗位址。</summary>
    public nint RewardListAddress => rewardAddress;

    /// <summary>急停或模組停用：結束這一趟，不提示（急停另有提示）。</summary>
    public void Abort(string why, long now)
    {
        lastNow = now;
        InConversation = false;
        conversationSeen = true;
        if (Active)
        {
            End(why);
        }
    }

    private void ForgetClaim(string why)
    {
        claimedYesno = 0;
        Diagnostics.Add($"「要繼續進行交換嗎？」{why}");
    }

    private void HandBack(Target what, Reason why, string logReason)
    {
        Diagnostics.Add($"自動領獎沒有按{Label(what)}（{logReason}），交給你自己按");
        if (handBackNoticed)
        {
            return;
        }

        handBackNoticed = true;
        Notices.Add(new Notice(what, why, false));
    }

    private void StepBack(Reason why, string logReason)
    {
        End($"退開：{logReason}");
        Notices.Add(new Notice(default, why, true));
    }

    private void End(string why)
    {
        Active = false;
        claimedYesno = 0;
        Diagnostics.Add($"自動領獎這一趟結束（{why}，{Math.Max(0, lastNow - startedMs) / 1000.0:0.0} 秒）：Saucy 按「關閉」{closed} 次、回答「要繼續進行交換嗎？」{answered} 次；" +
                        $"在 Saucy 之前被關掉的開獎結果視窗 {userClosed} 次、確認框 {userAnswered} 次");
    }

    private static string Label(Target what) => what == Target.RewardList ? "開獎結果視窗的「關閉」" : "「要繼續進行交換嗎？」的「是」";
}
