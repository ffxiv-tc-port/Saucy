using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Saucy.Framework;
using System;
using TcUiKit;

namespace Saucy.LeapOfFaith.Pathing;

/// <summary>登高跳跳樂預算路線的本次執行：使用者按開始才跑、不存檔，離開關卡或急停就結束。只在 framework 執行緒呼叫。</summary>
/// <remarks>預算路線不能用時（<see cref="Autopilot.FallbackRequested"/>），這一場改由 <see cref="LeapOfFaithAutomation"/> 的舊移動接手，直到離開關卡或停止。</remarks>
internal static class LeapRouteSession
{
    private static readonly Movement movement = new();
    private static Autopilot? autopilot;
    private static ushort roundContent;
    private static ushort fallbackContent;
    private static ushort haltedContent;

    private static Autopilot Pilot => autopilot ??= new Autopilot(movement);

    /// <summary>預算路線正在接管移動。</summary>
    public static bool IsActive => autopilot?.Active == true;

    /// <summary>這一場已退回舊的盡力而為移動。</summary>
    public static bool FallbackActive => fallbackContent != 0 && fallbackContent == CourseReader.ContentId;

    /// <summary>這一場被停止／急停過（只給介面顯示）；下一場或按開始就清掉。</summary>
    public static bool StoppedThisRound => haltedContent != 0 && haltedContent == CourseReader.ContentId;

    public static bool CanStart => !IsActive && CourseReader.IsLeapTerritory(Svc.ClientState.TerritoryType) && CourseReader.ContentId != 0;

    public static void Start()
    {
        if (!CanStart)
            return;

        fallbackContent = 0;
        haltedContent = 0;
        if (!PreciseMovement.IsReady)
        {
            fallbackContent = CourseReader.ContentId;
            Svc.Chat.Print("[Saucy] 登高跳跳樂：移動接管沒有就緒（特徵碼對不上），這一場改用舊的簡易移動（朝獎盃走、定時跳）。要停請用 /saucy stop 或面板的停止鈕。");
            return;
        }

        // 現場讀碰撞（讀未驗證的碰撞版面＋寫 ForcedStreamingSphere）等使用者裁記憶體寫入計畫；裁定前不論設定值都不走。
        Pilot.AllowLiveCapture = false;
        Pilot.Start();
    }

    /// <summary>停下預算路線，也結束這一場的退回移動。冪等。</summary>
    public static void Stop(string reason)
    {
        fallbackContent = 0;
        haltedContent = CourseReader.ContentId;
        autopilot?.Stop(reason);
    }

    public static void Tick()
    {
        var content = CourseReader.ContentId;
        if (content != roundContent)
        {
            roundContent = content;
            fallbackContent = 0;
            haltedContent = 0;
            if (content != 0)
                Pilot.BeginRound();
        }

        if (!IsActive)
            return;

        if (LeapOfFaithQuickExit.HoldsMovement)
        {
            Finish("提早退出任務等待中");
            return;
        }

        try
        {
            autopilot!.Update();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[登高跳跳樂] 預算路線執行時擲例外，改用舊做法");
            autopilot!.Stop("執行時發生錯誤", true);
        }

        if (!IsActive)
            Announce(content);
    }

    private static void Finish(string reason)
    {
        var content = CourseReader.ContentId;
        autopilot?.Stop(reason);
        Announce(content);
    }

    private static void Announce(ushort content)
    {
        var pilot = autopilot!;
        if (pilot.FallbackRequested && content != 0)
        {
            fallbackContent = content;
            Svc.Chat.Print($"[Saucy] 登高跳跳樂：預算路線不能用（{pilot.Message}），這一場改用舊的簡易移動（朝獎盃走、定時跳）。要停請用 /saucy stop 或面板的停止鈕。");
            return;
        }

        Svc.Chat.Print($"[Saucy] 登高跳跳樂預算路線：{pilot.Message}");
    }

    /// <param name="moduleEnabled">登高跳跳樂模組啟用與否：沒啟用時 <see cref="Tick"/> 不會被呼叫，按鈕停用並在列上說明。</param>
    public static void DrawControls(bool moduleEnabled)
    {
        ImGui.TextUnformatted("預算路線（自動拿獎盃並跑到終點）");
        var active = IsActive || FallbackActive;
        if (active)
        {
            if (ImGui.Button("停止預算路線##LeapRouteStop"))
                Stop("已停止");
        }
        else
        {
            using (ImRaii.Disabled(!moduleEnabled || !CanStart))
            {
                if (ImGui.Button("開始預算路線（本場）##LeapRouteStart"))
                    Start();
            }
        }

        if (TcUi.Hovered())
        {
            TcUi.Tooltip("用 SirenBox 預先算好的路線跑這一場：讀遊戲裡這一局的獎盃表，規劃拿獎盃與到終點的路線，自動走、跳、開寶箱。\n" +
                         "只在登高跳跳樂場內可按；每場都要自己按開始，進場不會自動開始（「活動解說員排程」頁勾「加入 GATE 時自動開啟對應頁面」，進場會直接打開這一頁）。\n" +
                         "自己按方向鍵就停手交還控制；/saucy stop 急停。\n" +
                         "讀不到關卡資料或路線跑不通時，這一場改用舊的簡易移動：朝看得到的獎盃或終點走、看藍色軌道起跳，沒有碰撞偵測、可能摔落（聊天欄會說明原因）。");
        }

        ImGui.SameLine();
        if (FallbackActive)
            SaucyTheme.TextMuted("已退回舊的簡易移動（這一場）");
        else if (StoppedThisRound)
            SaucyTheme.TextMuted("已停止（這一場）");
        else if (autopilot is { } pilot && pilot.Phase != LeapPhase.Idle)
            ImGui.TextUnformatted(pilot.Message);
        else if (!moduleEnabled)
            SaucyTheme.TextMuted("未啟用：先勾上面的「啟用」");
        else if (!CourseReader.IsLeapTerritory(Svc.ClientState.TerritoryType))
            SaucyTheme.TextMuted("進入登高跳跳樂後才能按");
        else if (CourseReader.ContentId == 0)
            SaucyTheme.TextMuted("關卡資料讀取中");
        else
            SaucyTheme.TextMuted("未啟動");
    }
}
