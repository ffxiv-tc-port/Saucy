using Dalamud.Plugin.Ipc;
using Saucy.Framework;
using Saucy.Framework.GoldSaucer;
using Saucy.JumboCactpot;
using Saucy.MiniCactpot;
using System;
using System.Collections.Generic;
using System.Threading;
namespace Saucy.IPC;

/// <summary>急停端點 <c>Saucy.StopAll</c>（Action&lt;string&gt;，參數是呼叫端署名，寫進記錄）。</summary>
/// <remarks>任何執行緒都可以呼叫、不會擲例外給呼叫端：在 framework 執行緒上當場停；其他執行緒只排隊，下一幀由 <see cref="ProcessPending"/> 停。
/// 停止點與 <c>/saucy stop</c> 共用 <see cref="StopNow"/>（同一份清單，含金碟導航／仙人微彩／仙人仙彩／GATE 手動觸發與定時走去活動解說員／孤樹無援連續遊玩與直送）；不改、不存設定。
/// 仙人仙彩另外關上 <see cref="JumboCactpotHalt"/>（不存檔），使用者按「解除急停」才恢復。
/// 刻意只提供停止、不提供開始：開始一律要使用者自己按。</remarks>
internal sealed class StopAllIpc : IDisposable
{
    internal const string EndpointName = "Saucy.StopAll";

    private readonly ICallGateProvider<string, object> provider;

    // 其他執行緒排進來的停止要求（呼叫端署名）；null＝沒有。
    private string? pending;

    private volatile bool disposed;

    internal StopAllIpc()
    {
        provider = Svc.PluginInterface.GetIpcProvider<string, object>(EndpointName);
        provider.RegisterAction(Request);
    }

    private void Request(string? source)
    {
        if (disposed)
        {
            return;
        }

        var label = string.IsNullOrWhiteSpace(source) ? "?" : source.Trim();
        if (Svc.Framework.IsInFrameworkUpdateThread)
        {
            StopNow(label);
            return;
        }

        Interlocked.Exchange(ref pending, label);
    }

    /// <summary>只在 framework 執行緒呼叫。</summary>
    internal void ProcessPending()
    {
        var label = Interlocked.Exchange(ref pending, null);
        if (label != null && !disposed)
        {
            StopNow(label);
        }
    }

    /// <summary>停下全部自動化並壓住目前的 GATE 時段。<c>/saucy stop</c> 與本端點共用。只在 framework 執行緒呼叫。</summary>
    /// <returns>壓到幾點；開始壓住那一步擲例外時回 null。</returns>
    /// <remarks>每個停止點各自包例外（比照卸載用的停止）：前面一點擲例外，後面的停止點與壓住照樣執行；擲例外的點各寫一行 Error，並列在急停那一行。</remarks>
    internal static DateTime? StopNow(string label)
    {
        var stopped = new List<string>();
        var failed = new List<string>();

        void Step(string name, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failed.Add(name);
                Svc.Log.Error(ex, $"[Saucy] 急停（{label}）：停止「{name}」時發生例外，其餘停止點照常執行");
            }
        }

        global::Saucy.OutOnALimb.OutOnALimbModule? limb = null;
        global::Saucy.FinerMiner.FinerMinerModule? ore = null;
        Step("偵測執行中的自動化", () =>
        {
            if (TriadRunSession.ModuleEnabled)
            {
                stopped.Add("九宮幻卡自動對戰");
            }

            if (TriadMapNavigation.IsNavigationActive)
            {
                stopped.Add("九宮幻卡 NPC 導航");
            }

            if (GoldSaucerNavigator.IsActive)
            {
                stopped.Add("金碟導航");
            }

            if (MiniCactpotAutoPlay.IsActive)
            {
                stopped.Add("仙人微彩自動遊玩");
            }

            if (JumboCactpotAutoTalk.IsActive)
            {
                stopped.Add("仙人仙彩自動對話");
            }

            if (GateScheduleAutomation.IsReturningAfterGate)
            {
                stopped.Add("GATE 結束後走回活動解說員");
            }

            if (global::Saucy.LeapOfFaith.LeapOfFaithQuickExit.IsActive)
            {
                stopped.Add("登高跳跳樂提早退出");
            }

            if (global::Saucy.LeapOfFaith.Pathing.LeapRouteSession.IsActive || global::Saucy.LeapOfFaith.Pathing.LeapRouteSession.FallbackActive)
            {
                stopped.Add("登高跳跳樂預算路線");
            }
            else if (C.GoldSaucerGates.LeapOfFaithAutoMovement && global::Saucy.LeapOfFaith.LeapOfFaithDetection.IsActive &&
                     !global::Saucy.LeapOfFaith.Pathing.LeapRouteSession.LegacyHalted)
            {
                stopped.Add("登高跳跳樂自動移動（這一場）");
            }

            limb = global::Saucy.Saucy.ModuleManager?.GetModule<global::Saucy.OutOnALimb.OutOnALimbModule>();
            if (limb?.AutoReplayRunning == true)
            {
                stopped.Add("孤樹無援連續遊玩");
            }

            if (limb?.DirectRunning == true)
            {
                stopped.Add("孤樹無援直送");
            }

            ore = global::Saucy.Saucy.ModuleManager?.GetModule<global::Saucy.FinerMiner.FinerMinerModule>();
            if (ore?.DirectRunning == true)
            {
                stopped.Add("礦脈探索直送");
            }
        });

        // 無論旗標如何都走一次：每個停止點都是冪等的，而且只收自己發起的導航與 AI。
        Step("九宮幻卡自動化", () => TriadRunSession.StopAllAutomation(announce: false));
        Step("金碟導航", () => GoldSaucerNavigator.Cancel());
        Step("仙人微彩自動遊玩", () => MiniCactpotAutoPlay.Cancel());
        Step("仙人仙彩自動對話、自動確認購買與自動領獎", () => JumboCactpotHalt.Engage(label));
        Step("GATE 手動觸發", () =>
        {
            if (GateScheduleAutomation.CancelManualTriggers())
            {
                stopped.Add("GATE 手動觸發的移動／報名");
            }
        });
        Step("定時走去活動解說員", () =>
        {
            if (GateScheduleAutomation.StopScheduledCoordinatorWalk())
            {
                stopped.Add("定時走去活動解說員");
            }
        });
        Step("登高跳跳樂預算路線", () => global::Saucy.LeapOfFaith.Pathing.LeapRouteSession.Stop($"急停（{label}）"));
        Step("孤樹無援連續遊玩", () => limb?.StopAutoReplay($"停止全部自動化（{label}）"));
        Step("孤樹無援直送", () => limb?.StopDirect($"急停（{label}）"));
        Step("礦脈探索直送", () => ore?.StopDirect($"急停（{label}）"));
        Step("仙人微彩交棒 Questionable", () =>
        {
            var mini = global::Saucy.Saucy.ModuleManager?.GetModule<MiniCactpotModule>();
            if (mini?.CancelQuestionableHandOff($"急停（{label}）") == true)
            {
                stopped.Add("仙人微彩交棒 Questionable 的待辦");
            }
        });

        DateTime? holdUntil = null;
        Step("壓住 GATE 時段", () => holdUntil = GateEmergencyHold.Begin(DateTime.Now));
        var what = stopped.Count == 0 ? "沒有偵測到執行中的自動化（各停止點仍走過一次）" : "已停止 " + string.Join("、", stopped);
        var hold = holdUntil is { } until
            ? $"GATE 定時流程與 GATE 模組壓到 {until:HH:mm} 不自動重新開始（手動按開始即解除）"
            : "沒能壓住 GATE 時段";
        var failures = failed.Count == 0 ? "" : $"；擲例外的停止點：{string.Join("、", failed)}";
        Svc.Log.Information($"[Saucy] 收到急停（{label}）：{what}；{hold}{failures}。");
        return holdUntil;
    }

    public void Dispose()
    {
        disposed = true;
        provider.UnregisterAction();
    }
}
