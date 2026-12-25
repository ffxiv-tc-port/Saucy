using Dalamud.Game.ClientState.Objects.Types;
using ECommons.GameHelpers;
using Saucy.Framework;
using System;
using System.Collections.Generic;
using System.Numerics;
namespace Saucy.Cliffhanger;

/// <summary>
/// Cliffhanger (搶救小雛鳥大作戰) has a real GFateDirector like most other GATEs.
/// the rescue target is EventNpc DataId 1010469 ("迷路的陸行鳥雛鳥"), and the main hazard is BattleNpc DataId 3782.
/// Only observes (chick / bomb positions, own trail) for the overlay; the actual climbing is <see cref="CliffhangerRouteSession"/>.
/// </summary>
internal static class CliffhangerAutomation
{
    private const uint ChickDataId = 1010469;
    private const uint BombDataId = 3782;

    // Actual blast radius is unknown (never confirmed against a real explosion hitbox) — 6 units
    // is a rough guess based on the bomb's visible ring size. Exposed as a live-tunable slider so it can be
    // corrected without a rebuild once observed against a real explosion.
    public static float BombBlastRadiusGuess => C.GoldSaucerGates.CliffhangerBombBlastRadiusGuess;

    public static global::Saucy.Framework.Module.GateType LastObservedGateType { get; private set; } =
        global::Saucy.Framework.Module.GateType.None;

    public static Vector3? CurrentTargetPosition { get; private set; }
    public static Vector3? NearestBombPosition { get; private set; }
    public static IReadOnlyList<Vector3> AllBombPositions { get; private set; } = [];

    // How long the nearest bomb has existed — a freshly-spawned bomb doesn't explode immediately,
    // so it's safe to just run past; only one that's "been around a while" is actually close to
    // going off and worth avoiding. Reuses the same tunable "炸彈標示顯示時間" slider as the age
    // threshold — once a bomb
    // outlives that window it's treated as old enough to matter.
    public static double? NearestBombAgeSeconds { get; private set; }

    private static readonly OwnTrail ownTrail = new();
    private static bool wasInGate;

    public static OwnTrail Trail => ownTrail;

    // Show a bomb's marker/blast circle only for a short window after it first appears, rather
    // than for its whole (possibly long) lifetime — the actual danger moment is right as it
    // spawns/telegraphs. Tunable since the real
    // telegraph-to-explosion timing is unconfirmed.
    private static readonly Dictionary<ulong, DateTime> bombFirstSeenUtc = [];

    // Same shared settle window used by WindBlows/SliceIsRight: right after registering, the actual teleport
    // onto the course hasn't necessarily landed yet, so IsInGate can flip true a moment before the character
    // has actually settled at the real starting position. Uses GateScheduleAutomation's join timer (populated
    // by GateNpcNavigation.TickList's registration interact), so every GATE module holds off movement on the
    // same signal.
    public const double PostJoinSettleSeconds = 30;

    public static void OnUpdate()
    {
        if (GateDirector.InSaucer && GateDirector.IsPlayerOnStage())
        {
            LastObservedGateType = GateDirector.GetCurrentGate();
        }

        var inGate = GateDirector.IsInGate(Module.GateType.Cliffhanger);
        if (inGate && !wasInGate)
        {
            ownTrail.Clear();
        }
        wasInGate = inGate;

        if (!inGate || !Player.Available)
        {
            CurrentTargetPosition = null;
            NearestBombPosition = null;
            return;
        }

        if (GateScheduleAutomation.IsWithinPostJoinSettle(Module.GateType.Cliffhanger, PostJoinSettleSeconds))
        {
            return;
        }

        ownTrail.Sample();

        FindTargetAndThreat();
    }

    private static void FindTargetAndThreat()
    {
        var playerPos = Player.Position;

        IGameObject? nearestChick = null;
        var nearestChickDist = float.MaxValue;
        IGameObject? nearestBomb = null;
        var nearestBombDist = float.MaxValue;
        var bombPositions = new List<Vector3>();

        foreach (var obj in Svc.Objects)
        {
            if (obj.BaseId == ChickDataId)
            {
                var dist = Vector3.Distance(obj.Position, playerPos);
                if (dist < nearestChickDist)
                {
                    nearestChick = obj;
                    nearestChickDist = dist;
                }
            }
            else if (obj.BaseId == BombDataId)
            {
                // A bomb that already exploded/died shouldn't keep showing an avoid marker or
                // blast circle — IsDead is on the base IGameObject interface so this works
                // regardless of the object's exact runtime type.
                if (obj.IsDead)
                {
                    bombFirstSeenUtc.Remove(obj.GameObjectId);
                    continue;
                }

                if (!bombFirstSeenUtc.TryGetValue(obj.GameObjectId, out var firstSeen))
                {
                    firstSeen = DateTime.UtcNow;
                    bombFirstSeenUtc[obj.GameObjectId] = firstSeen;
                }

                var displayExpired = (DateTime.UtcNow - firstSeen).TotalSeconds > C.GoldSaucerGates.CliffhangerBombDisplaySeconds;
                if (!displayExpired)
                {
                    bombPositions.Add(obj.Position);
                }

                var dist = Vector3.Distance(obj.Position, playerPos);
                if (dist < nearestBombDist)
                {
                    nearestBomb = obj;
                    nearestBombDist = dist;
                    NearestBombAgeSeconds = (DateTime.UtcNow - firstSeen).TotalSeconds;
                }
            }
        }

        if (nearestBomb == null)
        {
            NearestBombAgeSeconds = null;
        }

        CurrentTargetPosition = nearestChick?.Position;
        NearestBombPosition = nearestBomb?.Position;
        AllBombPositions = bombPositions;
    }
}
