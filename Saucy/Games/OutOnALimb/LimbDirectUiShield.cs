using FFXIVClientStructs.FFXIV.Component.GUI;
using Saucy.Framework;
using System.Collections.Generic;
namespace Saucy.OutOnALimb;

/// <summary>
/// 直送接手一局時把機台的開局選單（SelectString）和力量表（MiniGameAimg）藏起來，免得被滑鼠、鍵盤、手把按到：
/// 選單按「是」＝遊戲自己再開一局、多收一次金碟幣；力量表按停＝遊戲自己送停表。
/// 契約：只改 <c>IsVisible</c> 旗標，不呼叫 Hide／Close（那兩條會走取消回呼＝結束事件）；
/// 指標每幀用名字重取、位址只做等值比較、不跨幀保存；只在 framework 執行緒呼叫。
/// 使用者可能要自己按「取消」的出口一律 <c>Release(restore: true)</c>；遊戲自己結束事件時只忘掉記錄（窗由遊戲關）。
/// </summary>
internal static unsafe class LimbDirectUiShield
{
    private const int MenuSlot = 0;
    private const int MeterSlot = 1;
    private const int MaxInstances = 16;

    private static readonly string[] Names = [SelectStringHelper.SelectStringAddonName, LimbBoard.AimgAddon];
    private static readonly string[] Labels = ["機台開局選單", "力量表"];
    private static readonly nint[] Hidden = new nint[2];
    private static readonly bool[] Touched = new bool[2];
    private static int reshows;

    internal static bool Engaged { get; private set; }

    /// <summary>藏起認領的那扇開局選單，之後每幀 <see cref="Enforce"/> 維持；力量表是這個事件裡開著的那扇就藏。</summary>
    internal static void Engage(AtkUnitBase* menu)
    {
        ForgetRecords();
        Engaged = true;
        Hidden[MenuSlot] = (nint)menu;
        Enforce();
        Svc.Log.Information($"[OutOnALimb] 直送接手：藏起{Describe()}（直送結束或中止時再顯示）");
    }

    /// <summary>遊戲把窗又顯示出來就再藏一次（計次，收尾時記一行）。</summary>
    internal static void Enforce()
    {
        if (!Engaged || !Svc.Framework.IsInFrameworkUpdateThread)
        {
            return;
        }

        for (var slot = 0; slot < Names.Length; slot++)
        {
            var addon = FindLoaded(Names[slot], slot == MenuSlot ? Hidden[MenuSlot] : nint.Zero);
            if (addon == null || !addon->IsVisible)
            {
                continue;
            }

            var address = (nint)addon;
            if (Touched[slot] && Hidden[slot] == address)
            {
                reshows++;
            }

            addon->IsVisible = false;
            Hidden[slot] = address;
            Touched[slot] = true;
        }
    }

    /// <summary>結束這一局的藏窗。<paramref name="restore"/>＝把還開著、還是同一扇的窗顯示回來（卸載途中不碰）。</summary>
    internal static void Release(bool restore, string why)
    {
        if (!Engaged)
        {
            return;
        }

        Engaged = false;
        var restored = new List<string>();
        if (restore && Svc.Framework.IsInFrameworkUpdateThread && !Svc.Framework.IsFrameworkUnloading)
        {
            for (var slot = 0; slot < Names.Length; slot++)
            {
                var addon = Touched[slot] ? FindLoaded(Names[slot], Hidden[slot]) : null;
                if (addon != null && !addon->IsVisible)
                {
                    addon->IsVisible = true;
                    restored.Add(Labels[slot]);
                }
            }
        }

        if (restore || reshows > 0)
        {
            var shown = restored.Count > 0 ? $"已重新顯示{string.Join("、", restored)}" : restore ? "沒有要重新顯示的窗" : "窗交給遊戲關";
            var fought = reshows > 0 ? $"；期間遊戲把窗又顯示出來 {reshows} 次，都再藏回去" : string.Empty;
            Svc.Log.Information($"[OutOnALimb] 直送收起藏窗（{why}）：{shown}{fought}");
        }

        ForgetRecords();
    }

    /// <summary>這扇窗是不是這一局藏起來的那扇（只比位址）。</summary>
    internal static string? ShieldedLabel(string addonName, nint address)
    {
        if (!Engaged || address == nint.Zero)
        {
            return null;
        }

        for (var slot = 0; slot < Names.Length; slot++)
        {
            if (Names[slot] == addonName && Hidden[slot] == address)
            {
                return Labels[slot];
            }
        }

        return null;
    }

    private static string Describe()
    {
        var parts = new List<string>();
        for (var slot = 0; slot < Names.Length; slot++)
        {
            if (Touched[slot])
            {
                parts.Add(Labels[slot]);
            }
        }

        return parts.Count == 0 ? "（沒有找到開著的窗）" : string.Join("、", parts);
    }

    private static void ForgetRecords()
    {
        Hidden[MenuSlot] = nint.Zero;
        Hidden[MeterSlot] = nint.Zero;
        Touched[MenuSlot] = false;
        Touched[MeterSlot] = false;
        reshows = 0;
    }

    /// <summary>
    /// 同名窗可能不只一扇（SelectString 就是）：<paramref name="address"/> 非 0＝只要位址相同的那扇，0＝第一扇載入完成的。
    /// 不看可見性：藏起來的窗 ECommons <c>IsAddonReady</c> 會當成沒開。
    /// </summary>
    private static AtkUnitBase* FindLoaded(string name, nint address)
    {
        for (var index = 1; index <= MaxInstances; index++)
        {
            var addon = (AtkUnitBase*)Svc.GameGui.GetAddonByName(name, index).Address;
            if (addon == null)
            {
                return null;
            }

            if ((address == nint.Zero || (nint)addon == address) &&
                addon->IsReady && addon->UldManager.LoadedState == AtkLoadState.Loaded)
            {
                return addon;
            }
        }

        return null;
    }
}
