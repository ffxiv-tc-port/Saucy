// 本檔假設與契約：
// - 路線圖 Data/cliff1.nav（北側場地）、cliff2.nav（南側場地）由 ~/.claude/tools/dotnet/cliffhanger_course 從台服碰撞離線產生，照跑速 6 建圖；
//   建圖、規劃與逐幀執行沿用登高跳跳樂的 SirenBox 移植（extrant/SirenBox fa13c10，AGPL-3.0-or-later）。
// - 金碟遊樂場裡通常有「慢跑」狀態，實際跑速 7.2：執行器照實際跑速算起跳，路線圖裡照 6 排的滿速連跳因此都改成站定起跳。
// - 炸彈（BattleNpc 3782）出現後約 3.8 秒爆炸、半徑約 2 米：取自 KodakkuAssist 社群腳本的數值，沒有實機量過，所以留了餘量。
// - 只在 framework 執行緒呼叫；遊戲物件每幀重掃，只留 GameObjectId 當炸彈計時的鍵。
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility.Raii;
using Saucy.Framework;
using Saucy.LeapOfFaith.Pathing;
using Saucy.LeapOfFaith.Pathing.Nav;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using TcUiKit;

namespace Saucy.Cliffhanger;

/// <summary>搶救小雛鳥大作戰的自動攀登：照預先算好的路線走、跳到雛鳥身邊並互動。</summary>
/// <remarks>每次都要使用者按開始、不存檔；離開金碟遊樂場、模組停用（含急停）、這場 GATE 結束、救到雛鳥或失敗太多次就結束。</remarks>
internal static class CliffhangerRouteSession
{
    private const uint ChickDataId = 1010469;
    private const uint BombDataId = 3782;
    private const uint SprintStatus = 50;
    private const float BombFuse = 3.8f;

    /// <summary>爆炸半徑 2 米，加上身體寬度和沒量過的餘量。</summary>
    private const float BombDanger = 2.8f;
    private const float BombHeight = 3f;
    private const double BombHoldLimit = 6;
    private const double StillSeconds = 0.5;
    private const float StillDistance = 0.02f;

    /// <summary>比起點低這麼多就當作摔下平臺：地面也在路線圖範圍內，但從地面出發不算這場的路線。</summary>
    private const float FallMargin = 1.5f;
    private const int MaxFailures = 8;
    private const double ChickTimeout = 12;
    private const double ChickApproachAfter = 4;
    private const float ChickReach = 2f;
    private const float ChickSearch = 30f;
    private const int UpcomingPoints = 24;

    /// <summary>量走路速度的視窗：逐幀位移有計時抖動，單幀速度會高估到 9 以上，0.25 秒窗也還高 5%。</summary>
    private const double SpeedWindow = 0.5;

    private enum Phase
    {
        Idle,
        Waiting,
        Planning,
        Running,
        Recovering,
        Chick,
    }

    private static readonly JournalChannel log = new("搶救小雛鳥大作戰", "cliffhanger", "cliffhanger.log");
    private static readonly Movement movement = new(PreciseMovement.Owner.Cliffhanger);
    private static readonly Runner runner = new(movement, log);
    private static readonly Stopwatch still = new();
    private static readonly Stopwatch phaseClock = new();
    private static readonly Dictionary<ulong, DateTime> bombSeen = [];
    private static readonly HashSet<ulong> bombIgnored = [];
    private static readonly List<(double Time, Vector3 Position)> speedSamples = [];

    private static Task<PackedCourse?[]>? loading;
    private static PackedCourse? course;
    private static RoutePlanner? planner;
    private static Task<Route?>? planning;
    private static Phase phase;
    private static Vector3 lastPosition;
    private static Leg? loggedLeg;
    private static int legNumber;
    private static int failures;
    private static int runs;
    private static bool sawGate;
    private static bool offCourseAnnounced;
    private static double holdStarted = -1;
    private static ulong holdBomb;
    private static float runSpeed = JumpPhysics.RunSpeed;
    private static float legDistance;
    private static double legSeconds;
    private static float legPeak;

    /// <summary>本次已按開始、還沒結束（等 GATE、等傳送上平臺也算）。不存檔。</summary>
    public static bool Armed { get; private set; }

    /// <summary>給介面顯示的目前狀態。</summary>
    public static string Message { get; private set; } = string.Empty;

    private static string DataDirectory => Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName!, "Data", "Cliffhanger");

    private static bool Jumping => Svc.Condition[ConditionFlag.Jumping] || Svc.Condition[ConditionFlag.Jumping61];

    public static bool CanStart => !Armed && GateDirector.InSaucer;

    public static void Start()
    {
        if (!CanStart)
            return;

        if (!PreciseMovement.IsReady)
        {
            Svc.Chat.Print("[Saucy] 搶救小雛鳥大作戰：移動接管沒有就緒（特徵碼對不上），無法自動攀登。");
            return;
        }

        loading ??= Task.Run(LoadCourses);
        Armed = true;
        failures = 0;
        runs = 0;
        sawGate = false;
        offCourseAnnounced = false;
        course = null;
        planner = null;
        planning = null;
        bombSeen.Clear();
        bombIgnored.Clear();
        Enter(Phase.Waiting, "等 GATE 開始並傳送上平臺");
    }

    /// <summary>結束本次自動攀登並交還移動。冪等。</summary>
    /// <param name="announce">true＝在聊天欄說明原因（失敗時用；使用者自己停或急停不用）。</param>
    public static void Stop(string reason, bool announce = false)
    {
        if (!Armed)
            return;

        Armed = false;
        runner.Cancel();
        movement.Release();
        planning = null;
        Enter(Phase.Idle, reason);
        if (announce)
            Svc.Chat.Print($"[Saucy] 搶救小雛鳥大作戰自動攀登：{reason}");
    }

    public static void Update()
    {
        if (!Armed)
            return;

        if (!GateDirector.InSaucer)
        {
            Stop("已離開金碟遊樂場");
            return;
        }

        if (Svc.Objects.LocalPlayer is not { } player || Svc.Condition[ConditionFlag.BetweenAreas])
            return;

        if (movement.UserInput)
        {
            Stop("偵測到手動移動，已交還控制", true);
            return;
        }

        var position = player.Position;
        if (Vector3.Distance(position, lastPosition) > StillDistance)
            still.Restart();

        lastPosition = position;
        var inGate = GateDirector.IsInGate(Module.GateType.Cliffhanger);
        if (inGate)
            sawGate = true;
        else if (sawGate && GateDirector.GetCurrentGate() != Module.GateType.Cliffhanger)
        {
            Stop(phase == Phase.Chick ? "已救出雛鳥，這場 GATE 結束" : "這場 GATE 已結束");
            return;
        }

        switch (phase)
        {
            case Phase.Waiting:
                UpdateWaiting(position, inGate, player.StatusList.Any(static status => status.StatusId == SprintStatus));
                break;
            case Phase.Planning when planning is { IsCompleted: true }:
                BeginRun(position);
                break;
            case Phase.Running:
                UpdateRunning(position, inGate);
                break;
            case Phase.Recovering when !Jumping && still.Elapsed.TotalSeconds >= StillSeconds:
                Enter(Phase.Waiting, "重新規劃");
                break;
            case Phase.Chick:
                UpdateChick(position, inGate);
                break;
        }
    }

    private static PackedCourse?[] LoadCourses()
    {
        var result = new PackedCourse?[2];
        for (var i = 0; i < result.Length; i++)
        {
            var name = $"cliff{i + 1}.nav";
            try
            {
                result[i] = PackedCourse.Load(Path.Combine(DataDirectory, name));
                if (result[i] is null)
                    Svc.Log.Error($"[搶救小雛鳥大作戰] 路線圖 {name} 不存在或版本不對");
                else if (result[i]!.Graph.Speed != JumpPhysics.RunSpeed)
                {
                    Svc.Log.Error($"[搶救小雛鳥大作戰] 路線圖 {name} 的跑速 {result[i]!.Graph.Speed} 和執行器的 {JumpPhysics.RunSpeed} 不同，不使用");
                    result[i] = null;
                }
            }
            catch (Exception ex)
            {
                Svc.Log.Error(ex, $"[搶救小雛鳥大作戰] 讀取路線圖 {name} 失敗");
            }
        }

        return result;
    }

    private static void UpdateWaiting(Vector3 position, bool inGate, bool sprinting)
    {
        if (!inGate)
        {
            SetMessage(sawGate ? "不在場上：重新跟 NPC 報名傳送上平臺後會接著跑" : "等 GATE 開始並傳送上平臺");
            return;
        }

        if (loading is not { IsCompleted: true } ready)
        {
            SetMessage("讀取路線圖中");
            return;
        }

        if (!ready.IsCompletedSuccessfully || ready.Result.All(static item => item is null))
        {
            Stop("讀不到路線圖，詳情見日誌", true);
            return;
        }

        if (Jumping || still.Elapsed.TotalSeconds < StillSeconds)
            return;

        if (sprinting)
        {
            SetMessage("衝刺效果中，等效果結束（路線照一般跑速算）");
            return;
        }

        var found = ready.Result.FirstOrDefault(item => item is not null && position.Y >= item.Course.Start.Y - FallMargin && item.Graph.Nearest(position, 1.5f, 1.2f) is not null);
        if (found is null)
        {
            SetMessage("目前位置不在路線上（摔下平臺就重新報名傳送上去）");
            if (!offCourseAnnounced)
            {
                offCourseAnnounced = true;
                log.Write($"目前位置不在路線圖上：{position:F2}");
                Svc.Chat.Print("[Saucy] 搶救小雛鳥大作戰自動攀登：目前位置不在路線上，重新跟 NPC 報名傳送上平臺後會接著跑；要停請按面板的停止鈕或 /saucy stop。");
            }

            return;
        }

        offCourseAnnounced = false;
        if (!ReferenceEquals(found, course))
        {
            course = found;
            planner = new RoutePlanner(found.Graph, found.Course);
        }

        var current = planner!;
        planning = Task.Run(() => current.Plan(position, new HashSet<int>(), float.PositiveInfinity));
        Enter(Phase.Planning, "規劃路線中");
    }

    private static void BeginRun(Vector3 position)
    {
        if (planning!.IsFaulted)
        {
            Svc.Log.Error(planning.Exception, "[搶救小雛鳥大作戰] 規劃路線失敗");
            Stop("規劃路線失敗，詳情見日誌", true);
            return;
        }

        if (planning.Result is not { ReachesGoal: true } route)
        {
            Stop($"從目前位置找不到到雛鳥的路線（{position:F1}）", true);
            return;
        }

        runs++;
        legNumber = 0;
        loggedLeg = null;
        ResetLegSpeed();
        runSpeed = Autopilot.CurrentSpeed();
        log.Write($"開始第 {runs} 趟：{VariantName(course!)}，起點 {position:F2}，{route.Legs.Count} 段、{route.Jumps} 跳、約 {route.Seconds:F0} 秒；跑速 {runSpeed:F1}（路線圖照 {course!.Graph.Speed:F1} 排）");
        runner.Start(route.Legs, runSpeed, $"cliff{course!.Course.ContentId}-{runs:D2}");
        Enter(Phase.Running, "攀登中");
    }

    private static void UpdateRunning(Vector3 position, bool inGate)
    {
        if (!inGate)
        {
            runner.Cancel();
            log.Write($"跑到一半不在場上了：{position:F2}");
            Enter(Phase.Waiting, "不在場上");
            return;
        }

        if (BombAhead(position))
        {
            runner.Hold();
            speedSamples.Clear();
            return;
        }

        runner.Update();
        LogLeg();
        SampleLegSpeed(position);
        if (runner.State is RunState.Done or RunState.Failed)
            WriteLegSpeed();

        switch (runner.State)
        {
            case RunState.Done:
                log.Write($"到達終點：{position:F2}，找雛鳥互動");
                Enter(Phase.Chick, "到達終點，正在救雛鳥");
                break;
            case RunState.Failed:
                failures++;
                if (runner.Current is Leg.Jump jump)
                    planner!.ReportFailure(jump);
                else if (runner.Current is Leg.Walk)
                    planner!.ReportFailure(runner.FailedAt);

                log.Write($"第 {failures} 次失敗：{runner.Failure}，位置 {position:F2}");
                if (failures >= MaxFailures)
                    Stop($"失敗 {failures} 次（最後一次：{runner.Failure}），已停止", true);
                else
                    Enter(Phase.Recovering, $"{runner.Failure}，等站穩後重新規劃");

                break;
        }
    }

    private static void LogLeg()
    {
        if (runner.State != RunState.Running || ReferenceEquals(runner.Current, loggedLeg) || runner.Current is not { } leg)
            return;

        WriteLegSpeed();
        loggedLeg = leg;
        legNumber++;
        log.Write(leg switch
        {
            Leg.Walk walk => $"第 {legNumber} 段：走 {walk.Points.Count} 點到 {walk.Points[^1]:F2}",
            Leg.Jump jump => $"第 {legNumber} 段：從 {jump.Leap.Stand:F2} 跳到 {jump.Leap.Landing:F2}（速度 {jump.Leap.Speed:F2}）",
            _ => $"第 {legNumber} 段：{leg}",
        });
    }

    /// <summary>累計目前這段走路的實測速度；停下等炸彈、騰空和跳躍段不算。</summary>
    private static void SampleLegSpeed(Vector3 position)
    {
        if (runner.State != RunState.Running || runner.Current is not Leg.Walk || Jumping)
        {
            speedSamples.Clear();
            return;
        }

        var now = phaseClock.Elapsed.TotalSeconds;
        if (speedSamples.Count > 0)
        {
            var last = speedSamples[^1];
            legDistance += Flat(position, last.Position);
            legSeconds += now - last.Time;
        }

        speedSamples.Add((now, position));
        while (speedSamples.Count > 1 && now - speedSamples[1].Time >= SpeedWindow)
            speedSamples.RemoveAt(0);

        var first = speedSamples[0];
        if (now - first.Time >= SpeedWindow)
            legPeak = MathF.Max(legPeak, Flat(position, first.Position) / (float)(now - first.Time));
    }

    /// <summary>上一段是走路就寫出實測速度（跳躍的計劃／實際速度由執行器自己寫），然後歸零。</summary>
    private static void WriteLegSpeed()
    {
        if (loggedLeg is Leg.Walk && legSeconds > 0.1)
            log.Write($"第 {legNumber} 段走路實測：平均 {legDistance / legSeconds:F2}、最高 {(legPeak > 0 ? legPeak.ToString("F2") : "?（不到半秒）")}，計劃跑速 {runSpeed:F2}");

        ResetLegSpeed();
    }

    private static void ResetLegSpeed()
    {
        speedSamples.Clear();
        legDistance = 0;
        legSeconds = 0;
        legPeak = 0;
    }

    /// <summary>還沒爆的炸彈蓋住接下來這幾秒要走的路：走路段原地等它爆。人已經在圈裡就不等，繼續往外走。</summary>
    private static bool BombAhead(Vector3 position)
    {
        var now = DateTime.UtcNow;
        HashSet<ulong> live = [];
        (ulong Id, Vector3 Position, double Age)? danger = null;
        List<Vector3>? path = null;
        foreach (var obj in Svc.Objects)
        {
            if (obj.BaseId != BombDataId || obj.IsDead)
                continue;

            var id = obj.GameObjectId;
            live.Add(id);
            if (!bombSeen.TryGetValue(id, out var seen))
                bombSeen[id] = seen = now;

            var age = (now - seen).TotalSeconds;
            if (danger is not null || bombIgnored.Contains(id) || age > BombFuse + 1 || runner.Current is not Leg.Walk || Jumping)
                continue;

            var bomb = obj.Position;
            if (Flat(position, bomb) < BombDanger && MathF.Abs(position.Y - bomb.Y) < BombHeight)
                continue;

            path ??= [position, .. runner.Upcoming(UpcomingPoints)];
            var reach = runSpeed * (float)(BombFuse + 0.5 - age) + BombDanger;
            if (Covers(path, bomb, reach))
                danger = (id, bomb, age);
        }

        foreach (var id in bombSeen.Keys.Where(id => !live.Contains(id)).ToList())
        {
            bombSeen.Remove(id);
            bombIgnored.Remove(id);
        }

        var clock = phaseClock.Elapsed.TotalSeconds;
        if (danger is not { } found)
        {
            if (holdStarted >= 0)
                log.Write($"炸彈不再擋路，繼續（等了 {clock - holdStarted:F1} 秒）");

            holdStarted = -1;
            return false;
        }

        if (holdStarted < 0 || holdBomb != found.Id)
        {
            holdStarted = clock;
            holdBomb = found.Id;
            log.Write($"前方路線上有炸彈 {found.Position:F2}（已出現 {found.Age:F1} 秒），停下等它爆");
        }
        else if (clock - holdStarted > BombHoldLimit)
        {
            log.Write($"炸彈等了 {BombHoldLimit:F0} 秒還在，不再等它");
            bombIgnored.Add(found.Id);
            holdStarted = -1;
            return false;
        }

        return true;
    }

    /// <summary>沿著路線從頭量 <paramref name="reach"/> 米，有沒有一段離炸彈不到危險距離。</summary>
    private static bool Covers(List<Vector3> path, Vector3 bomb, float reach)
    {
        var walked = 0f;
        for (var i = 1; i < path.Count && walked < reach; i++)
        {
            var (a, b) = (path[i - 1], path[i]);
            var flat = new Vector2(b.X - a.X, b.Z - a.Z);
            var length = flat.Length();
            var t = length < 1e-4f ? 0 : Math.Clamp(Vector2.Dot(new Vector2(bomb.X - a.X, bomb.Z - a.Z), flat) / (length * length), 0, 1);
            var closest = Vector3.Lerp(a, b, t);
            if (Flat(closest, bomb) < BombDanger && MathF.Abs(closest.Y - bomb.Y) < BombHeight)
                return true;

            walked += length;
        }

        return false;
    }

    private static void UpdateChick(Vector3 position, bool inGate)
    {
        if (Svc.Condition[ConditionFlag.OccupiedInEvent] || Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] || !inGate)
        {
            movement.Release();
            log.Write("已和雛鳥互動");
            Stop("已救出雛鳥");
            return;
        }

        var elapsed = phaseClock.Elapsed.TotalSeconds;
        if (elapsed > ChickTimeout)
        {
            Stop("到了終點，但沒能和雛鳥互動", true);
            return;
        }

        Dalamud.Game.ClientState.Objects.Types.IGameObject? chick = null;
        foreach (var obj in Svc.Objects)
        {
            if (obj.BaseId == ChickDataId && Vector3.Distance(obj.Position, position) < ChickSearch && (chick is null || Vector3.Distance(obj.Position, position) < Vector3.Distance(chick.Position, position)))
                chick = obj;
        }

        if (chick is null)
        {
            movement.Drive(null);
            SetMessage("到達終點，附近沒看到雛鳥");
            return;
        }

        // 終點是實機錄到的互動位置；過幾秒還沒互動成功才往雛鳥靠，平臺上這幾步不會掉下去。
        var offset = new Vector2(chick.Position.X - position.X, chick.Position.Z - position.Z);
        movement.Drive(elapsed > ChickApproachAfter && offset.Length() > ChickReach && !Jumping && MathF.Abs(chick.Position.Y - position.Y) < 1f ? offset : null);
        ObjectHelper.TryInteractWithObject(chick, "Saucy.Cliffhanger.Chick");
    }

    private static string VariantName(PackedCourse item) => item.Course.ContentId == 1 ? "北側場地" : "南側場地";

    private static float Flat(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Z - b.Z).Length();

    private static void Enter(Phase next, string message)
    {
        phase = next;
        phaseClock.Restart();
        holdStarted = -1;
        SetMessage(message);
        if (next is not Phase.Planning)
            log.Write($"[{next}] {message}");
    }

    private static void SetMessage(string message) => Message = message;

    /// <param name="moduleEnabled">模組啟用與否：沒啟用時 <see cref="Update"/> 不會被呼叫，按鈕停用並在列上說明。</param>
    public static void DrawControls(bool moduleEnabled)
    {
        ImGui.TextUnformatted("自動攀登（照預先算好的路線跑到雛鳥身邊並救出）");
        if (Armed)
        {
            if (ImGui.Button("停止自動攀登##CliffhangerRouteStop"))
                Stop("已停止");
        }
        else
        {
            using (ImRaii.Disabled(!moduleEnabled || !CanStart))
            {
                if (ImGui.Button("開始自動攀登（本次）##CliffhangerRouteStart"))
                    Start();
            }
        }

        if (TcUi.Hovered())
        {
            TcUi.Tooltip("用預先從遊戲地形算好的路線（北、南兩個場地各一張）自動走、跳到雛鳥身邊並互動；炸彈落在前方路線上時原地等它爆。\n" +
                         "在金碟遊樂場內按一次，這次就會等 GATE 開始、傳送上平臺後自動跑；救到雛鳥、這場 GATE 結束、離開金碟遊樂場或失敗太多次就結束，下一場要再按。\n" +
                         "摔下平臺時會等你（或 GATE 自動報名）重新傳送上去再接著跑。\n" +
                         "自己按方向鍵就停手交還控制；/saucy stop 急停。執行紀錄在插件設定資料夾的 cliffhanger 子資料夾。");
        }

        ImGui.SameLine();
        if (Armed || Message.Length > 0)
            ImGui.TextUnformatted(Armed ? Message : $"上次結束：{Message}");
        else if (!moduleEnabled)
            SaucyTheme.TextMuted("未啟用：先勾上面的「啟用」");
        else if (!GateDirector.InSaucer)
            SaucyTheme.TextMuted("在金碟遊樂場內才能按");
        else
            SaucyTheme.TextMuted("未啟動");
    }
}
