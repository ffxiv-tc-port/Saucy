// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Autopilot.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Numerics;
using Saucy.LeapOfFaith.Pathing.Nav;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Saucy.LeapOfFaith.Pathing;

public enum LeapPhase
{
    Idle,
    Loading,
    Gate,
    Building,
    Planning,
    Running,
    Recovering,
    Chest,
    Finished,
}

/// <summary>一整局：讀關卡、進入場圈、規劃、跑、掉了重來、開寶箱。</summary>
public sealed class Autopilot : IDisposable
{
    private const double HopSeconds = 1.2;
    private const float HopReset = 0.8f;
    private const float StreamRadius = 600f;
    private const float RoundSeconds = 600f;

    /// <summary>留給意外和開箱的時間。</summary>
    private const float ReserveSeconds = 40f;
    private const double NoRouteTimeout = 5;
    private const double LoadSettleSeconds = 1;
    private const double LoadTimeout = 40;

    /// <summary>讀關卡（整張圖層）與讀獎盃表失敗後重試的間隔：每幀讀會每幀配置。</summary>
    private const double ReadIntervalSeconds = 0.25;

    /// <summary>有現成路線圖時，這麼久還讀不到獎盃表才去載入全場地形。</summary>
    private const double PackedPatience = 8;
    private const double GateTimeout = 15;
    private const double ChestTimeout = 12;
    private const double ChestRetrySeconds = 1.5;
    private const double StillSeconds = 0.4;
    private const float StillDistance = 0.01f;
    private const float GateReach = 25f;
    private const float PickupTolerance = 0.45f;
    private const float PickupHeight = 0.95f;

    /// <summary>碰到獎盃後，這麼久遊戲還沒記上就算沒拿到。</summary>
    private const double ConfirmSeconds = 3;

    /// <summary>離獎盃這麼近時停下來等確認：跑著穿過判定圈太快，遊戲不一定記上。</summary>
    private const float HoldReach = 0.4f;
    private const double HoldSeconds = 0.5;

    /// <summary>一次都沒確認過，卻已經這麼多次沒拿到，說明持有數本身沒在更新。</summary>
    private const int MaxUnconfirmed = 2;

    /// <summary>跑完再回去拿，除了 <see cref="ReserveSeconds"/> 還要多出這些時間；不然重新規劃會因為時間不夠直接停掉，連寶箱都開不了。</summary>
    private const float ReturnSeconds = 15f;
    private const float ChestReach = 8f;
    private const float DefaultSpeed = 6f;
    private const float JogSpeed = 7.2f;
    private const uint JogStatus = 4209;
    private const int MaxFailures = 40;

    /// <summary>去拿同一個獎盃時跳失敗這麼多次，就看看不拿它能不能繞開這一跳。</summary>
    private const int TrophyAttempts = 3;

    /// <summary>27 關的現成路線圖和手工修正，隨插件一起釋出。</summary>
    private static string DataDirectory => Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName!, "Data", "Leap");

    private readonly Movement movement;
    private readonly Runner runner;
    private readonly Stopwatch phaseClock = new();
    private readonly Stopwatch quiet = new();
    private readonly Stopwatch roundClock = new();
    private readonly Stopwatch noRoute = new();
    private readonly Stopwatch chestClock = new();
    private readonly Stopwatch still = Stopwatch.StartNew();
    private readonly HashSet<int> collected = [];
    private readonly Stopwatch verifyClock = new();

    /// <summary>碰到了、等遊戲確認的獎盃，以及碰到的時刻。</summary>
    private readonly Dictionary<int, double> pending = [];

    /// <summary>碰過但遊戲沒記上的。</summary>
    private readonly HashSet<int> missed = [];

    /// <summary>已經專門回去拿過一次的。</summary>
    private readonly HashSet<int> retried = [];

    /// <summary>人還在判定範圍裡的；沒記上之後要先離開再碰到才算再試一次，不然會一直停在原地。</summary>
    private readonly HashSet<int> inside = [];
    private (int Gold, int Silver, int Bronze)? lastHeld;
    private (int Trophy, double Since)? holding;
    private bool verifying;
    private bool positionLogged;
    private int confirmedCount;
    private int missedCount;
    private bool replanDue;
    private double plannedAt;
    private int returns;
    private Task<PackedCourse?>? packing;
    private Task<RoutePlanner>? building;
    private Task<Route?>? planning;
    private RoutePlanner? planner;
    private float speed;
    private int failures;
    private readonly Dictionary<int, int> attempts = [];
    private (int Trophy, Leg.Jump Jump)? doubtful;
    private bool padFailed;
    private ushort content;
    private Vector3 lastPosition;
    private Vector3 stuckAt;
    private int stuckCount;
    private Vector2? hop;
    private bool hopped;
    private double nextLoadRead;
    private double nextHeldRead;

    public Autopilot(Movement movement)
    {
        this.movement = movement;
        runner = new Runner(movement);
    }

    public LeapPhase Phase { get; private set; }

    public string Message { get; private set; } = "未啟動";

    public Course? Course { get; private set; }

    public Route? Route { get; private set; }

    public IReadOnlySet<int> Collected => collected;

    /// <summary>碰到了、正在等遊戲確認的獎盃。</summary>
    public IReadOnlyCollection<int> Pending => pending.Keys;

    /// <summary>碰過但遊戲沒記上的獎盃。</summary>
    public IReadOnlySet<int> Missed => missed;

    public int Failures => failures;

    /// <summary>優先用遊戲裡的倒計時；讀不到時按進場時間推算。</summary>
    public float RemainingSeconds => CourseReader.TimeLeft ?? MathF.Max(0, RoundSeconds - (float)roundClock.Elapsed.TotalSeconds);

    public int RemainingLegs => runner.Remaining;

    /// <summary>上一次跑完並開了寶箱。</summary>
    public bool Completed { get; private set; }

    public bool Active => Phase is not (LeapPhase.Idle or LeapPhase.Finished);

    /// <summary>上一次停下是因為預算路線在這一關不能用（讀不到、算不出、跑不通），呼叫端該改用舊做法。</summary>
    public bool FallbackRequested { get; private set; }

    /// <summary>沒有可用的現成路線圖時，是否現場讀碰撞計算；關閉時直接要求退回。每次 <see cref="Start"/> 前由呼叫端設定。</summary>
    public bool AllowLiveCapture { get; set; }

    /// <summary>進場時呼叫，開始計這一局的時間。</summary>
    public void BeginRound()
    {
        roundClock.Restart();
        if (!Active)
            Route = null;
    }

    public void Start()
    {
        if (Active || !CourseReader.IsLeapTerritory(Svc.ClientState.TerritoryType) || CourseReader.ContentId == 0)
            return;

        Completed = false;
        FallbackRequested = false;
        collected.Clear();
        pending.Clear();
        missed.Clear();
        retried.Clear();
        inside.Clear();
        lastHeld = null;
        holding = null;
        verifying = true;
        positionLogged = false;
        confirmedCount = 0;
        missedCount = 0;
        replanDue = false;
        plannedAt = 0;
        returns = 0;
        verifyClock.Restart();
        nextLoadRead = 0;
        nextHeldRead = 0;
        failures = 0;
        attempts.Clear();
        doubtful = null;
        hop = null;
        stuckCount = 0;
        padFailed = false;
        Course = null;
        Route = null;
        planner = null;
        building = null;
        planning = null;
        content = CourseReader.ContentId;
        var path = Path.Combine(DataDirectory, PackedCourse.FileName(content));
        packing = Task.Run(() => PackedCourse.Load(path));
        quiet.Reset();
        noRoute.Reset();
        Enter(LeapPhase.Loading, "正在讀取關卡");
        Journal.Write($"剩餘時間 {RemainingSeconds:F0} 秒（{(CourseReader.TimeLeft is null ? "推算" : "遊戲倒計時")}），副本物件 {CourseReader.DirectorCount}");
    }

    /// <param name="fallback">true＝預算路線不能用，要求呼叫端退回舊做法；手動接手、時間到、急停這類單純停止傳 false。</param>
    public void Stop(string reason = "已停止", bool fallback = false)
    {
        if (!Active)
            return;

        FallbackRequested = fallback;
        runner.Cancel();
        movement.Release();
        CollisionCapture.ForceStreaming(default, -1);
        Enter(LeapPhase.Finished, reason);
    }

    public void Dispose() => Stop();

    public void Update()
    {
        if (!Active)
            return;

        if (CourseReader.ContentId != content)
        {
            Stop("已離開關卡");
            return;
        }

        if (Svc.Objects.LocalPlayer is not { } player || Svc.Condition[ConditionFlag.BetweenAreas])
            return;

        if (RemainingSeconds <= 0)
        {
            Stop("挑戰時間到了");
            return;
        }

        if (movement.UserInput)
        {
            Stop("檢測到手動移動，已交還控制");
            return;
        }

        // 傳送後會先懸空再落下，掉落途中也沒法規劃，所以要等位置不動。
        if (Vector3.Distance(player.Position, lastPosition) > StillDistance)
            still.Restart();

        lastPosition = player.Position;
        MarkCollected(player.Position);
        switch (Phase)
        {
            case LeapPhase.Loading:
                UpdateLoading(player.Position);
                break;
            case LeapPhase.Gate:
                UpdateGate(player.Position);
                break;
            case LeapPhase.Building when building is { IsCompleted: true } && still.Elapsed.TotalSeconds >= StillSeconds:
                if (building.IsFaulted)
                {
                    Svc.Log.Error(building.Exception, "生成路線圖失敗");
                    Stop("生成路線圖失敗，詳情見日誌", true);
                    return;
                }

                planner = building.Result;
                BeginPlan(player.Position);
                break;
            case LeapPhase.Planning when planning is { IsCompleted: true }:
                BeginRun(player.Position);
                break;
            case LeapPhase.Running:
                UpdateRunning(player.Position);
                break;
            case LeapPhase.Recovering:
                UpdateRecovering(player.Position);
                break;
            case LeapPhase.Chest:
                UpdateChest(player.Position);
                break;
        }
    }

    private void UpdateLoading(Vector3 position)
    {
        if (packing is not { IsCompleted: true } ready)
            return;

        if (ready.IsFaulted)
            Svc.Log.Error(ready.Exception, "讀取現成路線圖失敗，改為現場計算");

        speed = CurrentSpeed();
        var packed = ready.IsCompletedSuccessfully && ready.Result is { } saved && saved.Graph.Speed == speed ? ready.Result : null;

        if (packed is null && !AllowLiveCapture)
        {
            Stop(speed == DefaultSpeed ? "這一關沒有現成路線圖" : $"現成路線圖是照跑速 {DefaultSpeed} 算的，目前跑速 {speed}", true);
            return;
        }

        // 載入全場地形會卡頓，只有現場計算時才需要。
        if (AllowLiveCapture && (packed is null || phaseClock.Elapsed.TotalSeconds > PackedPatience))
            CollisionCapture.ForceStreaming(position, StreamRadius);

        if (phaseClock.Elapsed.TotalSeconds < nextLoadRead)
            return;

        nextLoadRead = phaseClock.Elapsed.TotalSeconds + ReadIntervalSeconds;
        var loaded = AllowLiveCapture && CollisionCapture.IsLoading ? null : CourseReader.Read(position);
        if (loaded is not { } course)
        {
            quiet.Reset();
            if (phaseClock.Elapsed.TotalSeconds > LoadTimeout)
                Stop($"讀不到關卡資料：{CourseReader.Describe()}", true);

            return;
        }

        quiet.Start();
        if (quiet.Elapsed.TotalSeconds < LoadSettleSeconds)
            return;

        if (packed is not null && packed.Course.Candidates.Select(static item => item.LayoutId).ToHashSet().SetEquals(course.Candidates.Select(static item => item.LayoutId)))
        {
            CollisionCapture.ForceStreaming(default, -1);
            Course = packed.Course with { Trophies = course.Trophies };
            Journal.Write($"關卡 {content}：現成路線圖，{packed.Graph.Nodes.Count} 個節點，{course.Trophies.Count} 個獎盃");
            var known = Course;
            building = Task.Run(() => Corrected(new RoutePlanner(packed.Graph, known)));
            Enter(LeapPhase.Gate, "正在走進入場圈");
            return;
        }

        if (packed is not null)
        {
            if (!AllowLiveCapture)
            {
                Stop("現成路線圖和這一關對不上（可能是改版改了關卡）", true);
                return;
            }

            // 遊戲更新改了關卡：現成的圖作廢，回到現場計算。
            Journal.Write($"關卡 {content}：和現成路線圖對不上，改為現場計算");
            packing = Task.FromResult<PackedCourse?>(null);
            quiet.Reset();
            return;
        }

        Course = course;
        var mesh = CollisionCapture.Capture();
        CollisionCapture.ForceStreaming(default, -1);
        if (mesh.Triangles.Count == 0)
        {
            Stop("讀不到碰撞資料", true);
            return;
        }

        Journal.Write($"關卡 {content}：{mesh.Triangles.Count} 個三角形，{course.Trophies.Count} 個獎盃，速度 {speed}");

        // 生成路線圖要幾秒，走進入場圈的同時在後臺算。
        building = Task.Run(() => new RoutePlanner(new NavGraph(CourseTerrain.Build(mesh, course), speed, course.Start, CourseLaunches.Of(course)), course));
        Enter(LeapPhase.Gate, "正在走進入場圈");
    }

    private RoutePlanner Corrected(RoutePlanner planner)
    {
        foreach (var correction in Correction.Load(DataDirectory, content))
            planner.Apply(correction);

        return planner;
    }

    private void UpdateGate(Vector3 position)
    {
        var course = Course!;
        if (course.Gate is not { } gate || Vector3.Distance(position, gate.Position) > GateReach)
        {
            movement.Drive(null);
            Enter(LeapPhase.Building, "正在生成路線圖");
            return;
        }

        var offset = new Vector2(gate.Position.X - position.X, gate.Position.Z - position.Z);
        movement.Drive(offset.Length() > 0.3f ? offset : null);
        if (phaseClock.Elapsed.TotalSeconds > GateTimeout)
            Stop("走進入場圈後沒有被送到起點", true);
    }

    private void BeginPlan(Vector3 position)
    {
        var (current, budget, done) = (planner!, RemainingSeconds - ReserveSeconds, collected.ToHashSet());
        var suspect = doubtful;
        doubtful = null;

        // 沒拿到的都會排進這次規劃，不用再為它們重算。
        replanDue = false;
        plannedAt = verifyClock.Elapsed.TotalSeconds;
        planning = Task.Run(() =>
        {
            if (suspect is var (trophy, jump) && current.Plan(position, done.Append(trophy).ToHashSet(), budget) is { } without && !RoutePlanner.Repeats(without, jump))
            {
                Journal.Write($"獎盃 {trophy} 連續 {TrophyAttempts} 次沒跳到，放棄它");
                current.GiveUp(trophy);
                return without;
            }

            return current.Plan(position, done, budget);
        });
        Enter(LeapPhase.Planning, "正在規劃路線");
    }

    private void BeginRun(Vector3 position)
    {
        if (planning!.IsFaulted)
        {
            Svc.Log.Error(planning.Exception, "規劃路線失敗");
            Stop("規劃路線失敗，詳情見日誌", true);
            return;
        }

        if (planning.Result is not { } route)
        {
            // 掉到場地外面時，要過一會兒才會被送回起點。
            noRoute.Start();
            if (noRoute.Elapsed.TotalSeconds < NoRouteTimeout)
            {
                still.Restart();
                Enter(LeapPhase.Recovering, "等待回到場地");
                return;
            }

            Stop(padFailed ? "彈射板沒有反應，也沒有別的路能到終點" : $"從當前位置找不到路線（{position:F1}）", true);
            return;
        }

        noRoute.Reset();
        Route = route;
        Journal.Write($"路線：{route.Trophies.Count} 個獎盃，終點 {route.ReachesGoal}，{route.Jumps} 跳，約 {route.Seconds:F0} 秒；剩餘 {RemainingSeconds:F0} 秒（{(CourseReader.TimeLeft is null ? "推算" : "遊戲倒計時")}）");
        // 回去再拿不算失誤，另起一個檔名，免得蓋掉前面的軌跡。
        runner.Start(route.Legs, speed, $"leap{content}-{failures:D2}{(returns > 0 ? $"-r{returns}" : string.Empty)}");
        Enter(LeapPhase.Running, RunningMessage(route));
    }

    private static string RunningMessage(Route route) => route.ReachesGoal ? "正在跑" : "正在跑（這條路線到不了終點）";

    private void UpdateRunning(Vector3 position)
    {
        if (HoldForConfirm(position))
        {
            runner.Hold();
            return;
        }

        if (replanDue && runner.Current is Leg.Walk && !Jumping)
        {
            replanDue = false;

            // 剩下的時間要夠重新跑完整條路線，不然可能連終點都到不了；這種情況留到跑完再說。
            if (RemainingSeconds - ReserveSeconds > Route!.Seconds && GoBack())
                return;
        }

        runner.Update();
        switch (runner.State)
        {
            // 最後碰到的獎盃還沒有結果，等它確認或超時。
            case RunState.Done when pending.Count > 0:
                break;
            case RunState.Done when RemainingSeconds > ReserveSeconds + ReturnSeconds && GoBack():
                break;
            case RunState.Done when Route!.ReachesGoal:
                Enter(LeapPhase.Chest, "到達終點，正在開寶箱");
                chestClock.Reset();
                break;
            case RunState.Done:
                Stop("能拿的獎盃都拿了，但到不了終點", true);
                break;
            case RunState.Failed:
                failures++;
                if (runner.Current is Leg.Jump jump)
                {
                    planner!.ReportFailure(jump);
                    // 已經碰過的不是這一跳要去拿的：等確認的，和沒記上、還沒專門回去拿的。
                    var next = Route!.Trophies.FirstOrDefault(index => !collected.Contains(index) && !pending.ContainsKey(index) && (!missed.Contains(index) || retried.Contains(index)), -1);
                    attempts[next] = attempts.GetValueOrDefault(next) + 1;
                    if (next >= 0 && attempts[next] >= TrophyAttempts)
                        doubtful = (next, jump);
                }
                else if (runner.Current is Leg.Ride ride)
                {
                    padFailed = true;
                    planner!.ReportFailure(ride);
                }
                else if (runner.Current is Leg.Walk)
                {
                    planner!.ReportFailure(runner.FailedAt);
                    if (runner.Stuck)
                        PrepareHop();
                }

                still.Restart();
                Enter(LeapPhase.Recovering, $"{runner.Failure}，重新規劃");
                break;
        }
    }

    /// <summary>站在等確認的獎盃上時返回 true：這一幀停著，不往前跑。</summary>
    private bool HoldForConfirm(Vector3 position)
    {
        if (verifying && runner.Current is Leg.Walk && !Jumping)
        {
            foreach (var index in pending.Keys.Order().ToList())
            {
                if (!Touches(Course!.Trophies[index], position, HoldReach))
                    continue;

                var now = verifyClock.Elapsed.TotalSeconds;
                if (holding is not { } hold || hold.Trophy != index)
                {
                    holding = (index, now);
                    Message = "等遊戲確認獎盃";
                    Journal.Write($"停在獎盃 {index} 上等確認");
                    return true;
                }

                if (now - hold.Since <= HoldSeconds)
                    return true;

                // 人就站在圈裡，原地重算沒用，留到跑完再回來。
                Miss(index);
                if (!verifying)
                    break;
            }
        }

        if (holding is not null)
        {
            holding = null;
            Message = RunningMessage(Route!);
        }

        return false;
    }

    /// <summary>有沒記上、還沒專門回去過的獎盃就重新規劃，每個只回去一次。</summary>
    private bool GoBack()
    {
        var targets = missed.Where(index => !retried.Contains(index) && attempts.GetValueOrDefault(index) < TrophyAttempts).ToList();
        if (targets.Count == 0)
            return false;

        runner.Cancel();
        retried.UnionWith(targets);
        inside.ExceptWith(targets);
        replanDue = false;
        returns++;
        still.Restart();
        Enter(LeapPhase.Recovering, "獎盃沒記上，回去再拿");
        return true;
    }

    private void UpdateRecovering(Vector3 position)
    {
        movement.Drive(null);
        if (failures > MaxFailures || RemainingSeconds < ReserveSeconds)
        {
            Stop(failures > MaxFailures ? "失敗次數太多，已停止" : "時間不夠了，已停止", failures > MaxFailures);
            return;
        }

        if (hop is { } heading)
        {
            movement.Drive(heading);
            hopped = hopped || Movement.Jump();
            if (phaseClock.Elapsed.TotalSeconds < HopSeconds)
                return;

            hop = null;
            still.Restart();
            movement.Drive(null);
            return;
        }

        if (still.Elapsed.TotalSeconds >= StillSeconds)
            BeginPlan(position);
    }

    /// <summary>掛在臺沿外側時走不上去，重算也還是同一條路：朝前跳一下，還不行就換方向，最後總能脫身或掉下去重來。</summary>
    private void PrepareHop()
    {
        stuckCount = Vector3.Distance(lastPosition, stuckAt) < HopReset ? stuckCount + 1 : 1;
        stuckAt = lastPosition;
        var ahead = new Vector2(runner.FailedAt.X - lastPosition.X, runner.FailedAt.Z - lastPosition.Z);
        var turn = stuckCount / 2 * (stuckCount % 2 == 0 ? 1 : -1) * MathF.PI / 3;
        var (sin, cos) = MathF.SinCos(turn);
        hop = new Vector2(ahead.X * cos - ahead.Y * sin, ahead.X * sin + ahead.Y * cos);
        hopped = false;
    }

    private unsafe void UpdateChest(Vector3 position)
    {
        movement.Drive(null);
        if (phaseClock.Elapsed.TotalSeconds > ChestTimeout)
        {
            Stop("終點到了，但沒找到能開的寶箱");
            return;
        }

        if (Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Svc.Condition[ConditionFlag.OccupiedInEvent] || Svc.Condition[ConditionFlag.OccupiedInQuestEvent])
        {
            if (chestClock.IsRunning)
            {
                Completed = true;
                Stop("寶箱已開啟，完成");
            }

            return;
        }

        if (chestClock.IsRunning && chestClock.Elapsed.TotalSeconds < ChestRetrySeconds)
            return;

        var chest = Svc.Objects
            .Where(item => item.BaseId == CourseReader.GoalChest && item.IsTargetable && Vector3.Distance(item.Position, position) < ChestReach)
            .MinBy(item => Vector3.Distance(item.Position, position));
        if (chest is null)
            return;

        TargetSystem.Instance()->InteractWithObject((GameObject*)chest.Address, false);
        chestClock.Restart();
    }

    private void MarkCollected(Vector3 position)
    {
        if (Course is null)
            return;

        if (verifying)
            ReadHeld(Course.Trophies, position);

        for (var i = 0; i < Course.Trophies.Count; i++)
        {
            var trophy = Course.Trophies[i];
            if (!Touches(trophy, position, trophy.Radius + PickupTolerance))
            {
                inside.Remove(i);
                continue;
            }

            var entered = inside.Add(i);
            if (collected.Contains(i) || pending.ContainsKey(i) || missed.Contains(i) && !entered)
                continue;

            if (!verifying || lastHeld is null)
            {
                if (!positionLogged && verifying)
                    Journal.Write("讀不到遊戲裡的持有數，按位置判斷");

                positionLogged = true;
                collected.Add(i);
                Journal.Write($"拿到獎盃 {i}（{trophy.Tier}）");
                continue;
            }

            missed.Remove(i);
            pending[i] = verifyClock.Elapsed.TotalSeconds;
            Journal.Write($"碰到獎盃 {i}（{trophy.Tier}），等遊戲確認");
        }

        // 後臺規劃時會讀放棄名單，等它算完再處理超時。
        if (Phase == LeapPhase.Planning || pending.Count == 0)
            return;

        foreach (var (index, since) in pending.ToList())
        {
            if (index == holding?.Trophy || verifyClock.Elapsed.TotalSeconds - since <= ConfirmSeconds)
                continue;

            // 碰到之後又規劃過的話，現在的路線裡已經排了它。
            replanDue |= since >= plannedAt;
            Miss(index);
            if (!verifying)
                return;
        }
    }

    /// <summary>遊戲裡的持有數多了幾個，就確認幾個獎盃。</summary>
    private void ReadHeld(IReadOnlyList<Trophy> trophies, Vector3 position)
    {
        if (verifyClock.Elapsed.TotalSeconds < nextHeldRead)
            return;

        if (CourseReader.Held(trophies) is not { } held)
        {
            nextHeldRead = verifyClock.Elapsed.TotalSeconds + ReadIntervalSeconds;
            return;
        }

        if (lastHeld is not { } before)
        {
            // 中途啟動時可能已經拿過幾個，所以第一次讀到的只當基準。
            Journal.Write($"持有數：金 {held.Gold}/{Total(TrophyTier.Gold)} 銀 {held.Silver}/{Total(TrophyTier.Silver)} 銅 {held.Bronze}/{Total(TrophyTier.Bronze)}");
            lastHeld = held;
            return;
        }

        lastHeld = held;
        Confirm(TrophyTier.Gold, held.Gold - before.Gold);
        Confirm(TrophyTier.Silver, held.Silver - before.Silver);
        Confirm(TrophyTier.Bronze, held.Bronze - before.Bronze);

        int Total(TrophyTier tier) => trophies.Count(trophy => trophy.Tier == tier);

        void Confirm(TrophyTier tier, int gained)
        {
            for (; gained > 0; gained--)
            {
                confirmedCount++;
                var waiting = pending.Where(item => trophies[item.Key].Tier == tier).OrderBy(static item => item.Value).Select(static item => (int?)item.Key).FirstOrDefault();
                if (waiting is { } touched)
                {
                    Journal.Write($"確認獎盃 {touched}（{tier}），用了 {(verifyClock.Elapsed.TotalSeconds - pending[touched]) * 1000:F0} 毫秒");
                    Collect(touched);
                    continue;
                }

                // 沒有在等的：可能是確認來得太晚（先算剛才沒記上的），或者沒進判定範圍就拿到了，算最近的那個。
                var nearest = Enumerable.Range(0, trophies.Count).Where(index => trophies[index].Tier == tier && !collected.Contains(index))
                    .OrderByDescending(missed.Contains)
                    .ThenBy(index => Vector3.Distance(trophies[index].Position, position)).Select(static index => (int?)index).FirstOrDefault();
                if (nearest is not { } closest)
                    return;

                Journal.Write($"確認獎盃 {closest}（{tier}），沒有在等的，取最近的一個，距離 {Vector3.Distance(trophies[closest].Position, position):F1} 米");
                Collect(closest);
            }
        }

        void Collect(int index)
        {
            pending.Remove(index);
            missed.Remove(index);
            collected.Add(index);
        }
    }

    /// <summary>碰到了但遊戲沒記上。</summary>
    private void Miss(int index)
    {
        pending.Remove(index);
        missed.Add(index);
        missedCount++;
        attempts[index] = attempts.GetValueOrDefault(index) + 1;
        Journal.Write($"獎盃 {index} 碰到了但遊戲沒記上");
        if (confirmedCount == 0 && missedCount >= MaxUnconfirmed)
        {
            verifying = false;
            collected.UnionWith(pending.Keys);
            collected.UnionWith(missed);
            pending.Clear();
            missed.Clear();
            replanDue = false;
            Journal.Write("遊戲裡的持有數沒在更新，改回按位置判斷");
            return;
        }

        if (attempts[index] >= TrophyAttempts)
        {
            planner?.GiveUp(index);
            Journal.Write($"獎盃 {index} 試了 {attempts[index]} 次都沒拿到，放棄它");
        }
    }

    private static bool Touches(Trophy trophy, Vector3 position, float reach)
    {
        var offset = trophy.Position - position;
        return new Vector2(offset.X, offset.Z).Length() <= reach && MathF.Abs(offset.Y) <= PickupHeight;
    }

    private static bool Jumping => Svc.Condition[ConditionFlag.Jumping] || Svc.Condition[ConditionFlag.Jumping61];

    /// <summary>有「慢跑」狀態時跑得更快；落點要按實際速度算。</summary>
    internal static float CurrentSpeed() =>
        Svc.Objects.LocalPlayer is { } player && player.StatusList.Any(static status => status.StatusId == JogStatus) ? JogSpeed : DefaultSpeed;

    private void Enter(LeapPhase phase, string message)
    {
        Phase = phase;
        Message = message;
        holding = null;
        phaseClock.Restart();
        Journal.Write($"[{phase}] {message}");
    }
}
