// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Nav/NavGraph.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Numerics;

namespace Saucy.LeapOfFaith.Pathing.Nav;

public enum MoveKind : byte
{
    Walk,
    Jump,
    Launch,
}

/// <summary>一次跳躍：在 <paramref name="Stand"/> 站定，沿 <paramref name="Direction"/> (X, Z) 起步，以 <paramref name="Speed"/> 離地，落在 <paramref name="Landing"/>。</summary>
/// <param name="Reliability">加上速度和方向誤差後，仍落在差不多位置的比例。</param>
public sealed record Leap(Vector3 Stand, Vector2 Direction, float Speed, Vector3 Landing, float Seconds, float Reliability, bool Rolls = false);

/// <summary>一塊彈射板和它的落點。</summary>
/// <param name="Wait">平均要等多久才觸發。</param>
public sealed record Launch(Pad Pad, Vector3 Landing, float Wait, float Flight);

public readonly record struct Edge(int Target, MoveKind Kind, float Seconds, Leap? Leap = null, Launch? Launch = null);

/// <summary>由碰撞網格取樣出來的可走、可跳圖。</summary>
public sealed partial class NavGraph
{
    public const float Spacing = 0.5f;

    /// <summary>角色碰撞體：實測水平半徑 0.5，腳下約 0.5 以內的東西擋不住。</summary>
    private const float BodyRadius = 0.48f;
    private const float BodyCenter = 1f;

    /// <summary>飛行時比實際略胖一點：斜著蹭到牆時速度會丟光，實測就掉下去了。</summary>
    private const float FlightRadius = 0.55f;

    /// <summary>
    /// 空中時小腿也會撞牆：身體下端是半徑 0.5 的圓頭，臺沿比腳高 0.2 以內會被抬上去，再高就擋住（實測高 0.35 擋住）。
    /// </summary>
    private const float LegRadius = 0.5f;
    private const float LegSupport = (LegRadius - LedgeSnap) / LegRadius;

    /// <summary>頭部。碰到懸空物的下沿時水平速度會歸零，之後也不恢復。</summary>
    private const float HeadCenter = 1.5f;
    private const float CleanDrift = 0.06f;
    private const float MaxDrift = 0.25f;

    /// <summary>蹭牆的跳法多半會失敗，只留給沒有別的路的時候。</summary>
    private const float ScrapeReliability = 0.3f;

    /// <summary>下落時腳比檯面低這麼多以內，遊戲會直接把人放上去（實測 0.11、0.16、0.2 都行）。</summary>
    private const float LedgeSnap = 0.2f;

    /// <summary>最高點只比臺沿高一點點的跳法，實測多半會被臺沿擋住掉下去，有別的路就不用它。</summary>
    private const float NoClearance = 0.1f;
    private const float TightClearance = 0.5f;
    private const float SmallHeightError = 0.06f;
    private const float HeightError = 0.15f;

    /// <summary>斜坡助跑會把離地點抬高，按站位算高度時要多留這些。</summary>
    private const float RunUpLift = 0.1f;
    private const float EdgeSupport = 0.1f;

    /// <summary>站在窄樹枝上時，兩側陡一點也算有支撐。</summary>
    private const float SupportNormal = 0.35f;

    /// <summary>走得上去的陡坡，跳上去不一定站得住（實測 0.61 會滑下去）。</summary>
    private const float LandingNormal = 0.66f;
    private const float MaxStep = 0.35f;
    private const float TimeStep = 0.015f;
    private const float MaxDrop = 16f;
    private const float MaxRange = 11f;
    private const float LipSearch = 0.8f;
    private const float LipReserve = 0.1f;
    private const int LiftoffStride = 5;

    /// <summary>按下跳躍後還會往前滑一段才離地，出了邊緣這麼遠也照樣起跳（實測 0.22）。</summary>
    private const float LipOverrun = 0.15f;
    private const float RegionSize = 3f;
    private const int CandidatesPerRegion = 24;
    private const float OptionSpacing = 0.7f;
    private const int LeapsPerRegion = 2;
    private const int MaxLeapsPerRegion = 5;
    private const float MinReliability = 0.5f;
    private const float SpeedError = 0.4f;
    private const float AngleError = 0.03f;
    private const float StandError = 0.12f;
    private const float RollError = 0.1f;
    private const float MaxRollDrift = 0.5f;

    /// <summary>格點中心踩空時再試四個角，免得漏掉很小的踏腳石。</summary>
    private static readonly Vector2[] SampleOffsets = [new(0, 0), new(0.2f, 0.2f), new(-0.2f, 0.2f), new(0.2f, -0.2f), new(-0.2f, -0.2f)];

    /// <summary>這麼窄的縫會直接跨過去。</summary>
    private const float MaxCrack = 0.3f;

    private readonly Terrain terrain = null!;
    private readonly bool packed;
    private readonly int[][] grid;
    private readonly int gridX;
    private readonly int gridZ;
    private readonly int gridWidth;
    private readonly int gridDepth;
    private readonly List<Vector3> nodes = [];
    private readonly float[] margins;
    private readonly List<Edge>[] edges;
    private readonly int[] component;
    private bool[] reached = [];

    /// <summary>只用來模擬跳躍（<see cref="Fly"/>），不生成圖。</summary>
    public NavGraph(Terrain terrain, float speed)
    {
        this.terrain = terrain;
        Speed = speed;
        (grid, margins, edges, component) = ([], [], [], []);
    }

    /// <param name="terrain">碰撞。</param>
    /// <param name="speed">當前跑步速度。</param>
    /// <param name="start">起點；只展開從這裡能到的平臺。</param>
    /// <param name="launches">彈射板：站上去等它觸發，會被送到固定位置。</param>
    public NavGraph(Terrain terrain, float speed, Vector3 start, IReadOnlyList<Launch> launches)
    {
        this.terrain = terrain;
        Speed = speed;
        (gridX, gridZ) = Key(terrain.Min);
        var (endX, endZ) = Key(terrain.Max);
        (gridWidth, gridDepth) = (endX - gridX + 1, endZ - gridZ + 1);
        grid = new int[gridWidth * gridDepth][];
        BuildNodes();
        margins = new float[nodes.Count];
        edges = new List<Edge>[nodes.Count];
        Parallel.For(0, nodes.Count, Work.Options, index =>
        {
            margins[index] = Margin(nodes[index]);
            edges[index] = WalkEdges(index);
        });
        component = Components();
        Start = Nearest(start, 2f, 1.5f);
        if (Start is { } origin)
            Expand(origin, launches);
    }

    /// <summary>起點對應的節點。</summary>
    public int? Start { get; }

    /// <summary>從起點走、跳、彈射能到的平臺。</summary>
    public bool Reached(int node) => reached[component[node]];

    public float Speed { get; }

    public IReadOnlyList<Vector3> Nodes => nodes;

    public IReadOnlyList<Edge> EdgesOf(int node) => edges[node];

    public int ComponentOf(int node) => component[node];

    /// <summary>節點四周至少多遠還有地面（最多量到 0.6）。</summary>
    public float MarginOf(int node) => margins[node];

    public void AddEdge(int from, Edge edge) => edges[from].Add(edge);

    /// <summary>離 <paramref name="point"/> 水平不超過 <paramref name="radius"/>、高度差不超過 <paramref name="height"/> 的節點。</summary>
    public IEnumerable<int> Near(Vector3 point, float radius, float height) => Near(point, radius, -height, height);

    public int? Nearest(Vector3 point, float radius, float height)
    {
        int? best = null;
        var distance = float.MaxValue;
        foreach (var index in Near(point, radius, height))
        {
            var candidate = Vector3.DistanceSquared(nodes[index], point);
            if (candidate < distance)
                (best, distance) = (index, candidate);
        }

        return best;
    }

    private static (int X, int Z) Key(Vector3 point) => ((int)MathF.Round(point.X / Spacing), (int)MathF.Round(point.Z / Spacing));

    private int[] Column(int x, int z)
    {
        x -= gridX;
        z -= gridZ;
        return x < 0 || z < 0 || x >= gridWidth || z >= gridDepth ? [] : grid[z * gridWidth + x] ?? [];
    }

    private IEnumerable<int> Near(Vector3 point, float radius, float below, float above)
    {
        var (cx, cz) = Key(point);
        var reach = (int)MathF.Ceiling((radius + 0.2f) / Spacing);
        for (var z = cz - reach; z <= cz + reach; z++)
        {
            for (var x = cx - reach; x <= cx + reach; x++)
            {
                foreach (var index in Column(x, z))
                {
                    var delta = nodes[index] - point;
                    if (delta.Y >= below && delta.Y <= above && delta.X * delta.X + delta.Z * delta.Z <= radius * radius)
                        yield return index;
                }
            }
        }
    }

    private void BuildNodes()
    {
        var rows = new List<(int X, List<Vector3> Points)>[gridDepth];
        Parallel.For(0, gridDepth, Work.Options, row =>
        {
            List<float> heights = [];
            List<(int, List<Vector3>)> found = [];
            for (var column = 0; column < gridWidth; column++)
            {
                List<Vector3> points = [];
                foreach (var offset in SampleOffsets)
                {
                    var (x, z) = ((gridX + column) * Spacing + offset.X, (gridZ + row) * Spacing + offset.Y);
                    terrain.Heights(x, z, heights);
                    foreach (var y in heights)
                    {
                        var point = new Vector3(x, y, z);
                        if (y < terrain.Min.Y || y > terrain.Max.Y || points.Any(other => MathF.Abs(other.Y - y) < 0.4f))
                            continue;

                        if (!BodyBlocked(point) && !Buried(point) && Supported(point, EdgeSupport, SupportNormal))
                            points.Add(point);
                    }
                }

                if (points.Count > 0)
                    found.Add((column, points));
            }

            rows[row] = found;
        });

        for (var row = 0; row < gridDepth; row++)
        {
            foreach (var (column, points) in rows[row])
            {
                grid[row * gridWidth + column] = [.. Enumerable.Range(nodes.Count, points.Count)];
                nodes.AddRange(points);
            }
        }
    }

    private bool BodyBlocked(Vector3 feet) =>
        terrain.Touches(feet + new Vector3(0, BodyCenter, 0), BodyRadius)
        || terrain.Touches(feet + new Vector3(0, HeadCenter, 0), BodyRadius);

    /// <summary>上面緊挨著還有一層能站的地面：這一層埋在石板裡，站不進去。</summary>
    private bool Buried(Vector3 point) => terrain.GroundBelow(point.X, point.Z, point.Y + BodyCenter, point.Y + 0.3f) is not null;

    /// <summary>四周 <paramref name="radius"/> 遠處也有差不多高的地面。</summary>
    private bool Supported(Vector3 point, float radius, float steepest = Terrain.WalkableNormal) =>
        Ground(point, radius, 0, steepest) && Ground(point, -radius, 0, steepest) && Ground(point, 0, radius, steepest) && Ground(point, 0, -radius, steepest);

    private bool Ground(Vector3 point, float dx, float dz, float steepest)
    {
        var slack = 0.15f + MathF.Max(MathF.Abs(dx), MathF.Abs(dz));
        return terrain.GroundBelow(point.X + dx, point.Z + dz, point.Y + slack, point.Y - slack, steepest) is not null;
    }

    private float Margin(Vector3 point)
    {
        for (var radius = 0.6f; radius > 0.15f; radius -= 0.1f)
        {
            if (Supported(point, radius))
                return radius;
        }

        return 0.1f;
    }

    /// <summary>兩點之間沿直線走得通：一路有地面、沒有高臺階、身體不撞牆。</summary>
    public bool CanWalk(Vector3 from, Vector3 to)
    {
        var offset = new Vector2(to.X - from.X, to.Z - from.Z);
        var steps = Math.Max(1, (int)MathF.Ceiling(offset.Length() / 0.125f));
        var height = from.Y;
        var crack = 0f;
        for (var i = 1; i <= steps; i++)
        {
            var x = from.X + offset.X * i / steps;
            var z = from.Z + offset.Y * i / steps;
            if (terrain.GroundBelow(x, z, height + MaxStep, height - MaxStep) is not { } ground)
            {
                crack += offset.Length() / steps;
                if (crack > MaxCrack || i == steps)
                    return false;

                continue;
            }

            crack = 0;
            height = ground;
            if (i % 2 == 0 && BodyBlocked(new Vector3(x, height, z)))
                return false;
        }

        return MathF.Abs(height - to.Y) < 0.05f;
    }

    /// <summary>走得通，而且左右各偏一點也還踩在地上。</summary>
    public bool CanStroll(Vector3 from, Vector3 to)
    {
        if (packed)
            return CanStrollOnGrid(from, to);

        var offset = new Vector2(to.X - from.X, to.Z - from.Z);
        if (offset.LengthSquared() < 1e-4f)
            return true;

        var side = Vector2.Normalize(new Vector2(-offset.Y, offset.X)) * 0.3f;
        var steps = (int)MathF.Ceiling(offset.Length() / 0.25f);
        var height = from.Y;
        for (var i = 1; i < steps; i++)
        {
            var x = from.X + offset.X * i / steps;
            var z = from.Z + offset.Y * i / steps;
            if (terrain.GroundBelow(x, z, height + MaxStep, height - MaxStep) is not { } ground)
                return false;

            height = ground;
            if (terrain.GroundBelow(x + side.X, z + side.Y, height + 0.4f, height - 0.4f) is null || terrain.GroundBelow(x - side.X, z - side.Y, height + 0.4f, height - 0.4f) is null)
                return false;
        }

        return CanWalk(from, to);
    }

    private List<Edge> WalkEdges(int index)
    {
        List<Edge> result = [];
        var from = nodes[index];
        var (x, z) = Key(from);
        for (var dz = -1; dz <= 1; dz++)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dz == 0)
                    continue;

                foreach (var target in Column(x + dx, z + dz))
                {
                    if (MathF.Abs(nodes[target].Y - from.Y) < 1f && CanWalk(from, nodes[target]))
                        result.Add(new Edge(target, MoveKind.Walk, new Vector2(nodes[target].X - from.X, nodes[target].Z - from.Z).Length() / Speed));
                }
            }
        }

        return result;
    }

    private int[] Components()
    {
        var label = new int[nodes.Count];
        Array.Fill(label, -1);
        var next = 0;
        var queue = new Queue<int>();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (label[i] >= 0)
                continue;

            label[i] = next;
            queue.Enqueue(i);
            while (queue.TryDequeue(out var node))
            {
                foreach (var edge in edges[node])
                {
                    if (label[edge.Target] >= 0)
                        continue;

                    label[edge.Target] = next;
                    queue.Enqueue(edge.Target);
                }
            }

            next++;
        }

        return label;
    }

    /// <summary>一層一層往外擴：先算當前這批平臺能跳到哪，新到的平臺進下一批。</summary>
    private void Expand(int origin, IReadOnlyList<Launch> launches)
    {
        var members = Enumerable.Range(0, nodes.Count).ToLookup(node => component[node]);
        reached = new bool[component.Max() + 1];
        reached[component[origin]] = true;
        List<int> frontier = [component[origin]];
        while (frontier.Count > 0)
        {
            List<int> batch = [.. frontier.SelectMany(platform => members[platform])];
            foreach (var launch in launches)
            {
                if (Nearest(launch.Landing, 2.5f, 4f) is not { } landing)
                    continue;

                foreach (var node in batch.Where(node => OnPad(nodes[node], launch.Pad)))
                    edges[node].Add(new Edge(landing, MoveKind.Launch, launch.Wait + launch.Flight, Launch: launch));
            }

            AddLeaps(batch);
            frontier = [.. batch.SelectMany(node => edges[node]).Select(edge => component[edge.Target]).Distinct().Where(platform => !reached[platform])];
            foreach (var platform in frontier)
                reached[platform] = true;
        }
    }

    /// <summary>彈射板是個約 2 米高的蘑菇，頂上和板面都算；帽子底下本來就站不了人。</summary>
    private static bool OnPad(Vector3 point, Pad pad) =>
        point.Y > pad.Position.Y - 0.5f && point.Y < pad.Position.Y + 2.6f && new Vector2(point.X - pad.Position.X, point.Z - pad.Position.Z).Length() < pad.Radius * 0.6f;

    /// <summary>
    /// 每個節點對附近每塊別的平臺挑兩個最合適的落點；再按「出發平臺的一小片區域 → 目標平臺」分組，
    /// 從最好跳的開始模擬，夠用就停，避免把幾百萬種跳法全算一遍。
    /// </summary>
    private void AddLeaps(List<int> sources)
    {
        var groups = new ConcurrentDictionary<(int From, int To, int X, int Z), ConcurrentBag<(float Score, int From, int To)>>();
        Parallel.ForEach(sources, Work.Options, () => new Dictionary<int, List<(float Score, int To)>>(), (index, _, options) =>
        {
            options.Clear();
            var from = nodes[index];
            var home = component[index];
            var reach = (int)MathF.Ceiling(MaxRange / Spacing);
            var (cx, cz) = Key(from);
            for (var z = cz - reach; z <= cz + reach; z++)
            {
                for (var x = cx - reach; x <= cx + reach; x++)
                {
                    foreach (var target in Column(x, z))
                    {
                        if (component[target] == home || Score(index, target) is not { } score)
                            continue;

                        if (!options.TryGetValue(component[target], out var list))
                            options[component[target]] = list = [];

                        list.Add((score, target));
                    }
                }
            }

            foreach (var (to, list) in options)
            {
                var bag = groups.GetOrAdd((home, to, (int)MathF.Floor(from.X / RegionSize), (int)MathF.Floor(from.Z / RegionSize)), static _ => []);
                var first = list.Min();
                bag.Add((first.Score, index, first.To));

                // 最好的落點可能正好在跳不到的邊角上，再留一個隔開一點的。
                var others = list.Where(item => Vector3.DistanceSquared(nodes[item.To], nodes[first.To]) > OptionSpacing * OptionSpacing).ToList();
                if (others.Count > 0)
                    bag.Add((others.Min().Score, index, others.Min().To));
            }

            return options;
        }, static _ => { });

        var found = new ConcurrentBag<(int From, Edge Edge)>();
        Parallel.ForEach(groups, Work.Options, group =>
        {
            var kept = 0;
            foreach (var (_, from, to) in group.Value.OrderBy(static item => item.Score).ThenBy(static item => item.From).Take(CandidatesPerRegion))
            {
                if (FindLeap(from, to) is not { } edge)
                    continue;

                found.Add((from, edge));
                if (component[edge.Target] != group.Key.To)
                    continue;

                kept++;
                if (kept >= MaxLeapsPerRegion || kept >= LeapsPerRegion && edge.Leap!.Reliability >= 1)
                    break;
            }
        });

        foreach (var (from, edge) in found.OrderBy(static item => item.From).ThenBy(static item => item.Edge.Target).ThenBy(static item => item.Edge.Seconds))
            edges[from].Add(edge);
    }

    /// <summary>越小越好跳；null 表示速度不夠。</summary>
    private float? Score(int from, int to)
    {
        var offset = nodes[to] - nodes[from];
        if (offset.Y is < -MaxDrop or > JumpPhysics.PeakHeight + LedgeSnap + RunUpLift)
            return null;

        var airTime = AirTime(offset.Y);
        var distance = new Vector2(offset.X, offset.Z).Length();
        var speed = (distance - LipSearch) / airTime;
        return speed > Speed ? null : distance / airTime + (0.6f - margins[to]) * 8 + (0.6f - margins[from]) * 2;
    }

    /// <summary>落到這個高度差的滯空時間；比跳躍頂點還高的靠踩臺沿，按到頂點算。</summary>
    private static float AirTime(float rise) => JumpPhysics.AirTime(MathF.Min(rise, JumpPhysics.PeakHeight - 0.01f))!.Value;

    private Edge? FindLeap(int from, int to)
    {
        var (start, target) = (nodes[from], nodes[to]);
        var offset = new Vector2(target.X - start.X, target.Z - start.Z);
        var distance = offset.Length();
        if (distance < 0.05f)
            return null;

        var direction = offset / distance;
        Leap? best = null;
        foreach (var liftoff in Liftoffs(start, direction))
        {
            var remaining = new Vector2(target.X - liftoff.X, target.Z - liftoff.Z).Length();
            var ideal = remaining / AirTime(target.Y - liftoff.Y);

            // 貼著牆往上翻時，會先被擋住一段時間，實際需要的速度更高。
            foreach (var extra in (ReadOnlySpan<float>)[0f, 0.8f, 1.6f, MathF.Max(1.7f, Speed - ideal)])
            {
                var speed = Math.Clamp(ideal + extra, JumpPhysics.MinSpeed, Speed);
                if (TryLeap(start, liftoff, direction, speed) is { } leap && (best is null || leap.Reliability > best.Reliability))
                    best = leap;

                if (best is { Reliability: >= 1 } || ideal + extra >= Speed)
                    break;
            }

            if (best is { Reliability: >= 1 })
                break;
        }

        if (best is null || Nearest(best.Landing, Spacing, 0.4f) is not { } node || component[node] == component[from])
            return null;

        return new Edge(node, MoveKind.Jump, 0.35f + JumpPhysics.PressDelay(best.Speed) + JumpPhysics.LiftDelay + best.Seconds, best);
    }

    private Leap? TryLeap(Vector3 node, Vector3 liftoff, Vector2 direction, float speed)
    {
        var runUp = JumpPhysics.RunUp(speed);
        var (x, z) = (liftoff.X - direction.X * runUp, liftoff.Z - direction.Y * runUp);
        if (terrain.GroundBelow(x, z, liftoff.Y + 0.6f, liftoff.Y - 0.6f) is not { } ground)
            return null;

        // 起跳那一下可能已經頂著牆，所以只要求站位能站住，不要求站位到離地點一路通暢。
        var stand = new Vector3(x, ground, z);
        if (!Supported(stand, EdgeSupport, SupportNormal) || !CanWalk(node, stand))
            return null;

        if (Fly(stand, direction, speed) is not { } landing || !Near(landing.Point, Spacing, 0.4f).Any())
            return null;

        // 全速跳也會衝過頭（起跳晚一兩幀），所以誤差不按最高速度封頂。
        var hits = Footing(landing.Point);
        foreach (var (speedError, angleError) in (ReadOnlySpan<(float, float)>)[(SpeedError, 0), (-SpeedError, 0), (0, AngleError), (0, -AngleError)])
        {
            var (sin, cos) = MathF.SinCos(angleError);
            var turned = new Vector2(direction.X * cos - direction.Y * sin, direction.X * sin + direction.Y * cos);
            if (Fly(stand, turned, speed + speedError) is { } other && Close(other.Point, landing.Point))
                hits += Footing(other.Point);
        }

        // 站位左右偏一點，可能就會蹭到旁邊的柱子。
        foreach (var side in (ReadOnlySpan<float>)[StandError, -StandError])
        {
            var (sx, sz) = (stand.X - direction.Y * side, stand.Z + direction.X * side);
            if (terrain.GroundBelow(sx, sz, stand.Y + MaxStep, stand.Y - MaxStep) is { } level && Fly(new Vector3(sx, level, sz), direction, speed) is { } other && Close(other.Point, landing.Point))
                hits += Footing(other.Point);
        }

        var reliability = hits / 7f;
        if (reliability < MinReliability)
            return null;

        if (landing.Scraped)
            reliability *= ScrapeReliability;

        if (landing.Snapped || !Clears(SmallHeightError))
            reliability *= NoClearance;
        else if (!Clears(HeightError))
            reliability *= TightClearance;

        // 路線圖檔案裡只存兩位小數，這裡先取整，讀出來的才和現場算的一樣。
        return new Leap(stand, direction, speed, landing.Point, landing.Seconds, MathF.Round(reliability * 100) / 100);

        // 少跳一點還能落到同一個檯面上；只落到臺沿下面的窄邊不算，身體會被檯面側壁頂開。
        bool Clears(float shortfall) =>
            Fly(stand, direction, speed, shortfall) is { Snapped: false } low && Close(low.Point, landing.Point) && low.Point.Y > landing.Point.Y - LedgeSnap;
    }

    /// <summary>不停步的跳法：全速跑過來，提前一點起跳，落在同一個地方。站位是全速助跑的起點。</summary>
    public static Vector3 RollStand(Leap leap, float speed)
    {
        var back = speed * leap.Seconds + JumpPhysics.RunUp(speed);
        return new Vector3(leap.Landing.X - leap.Direction.X * back, leap.Stand.Y, leap.Landing.Z - leap.Direction.Y * back);
    }

    /// <summary>用地形檢驗 <see cref="RollStand"/>：方向、左右、起跳時機各偏一點都要落在同一處。</summary>
    public bool CanRoll(Leap leap)
    {
        var stand = RollStand(leap, Speed);
        if (terrain.GroundBelow(stand.X, stand.Z, stand.Y + LedgeSnap, stand.Y - LedgeSnap) is not { } level)
            return false;

        var direction = leap.Direction;
        var side = new Vector2(-direction.Y, direction.X) * StandError;
        var ahead = direction * RollError;
        foreach (var (offset, angle, shortfall) in (ReadOnlySpan<(Vector2, float, float)>)[(default, 0, 0), (default, 0, SmallHeightError), (side, 0, 0), (-side, 0, 0), (ahead, 0, 0), (-ahead, 0, 0), (default, AngleError, 0), (default, -AngleError, 0)])
        {
            var (sin, cos) = MathF.SinCos(angle);
            var turned = new Vector2(direction.X * cos - direction.Y * sin, direction.X * sin + direction.Y * cos);
            var (x, z) = (stand.X + offset.X, stand.Z + offset.Y);
            if (terrain.GroundBelow(x, z, level + LedgeSnap, level - LedgeSnap) is not { } ground
                || Fly(new Vector3(x, ground, z), turned, Speed, shortfall) is not { Snapped: false } landing
                || MathF.Abs(landing.Point.Y - leap.Landing.Y) > LedgeSnap || new Vector2(landing.Point.X - leap.Landing.X, landing.Point.Z - leap.Landing.Z).Length() > MaxRollDrift)
                return false;
        }

        return true;
    }

    /// <summary>落在陡面上多半會滑下去，只算半次成功。</summary>
    private float Footing(Vector3 point) => terrain.GroundBelow(point.X, point.Z, point.Y + 0.05f, point.Y - 0.05f, LandingNormal) is null ? 0.5f : 1;

    /// <summary>有誤差時落點只偏了一點，沒有掉到別的高度去。</summary>
    private static bool Close(Vector3 a, Vector3 b) =>
        MathF.Abs(a.Y - b.Y) < 0.6f && new Vector2(a.X - b.X, a.Z - b.Z).Length() < 1f;

    /// <summary>離地點：格點本身，以及沿跳躍方向的平臺邊緣。</summary>
    private IEnumerable<Vector3> Liftoffs(Vector3 from, Vector2 direction)
    {
        yield return from;
        var last = from;
        var steps = 0;
        for (var distance = 0.05f; distance <= LipSearch; distance += 0.05f)
        {
            var x = from.X + direction.X * distance;
            var z = from.Z + direction.Y * distance;
            if (terrain.GroundBelow(x, z, last.Y + MaxStep, last.Y - MaxStep) is { } ground)
            {
                last = new Vector3(x, ground, z);

                // 很小的踏腳石上，兩頭都可能站不下助跑，中間的位置也要試。
                if (++steps % LiftoffStride == 0 && distance < LipSearch - 0.1f)
                    yield return last;

                continue;
            }

            var back = distance - 0.05f - LipReserve;
            if (back > 0.05f)
                yield return new Vector3(from.X + direction.X * back, last.Y, from.Z + direction.Y * back);

            var beyond = distance - 0.05f + LipOverrun;
            yield return new Vector3(from.X + direction.X * beyond, last.Y, from.Z + direction.Y * beyond);
            yield break;
        }

        yield return last;
    }

    /// <summary>從站定開始模擬：地面加速、離地、撞牆滑動、落地。</summary>
    /// <param name="shortfall">假設跳得比理論低多少，用來檢驗高度餘量。</param>
    public (Vector3 Point, float Seconds, bool Scraped, bool Snapped)? Fly(Vector3 stand, Vector2 direction, float speed, float shortfall = 0)
    {
        // 地面加速段，可能被牆擋住。
        var runUp = JumpPhysics.RunUp(speed);
        var feet = stand;
        var crack = 0f;
        for (var moved = 0f; moved < runUp;)
        {
            var step = MathF.Min(0.1f, runUp - moved);
            moved += step;
            if (Move(feet, direction * step, feet.Y) is not { } next)
                return null;

            if (terrain.GroundBelow(next.X, next.Z, feet.Y + MaxStep, feet.Y - MaxStep) is { } ground)
                (feet, crack) = (next with { Y = ground }, 0);
            else if ((crack += step) <= MaxCrack)
                feet = next;
            else
                return null;
        }

        var origin = feet.Y;
        var scraped = false;
        for (var time = TimeStep; ; time += TimeStep)
        {
            var height = origin + JumpPhysics.Rise(time) - shortfall * MathF.Min(1, time / 0.2f);
            if (height < origin - MaxDrop || height < terrain.Min.Y || Move(feet, direction * (speed * TimeStep), height) is not { } body || terrain.PushOut(body + new Vector3(0, LegRadius, 0), LegRadius, LegSupport) is not { } leg)
                return null;

            var next = new Vector3(leg.X, height, leg.Z);

            // 只有正面頂牆會保住速度，升過牆頂後繼續往前；斜著擦牆不行。
            var drift = (next.X - stand.X) * direction.Y - (next.Z - stand.Z) * direction.X;
            scraped |= MathF.Abs(drift) > CleanDrift;
            if (MathF.Abs(drift) > MaxDrift || terrain.Overhang(next + new Vector3(0, HeadCenter, 0), BodyRadius) || terrain.Overhang(next + new Vector3(0, BodyCenter, 0), FlightRadius))
                return null;

            if (height < feet.Y && terrain.GroundBelow(next.X, next.Z, MathF.Max(feet.Y + 0.01f, height + LedgeSnap), height) is { } ground)
                return (next with { Y = ground }, time, scraped, ground > origin + JumpPhysics.PeakHeight - shortfall);

            feet = next;
        }
    }

    private Vector3? Move(Vector3 feet, Vector2 offset, float height)
    {
        var center = new Vector3(feet.X + offset.X, height + BodyCenter, feet.Z + offset.Y);
        return terrain.PushOut(center, FlightRadius) is { } pushed ? new Vector3(pushed.X, height, pushed.Z) : null;
    }
}
