using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Network;
using System;
using System.Collections.Generic;
using System.Threading;
using EventHandler = FFXIVClientStructs.FFXIV.Client.Game.Event.EventHandler;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
namespace Saucy.OutOnALimb;

/// <summary>伺服器回應的複本（只有整數，不留任何原生指標）。</summary>
internal sealed record LimbYieldResponse(short Scene, byte YieldId, int Count, int[] Values);

/// <summary>
/// 直送模式碰原生層的全部入口：送出走遊戲自己的 SendEventYield（不寫死 opcode）、結束走 CS <c>EventHandler.CancelInteraction</c>、
/// 結果讀 CS <c>PacketDispatcher.HandleEventYieldPacket</c> 的只讀 hook（照原參數呼叫原函式）。
/// 契約：送出／結束／查場景只在 framework 執行緒呼叫，handler 每次當場用 <c>GetEventHandlerById</c> 重取、絕不跨幀保存；
/// 每次送出與結束前同一幀確認網路模組就緒（送出物件取自 <c>Framework->NetworkModuleProxy</c>，null＝原生崩潰）。
/// hook 可能在任何執行緒被呼叫：只抄整數進加鎖佇列，不用 EzThrottler／TaskManager，例外不逸出。
/// 任一位址解不到或交叉驗證不符＝直送停用（<see cref="UnavailableReason"/>），模組其他功能照常。
/// 礦脈探索直送共用本檔（同一協定、同一 handler 類別）：各入口的 eventId 預設孤樹無援；同一時間只收一台機台的回應。
/// </summary>
internal static unsafe class LimbDirectNative
{
    internal const uint MachineEventId = 0x00240006;
    internal const short PlayScene = 0x0E;

    /// <summary>handler +0x90 的 bit0＝遊戲自己已有一包在等回應（遊戲的 yield 包裝在此時不送）。</summary>
    private const int HandlerFlagsOffset = 0x90;

    private const string SendEventYieldSignature =
        "4C 8B DC 49 89 73 18 55 41 56 41 57 49 8D AB ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? " +
        "48 33 C4 48 89 85 ?? ?? ?? ?? F6 05 ?? ?? ?? ?? 04 41 0F B6 F0 44 0F B7 F2 44 8B F9";

    /// <summary>遊戲自己的 yield 包裝；+0x25 的 E8 目標必須等於上面那支，否則停用。</summary>
    private const string YieldWrapperSignature =
        "40 53 48 83 EC 30 F6 81 90 00 00 00 01 48 8B D9 75 ?? 44 88 4C 24 20 4D 8B C8 44 0F B6 C2 " +
        "0F B7 51 78 8B 49 20 E8 ?? ?? ?? ?? 80 8B 90 00 00 00 01";

    private const int WrapperCallOffset = 0x25;
    private const int MaxCopiedValues = 16;
    private const int MaxQueued = 32;

    private delegate void HandleEventYieldDelegate(uint eventId, short scene, byte yieldId, int* values, byte count);

    private static readonly object QueueLock = new();
    private static readonly Queue<LimbYieldResponse> Responses = new();

    private static bool resolved;
    private static string? unavailableReason;
    private static delegate* unmanaged<uint, ushort, byte, uint*, byte, void> sendEventYield;
    private static Hook<HandleEventYieldDelegate>? hook;
    private static volatile bool capturing;
    private static uint captureEventId = MachineEventId;
    private static bool overflowed;
    private static int detourFailures;

    /// <summary>null＝可用；否則是給使用者看的原因。第一次讀時才解析（只在 framework 執行緒讀）。</summary>
    internal static string? UnavailableReason
    {
        get
        {
            EnsureResolved();
            return unavailableReason;
        }
    }

    private static void EnsureResolved()
    {
        if (resolved)
        {
            return;
        }

        resolved = true;
        try
        {
            unavailableReason = Resolve();
        }
        catch (Exception ex)
        {
            unavailableReason = "解析遊戲函式時發生例外";
            Svc.Log.Error(ex, "[OutOnALimb] 直送模式：解析遊戲函式時發生例外，直送停用");
        }

        Svc.Log.Information(unavailableReason == null
            ? "[OutOnALimb] 直送模式：送出函式與交叉驗證都對上、讀結果的函式已解析，可用"
            : $"[OutOnALimb] 直送模式不可用：{unavailableReason}");
    }

    private static string? Resolve()
    {
        if (!Svc.SigScanner.TryScanText(SendEventYieldSignature, out var send) || send == nint.Zero)
        {
            return "找不到送出砍樹動作的遊戲函式（改版後特徵碼對不上）";
        }

        if (!Svc.SigScanner.TryScanText(YieldWrapperSignature, out var wrapper) || wrapper == nint.Zero)
        {
            return "找不到交叉驗證用的遊戲函式（改版後特徵碼對不上）";
        }

        var call = (byte*)wrapper + WrapperCallOffset;
        if (*call != 0xE8)
        {
            return "交叉驗證用的遊戲函式形狀變了";
        }

        var target = (nint)(call + 5 + *(int*)(call + 1));
        if (target != send)
        {
            return "兩條特徵碼指到不同的函式（改版後要重新鑑識）";
        }

        if (PacketDispatcher.MemberFunctionPointers.HandleEventYieldPacket == null)
        {
            return "讀取伺服器回應的遊戲函式解析不到";
        }

        if (EventFramework.MemberFunctionPointers.GetEventHandlerById == null)
        {
            return "查詢機台事件的遊戲函式解析不到";
        }

        sendEventYield = (delegate* unmanaged<uint, ushort, byte, uint*, byte, void>)send;
        return null;
    }

    /// <summary>開始收回應（第一次呼叫時才建立 hook）。回 null＝成功；正在收另一台機台＝拒絕。只在 framework 執行緒呼叫。</summary>
    internal static string? StartCapture(uint eventId = MachineEventId)
    {
        var reason = UnavailableReason;
        if (reason != null)
        {
            return reason;
        }

        if (capturing && captureEventId != eventId)
        {
            return "另一台機台的直送正在進行";
        }

        try
        {
            hook ??= Svc.Hook.HookFromAddress<HandleEventYieldDelegate>(
                (nint)PacketDispatcher.MemberFunctionPointers.HandleEventYieldPacket, Detour);
            hook.Enable();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[OutOnALimb] 直送模式：掛讀取回應的 hook 失敗");
            return "掛讀取回應的 hook 失敗";
        }

        captureEventId = eventId;
        ClearResponses();
        capturing = true;
        return null;
    }

    /// <summary>只停自己開的收集：<paramref name="eventId"/> 不是目前收集的機台＝不動。</summary>
    internal static void StopCapture(uint eventId = MachineEventId)
    {
        if (eventId != captureEventId)
        {
            return;
        }

        captureEventId = MachineEventId;
        capturing = false;
        hook?.Disable();
        ClearResponses();
    }

    /// <summary>拆掉 hook（模組停用／卸載）。另一台機台正在收集＝不動，留給它自己的 <see cref="StopCapture"/>。</summary>
    internal static void Shutdown(uint eventId = MachineEventId)
    {
        if (capturing && captureEventId != eventId)
        {
            return;
        }

        captureEventId = MachineEventId;
        capturing = false;
        hook?.Dispose();
        hook = null;
        ClearResponses();
    }

    internal static void ClearResponses()
    {
        lock (QueueLock)
        {
            Responses.Clear();
            overflowed = false;
        }
    }

    /// <returns>false＝佇列空。<paramref name="lost"/>＝曾經因佇列滿丟掉回應（呼叫端要中止）。</returns>
    internal static bool TryDequeue(out LimbYieldResponse? response, out bool lost)
    {
        lock (QueueLock)
        {
            lost = overflowed;
            return Responses.TryDequeue(out response);
        }
    }

    private static void Detour(uint eventId, short scene, byte yieldId, int* values, byte count)
    {
        try
        {
            if (capturing && eventId == captureEventId)
            {
                var copied = values == null ? 0 : Math.Min((int)count, MaxCopiedValues);
                var copy = new int[copied];
                for (var i = 0; i < copied; i++)
                {
                    copy[i] = values[i];
                }

                lock (QueueLock)
                {
                    if (Responses.Count < MaxQueued)
                    {
                        Responses.Enqueue(new(scene, yieldId, count, copy));
                    }
                    else
                    {
                        overflowed = true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            NoteDetourFailure(ex);
        }

        try
        {
            hook?.Original(eventId, scene, yieldId, values, count);
        }
        catch (Exception ex)
        {
            NoteDetourFailure(ex);
        }
    }

    private static void NoteDetourFailure(Exception ex)
    {
        if (Interlocked.Increment(ref detourFailures) == 1)
        {
            Svc.Log.Error(ex, "[OutOnALimb] 直送模式：讀取回應的 hook 擲例外（只記這一次）");
        }
    }

    private static bool IsNetworkReady()
    {
        var framework = GameFramework.Instance();
        return framework != null && framework->IsNetworkModuleInitialized && framework->NetworkModuleProxy != null;
    }

    private static EventHandler* GetHandler(uint eventId)
    {
        var eventFramework = EventFramework.Instance();
        return eventFramework == null ? null : eventFramework->GetEventHandlerById(eventId);
    }

    private static bool InMachineEvent => Svc.Condition[ConditionFlag.OccupiedInQuestEvent];

    /// <summary>機台事件正在開局選單／遊玩場景：handler 在、場景是 0x0E、而且在事件條件中。</summary>
    internal static bool IsPlayScene(uint eventId = MachineEventId)
    {
        try
        {
            var handler = GetHandler(eventId);
            return handler != null && handler->Info.EventId.Id == eventId && handler->Scene == PlayScene && InMachineEvent;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>遊戲自己有一包在等回應（直送從不設這個旗標，所以成立＝有人按了選單或力量表）。只讀，只在 framework 執行緒呼叫。</summary>
    internal static bool IsGameAwaitingReply(uint eventId = MachineEventId)
    {
        try
        {
            var handler = GetHandler(eventId);
            return handler != null && handler->Info.EventId.Id == eventId && handler->Scene == PlayScene &&
                   (*((byte*)handler + HandlerFlagsOffset) & 1) != 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>送一包 yield。<paramref name="param"/> &lt; 0＝不帶參數。回 null＝已送出；否則是沒送的原因。只在 framework 執行緒呼叫。</summary>
    internal static string? TrySend(byte code, int param, uint eventId = MachineEventId)
    {
        if (!Svc.Framework.IsInFrameworkUpdateThread)
        {
            return "不在遊戲主執行緒";
        }

        if (sendEventYield == null || UnavailableReason != null)
        {
            return "送出函式不可用";
        }

        try
        {
            if (!IsNetworkReady())
            {
                return "網路模組沒有就緒";
            }

            var handler = GetHandler(eventId);
            if (handler == null || handler->Info.EventId.Id != eventId)
            {
                return "找不到機台事件";
            }

            if (handler->Scene != PlayScene)
            {
                return $"機台場景已不是開局選單（0x{(ushort)handler->Scene:X}）";
            }

            if (!InMachineEvent)
            {
                return "已不在機台事件中";
            }

            if ((*((byte*)handler + HandlerFlagsOffset) & 1) != 0)
            {
                return "遊戲自己有一包在等回應（可能有人按了機台選單）";
            }

            var payload = stackalloc uint[2];
            if (param < 0)
            {
                sendEventYield(eventId, (ushort)PlayScene, code, null, 0);
            }
            else
            {
                payload[0] = (uint)param;
                payload[1] = 0;
                sendEventYield(eventId, (ushort)PlayScene, code, payload, 1);
            }

            return null;
        }
        catch (InvalidOperationException)
        {
            return "遊戲函式解析不到";
        }
    }

    /// <summary>請遊戲結束機台事件（遊戲自己送 1 個結束封包）。回 null＝已請求；否則是沒請求的原因。只在 framework 執行緒呼叫。</summary>
    internal static string? TryCancel(uint eventId = MachineEventId)
    {
        if (!Svc.Framework.IsInFrameworkUpdateThread || Svc.Framework.IsFrameworkUnloading)
        {
            return "不在遊戲主執行緒";
        }

        try
        {
            if (!IsNetworkReady())
            {
                return "網路模組沒有就緒";
            }

            var handler = GetHandler(eventId);
            if (handler == null || handler->Info.EventId.Id != eventId)
            {
                return "找不到機台事件（可能已經結束）";
            }

            if (handler->Scene != PlayScene)
            {
                return $"機台場景已不是開局選單（0x{(ushort)handler->Scene:X}）";
            }

            handler->CancelInteraction();
            return null;
        }
        catch (InvalidOperationException)
        {
            return "遊戲函式解析不到";
        }
    }
}
