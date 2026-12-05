using Dalamud.Game.ClientState.Objects.Enums;
using ECommons.GameHelpers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
namespace Saucy.Framework;

/// <summary>除錯頁「錄製」用：一筆附近物件的取樣。</summary>
public readonly record struct RecordedObject(
    float ElapsedSeconds, uint DataId, ObjectKind Kind, string Name, Vector3 Position, float DistanceToPlayer);

/// <summary>登高跳跳樂與搶救小雛鳥錄製器共用的物件取樣與物件檔匯出。只在主執行緒呼叫。</summary>
internal static class GateRunRecording
{
    /// <summary>把玩家 <paramref name="radius"/> 米內的物件各記一筆。呼叫端要先確定 <see cref="Player.Available"/>。</summary>
    public static void SampleNearbyObjects(List<RecordedObject> objects, float elapsed, float radius)
    {
        var playerPos = Player.Position;
        foreach (var obj in Svc.Objects)
        {
            if (obj == null)
            {
                continue;
            }

            var dist = Vector3.Distance(obj.Position, playerPos);
            if (dist > radius)
            {
                continue;
            }

            objects.Add(new RecordedObject(elapsed, obj.BaseId, obj.ObjectKind, obj.Name.TextValue, obj.Position, dist));
        }
    }

    /// <summary>寫出 <c>{Summary, Raw}</c>：Summary 依 DataId／種類／名稱去重方便閱讀，每筆距離留在 Raw。</summary>
    public static void WriteObjectsExport(string path, List<RecordedObject> objects)
    {
        var distinctSummary = objects
            .GroupBy(o => (o.DataId, o.Kind, o.Name))
            .Select(g => new
            {
                g.Key.DataId, g.Key.Kind, g.Key.Name, Samples = g.Count(), FirstSeen = g.Min(o => o.ElapsedSeconds),
                FirstPosition = g.OrderBy(o => o.ElapsedSeconds).First().Position
            })
            .OrderBy(o => o.Kind).ThenBy(o => o.DataId)
            .ToList();
        File.WriteAllText(path, JsonSerializer.Serialize(
            new { Summary = distinctSummary, Raw = objects },
            new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
    }
}
