namespace Saucy.TripleTriad;

internal static unsafe class TriadUiState
{
    private static volatile bool boardVisibleSnapshot;

    /// <summary>牌組最佳化會從背景執行緒呼叫：那裡只讀框架執行緒最近一次的結果，不碰原生視窗（RunBot 每幀都會更新）。</summary>
    public static bool IsBoardVisible()
    {
        if (Svc.Framework.IsInFrameworkUpdateThread)
        {
            boardVisibleSnapshot = TriadLocalClientStructs.TryGetBoard(out var _);
        }

        return boardVisibleSnapshot;
    }

    public static bool IsResultVisible() =>
        TriadLocalClientStructs.TryGetResult(out var _);

    public static bool IsMatchRegistrationVisible() =>
        TriadLocalClientStructs.TryGetRequest(out var _);

    public static bool IsPrepDeckSelectVisible() =>
        IsDeckSelectOverlayVisible() &&
        !IsBoardVisible() &&
        !IsResultVisible();

    public static bool IsAutomationFlowActive() =>
        IsBoardVisible() ||
        IsResultVisible() ||
        IsMatchRegistrationVisible() ||
        IsPrepDeckSelectVisible();

    internal static bool IsDeckSelectOverlayVisible() =>
        TriadLocalClientStructs.TryGetSelDeck(out var _);
}
