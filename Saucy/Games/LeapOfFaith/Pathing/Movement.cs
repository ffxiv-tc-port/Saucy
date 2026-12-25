// 介面取自 extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Movement.cs（AGPL-3.0-or-later）；實作改走 Saucy 共用的 PreciseMovement（同一條 RMIWalk hook），不另掛 hook。
using FFXIVClientStructs.FFXIV.Client.Game;
using Saucy.Framework;
using System.Numerics;

namespace Saucy.LeapOfFaith.Pathing;

/// <summary>接管角色的行走方向；速度、重力和碰撞仍由遊戲自己算。只在 framework 執行緒呼叫。</summary>
/// <remarks>和 SirenBox 不同：玩家自己的輸入不會被歸零（PreciseMovement 一律讓真實輸入優先），只是被偵測到後由 <see cref="Autopilot"/> 停手。</remarks>
public sealed unsafe class Movement
{
    private const uint JumpGeneralAction = 2;

    private readonly PreciseMovement.Owner owner;

    public Movement() : this(PreciseMovement.Owner.LeapOfFaith) { }

    internal Movement(PreciseMovement.Owner owner) => this.owner = owner;

    private bool driving;
    private long inputBaseline;

    /// <summary>接管期間玩家自己按了方向鍵。</summary>
    public bool UserInput => driving && PreciseMovement.RealInputFrames != inputBaseline;

    /// <summary>世界座標下的前進方向 (X, Z)；null＝站住（仍算接管中）。</summary>
    public void Drive(Vector2? worldDirection)
    {
        if (!driving)
        {
            driving = true;
            inputBaseline = PreciseMovement.RealInputFrames;
        }

        if (worldDirection is { } value && value.LengthSquared() > 1e-6f)
        {
            var unit = Vector2.Normalize(value);
            PreciseMovement.SetDesiredDirection(owner, new Vector3(unit.X, 0, unit.Y), face: true);
        }
        else
        {
            PreciseMovement.Release(owner);
        }
    }

    /// <summary>把控制權還給玩家。</summary>
    public void Release()
    {
        driving = false;
        PreciseMovement.Release(owner);
    }

    /// <summary>按一次跳躍（一般動作 2）。</summary>
    public static bool Jump() => ActionManager.Instance()->UseAction(ActionType.GeneralAction, JumpGeneralAction);
}
