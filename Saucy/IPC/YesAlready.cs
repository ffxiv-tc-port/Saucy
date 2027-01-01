using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using System;
using System.Collections.Generic;
namespace Saucy.IPC;

internal static class YesAlready
{
    private const string InternalName = "YesAlready";

    /// <summary><c>Func&lt;string, int, bool&gt;</c>：把 YesAlready 的單一個功能暫停幾毫秒，時間到它自己恢復。</summary>
    private const string PauseBotherChannel = "YesAlready.PauseBother";

    /// <summary>YesAlready 選 SelectIconString 清單選項的那個功能（它的類別簡名）。</summary>
    private const string ListSelectionFeature = "SelectIconString";

    /// <summary>YesAlready 選 SelectString 選單選項的那個功能（它的類別簡名）。</summary>
    private const string SelectStringFeature = "SelectString";

    /// <summary>YesAlready 在仙人仙彩購票面板 PostSetup 當下送號碼的那個功能（它的類別簡名）。</summary>
    private const string LotteryWeeklyInputFeature = "LotteryWeeklyInput";

    /// <summary>YesAlready 依文字規則按 SelectYesno「是」的那個功能（它的類別簡名）；它在確認框 PostSetup 當下就按。</summary>
    private const string SelectYesnoFeature = "SelectYesno";

    /// <summary>YesAlready 依目標名稱規則翻 Talk 對話框的那個功能（它的類別簡名）；它在 Talk 的 PostUpdate 每幀判斷。</summary>
    private const string TalkFeature = "Talk";

    /// <summary>YesAlready 把幻卡回收張數拉滿並按「回收」的那個功能（它的類別簡名）；它在確認框 PostSetup 當下就按。</summary>
    private const string ShopCardDialogFeature = "ShopCardDialog";

    private static ICallGateSubscriber<string, int, bool>? pauseBotherSubscriber;

    /// <summary>不寫結果 log 的呼叫端，回 false 時每個功能只寫一次。</summary>
    private static readonly HashSet<string> notPausedLogged = [];

    // 對方回 false 分不出「本來就沒啟用」和「找不到這個名字」，照舊當成不會按；log 要讓後者看得出來。
    private static string NotPausedText(string feature) =>
        $"YesAlready 回報沒有暫停——該功能本來就沒啟用，或 YesAlready 已改了功能名稱（Saucy 用的是「{feature}」，對不上時 Saucy 無法讓它讓位）";

    /// <summary>請 YesAlready 在這段時間不要選 SelectIconString 清單選項。只在 framework 執行緒呼叫。</summary>
    /// <returns>true＝確定這段時間它不會選（已暫停、該功能本來就關著、或它根本沒載入）；false＝問不到，不能這樣假設。</returns>
    /// <remarks>對方回 false 的意思是「找不到這個功能或它本來就關著」；功能若被改名，這個判斷會失準。</remarks>
    public static bool TryPauseListSelection(int milliseconds) =>
        TryPauseFeature(ListSelectionFeature, "清單選項", milliseconds);

    /// <summary>同 <see cref="TryPauseListSelection"/>，對象換成 SelectString 選單（例如仙人仙彩發放員的「要做什麼？」）。</summary>
    public static bool TryPauseSelectString(int milliseconds) =>
        TryPauseFeature(SelectStringFeature, " SelectString 選單選項", milliseconds);

    /// <summary>同 <see cref="TryPauseListSelection"/>，對象換成 YesAlready 的仙人仙彩自動填號（開窗當下就送號碼的那個功能）。</summary>
    /// <remarks>只是限時暫停，不改使用者在 YesAlready 的設定；YesAlready 沒有 IPC 讀得到那個設定本身是開是關。</remarks>
    public static bool TryPauseLotteryWeeklyInput(int milliseconds) =>
        TryPauseFeature(LotteryWeeklyInputFeature, "仙人仙彩自動填號", milliseconds);

    /// <summary>同 <see cref="TryPauseListSelection"/>，對象換成 SelectYesno 確認框；要在確認框出現<b>之前</b>呼叫才有用。</summary>
    public static bool TryPauseSelectYesno(int milliseconds) =>
        TryPauseFeature(SelectYesnoFeature, "是／否確認框", milliseconds);

    /// <summary>同 <see cref="TryPauseListSelection"/>，對象換成幻卡回收確認框；要在確認框出現<b>之前</b>呼叫才有用。</summary>
    public static bool TryPauseShopCardDialog(int milliseconds) =>
        TryPauseFeature(ShopCardDialogFeature, "幻卡回收確認框", milliseconds);

    /// <summary>同 <see cref="TryPauseListSelection"/>，對象換成 Talk 對話框；它每幀都判斷，所以要在按之前、而且持續續期。</summary>
    /// <param name="logOutcome">false＝不寫結果 log（每幾百毫秒續期一次的呼叫端自己決定何時寫）。</param>
    public static bool TryPauseTalk(int milliseconds, bool logOutcome) =>
        TryPauseFeature(TalkFeature, " Talk 對話框", milliseconds, logOutcome);

    public static bool IsLoaded =>SubscriptionManager.IsLoaded(InternalName);

    private static bool TryPauseFeature(string feature, string label, int milliseconds, bool logOutcome = true)
    {
        try
        {
            pauseBotherSubscriber ??= Svc.PluginInterface.GetIpcSubscriber<string, int, bool>(PauseBotherChannel);
            var paused = pauseBotherSubscriber.InvokeFunc(feature, milliseconds);
            if (logOutcome)
            {
                Svc.Log.Information($"[Saucy] 請 YesAlready 暫停{label} {milliseconds} 毫秒：{(paused ? "已暫停" : NotPausedText(feature))}");
            }
            else if (!paused && notPausedLogged.Add(feature))
            {
                Svc.Log.Information($"[Saucy] 請 YesAlready 暫停{label}：{NotPausedText(feature)}（之後同一功能不再重複寫）");
            }

            return true;
        }
        catch (IpcNotReadyError)
        {
            // 沒載入＝不會按；載入了卻沒有這個端點＝版本不明，不能假設它不會按。
            return !SubscriptionManager.IsLoaded(InternalName);
        }
        catch (Exception ex)
        {
            if (logOutcome)
            {
                Svc.Log.Information(ex, $"[Saucy] 無法請 YesAlready 暫停{label}功能");
            }

            return false;
        }
    }
}
