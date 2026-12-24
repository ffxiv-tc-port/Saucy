using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using ECommons.GameHelpers;
using Saucy.Framework;
using Saucy.IPC;
using Saucy.OutOnALimb;
using System;
namespace Saucy.FinerMiner;

/// <summary>
/// 礦脈探索直送：站在陸行鳥廣場的礦脈探索機台旁，用遊戲自己的互動開局，之後不開挖掘畫面、逐包送挖掘位置（協定同孤樹無援直送，原生入口共用 <see cref="LimbDirectNative"/>）。
/// 契約：只在 framework 執行緒推進；每次執行都要使用者按開始（執行旗標不存檔），載入／進區／登入都不會自己開始；
/// 孤樹無援的直送或連續遊玩在跑就不開始，跑到一半它們開始了就中止；開局選單開窗時請 YesAlready 讓開，問不到就不開始；開局選單文字沒有礦脈探索機台名就不接手。
/// 任何中止：先停送，再請遊戲結束這一局一次（不重送），聊天欄提示原因，這次執行就停。
/// </summary>
public unsafe partial class FinerMinerModule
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

    private const long DirectApproachTimeoutMs = 10000;
    private const long DirectSceneTimeoutMs = 5000;
    private const long DirectMenuTimeoutMs = 3000;
    private const long DirectEndingTimeoutMs = 5000;
    private const long DirectCooldownMs = 1500;
    private const float DirectFallbackRange = 2.5f;
    private const string DirectInteractThrottleKey = "Saucy.FinerMiner.DirectInteract";

    /// <summary>請 YesAlready 暫停的長度：它只在 PostSetup 判斷一次。</summary>
    private const int YieldMs = 2000;

    /// <summary>自己戳機台後這麼久內出現的選單，才算是自己叫出來的。</summary>
    private const long MenuExpectMs = 5000;

    private DirectPhase directPhase;
    private long directPhaseSinceMs;
    private OreDirectGame? directGame;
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

    public bool DirectRunning => directPhase != DirectPhase.Off;

    public int DirectGamesDone { get; private set; }

    public static string? DirectUnavailableReason => LimbDirectNative.UnavailableReason;

    private static long NowMs => Environment.TickCount64;

    private int DirectGameCap => Math.Clamp(Cfg.DirectMaxGames, 1, 50);

    /// <summary>孤樹無援那邊有自動化在跑時的說明；null＝沒有。</summary>
    private static string? LimbBusyReason()
    {
        var limb = global::Saucy.Saucy.ModuleManager?.GetModule<OutOnALimbModule>();
        return limb?.DirectRunning == true ? "孤樹無援直送正在進行"
            : limb?.AutoReplayRunning == true ? "孤樹無援連續遊玩正在進行"
            : null;
    }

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

        if (LimbBusyReason() is { } busy)
        {
            NotifyDirect($"{busy}，不開始");
            return;
        }

        if (Svc.ClientState.TerritoryType != LimbMachine.ChocoboSquareTerritory)
        {
            NotifyDirect(OreMachine.IsNearHousingMachine()
                ? "房屋家具版的機台不支援，請用一般模式"
                : "只能在陸行鳥廣場的礦脈探索機台使用");
            return;
        }

        var reason = LimbDirectNative.StartCapture(OreMachine.EventId);
        if (reason != null)
        {
            NotifyDirect($"不可用：{reason}");
            return;
        }

        DirectGamesDone = 0;
        directStopAfterEnding = false;
        directStopRequest = null;
        BeginDirectApproach();
        LastAction = "直送：開始";
        Svc.Log.Information($"[FinerMiner] 直送開始：最多 {DirectGameCap} 局、每次間隔 {Cfg.DirectSwingIntervalMs} 毫秒、" +
                            $"區段 {Cfg.DirectZone}、最多翻倍 {Cfg.DirectMaxDoubles} 次、金碟幣下限 {Cfg.DirectMgpFloor}");
    }

    /// <summary>停止直送。停止鈕、急停、換區都走這裡；遊玩中先停送再請遊戲結束這一局。只在框架執行緒呼叫。</summary>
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

    /// <summary>面板停止鈕用：只記下要求，下一幀在框架更新裡才停。</summary>
    public void RequestStopDirect(string reason) => directStopRequest = reason;

    /// <summary>模組停用／插件卸載：之後不會再有每幀更新，當場收掉（能請遊戲結束這一局就請一次）。</summary>
    private void AbandonDirect(string reason)
    {
        if (directPhase == DirectPhase.Off)
        {
            return;
        }

        if (directPhase is DirectPhase.AwaitScene or DirectPhase.AwaitMenu or DirectPhase.Playing)
        {
            var cancel = LimbDirectNative.TryCancel(OreMachine.EventId);
            if (!Svc.Framework.IsFrameworkUnloading)
            {
                NotifyDirect($"因{reason}停止。" + (cancel == null ? "已請遊戲結束這一局。" : "請按機台選單的「取消」結束這一局。"));
            }

            Svc.Log.Information($"[FinerMiner] 直送因{reason}停止（{(cancel == null ? "已請遊戲結束這一局" : $"沒能請遊戲結束這一局：{cancel}")}）");
        }

        LimbDirectUiShield.Release(restore: true, reason);
        directPhase = DirectPhase.Off;
        directGame = null;
        LimbDirectNative.StopCapture(OreMachine.EventId);
    }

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
        else if (LimbBusyReason() is { } busy)
        {
            StopDirect(busy);
        }

        var now = NowMs;
        var elapsed = now - directPhaseSinceMs;
        switch (directPhase)
        {
            case DirectPhase.Approach:
                RunDirectApproach(now, elapsed);
                break;
            case DirectPhase.AwaitScene:
                if (LimbDirectNative.IsPlayScene(OreMachine.EventId))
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
                if (!LimbDirectNative.IsPlayScene(OreMachine.EventId))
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

        var mgp = OutOnALimbModule.ReadMgp();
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
        if (!OreMachine.TryFindArcadeMachine(out var machine))
        {
            FinishDirectRun("附近找不到陸行鳥廣場的礦脈探索機台");
            return;
        }

        var inRange = InteractRangeCheck.IsWithinRange(machine, "FinerMiner")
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
        if (!LimbDirectNative.IsPlayScene(OreMachine.EventId))
        {
            BeginDirectEnding("機台事件已經結束", aborted: true);
            return;
        }

        if (directMenuClaimFailed)
        {
            BeginDirectEnding("無法確認 YesAlready 不會按機台選單", aborted: true);
            return;
        }

        if (LimbBoard.IsMinerOpen)
        {
            BeginDirectEnding("挖掘畫面被打開了（有人按了選單的開始）", aborted: true);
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

        var text = OutOnALimbModule.ReadMenuText(menu);
        if (!OreMachine.TextMentionsMachine(text))
        {
            Svc.Log.Information($"[FinerMiner] 直送：開局選單裡沒有礦脈探索的機台名，選單文字：{OutOnALimbModule.Flatten(text)}");
            BeginDirectEnding("開局選單認不出是礦脈探索", aborted: true);
            return;
        }

        var fee = LimbPrompt.TryParseFee(text);
        if (fee == null)
        {
            Svc.Log.Information($"[FinerMiner] 直送：從開局選單讀不出費用，選單文字：{OutOnALimbModule.Flatten(text)}");
            BeginDirectEnding("讀不出這一局要花多少金碟幣", aborted: true);
            return;
        }

        var mgp = OutOnALimbModule.ReadMgp();
        if (mgp < 0 || mgp < fee.Value)
        {
            BeginDirectEnding(mgp < 0 ? "讀不到金碟幣持有數" : $"金碟幣 {mgp} 不夠付這一局的 {fee.Value}", aborted: true);
            return;
        }

        directFee = fee.Value;
        directMgpBefore = mgp;
        LimbDirectNative.ClearResponses();
        directGame = new(Cfg.DirectSwingIntervalMs, Cfg.DirectZone, Cfg.DirectMaxDoubles);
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

        if (!LimbDirectNative.IsPlayScene(OreMachine.EventId))
        {
            BeginDirectEnding("機台事件被結束了", aborted: true);
            return;
        }

        if (LimbBoard.IsMinerOpen)
        {
            BeginDirectEnding("挖掘畫面被打開了（有人按了選單的開始）", aborted: true);
            return;
        }

        while (LimbDirectNative.TryDequeue(out var response, out var lost))
        {
            if (lost || response == null)
            {
                BeginDirectEnding("收到的回應太多，有回應被丟掉", aborted: true);
                return;
            }

            if (response.YieldId == LimbDirectGame.YieldSwing && response.Values.Length > 5)
            {
                var v = response.Values;
                Svc.Log.Information($"[FinerMiner] 直送挖掘回應：手感 p1={v[1]}、剩餘耐久 p2={v[2]}、結束 p5={v[5]}" +
                                    $"（挖前耐久 {game.Durability}，照手感推算 {OreDirectGame.ExpectedDurability(game.Durability, v[1])}）");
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
                LastAction = $"直送：第 {DirectGamesDone + 1} 局，挖到 {game.VeinsStruck} 條、共 {game.TotalSwings} 次";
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
                var error = LimbDirectNative.TrySend(step.Code, step.Param, OreMachine.EventId);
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
                    Svc.Log.Information($"[FinerMiner] 直送第 {DirectGamesDone + 1} 局：已送出開局，等伺服器回應");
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

        var cancel = LimbDirectNative.TryCancel(OreMachine.EventId);
        LimbDirectNative.ClearResponses();
        if (cancel != null)
        {
            LimbDirectUiShield.Release(restore: true, "沒能請遊戲結束這一局");
        }

        SetDirectPhase(DirectPhase.Ending);
        var outcome = cancel == null ? "已請遊戲結束這一局" : $"沒能請遊戲結束這一局：{cancel}";
        if (!aborted)
        {
            Svc.Log.Information($"[FinerMiner] 直送收工：{reason}（{outcome}）");
            return;
        }

        var inEvent = Svc.Condition[ConditionFlag.OccupiedInQuestEvent];
        var hint = cancel == null ? "已請遊戲結束這一局。" : inEvent ? "請按機台選單的「取消」結束這一局。" : string.Empty;
        LastAction = $"直送已中止：{reason}";
        NotifyDirect($"已中止：{reason}。{hint}");
        Svc.Log.Information($"[FinerMiner] 直送中止：{reason}（{outcome}）");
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
        LimbDirectNative.StopCapture(OreMachine.EventId);
        LastAction = $"直送已停止（{reason}；完成 {DirectGamesDone} 局）";
        Svc.Log.Information($"[FinerMiner] 直送停止：{reason}（完成 {DirectGamesDone} 局）");
        if (notify)
        {
            NotifyDirect($"已停止：{reason}（完成 {DirectGamesDone} 局）");
        }
    }

    /// <summary>每局一行（不寫封包內容）；開局區段回應參數一併記下，供對照「區段＝次數」的推測。</summary>
    private void LogDirectGame(long now)
    {
        var game = directGame;
        if (game == null || directPlayStartMs == 0)
        {
            return;
        }

        var after = OutOnALimbModule.ReadMgp();
        var mgp = directMgpBefore >= 0 && after >= 0 ? $"{after - directMgpBefore:+#,0;-#,0;0}（{directMgpBefore:#,0}→{after:#,0}）" : "?";
        Svc.Log.Information($"[FinerMiner] 直送一局：區段 {game.Zone}（伺服器回 {game.ServerZoneParam}）、挖到 {game.VeinsStruck} 條、{game.TotalSwings} 次、" +
                            $"翻倍 {game.DoublesUsed} 次、費用 {directFee}、金碟幣 {mgp}、耗時 {(now - directPlayStartMs) / 1000.0:0.0} 秒、" +
                            $"每次間隔 {game.IntervalMs} 毫秒、結束：{(directEndReason.Length == 0 ? "?" : directEndReason)}");
    }

    private bool IsDirectMenuWindow() =>
        directPhase is DirectPhase.AwaitScene or DirectPhase.AwaitMenu &&
        Environment.TickCount64 - directInteractMs <= MenuExpectMs;

    private void RegisterDirectYieldListeners()
    {
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, SelectYesnoHelper.AddonName, OnDirectYesnoPreSetup);
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, SelectStringHelper.SelectStringAddonName, OnDirectSelectStringPreSetup);
    }

    private void UnregisterDirectYieldListeners()
    {
        Svc.AddonLifecycle.UnregisterListener(OnDirectYesnoPreSetup);
        Svc.AddonLifecycle.UnregisterListener(OnDirectSelectStringPreSetup);
    }

    // 直送不按任何視窗，只請 YesAlready 別替使用者按掉開局時跳出的確認框。
    private void OnDirectYesnoPreSetup(AddonEvent type, AddonArgs args)
    {
        if (args is AddonSetupArgs setup && setup.Addon.Address != nint.Zero && IsDirectMenuWindow())
        {
            YesAlready.TryPauseSelectYesno(YieldMs);
        }
    }

    private void OnDirectSelectStringPreSetup(AddonEvent type, AddonArgs args)
    {
        if (args is not AddonSetupArgs setup || setup.Addon.Address == nint.Zero || !IsDirectMenuWindow())
        {
            return;
        }

        if (YesAlready.TryPauseSelectString(YieldMs))
        {
            directMenuClaimed = true;
        }
        else
        {
            directMenuClaimFailed = true;
        }
    }

    private static void NotifyDirect(string message) => Svc.Chat.Print("[Saucy] 礦脈探索直送：" + message);
}
