using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Lumina.Excel.Sheets;
using Saucy.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
namespace Saucy.FinerMiner;

/// <summary>
/// 認出玩家面前那台是不是「礦脈探索」。力量表畫面 <c>MiniGameAimg</c> 與孤樹無援共用，認不出來一律不碰。
/// 名稱從當前用戶端資料表讀（公共機台 EObjName#2006037、房屋家具版 Item#30426）；直送另用 EObj 表 Data＝機台事件的列找公共機台。
/// 回傳的物件只在當幀有效（物件表包裝會就地改寫位址），呼叫端用完就丟。
/// </summary>
internal static class OreMachine
{
    /// <summary>GoldSaucerArcadeMachine 表的礦脈探索列（孤樹無援是 0x00240006）。</summary>
    internal const uint EventId = 0x00240005;

    private const uint ArcadeEObjNameRowId = 2006037;
    private const uint HousingItemRowId = 30426;

    /// <summary>機台判定的水平距離上限（公尺）。陸行鳥廣場兩種機台最近相距約 16.8 公尺。</summary>
    private const float MaxDistance = 5f;

    private static HashSet<string>? machineNames;
    private static HashSet<uint>? arcadeBaseIds;

    internal static bool IsNearOreMachine() => TryFindNearbyMachine(out _);

    internal static bool IsNearHousingMachine() =>
        TryFindNearbyMachine(out var machine) && machine.ObjectKind == ObjectKind.Housing;

    internal static bool TryFindNearbyMachine([NotNullWhen(true)] out IGameObject? machine)
    {
        machine = null;
        var names = machineNames ??= BuildMachineNames();
        if (names.Count == 0)
        {
            return false;
        }

        var bestDistance = float.MaxValue;
        foreach (var obj in Svc.Objects)
        {
            if (obj.ObjectKind is not (ObjectKind.EventObj or ObjectKind.Housing))
            {
                continue;
            }

            var name = obj.Name.TextValue;
            if (string.IsNullOrEmpty(name) || !names.Contains(name))
            {
                continue;
            }

            var distance = ObjectHelper.GetHorizontalEdgeDistance(obj);
            if (distance <= MaxDistance && distance < bestDistance)
            {
                bestDistance = distance;
                machine = obj;
            }
        }

        return machine != null;
    }

    /// <summary>找陸行鳥廣場的公共礦脈探索機台（EventObj、BaseId 屬於機台事件的 EObj 列）。</summary>
    internal static bool TryFindArcadeMachine([NotNullWhen(true)] out IGameObject? machine)
    {
        machine = null;
        var baseIds = arcadeBaseIds ??= BuildArcadeBaseIds();
        if (baseIds.Count == 0)
        {
            return false;
        }

        var bestDistance = float.MaxValue;
        foreach (var obj in Svc.Objects)
        {
            if (obj.ObjectKind != ObjectKind.EventObj || !baseIds.Contains(obj.BaseId))
            {
                continue;
            }

            var distance = ObjectHelper.GetHorizontalEdgeDistance(obj);
            if (distance <= MaxDistance && distance < bestDistance)
            {
                bestDistance = distance;
                machine = obj;
            }
        }

        return machine != null;
    }

    /// <summary>文字裡有沒有礦脈探索的機台名（開局選單第一行是機台名）。讀不到名稱回 false＝不動作。</summary>
    internal static bool TextMentionsMachine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var names = machineNames ??= BuildMachineNames();
        foreach (var name in names)
        {
            if (text.Contains(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<uint> BuildArcadeBaseIds()
    {
        var ids = new HashSet<uint>();
        var sheet = Svc.Data.GetExcelSheet<EObj>();
        if (sheet != null)
        {
            foreach (var row in sheet)
            {
                if (row.Data == EventId)
                {
                    ids.Add(row.RowId);
                }
            }
        }

        Svc.Log.Information(ids.Count == 0
            ? "[FinerMiner] EObj 表找不到礦脈探索機台事件的列，直送找不到機台"
            : $"[FinerMiner] 礦脈探索機台 EObj 列：{string.Join(", ", ids)}");
        return ids;
    }

    private static HashSet<string> BuildMachineNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 台服有「列存在但欄位空白＝未開放」的情形，判定看內容。
        var eobjName = Svc.Data.GetExcelSheet<EObjName>()?.GetRowOrDefault(ArcadeEObjNameRowId)?.Singular.ExtractText();
        if (!string.IsNullOrWhiteSpace(eobjName))
        {
            names.Add(eobjName);
        }

        var itemName = Svc.Data.GetExcelSheet<Item>()?.GetRowOrDefault(HousingItemRowId)?.Singular.ExtractText();
        if (!string.IsNullOrWhiteSpace(itemName))
        {
            names.Add(itemName);
        }

        Svc.Log.Information(names.Count == 0
            ? "[FinerMiner] 資料表讀不到礦脈探索的機台名，礦脈探索自動化不會動作"
            : $"[FinerMiner] 礦脈探索機台名：{string.Join(" / ", names)}");
        return names;
    }
}
