using ECommons.EzIpcManager;
using ECommons.GameHelpers;
using System;
using System.Numerics;
namespace Saucy.IPC;

[IPC(IPCNames.Vnavmesh)]
internal static class Vnavmesh
{
    public const float NpcCloseRange = 3f;

    public const float AetheryteCloseRange = 8.5f;

    [EzIPC("Nav.IsReady")]
    private static Func<bool> NavIsReadyRpc = null!;

    [EzIPC("Nav.BuildProgress")]
    private static Func<float> NavBuildProgressRpc = null!;

    [EzIPC("Nav.Reload")]
    private static Func<bool> NavReloadRpc = null!;

    [EzIPC("Nav.PathfindInProgress")]
    private static Func<bool> NavPathfindInProgressRpc = null!;

    [EzIPC("Query.Mesh.PointOnFloor")]
    private static Func<Vector3, bool, float, Vector3?> QueryMeshPointOnFloorRpc = null!;

    [EzIPC("Path.IsRunning")]
    private static Func<bool> PathIsRunningRpc = null!;

    [EzIPC("Path.Stop")]
    private static Action PathStopRpc = null!;

    [EzIPC("Nav.PathfindCancelAll")]
    private static Action NavPathfindCancelAllRpc = null!;

    [EzIPC("SimpleMove.PathfindAndMoveTo")]
    private static Func<Vector3, bool, bool> SimpleMovePathfindAndMoveToRpc = null!;

    [EzIPC("SimpleMove.PathfindAndMoveCloseTo")]
    private static Func<Vector3, bool, float, bool> SimpleMovePathfindAndMoveCloseToRpc = null!;

    [EzIPC("SimpleMove.PathfindInProgress")]
    private static Func<bool> SimpleMovePathfindInProgressRpc = null!;

    public static bool IsInstalled => SubscriptionManager.IsInitialized(IPCNames.Vnavmesh);

    public static bool IsNavReady() => IsInstalled && NavIsReadyRpc();

    public static float GetBuildProgress() =>
        IsInstalled && NavBuildProgressRpc.TryInvoke(out var progress) ? progress : -1f;

    public static bool IsBuildInProgress()
    {
        var progress = GetBuildProgress();
        return progress is >= 0f and < 1f;
    }

    public static void TryEnsureNavMeshLoading()
    {
        if (!IsInstalled || IsNavReady())
        {
            return;
        }

        // Match Henchman: poll until ready. Only kick a load when vnavmesh is not already building.
        if (IsBuildInProgress())
        {
            return;
        }

        NavReloadRpc?.TryInvoke(out var _);
    }

    public static bool ShouldDeferHeavyWork() =>
        IsInstalled && (!IsNavReady() || IsBuildInProgress() || IsPathfindInProgress());

    /// Navmesh build/load, path calculation, and active movement all contend with deck optimizer CPU.
    public static bool ShouldDeferDeckOptimizerWork() =>
        IsInstalled && (!IsNavReady() || IsBuildInProgress() || IsMoving());

    public static bool IsPathRunning() => IsInstalled && PathIsRunningRpc();

    public static bool IsPathfindInProgress() =>
        IsInstalled && (SimpleMovePathfindInProgressRpc() || NavPathfindInProgressRpc());

    public static bool IsMoving() => IsPathRunning() || IsPathfindInProgress();

    /// <summary>停下移動：先取消還在算的尋路（只送 <c>Path.Stop</c> 的話，算完 vnavmesh 照樣開走），再停路徑。</summary>
    public static void StopPath()
    {
        if (IsInstalled)
        {
            NavPathfindCancelAllRpc.TryInvoke();
            PathStopRpc();
        }
    }

    /// <summary>停呼叫端確定是自己送的路徑：已經在走（尋路算完）就只送 <c>Path.Stop</c>，
    /// 不連帶作廢別人排隊中的尋路；還在算路時才全域取消（vnavmesh 沒有逐筆取消）。</summary>
    public static void StopOwnPath()
    {
        if (!IsInstalled)
        {
            return;
        }

        if (!IsPathRunning() && IsPathfindInProgress())
        {
            NavPathfindCancelAllRpc.TryInvoke();
        }

        PathStopRpc();
    }

    /// <summary>收回 <paramref name="ownsPath"/> 標記為自己送的路徑：清掉標記，還在走才停；別人的路徑不碰。</summary>
    /// <returns>這次真的停了一條還在走的路徑。</returns>
    public static bool ReleaseOwnPath(ref bool ownsPath)
    {
        if (!ownsPath)
        {
            return false;
        }

        ownsPath = false;
        if (!IsMoving())
        {
            return false;
        }

        StopOwnPath();
        return true;
    }

    public static Vector3? TryGetPointOnFloor(Vector3 position, bool allowUnlandable = false, float halfExtentXz = 3f) =>
        IsInstalled && QueryMeshPointOnFloorRpc.TryInvoke(position, allowUnlandable, halfExtentXz, out var point)
            ? point
            : null;

    public static bool TryPathfindAndMoveTo(Vector3 destination, bool fly = false) =>
        IsInstalled &&
        IsNavReady() &&
        SimpleMovePathfindAndMoveToRpc.TryInvoke(destination, fly, out var started) &&
        started;

    public static bool TryPathfindAndMoveCloseTo(Vector3 destination, bool fly, float range) =>
        IsInstalled &&
        IsNavReady() &&
        SimpleMovePathfindAndMoveCloseToRpc.TryInvoke(destination, fly, range, out var started) &&
        started;

    public static bool TryMoveTo(Vector3 destination, bool fly, float closeRange = 0f)
    {
        if (closeRange > 0f && IsWithinHorizontalRange(destination, closeRange))
        {
            return true;
        }

        var started = closeRange > 0f
            ? TryPathfindAndMoveCloseTo(destination, fly, closeRange)
            : TryPathfindAndMoveTo(destination, fly);
        if (!started)
        {
            return false;
        }

        return IsMoving() || (closeRange > 0f && IsWithinHorizontalRange(destination, closeRange));
    }

    /// <summary>到達就停下 vnavmesh 目前在走的任何路徑（不分是誰送的，含全域取消算路）。
    /// 只給 GATE 場內的小遊戲用：那裡的移動整段由 Saucy 掌控；其他地方一律用 <see cref="TickOwnArrival"/>。</summary>
    public static bool TickArrivalStoppingAnyPath(Vector3 destination, float closeRange)
    {
        if (IsWithinHorizontalRange(destination, closeRange) && IsMoving())
        {
            StopPath();
        }

        return IsWithinHorizontalRange(destination, closeRange) && !IsMoving();
    }

    /// <summary>同 <see cref="TickArrivalStoppingAnyPath"/>，但到達時只停 <paramref name="ownsPath"/> 標記為自己的路徑（停了就清掉）；
    /// 別人的路徑不碰，等它停了才回報到達。</summary>
    public static bool TickOwnArrival(Vector3 destination, float closeRange, ref bool ownsPath)
    {
        if (ownsPath && IsWithinHorizontalRange(destination, closeRange) && IsMoving())
        {
            ownsPath = false;
            StopOwnPath();
        }

        return IsWithinHorizontalRange(destination, closeRange) && !IsMoving();
    }

    public static bool IsWithinHorizontalRange(Vector3 destination, float range)
    {
        var delta = Player.Position - destination;
        return (delta.X * delta.X) + (delta.Z * delta.Z) <= range * range;
    }
}
