using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using ECommons.GameHelpers;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Saucy.Framework;
using Saucy.IPC;
using System;
using System.Collections.Generic;
using System.Text;
using static ECommons.GenericHelpers;
namespace Saucy.OutOnALimb;

/// <summary>
/// 直送模式的執行流程：站在陸行鳥廣場機台旁，用遊戲自己的互動開局，之後不開砍樹畫面、逐包送砍樹動作（規格見艦隊根 docs/research/limb-direct-spec-20261211.md）。
/// 契約：只在 framework 執行緒推進；每次執行都要使用者按開始（執行旗標不存檔），載入／進區／登入都不會自己開始；
/// 執行中整段跳過介面版的自動化（停力量表、砍伐、連續遊玩），開局選單開窗時請 YesAlready 讓開，問不到就不開始。
/// 任何中止：先停送，再請遊戲結束這一局一次（不重送），聊天欄提示原因，這次執行就停。
/// 接手一局後藏起開局選單與力量表（<see cref="LimbDirectUiShield"/>）；使用者可能要自己按「取消」的出口都先顯示回來。
/// </summary>
public unsafe partial class OutOnALimbModule
{
    private enum DirectPhase
    {
        Off,
        Approach,
        AwaitScene,
        AwaitMenu,
        Playing,
        Ending,
        Cooldown
    }

    /// <summary>上一局結束後等多久還沒能開下一局就停（結算視窗、事件條件清掉都要時間）。</summary>
    private const long DirectApproachTimeoutMs = 10000;

    private const long DirectSceneTimeoutMs = 5000;
    private const long DirectMenuTimeoutMs = 3000;
    private const long DirectEndingTimeoutMs = 5000;

    /// <summary>一局結束到量金碟幣、開下一局之間的間隔。</summary>
    private const long DirectCooldownMs = 1500;

    /// <summary>問不到遊戲的互動範圍時，退回水平邊緣距離判斷的上限（公尺）。</summary>
    private const float DirectFallbackRange = 2.5f;

    private const string DirectInteractThrottleKey = "Saucy.OutOnALimb.DirectInteract";
    private const uint MgpItemId = 29;

    /// <summary>每局最多記幾行「機台窗收到介面事件」（同一扇窗同一種事件只記第一次）。</summary>
    private const int MaxUiEventLinesPerGame = 8;

    private DirectPhase directPhase;
    private long directPhaseSinceMs;
    private LimbDirectGame? directGame;
    private long directFrame;
    private long directLastSendFrame = -1;
    private long directPlayStartMs;
    private int directMgpBefore = -1;
    private int directFee = -1;
    private long directInteractMs;
    private bool directMenuClaimed;
    private bool directMenuClaimFailed;
    private bool directStopAfterEnding;
    private string directEndReason = string.Empty;
    private string? directStopRequest;
    private readonly HashSet<(string Addon, byte EventType)> directUiEventsLogged = [];
    private bool directGameReplyLogged;

    /// <summary>直送這次執行是否進行中（不寫進設定檔）。</summary>
    public bool DirectRunning => directPhase != DirectPhase.Off;

    public int DirectGamesDone { get; private set; }

    /// <summary>直送不可用的原因；null＝可用。第一次讀會解析遊戲函式，只在框架執行緒讀。</summary>
    public static string? DirectUnavailableReason => LimbDirectNative.UnavailableReason;

    /// <summary>面板上的「開始直送」。</summary>
    public void StartDirect()
    {
        if (DirectRunning)
        {
            return;
        }

        if (!Cfg.DirectMode)
        {
            LastAction = "直送模式沒有打開";
            return;
        }

        if (Svc.ClientState.TerritoryType != LimbMachine.ChocoboSquareTerritory)
        {
            NotifyDirect(LimbMachine.IsNearHousingMachine()
                ? "房屋家具版的機台不支援，請用一般模式"
                : "只能在陸行鳥廣場的孤樹無援機台使用");
            return;
        }

        if (global::Saucy.Saucy.ModuleManager?.GetModule<global::Saucy.FinerMiner.FinerMinerModule>()?.DirectRunning == true)
        {
            NotifyDirect("礦脈探索直送正在進行，不開始");
            return;
        }

        var reason = LimbDirectNative.StartCapture();
        if (reason != null)
        {
            NotifyDirect($"不可用：{reason}");
            return;
        }

        StopAutoReplay("改用直送模式");
        DirectGamesDone = 0;
        directStopAfterEnding = false;
        directStopRequest = null;
        BeginDirectApproach();
        LastAction = "直送：開始";
        Svc.Log.Information($"[OutOnALimb] 直送開始：最多 {DirectGameCap} 局、每刀間隔 {Cfg.DirectSwingIntervalMs} 毫秒、" +
                            $"區段 {Cfg.DirectZone}、最多翻倍 {Cfg.DirectMaxDoubles} 次、金碟幣下限 {Cfg.DirectMgpFloor}");
    }

    /// <summary>停止直送。面板的停止鈕、急停、換區都走這裡；遊玩中會先停送再請遊戲結束這一局。只在框架執行緒呼叫。</summary>
    public void StopDirect(string reason)
    {
        switch (directPhase)
        {
            case DirectPhase.Off:
                return;
            case DirectPhase.AwaitScene:
            case DirectPhase.AwaitMenu:
            case DirectPhase.Playing:
                BeginDirectEnding(reason, aborted: true);
                return;
            case DirectPhase.Ending:
                directStopAfterEnding = true;
                return;
            default:
                FinishDirectRun(reason);
                return;
        }
    }

    /// <summary>面板停止鈕用：只記下要求，下一幀在框架更新裡才停（請遊戲結束這一局不在繪製途中做）。</summary>
    public void RequestStopDirect(string reason) => directStopRequest = reason;

    /// <summary>模組停用／插件卸載：之後不會再有每幀更新，所以當場收掉（能請遊戲結束這一局就請一次）。</summary>
    /// <remarks>藏窗與回應收集和礦脈探索直送共用：自己沒在跑就不碰藏窗，礦脈正在收集時 Shutdown 不拆 hook。</remarks>
    private void AbandonDirect(string reason)
    {
        if (directPhase == DirectPhase.Off)
        {
            LimbDirectNative.Shutdown();
            return;
        }

        if (directPhase is DirectPhase.AwaitScene or DirectPhase.AwaitMenu or DirectPhase.Playing)
        {
            var cancel = LimbDirectNative.TryCancel();
            if (!Svc.Framework.IsFrameworkUnloading)
            {
                NotifyDirect($"因{reason}停止。" + (cancel == null ? "已請遊戲結束這一局。" : "請按機台選單的「取消」結束這一局。"));
            }

            Svc.Log.Information($"[OutOnALimb] 直送因{reason}停止（{(cancel == null ? "已請遊戲結束這一局" : $"沒能請遊戲結束這一局：{cancel}")}）");
        }

        LimbDirectUiShield.Release(restore: true, reason);
        directPhase = DirectPhase.Off;
        directGame = null;
        LimbDirectNative.Shutdown();
    }

    private int DirectGameCap => Math.Clamp(Cfg.DirectMaxGames, 1, 50);

    private static long NowMs => Environment.TickCount64;

    private void SetDirectPhase(DirectPhase phase)
    {
        directPhase = phase;
        directPhaseSinceMs = NowMs;
    }

    private void BeginDirectApproach()
    {
        directGame = null;
        directPlayStartMs = 0;
        directFee = -1;
        directMgpBefore = -1;
        directEndReason = string.Empty;
        directMenuClaimed = false;
        directMenuClaimFailed = false;
        directUiEventsLogged.Clear();
        directGameReplyLogged = false;
        SetDirectPhase(DirectPhase.Approach);
    }

    private void RunDirect()
    {
        directFrame++;
        if (directStopRequest is { } requested)
        {
            directStopRequest = null;
            StopDirect(requested);
        }

        if (!Player.Available)
        {
            StopDirect("角色不在線上");
        }
        else if (Svc.ClientState.TerritoryType != LimbMachine.ChocoboSquareTerritory)
        {
            StopDirect("離開了陸行鳥廣場");
        }

        var now = NowMs;
        var elapsed = now - directPhaseSinceMs;
        switch (directPhase)
        {
            case DirectPhase.Approach:
                RunDirectApproach(now, elapsed);
                break;
            case DirectPhase.AwaitScene:
                if (LimbDirectNative.IsPlayScene())
                {
                    SetDirectPhase(DirectPhase.AwaitMenu);
                }
                else if (elapsed > DirectSceneTimeoutMs)
                {
                    BeginDirectEnding($"跟機台互動後 {DirectSceneTimeoutMs / 1000} 秒內機台沒有開始", aborted: true);
                }

                break;
            case DirectPhase.AwaitMenu:
                RunDirectAwaitMenu(elapsed);
                break;
            case DirectPhase.Playing:
                RunDirectPlaying(now);
                break;
            case DirectPhase.Ending:
                // 結束後場景變 0xFFFF；結算視窗若讓事件條件多留一下，開下一局前的等待會再等它清掉。
                if (!LimbDirectNative.IsPlayScene())
                {
                    LimbDirectUiShield.Release(restore: false, "機台事件已結束");
                    SetDirectPhase(DirectPhase.Cooldown);
                }
                else if (elapsed > DirectEndingTimeoutMs)
                {
                    LimbDirectUiShield.Release(restore: true, "機台事件沒有結束");
                    NotifyDirect($"機台事件 {DirectEndingTimeoutMs / 1000} 秒內沒有結束，請按機台選單的「取消」。");
                    LogDirectGame(now);
                    FinishDirectRun("機台事件沒有結束", notify: false);
                }

                break;
            case DirectPhase.Cooldown:
                if (elapsed >= DirectCooldownMs)
                {
                    FinishDirectGame(now);
                }

                break;
        }

        LimbDirectUiShield.Enforce();
    }

    private void RunDirectApproach(long now, long elapsed)
    {
        if (elapsed > DirectApproachTimeoutMs)
        {
            FinishDirectRun($"{DirectApproachTimeoutMs / 1000} 秒內沒能跟機台互動");
            return;
        }

        if (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || !Player.Interactable)
        {
            return;
        }

        var mgp = ReadMgp();
        if (mgp < 0)
        {
            return;
        }

        if (mgp < Cfg.DirectMgpFloor)
        {
            FinishDirectRun($"金碟幣 {mgp} 低於設定的下限 {Cfg.DirectMgpFloor}");
            return;
        }

        // machine 只在這一幀有效，用完就丟。
        if (!LimbMachine.TryFindArcadeMachine(out var machine))
        {
            FinishDirectRun("附近找不到陸行鳥廣場的孤樹無援機台");
            return;
        }

        var inRange = InteractRangeCheck.IsWithinRange(machine, "OutOnALimb")
                      ?? ObjectHelper.GetHorizontalEdgeDistance(machine) <= DirectFallbackRange;
        if (!inRange)
        {
            FinishDirectRun("離機台太遠，請站到機台旁邊再按開始");
            return;
        }

        if (ObjectHelper.TryInteractWithObject(machine, DirectInteractThrottleKey))
        {
            directInteractMs = now;
            directMgpBefore = mgp;
            SetDirectPhase(DirectPhase.AwaitScene);
            LastAction = $"直送：跟機台互動（第 {DirectGamesDone + 1}/{DirectGameCap} 局）";
        }
    }

    private void RunDirectAwaitMenu(long elapsed)
    {
        if (!LimbDirectNative.IsPlayScene())
        {
            BeginDirectEnding("機台事件已經結束", aborted: true);
            return;
        }

        if (directMenuClaimFailed)
        {
            BeginDirectEnding("無法確認 YesAlready 不會按機台選單", aborted: true);
            return;
        }

        if (LimbBoard.IsBotanistOpen)
        {
            BeginDirectEnding("砍樹畫面被打開了（有人按了選單的開始）", aborted: true);
            return;
        }

        if (!SelectStringHelper.TryGetArcadeMenu(out var menu) || !SelectStringHelper.IsArcadeYesnoMenu(menu))
        {
            if (elapsed > DirectMenuTimeoutMs)
            {
                BeginDirectEnding("沒看到機台的開始選單", aborted: true);
            }

            return;
        }

        if (!directMenuClaimed)
        {
            BeginDirectEnding("機台選單開窗時沒能先請 YesAlready 讓開", aborted: true);
            return;
        }

        var text = ReadMenuText(menu);
        var fee = LimbPrompt.TryParseFee(text);
        if (fee == null)
        {
            Svc.Log.Information($"[OutOnALimb] 直送：從開局選單讀不出費用，選單文字：{Flatten(text)}");
            BeginDirectEnding("讀不出這一局要花多少金碟幣", aborted: true);
            return;
        }

        var mgp = ReadMgp();
        if (mgp < 0 || mgp < fee.Value)
        {
            BeginDirectEnding(mgp < 0 ? "讀不到金碟幣持有數" : $"金碟幣 {mgp} 不夠付這一局的 {fee.Value}", aborted: true);
            return;
        }

        directFee = fee.Value;
        directMgpBefore = mgp;
        LimbDirectNative.ClearResponses();
        directGame = new(Cfg.DirectSwingIntervalMs, Cfg.DirectZone, Cfg.DirectMaxDoubles, Cfg.Step);
        LimbDirectUiShield.Engage(&menu->AtkUnitBase);
        SetDirectPhase(DirectPhase.Playing);
        LastAction = $"直送：第 {DirectGamesDone + 1}/{DirectGameCap} 局開始（費用 {directFee}）";
    }

    private void RunDirectPlaying(long now)
    {
        var game = directGame;
        if (game == null)
        {
            BeginDirectEnding("內部狀態遺失", aborted: true);
            return;
        }

        if (!LimbDirectNative.IsPlayScene())
        {
            BeginDirectEnding("機台事件被結束了", aborted: true);
            return;
        }

        if (LimbBoard.IsBotanistOpen)
        {
            BeginDirectEnding("砍樹畫面被打開了（有人按了選單的開始）", aborted: true);
            return;
        }

        if (!directGameReplyLogged && LimbDirectNative.IsGameAwaitingReply())
        {
            directGameReplyLogged = true;
            Svc.Log.Information($"[OutOnALimb] 直送第 {DirectGamesDone + 1} 局：遊戲自己送出了一包、正在等回應（直送不會這樣送；機台選單或力量表被按了）");
        }

        while (LimbDirectNative.TryDequeue(out var response, out var lost))
        {
            if (lost || response == null)
            {
                BeginDirectEnding("收到的回應太多，有回應被丟掉", aborted: true);
                return;
            }

            var error = response.Scene != LimbDirectNative.PlayScene
                ? $"回應的場景是 0x{(ushort)response.Scene:X}，不是開局選單"
                : game.OnResponse(response.YieldId, response.Count, response.Values, now);
            if (error != null)
            {
                BeginDirectEnding(error, aborted: true);
                return;
            }

            if (response.YieldId == LimbDirectGame.YieldSwing)
            {
                LastAction = $"直送：第 {DirectGamesDone + 1} 局，砍倒 {game.TreesFelled} 棵、共 {game.TotalSwings} 刀";
            }
        }

        var step = game.Next(now);
        switch (step.Kind)
        {
            case LimbDirectKind.Finish:
                BeginDirectEnding(step.Reason, aborted: false);
                return;
            case LimbDirectKind.Abort:
                BeginDirectEnding(step.Reason, aborted: true);
                return;
            case LimbDirectKind.Send when directLastSendFrame != directFrame:
                var error = LimbDirectNative.TrySend(step.Code, step.Param);
                if (error != null)
                {
                    BeginDirectEnding($"沒有送出：{error}", aborted: true);
                    return;
                }

                directLastSendFrame = directFrame;
                game.MarkSent(now);
                if (step.Code == LimbDirectGame.CodeStart)
                {
                    directPlayStartMs = now;
                    Svc.Log.Information($"[OutOnALimb] 直送第 {DirectGamesDone + 1} 局：已送出開局，等伺服器回應");
                }

                return;
        }
    }

    /// <summary>停送並請遊戲結束這一局（只請一次）。中止的話這次執行在這一局收尾後就停。</summary>
    private void BeginDirectEnding(string reason, bool aborted)
    {
        directEndReason = reason;
        if (aborted)
        {
            directStopAfterEnding = true;
        }

        var cancel = LimbDirectNative.TryCancel();
        LimbDirectNative.ClearResponses();
        if (cancel != null)
        {
            LimbDirectUiShield.Release(restore: true, "沒能請遊戲結束這一局");
        }

        SetDirectPhase(DirectPhase.Ending);

        if (!aborted)
        {
            Svc.Log.Information($"[OutOnALimb] 直送收工：{reason}（{(cancel == null ? "已請遊戲結束這一局" : $"沒能請遊戲結束這一局：{cancel}")}）");
            return;
        }

        var inEvent = Svc.Condition[ConditionFlag.OccupiedInQuestEvent];
        var hint = cancel == null ? "已請遊戲結束這一局。" : inEvent ? "請按機台選單的「取消」結束這一局。" : string.Empty;
        LastAction = $"直送已中止：{reason}";
        NotifyDirect($"已中止：{reason}。{hint}");
        Svc.Log.Information($"[OutOnALimb] 直送中止：{reason}（{(cancel == null ? "已請遊戲結束這一局" : $"沒能請遊戲結束這一局：{cancel}")}）");
    }

    private void FinishDirectGame(long now)
    {
        LogDirectGame(now);
        if (directPlayStartMs != 0)
        {
            DirectGamesDone++;
        }

        if (directStopAfterEnding)
        {
            FinishDirectRun(directEndReason, notify: false);
            return;
        }

        if (DirectGamesDone >= DirectGameCap)
        {
            FinishDirectRun($"已完成 {DirectGamesDone} 局");
            return;
        }

        BeginDirectApproach();
    }

    private void FinishDirectRun(string reason, bool notify = true)
    {
        LimbDirectUiShield.Release(restore: true, reason);
        directPhase = DirectPhase.Off;
        directGame = null;
        LimbDirectNative.StopCapture();
        LastAction = $"直送已停止（{reason}；完成 {DirectGamesDone} 局）";
        Svc.Log.Information($"[OutOnALimb] 直送停止：{reason}（完成 {DirectGamesDone} 局）");
        if (notify)
        {
            NotifyDirect($"已停止：{reason}（完成 {DirectGamesDone} 局）");
        }
    }

    /// <summary>每局一行：區段、棵數、刀數、金碟幣、耗時、間隔設定、結束原因。不寫封包內容。</summary>
    private void LogDirectGame(long now)
    {
        var game = directGame;
        if (game == null || directPlayStartMs == 0)
        {
            return;
        }

        var after = ReadMgp();
        var mgp = directMgpBefore >= 0 && after >= 0 ? $"{after - directMgpBefore:+#,0;-#,0;0}（{directMgpBefore:#,0}→{after:#,0}）" : "?";
        Svc.Log.Information($"[OutOnALimb] 直送一局：區段 {game.Zone}、砍倒 {game.TreesFelled} 棵、{game.TotalSwings} 刀、" +
                            $"翻倍 {game.DoublesUsed} 次、費用 {directFee}、金碟幣 {mgp}、耗時 {(now - directPlayStartMs) / 1000.0:0.0} 秒、" +
                            $"每刀間隔 {game.IntervalMs} 毫秒、結束：{(directEndReason.Length == 0 ? "?" : directEndReason)}");
    }

    /// <summary>開局選單的說明文字：先讀文字節點，再補上 AtkValues 裡的字串。</summary>
    internal static string ReadMenuText(AddonSelectString* menu)
    {
        var builder = new StringBuilder();
        try
        {
            builder.Append(new AddonMaster.SelectString(menu).Text);
        }
        catch (Exception ex)
        {
            Svc.Log.Verbose(ex, "[OutOnALimb] SelectString text read failed");
        }

        for (var i = 0; i < Math.Min((int)menu->AtkUnitBase.AtkValuesCount, 8); i++)
        {
            var value = GetAtkValueTextOrNull(&menu->AtkUnitBase, i);
            if (!string.IsNullOrWhiteSpace(value))
            {
                builder.Append('\n').Append(value);
            }
        }

        return builder.ToString();
    }

    /// <summary>金碟幣持有數；沒登入、背包還沒載入回 -1。</summary>
    internal static int ReadMgp()
    {
        if (!Player.Available)
        {
            return -1;
        }

        var inventory = InventoryManager.Instance();
        var currency = inventory->GetInventoryContainer(InventoryType.Currency);
        if (currency == null || !currency->IsLoaded)
        {
            return -1;
        }

        return inventory->GetInventoryItemCount(MgpItemId, false, false, false);
    }

    /// <summary>開局選單開窗的時窗：自己剛跟機台互動、還在等場景或選單。</summary>
    private bool IsDirectMenuWindow() =>
        directPhase is DirectPhase.AwaitScene or DirectPhase.AwaitMenu &&
        Environment.TickCount64 - directInteractMs <= MenuExpectMs;

    private void ClaimDirectSelectString()
    {
        if (YesAlready.TryPauseSelectString(YieldMs))
        {
            directMenuClaimed = true;
        }
        else
        {
            directMenuClaimFailed = true;
        }
    }

    private void RegisterDirectUiDiag()
    {
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreReceiveEvent, SelectStringHelper.SelectStringAddonName, OnDirectUiEvent);
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreReceiveEvent, LimbBoard.AimgAddon, OnDirectUiEvent);
    }

    private void UnregisterDirectUiDiag() => Svc.AddonLifecycle.UnregisterListener(OnDirectUiEvent);

    /// <summary>只讀診斷：直送接手中，機台的開局選單或力量表收到介面事件（滑鼠、鍵盤、手把）就記一行。不擋、不改參數。</summary>
    private void OnDirectUiEvent(AddonEvent type, AddonArgs args)
    {
        try
        {
            if (directPhase is not (DirectPhase.AwaitMenu or DirectPhase.Playing or DirectPhase.Ending) ||
                args is not AddonReceiveEventArgs received)
            {
                return;
            }

            var address = args.Addon.Address;
            var name = args.AddonName;
            var label = LimbDirectUiShield.ShieldedLabel(name, address) ??
                        (directPhase == DirectPhase.AwaitMenu && address != nint.Zero ? $"{name}（藏起來之前）" : null);
            if (label == null || directUiEventsLogged.Count >= MaxUiEventLinesPerGame ||
                !directUiEventsLogged.Add((name, received.AtkEventType)))
            {
                return;
            }

            var visible = ((AtkUnitBase*)address)->IsVisible;
            Svc.Log.Information($"[OutOnALimb] 直送第 {DirectGamesDone + 1} 局：{label}收到介面事件 {(AtkEventType)received.AtkEventType}" +
                                $"（參數 {received.EventParam}、窗{(visible ? "顯示中" : "藏著")}、階段 {directPhase}）");
        }
        catch (Exception ex)
        {
            Svc.Log.Verbose(ex, "[OutOnALimb] direct UI event diag failed");
        }
    }

    private static void NotifyDirect(string message)
    {
        Svc.Chat.Print("[Saucy] 孤樹無援直送：" + message);
    }
}
