using ECommons.LanguageHelpers;

namespace Saucy.JumboCactpot;

/// <summary>仙人仙彩自動化的急停閘：急停（<c>Saucy.StopAll</c>、<c>/saucy stop</c>）或導航頁「停止」之後，
/// 擋住自動對話的所有接手路徑（導航抵達、帶路站定、自己對話）、自動確認購買與自動領獎，直到使用者按「解除急停」。</summary>
/// <remarks>
/// 契約：只在 framework 執行緒呼叫；不存設定，插件重新載入就清掉。
/// 刻意不擋「購票面板開著時填號碼」：那是模組的既有功能，只在使用者自己開出面板時動作、不扣金碟幣。
/// </remarks>
internal static class JumboCactpotHalt
{
    private static bool blockedNoticeShown;

    public static bool IsActive { get; private set; }

    /// <summary>停下這一趟自動對話、清掉自動確認的武裝與認領，並關上閘門。已關著就只再清一次。</summary>
    public static void Engage(string source)
    {
        JumboCactpotAutoTalk.Cancel(announce: false);
        JumboCactpotAutoClaim.Cancel("急停");
        global::Saucy.Saucy.ModuleManager?.GetModule<JumboCactpotModule>()?.ResetAutoConfirm();
        if (IsActive)
        {
            return;
        }

        IsActive = true;
        blockedNoticeShown = false;
        Svc.Log.Information($"[JumboCactpotHalt] 急停（{source}）：仙人仙彩自動對話、自動確認購買與自動領獎暫停，等你按「解除急停」");
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot automation is on emergency stop: Saucy will not talk to the broker, pick \"join\", confirm purchases or claim prizes until you press \"Resume\" on the Jumbo Cactpot tab or the Navigation panel. Filling in the number while the ticket panel is open still works.".Loc());
    }

    /// <summary>使用者按「解除急停」。</summary>
    public static void Release()
    {
        if (!IsActive)
        {
            return;
        }

        IsActive = false;
        Svc.Log.Information("[JumboCactpotHalt] 你按了「解除急停」：仙人仙彩自動化恢復照設定運作");
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot automation resumed.".Loc());
    }

    /// <summary>閘門擋下一次接手：log 每次都寫；聊天欄每次急停只提示一次，免得忘了解除的人以為壞了。</summary>
    public static void NoteBlocked(string what)
    {
        Svc.Log.Information($"[JumboCactpotHalt] 急停中，不{what}");
        if (blockedNoticeShown)
        {
            return;
        }

        blockedNoticeShown = true;
        Svc.Chat.Print("[Saucy] " + "Jumbo Cactpot automation is still on emergency stop, so Saucy did nothing this time. Press \"Resume\" on the Jumbo Cactpot tab to turn it back on.".Loc());
    }
}
