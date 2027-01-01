using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ECommons.ImGuiMethods;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using Saucy.AirForce;
using Saucy.Cliffhanger;
using Saucy.Framework;
using Saucy.IPC;
using Saucy.LeapOfFaith;
using Saucy.OtherGames;
using System;
using System.Collections.Generic;
using TcUiKit;
namespace Saucy;

public unsafe partial class PluginUI
{
    /// <summary>力量表難度下拉選單的顯示名稱——三個成員本身是怪物名(泰坦/毛爾波爾/仙人掌怪)，
    /// 沿用本檔既有註解與提示文字裡已經在用的譯名，不是新創。</summary>
    private static readonly Dictionary<global::Saucy.OutOnALimb.LimbDifficulty, string> LimbDifficultyNames = new()
    {
        [global::Saucy.OutOnALimb.LimbDifficulty.Titan] = "Titan".Loc(),
        [global::Saucy.OutOnALimb.LimbDifficulty.Morbol] = "Morbol".Loc(),
        [global::Saucy.OutOnALimb.LimbDifficulty.Cactuar] = "Cactuar".Loc(),
    };

    private static void DrawOutOnALimbPanel()
    {
        DrawPanelHeader("Out on a Limb".Loc(), "Chocobo Square logging machine".Loc());
        var enabled = C.IsModuleEnabled(ModuleNames.OutOnALimb);
        if (ImGui.Checkbox("啟用##OutOnALimb", ref enabled))
        {
            C.SetModuleEnabled(ModuleNames.OutOnALimb, enabled);
            C.Save();
        }

        SaucyTheme.HelpFold("啟用後，孤樹無援的機台畫面開著時會自動幫你停力量表、並依每一刀的系統訊息手感" +
                            "（沒手感／接觸到／很接近／正中目標）逐步收斂出最佳砍伐位置後揮斧。" +
                            "除非你另外打開下面的「連續遊玩」並按下開始，" +
                            "模組不會自己去找機台、不會自己互動、也不會自己開始新的一局。");

        ImGui.Dummy(new(0, 4));
        if (C.OutOnALimb.DirectMode)
        {
            SaucyTheme.TextWarning("直送模式已打開：按下「開始直送」後不開砍樹畫面，直接把砍樹動作送給伺服器，" +
                                   "刀距與畫面狀態都和手動遊玩不同，伺服器看得出來。");
        }
        else
        {
            SaucyTheme.TextMuted("這是伺服器看得見的行為模式：自動出手沒有人類的反應延遲，連續遊玩時尤其明顯。" +
                                 "模組只讀取畫面上本來就顯示給你看的資料（機台面板欄位、指針刻度、樹的量表），" +
                                 "不讀寫遊戲封包、不修改遊戲記憶體，出手方式就是按下畫面上原本就有的按鈕。");
        }

        if (enabled)
        {
            using var indent = ImRaii.PushIndent();

            var difficulty = C.OutOnALimb.Difficulty;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGuiEx.EnumCombo("力量表目標##LimbDifficulty", ref difficulty, names: LimbDifficultyNames))
            {
                C.OutOnALimb.Difficulty = difficulty;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("第一階段力量表要停在哪一格。泰坦最快（獎勵最高）也最難停中，仙人掌怪最慢最好停。\n" +
                             "三個名字對應的是「當下量到的三段寬度排名」（最窄＝泰坦），" +
                             "不是寫死的節點編號——伺服器每一局給的區間寬度可以不一樣。");
            }

            var tolerance = C.OutOnALimb.Tolerance;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("容許誤差##LimbTolerance", ref tolerance, 1, 4))
            {
                C.OutOnALimb.Tolerance = Math.Clamp(tolerance, 1, 4);
            }
            ImGuiLayout.SaveConfigWhenEditEnds();

            var requiredFps = RequiredFramerate(C.OutOnALimb.Difficulty, C.OutOnALimb.Tolerance);
            var currentFps = (int)ImGui.GetIO().Framerate;
            SaucyTheme.TextMuted($"參考畫面更新率：{requiredFps} FPS（你目前 {currentFps} FPS）。" +
                                 "現在除了「這一幀夠不夠近」之外，還會判斷「兩幀之間有沒有掃過目標」，" +
                                 "所以更新率不夠時不會像以前那樣整段掃過去都按不到；這個數字只是精準度的參考。");

            var autoPowerMeter = C.OutOnALimb.AutoPowerMeter;
            if (ImGui.Checkbox("自動停力量表##LimbAutoPowerMeter", ref autoPowerMeter))
            {
                C.OutOnALimb.AutoPowerMeter = autoPowerMeter;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("力量表畫面是孤樹無援與礦脈探索共用的，所以只有在附近確實認得出" +
                             "孤樹無援機台時才會幫你停——認不出來就完全不碰，由你自己停表，砍伐階段照樣會接手。");
            }

            var autoContinue = C.OutOnALimb.AutoContinue;
            if (ImGui.Checkbox("自動接受「挑戰翻倍」##LimbAutoContinue", ref autoContinue))
            {
                C.OutOnALimb.AutoContinue = autoContinue;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("預設關閉：砍完一棵樹後的續戰確認框交給你自己按。" +
                             "開啟後，只有在剩餘時間足夠時才會接受；讀不到剩餘時間一律按「否」收工。");
            }

            if (autoContinue)
            {
                var stopAt = C.OutOnALimb.StopAtSecondsRemaining;
                ImGui.SetNextItemWidth(140f.Scale());
                if (ImGui.DragInt("剩餘秒數低於此值就收工##LimbStopAt", ref stopAt, 0.5f, 0, 60))
                {
                    C.OutOnALimb.StopAtSecondsRemaining = Math.Clamp(stopAt, 0, 60);
                }
                ImGuiLayout.SaveConfigWhenEditEnds();
            }

            DrawOutOnALimbAutoReplay();
            DrawOutOnALimbDirect();

            ImGui.Dummy(new(0, 4));
            var logDiag = C.OutOnALimb.LogBoardDiagnostics;
            if (ImGui.Checkbox("把機台面板欄位寫進 log##LimbDiag", ref logDiag))
            {
                C.OutOnALimb.LogBoardDiagnostics = logDiag;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("診斷用：每秒把機台面板的 AtkValue[0..15] 與指針刻度寫一行到 log（Information 等級）。" +
                             "只有要回報問題時才需要打開。");
            }
        }

        ImGui.Dummy(new(0, 4));
        var limbModule = global::Saucy.Saucy.ModuleManager.GetModule<global::Saucy.OutOnALimb.OutOnALimbModule>();
        SaucyTheme.TextMuted($"狀態：{(limbModule == null ? "模組未載入" : enabled ? limbModule.LastAction : "未啟用")}");
        if (limbModule != null && enabled)
        {
            SaucyTheme.TextMuted($"解題器：{limbModule.SolverSummary}");

            // ⚠️ 回饋來源的健康狀況放在列上而不是 tooltip：
            // 「解題器沒有資料可學」是使用者必須一眼看到的事，不是起疑才查的事。
            SaucyTheme.TextMuted(limbModule.FeedbackSummary);
        }
    }

    /// <summary>連續遊玩區塊。開關是設定、真正會動作的是「開始」按鈕——
    /// 而且停止鈕永遠畫在列上（不藏在 tooltip 或折疊區裡），跑起來時一眼就找得到。</summary>
    private static void DrawOutOnALimbAutoReplay()
    {
        ImGui.Dummy(new(0, 6));
        ImGui.Separator();
        ImGui.Dummy(new(0, 2));

        var module = global::Saucy.Saucy.ModuleManager.GetModule<global::Saucy.OutOnALimb.OutOnALimbModule>();
        var running = module?.AutoReplayRunning == true;

        var autoReplay = C.OutOnALimb.AutoReplay;
        if (ImGui.Checkbox("允許連續遊玩##LimbAutoReplay", ref autoReplay))
        {
            C.OutOnALimb.AutoReplay = autoReplay;
            C.Save();
            if (!autoReplay)
            {
                module?.StopAutoReplay("設定已關閉");
            }
        }
        if (TcUi.Hovered())
        {
            using var tip = TcUi.BeginTooltip();
            ImGui.TextUnformatted("一局結束後自動再跟機台開下一局，省掉中間的等待。");
            ImGui.TextColored(SaucyTheme.TextErrorColor, "●");
            ImGui.SameLine();
            ImGui.TextUnformatted("預設關閉，而且光是打開這個開關還不會動作——一定要按下面的「開始連續遊玩」。");
            ImGui.TextUnformatted("這是設計成短時間、有人在旁邊看著的用法，不是掛機：跑滿設定的局數就會自己停。");
        }

        if (!autoReplay)
        {
            SaucyTheme.TextMuted("連續遊玩關閉中：一局結束後由你自己跟機台開下一局。");
            return;
        }

        var maxGames = C.OutOnALimb.AutoReplayMaxGames;
        ImGui.SetNextItemWidth(140f.Scale());
        if (ImGui.SliderInt("最多自動幾局##LimbReplayCap", ref maxGames, 1, 20))
        {
            C.OutOnALimb.AutoReplayMaxGames = Math.Clamp(maxGames, 1, 20);
        }
        ImGuiLayout.SaveConfigWhenEditEnds();
        if (TcUi.Hovered())
        {
            TcUi.Tooltip("到達這個局數就自己停下來，要再跑得重新按一次「開始連續遊玩」。");
        }

        if (module == null)
        {
            SaucyTheme.TextMuted("模組未載入。");
            return;
        }

        ImGui.Dummy(new(0, 2));
        if (running)
        {
            using (ImRaii.PushColor(ImGuiCol.Button, SaucyTheme.TextErrorColor))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, SaucyTheme.TextErrorColor))
            using (ImRaii.PushColor(ImGuiCol.ButtonActive, SaucyTheme.TextErrorColor))
            {
                if (ImGui.Button("■ 停止連續遊玩##LimbReplayStop", new(220f.Scale(), 0f)))
                {
                    module.StopAutoReplay("使用者按下停止");
                }
            }

            ImGui.SameLine();
            SaucyTheme.TextWarning($"進行中：{module.AutoReplayGamesDone}/{Math.Max(1, C.OutOnALimb.AutoReplayMaxGames)} 局");
        }
        else
        {
            if (ImGui.Button("▶ 開始連續遊玩##LimbReplayStart", new(220f.Scale(), 0f)))
            {
                module.StartAutoReplay();
            }

            ImGui.SameLine();
            SaucyTheme.TextMuted("按下之後才會自己跟機台互動；站到機台旁邊再按。");
        }
    }

    /// <summary>直送模式區塊：開關與參數是設定，真正動作的是「開始直送」；停止鈕執行中永遠畫在列上。</summary>
    private static void DrawOutOnALimbDirect()
    {
        ImGui.Dummy(new(0, 6));
        ImGui.Separator();
        ImGui.Dummy(new(0, 2));

        var module = global::Saucy.Saucy.ModuleManager.GetModule<global::Saucy.OutOnALimb.OutOnALimbModule>();
        var running = module?.DirectRunning == true;

        var direct = C.OutOnALimb.DirectMode;
        using (ImRaii.Disabled(running))
        {
            if (ImGui.Checkbox("直送模式（不開砍樹畫面）##LimbDirect", ref direct))
            {
                C.OutOnALimb.DirectMode = direct;
                C.Save();
            }
        }

        SaucyTheme.HelpFold("打開後多一組「開始直送」：站在陸行鳥廣場的孤樹無援機台旁按下開始，Saucy 用遊戲自己的互動開局，" +
                            "之後不開砍樹畫面，直接把每一刀送給伺服器並依回應找最佳位置；樹倒了依設定翻倍，" +
                            "剩餘時間不夠砍下一棵就提早收工，最後請遊戲結束這一局（只送一次）。\n" +
                            "預設關；每次都要手動按開始，載入、進區、登入都不會自己開始；" +
                            "按停止、/saucy stop 或 TCToolbox 急停都會停送並結束這一局，中止時聊天欄會說明原因。\n" +
                            "執行中暫停介面版的自動停力量表與連續遊玩，開局選單出現時請 YesAlready 不要按。" +
                            "直送進行中不要按機台選單：接手後開局選單與力量表會先藏起來，結束或中止時再顯示；" +
                            "按到「是」遊戲會再開一局、多收一次金碟幣，直送會中止。" +
                            "房屋家具版的機台不支援。伺服器看得出這不是手動遊玩（刀距、沒有開砍樹畫面）。");

        if (!direct)
        {
            return;
        }

        var unavailable = global::Saucy.OutOnALimb.OutOnALimbModule.DirectUnavailableReason;
        if (unavailable != null)
        {
            SaucyTheme.TextError("直送不可用");
            ImGui.SameLine();
            SaucyTheme.TextMuted(unavailable);
        }

        using (ImRaii.Disabled(running))
        {
            var seconds = C.OutOnALimb.DirectSwingIntervalMs / 1000f;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderFloat("每刀間隔（秒）##LimbDirectInterval", ref seconds, 0f, 3.4f, "%.2f"))
            {
                C.OutOnALimb.DirectSwingIntervalMs = Math.Clamp((int)Math.Round(seconds * 1000f), 0, 3400);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("從收到上一刀的結果起，等這麼久才送下一刀。\n" +
                             "0＝收到就送，實際仍受伺服器約 0.3 秒一刀的節奏限制；最慢 3.4 秒＝手動看動畫的節奏。\n" +
                             "每刀超過約 2.5 秒時，60 秒內砍不完 6 棵，會依剩餘時間提早收工。");
            }

            var zone = C.OutOnALimb.DirectZone;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("力量表區段##LimbDirectZone", ref zone, 0, 2))
            {
                C.OutOnALimb.DirectZone = Math.Clamp(zone, 0, 2);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("開局時直接送給伺服器的力量表結果（0／1／2），不是在畫面上停表。\n" +
                             "DailyRoutines 固定送 2（推測是最窄、最快的那一格）；手動停表的結果也是這個值。");
            }

            var doubles = C.OutOnALimb.DirectMaxDoubles;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("最多翻倍次數##LimbDirectDoubles", ref doubles, 0, 5))
            {
                C.OutOnALimb.DirectMaxDoubles = Math.Clamp(doubles, 0, 5);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("砍倒一棵後最多再挑戰幾棵（5＝最多 6 棵）。翻倍失敗這一局就什麼都拿不到，" +
                             "所以剩餘時間估起來不夠砍下一棵時會提早收工。");
            }

            var games = C.OutOnALimb.DirectMaxGames;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("最多連續幾局##LimbDirectGames", ref games, 1, 50))
            {
                C.OutOnALimb.DirectMaxGames = Math.Clamp(games, 1, 50);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }

            var floor = C.OutOnALimb.DirectMgpFloor;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.InputInt("金碟幣下限##LimbDirectFloor", ref floor, 1000, 10000))
            {
                C.OutOnALimb.DirectMgpFloor = Math.Clamp(floor, 0, 9_999_999);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("持有的金碟幣低於這個數就不開下一局。0＝只要夠付這一局就開。");
            }
        }

        if (module == null)
        {
            SaucyTheme.TextMuted("模組未載入。");
            return;
        }

        ImGui.Dummy(new(0, 2));
        if (running)
        {
            using (ImRaii.PushColor(ImGuiCol.Button, SaucyTheme.TextErrorColor))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, SaucyTheme.TextErrorColor))
            using (ImRaii.PushColor(ImGuiCol.ButtonActive, SaucyTheme.TextErrorColor))
            {
                if (ImGui.Button("■ 停止直送##LimbDirectStop", new(220f.Scale(), 0f)))
                {
                    module.RequestStopDirect("使用者按下停止");
                }
            }

            ImGui.SameLine();
            SaucyTheme.TextWarning($"進行中：{module.DirectGamesDone}/{Math.Clamp(C.OutOnALimb.DirectMaxGames, 1, 50)} 局");
        }
        else
        {
            using (ImRaii.Disabled(unavailable != null))
            {
                if (ImGui.Button("開始直送##LimbDirectStart", new(220f.Scale(), 0f)))
                {
                    module.StartDirect();
                }
            }

            if (TcUi.Hovered())
            {
                TcUi.Tooltip("直送進行中不要按機台選單或力量表：按到「是」遊戲會再開一局、多收一次金碟幣，直送會中止。");
            }

            ImGui.SameLine();
            SaucyTheme.TextMuted("站到陸行鳥廣場的機台旁邊再按；每次都要手動按。");
        }
    }

    /// <summary>指針掃過目標所需的取樣率——容許誤差越窄、難度越高，指針停留在窗口內的時間越短。
    /// 數值沿用上游 Saucy 的實測表。</summary>
    private static int RequiredFramerate(global::Saucy.OutOnALimb.LimbDifficulty difficulty, int tolerance)
    {
        int[] table = difficulty switch
        {
            global::Saucy.OutOnALimb.LimbDifficulty.Titan => [480, 240, 120, 90, 60],
            global::Saucy.OutOnALimb.LimbDifficulty.Morbol => [240, 120, 90, 60, 30],
            var _ => [120, 90, 60, 30, 15]
        };

        var index = Math.Clamp(tolerance, 0, table.Length - 1);
        return table[index];
    }

    private static void DrawSellCardsPanel()
    {
        DrawPanelHeader("快速賣重複卡", "九宮幻卡回收輔助");
        var enabled = C.IsModuleEnabled(ModuleNames.SellDuplicateCards);
        if (ImGui.Checkbox("啟用##SellCards", ref enabled))
        {
            C.SetModuleEnabled(ModuleNames.SellDuplicateCards, enabled);
            C.Save();
        }

        SaucyTheme.HelpFold("列出背包和陸行鳥鞍囊裡多出來的幻卡、可以換多少金碟幣，並標出牌組用到的卡。" +
                            "這一頁隨時看得到；遊戲的「幻卡回收」視窗開著時，旁邊也會顯示同一份清單。");

        if (!enabled)
        {
            return;
        }

        using (ImRaii.PushIndent())
        {
            var keep = C.SellCardsKeepAtLeast;
            ImGui.SetNextItemWidth(220f.Scale());
            if (ImGui.SliderInt("每種卡至少保留##SellCardsKeepAtLeast", ref keep, 0, Configuration.SellCardsMaxKeepAtLeast))
            {
                C.SellCardsKeepAtLeast = Math.Clamp(keep, 0, Configuration.SellCardsMaxKeepAtLeast);
            }
            ImGuiLayout.SaveConfigWhenEditEnds();
            TcUi.HoverTip("背包裡超過這個張數的才算「可回收」。預設 1。");

            var send = C.SellCardsSendButton;
            if (ImGui.Checkbox("顯示「送出」按鈕##SellCardsSendButton", ref send))
            {
                C.SellCardsSendButton = send;
                C.Save();
            }
            TcUi.HoverTip("清單每一列多一顆「送出」：「幻卡回收」視窗開著時按一下，就替你點選那張卡、叫出遊戲的回收確認框。\n" +
                          "張數和「回收」永遠由你自己按，也不會自動送下一張。\n" +
                          "牌組用到的卡、沒有超過保留張數的卡不能送。\n" +
                          "YesAlready 若開了自動確認幻卡回收，送出前會請它暫停幾秒；你自己在遊戲視窗點卡時不受影響。");
        }

        ImGui.Dummy(new(0, 4));
        var module = global::Saucy.Saucy.ModuleManager.GetModule<global::Saucy.SellCards.SellDuplicateCardsModule>();
        if (module is not { IsEnabled: true })
        {
            SaucyTheme.TextMuted("狀態：模組未載入");
            return;
        }

        module.DrawCardList();
        SaucyTheme.TextMuted($"狀態：{module.LastAction}");
    }

    private static BannerInfo BuildBannerInfo()
    {
        var im = InventoryManager.Instance();
        var mgp = im != null ? im->GetInventoryItemCount(MgpItemId, false, false, false) : 0;

        string status;
        if (TriadRunSession.ModuleEnabled)
        {
            status = "Triple Triad";
        }
        else if (C.IsModuleEnabled(ModuleNames.AnyWayTheWindBlows))
        {
            status = "Wind Blows";
        }
        else if (C.IsModuleEnabled(ModuleNames.AirForceOne))
        {
            status = "Air Force One";
        }
        else if (C.IsModuleEnabled(ModuleNames.LeapOfFaith))
        {
            status = "Leap of Faith";
        }
        else if (C.IsModuleEnabled(ModuleNames.Cliffhanger))
        {
            status = "Cliffhanger";
        }
        else if (C.IsModuleEnabled(ModuleNames.MiniCactpot))
        {
            status = "Mini Cactpot";
        }
        else
        {
            status = "Idle";
        }

        var sessionDelta = C.SessionStats.MGPWon + C.SessionStats.CuffMGP + C.SessionStats.LimbMGP +
                           C.SessionStats.AirForceMGP;

        return new()
        {
            Mgp = mgp, SessionDelta = sessionDelta, ModuleStatus = status
        };
    }
}
