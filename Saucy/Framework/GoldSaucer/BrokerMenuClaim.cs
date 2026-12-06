using System;
namespace Saucy.Framework.GoldSaucer;

/// <summary>發放員選單的認領：互動前請 YesAlready 暫停它的選單選項，確認它不會選才記下這段期間；
/// 只有第一次出現的時間落在期間內的選單才歸 Saucy 按（YesAlready 只在選單 setup 當下判斷要不要選）。</summary>
/// <remarks>只在 framework 執行緒呼叫；一趟（session）一份。</remarks>
internal sealed class BrokerMenuClaim(TimeSpan length, Func<int, bool> pause, Action<string> log)
{
    private DateTime? lastAttemptUtc;
    private bool failLogged;
    private DateTime? claimedFromUtc;
    private DateTime? claimedUntilUtc;

    /// <summary>每半個認領長度最多問一次：問不到時不會每幀重打 IPC，連續認領也不會中斷。</summary>
    public void Renew(DateTime now)
    {
        if (lastAttemptUtc is { } tried && now - tried < length / 2)
        {
            return;
        }

        lastAttemptUtc = now;
        if (!pause((int)length.TotalMilliseconds))
        {
            if (!failLogged)
            {
                failLogged = true;
                log("無法確認 YesAlready 不會選發放員的選單，這一扇交給你自己選");
            }

            return;
        }

        // 連續認領時保留最早的起點：YesAlready 的暫停取 max，中間沒有斷過。
        if (claimedUntilUtc is not { } until || until <= now)
        {
            claimedFromUtc = now;
        }

        claimedUntilUtc = now + length;
    }

    /// <summary>第一次看到這扇選單的時間落在認領期間內＝它 setup 時 YesAlready 的選項正暫停著，之後也不會再判斷它。</summary>
    public bool Covers(DateTime menuSeenUtc) =>
        claimedFromUtc is { } from && claimedUntilUtc is { } until &&
        menuSeenUtc >= from && menuSeenUtc <= until;

    /// <summary>此刻仍在認領期間內（YesAlready 的選項還暫停著）：按下去的那一刻也要在期間內。</summary>
    public bool IsActiveAt(DateTime now) =>
        claimedFromUtc is { } from && claimedUntilUtc is { } until && now >= from && now <= until;
}
