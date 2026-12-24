using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ECommons.ImGuiMethods;
using ECommons.LanguageHelpers;
using Saucy.FinerMiner;
using System;
using TcUiKit;
namespace Saucy;

public unsafe partial class PluginUI
{
    private static void DrawFinerMinerPanel()
    {
        DrawPanelHeader("礦脈探索".Loc(), "陸行鳥廣場的採礦機台");
        var enabled = C.IsModuleEnabled(ModuleNames.FinerMiner);
        if (ImGui.Checkbox("啟用##FinerMiner", ref enabled))
        {
            C.SetModuleEnabled(ModuleNames.FinerMiner, enabled);
            C.Save();
        }

        SaucyTheme.HelpFold("啟用後，礦脈探索的機台畫面開著時會自動幫你停力量表，並依每次挖掘的系統訊息手感" +
                            "（沒手感／接觸到／很接近／正中目標）縮小礦脈可能的位置後挖掘。" +
                            "只按畫面上本來就有的按鈕、不讀寫封包；挑戰翻倍的確認框交給你自己按，" +
                            "模組不會自己去找機台、不會自己互動、也不會自己開始新的一局（直送除外，見下方）。");

        var module = global::Saucy.Saucy.ModuleManager.GetModule<FinerMinerModule>();
        if (enabled)
        {
            using var indent = ImRaii.PushIndent();

            var difficulty = C.FinerMiner.Difficulty;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGuiEx.EnumCombo("力量表目標##OreDifficulty", ref difficulty, names: LimbDifficultyNames))
            {
                C.FinerMiner.Difficulty = difficulty;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("力量表決定每條礦脈可以挖幾次：泰坦 4 次、毛爾波爾 5 次、仙人掌怪 6 次，次數越少金碟幣越多。\n" +
                             "三個名字對應的是當下量到的三段寬度排名（最窄＝泰坦）。");
            }

            var tolerance = C.FinerMiner.Tolerance;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("容許誤差##OreTolerance", ref tolerance, 1, 4))
            {
                C.FinerMiner.Tolerance = Math.Clamp(tolerance, 1, 4);
            }
            ImGuiLayout.SaveConfigWhenEditEnds();

            var autoPowerMeter = C.FinerMiner.AutoPowerMeter;
            if (ImGui.Checkbox("自動停力量表##OreAutoPowerMeter", ref autoPowerMeter))
            {
                C.FinerMiner.AutoPowerMeter = autoPowerMeter;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("力量表畫面是礦脈探索與孤樹無援共用的，所以只有在附近認得出礦脈探索機台、" +
                             "而且附近沒有孤樹無援機台時才會幫你停；認不出來就完全不碰。");
            }

            DrawFinerMinerDirect(module);

            ImGui.Dummy(new(0, 4));
            var logDiag = C.FinerMiner.LogBoardDiagnostics;
            if (ImGui.Checkbox("把機台面板欄位寫進 log##OreDiag", ref logDiag))
            {
                C.FinerMiner.LogBoardDiagnostics = logDiag;
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("診斷用：每秒把力量表與挖掘畫面的 AtkValue[0..15] 與指針刻度寫一行到 log（Information 等級）。");
            }
        }

        ImGui.Dummy(new(0, 4));
        SaucyTheme.TextMuted($"狀態：{(module == null ? "模組未載入" : enabled ? module.LastAction : "未啟用")}");
        if (module != null && enabled)
        {
            SaucyTheme.TextMuted($"解題器：{module.SolverSummary}");
        }
    }

    /// <summary>直送區塊：開關與參數是設定，真正動作的是「開始直送」；停止鈕執行中永遠畫在列上。</summary>
    private static void DrawFinerMinerDirect(FinerMinerModule? module)
    {
        ImGui.Dummy(new(0, 6));
        ImGui.Separator();
        ImGui.Dummy(new(0, 2));

        var running = module?.DirectRunning == true;
        var direct = C.FinerMiner.DirectMode;
        using (ImRaii.Disabled(running))
        {
            if (ImGui.Checkbox("直送模式（不開挖掘畫面）##OreDirect", ref direct))
            {
                C.FinerMiner.DirectMode = direct;
                C.Save();
            }
        }

        SaucyTheme.HelpFold("打開後多一組「開始直送」：站在陸行鳥廣場的礦脈探索機台旁按下開始，Saucy 用遊戲自己的互動開局，" +
                            "之後不開挖掘畫面，直接把每次挖掘的位置送給伺服器並依回應找礦脈；挖到了依設定翻倍，" +
                            "次數用完沒挖到或剩餘時間不夠挖下一條就收工，最後請遊戲結束這一局（只送一次）。\n" +
                            "預設關；每次都要手動按開始，載入、進區、登入都不會自己開始；" +
                            "按停止、/saucy stop 或 TCToolbox 急停都會停送並結束這一局，中止時聊天欄會說明原因。\n" +
                            "孤樹無援的直送或連續遊玩在跑時不會開始。直送進行中不要按機台選單：" +
                            "接手後開局選單與力量表會先藏起來，結束或中止時再顯示；按到「是」遊戲會再開一局、多收一次金碟幣，直送會中止。" +
                            "房屋家具版的機台不支援。伺服器看得出這不是手動遊玩（沒有開挖掘畫面）。");

        if (!direct)
        {
            return;
        }

        var unavailable = FinerMinerModule.DirectUnavailableReason;
        if (unavailable != null)
        {
            SaucyTheme.TextError("直送不可用");
            ImGui.SameLine();
            SaucyTheme.TextMuted(unavailable);
        }

        using (ImRaii.Disabled(running))
        {
            var seconds = C.FinerMiner.DirectSwingIntervalMs / 1000f;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderFloat("每次間隔（秒）##OreDirectInterval", ref seconds, 0.33f, 3.4f, "%.2f"))
            {
                C.FinerMiner.DirectSwingIntervalMs = Math.Clamp((int)Math.Round(seconds * 1000f), 330, 3400);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("從收到上一次挖掘的結果起，等這麼久才送下一次（0.33～3.4 秒；最慢 3.4 秒＝手動看動畫的節奏）。");
            }

            var zone = C.FinerMiner.DirectZone;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("力量表區段##OreDirectZone", ref zone, 0, 2))
            {
                C.FinerMiner.DirectZone = Math.Clamp(zone, 0, 2);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("開局時直接送給伺服器的力量表結果（0／1／2），不是在畫面上停表。\n" +
                             "比照孤樹無援推測 0＝仙人掌怪（每條礦脈 6 次）、2＝泰坦（4 次、金碟幣最多）；每局的 log 會記下伺服器回的參數供對照。");
            }

            var doubles = C.FinerMiner.DirectMaxDoubles;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("最多翻倍次數##OreDirectDoubles", ref doubles, 0, 4))
            {
                C.FinerMiner.DirectMaxDoubles = Math.Clamp(doubles, 0, 4);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }
            if (TcUi.Hovered())
            {
                TcUi.Tooltip("挖到一條後最多再挑戰幾條。翻倍失敗這一局就什麼都拿不到，" +
                             "所以剩餘時間估起來不夠挖下一條時會提早收工。");
            }

            var games = C.FinerMiner.DirectMaxGames;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.SliderInt("最多連續幾局##OreDirectGames", ref games, 1, 50))
            {
                C.FinerMiner.DirectMaxGames = Math.Clamp(games, 1, 50);
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                C.Save();
            }

            var floor = C.FinerMiner.DirectMgpFloor;
            ImGui.SetNextItemWidth(140f.Scale());
            if (ImGui.InputInt("金碟幣下限##OreDirectFloor", ref floor, 1000, 10000))
            {
                C.FinerMiner.DirectMgpFloor = Math.Clamp(floor, 0, 9_999_999);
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
                if (ImGui.Button("■ 停止直送##OreDirectStop", new(220f.Scale(), 0f)))
                {
                    module.RequestStopDirect("使用者按下停止");
                }
            }

            ImGui.SameLine();
            SaucyTheme.TextWarning($"進行中：{module.DirectGamesDone}/{Math.Clamp(C.FinerMiner.DirectMaxGames, 1, 50)} 局");
        }
        else
        {
            using (ImRaii.Disabled(unavailable != null))
            {
                if (ImGui.Button("開始直送##OreDirectStart", new(220f.Scale(), 0f)))
                {
                    module.StartDirect();
                }
            }

            if (TcUi.Hovered())
            {
                TcUi.Tooltip("直送進行中不要按機台選單或力量表：按到「是」遊戲會再開一局、多收一次金碟幣，直送會中止。");
            }

            ImGui.SameLine();
            SaucyTheme.TextMuted("站到陸行鳥廣場的礦脈探索機台旁邊再按；每次都要手動按。");
        }
    }
}
