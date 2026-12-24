// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Nav/Course.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using System.Text.Json;

namespace Saucy.LeapOfFaith.Pathing.Nav;

public enum TrophyTier : byte
{
    Gold = 1,
    Silver = 2,
    Bronze = 3,
}

/// <summary>一個獎盃。<paramref name="Radius"/> 是碰到它的水平判定半徑。</summary>
public sealed record Trophy(uint LayoutId, TrophyTier Tier, Vector3 Position, float Radius)
{
    public int Mgp => Tier switch { TrophyTier.Gold => 500, TrophyTier.Silver => 300, _ => 100 };
}

/// <summary>地上的圓形機關（藍色加速板、紅色彈射板）。</summary>
public sealed record Pad(Vector3 Position, float Radius);

/// <summary>一局跳跳樂里規劃路線需要的全部資訊。</summary>
public sealed record Course(
    ushort ContentId,
    Pad? Gate,
    Vector3 Start,
    IReadOnlyList<Trophy> Trophies,
    IReadOnlyList<Trophy> Candidates,
    Vector3? Goal,
    float GoalRadius,
    IReadOnlyList<Pad> SpeedPads,
    IReadOnlyList<Pad> LaunchPads,
    IReadOnlyList<Pad> OtherPads,
    IReadOnlyList<Vector3> Landings)
{
    internal static readonly JsonSerializerOptions Options = new() { IncludeFields = true, WriteIndented = true };

    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, Options));

    public static Course Load(string path) =>
        JsonSerializer.Deserialize<Course>(File.ReadAllText(path), Options) ?? throw new InvalidDataException($"{path} 不是關卡檔案。");
}

/// <summary>規劃要用到的地形範圍。</summary>
public static class CourseTerrain
{
    /// <summary>路線會繞到獎盃外面去，所以四周要多留一些。</summary>
    private static readonly Vector3 Margin = new(24, 10, 24);

    /// <summary>第二張圖（沙都）底下鋪滿實心沙地，高 120；踩上去算掉落，會被送回起點，不能當路走。</summary>
    private const float SandFloor = 120.5f;

    public static Terrain Build(CollisionMesh mesh, Course course)
    {
        List<Vector3> points = [course.Start, .. course.Candidates.Select(static item => item.Position), .. course.Trophies.Select(static item => item.Position), .. course.Landings];
        if (course.Goal is { } goal)
            points.Add(goal);

        var min = points.Aggregate(Vector3.Min) - Margin;
        if (course.ContentId is >= 705 and <= 713)
            min.Y = MathF.Max(min.Y, SandFloor);

        return new Terrain(mesh, min, points.Aggregate(Vector3.Max) + Margin);
    }
}

/// <summary>把關卡里的機關變成規劃用的彈射。</summary>
public static class CourseLaunches
{
    /// <summary>紅板每 10.07 秒觸發一次。</summary>
    private const float Cycle = 10.07f;
    private const float Flight = 2.5f;
    private const float MinPadFlight = 8f;

    public static IReadOnlyList<Launch> Of(Course course) => [.. Timed(course), .. Paired(course)];

    /// <summary>第三張圖的紅板：週期觸發，都飛到同一個落點。</summary>
    private static IEnumerable<Launch> Timed(Course course) =>
        course.Landings.Count == 0 ? [] : course.LaunchPads.Select(pad => new Launch(pad, course.Landings[0], Cycle / 2, Flight));

    /// <summary>
    /// 第二張圖的機關：每塊板對應一個落點，但圖層裡沒寫哪塊對哪個。
    /// 總距離最短的配對，但落點就在板子旁邊的不算（那是從對面飛回來的落點）。
    /// </summary>
    private static IEnumerable<Launch> Paired(Course course)
    {
        if (course.OtherPads.Count == 0 || course.OtherPads.Count != course.Landings.Count)
            return [];

        var best = (Cost: float.MaxValue, Order: Array.Empty<Vector3>());
        Permute([.. course.Landings], 0, order =>
        {
            var cost = 0f;
            for (var i = 0; i < order.Length; i++)
            {
                var pad = course.OtherPads[i].Position;
                var distance = Vector3.Distance(order[i], pad);
                cost += distance > MinPadFlight ? distance : 1e4f;
            }

            if (cost < best.Cost)
                best = (cost, (Vector3[])order.Clone());
        });

        return best.Cost >= 1e4f ? [] : [.. course.OtherPads.Select((pad, i) => new Launch(pad, best.Order[i], 1f, Flight))];
    }

    private static void Permute(Vector3[] items, int index, Action<Vector3[]> visit)
    {
        if (index == items.Length)
        {
            visit(items);
            return;
        }

        for (var i = index; i < items.Length; i++)
        {
            (items[index], items[i]) = (items[i], items[index]);
            Permute(items, index + 1, visit);
            (items[index], items[i]) = (items[i], items[index]);
        }
    }
}
