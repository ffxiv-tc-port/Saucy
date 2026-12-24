// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Nav/JumpPhysics.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Saucy.LeapOfFaith.Pathing.Nav;

/// <summary>在客戶端裡逐幀錄下來再擬合出的移動引數。</summary>
/// <remarks>
/// 起步是勻加速，離地那一刻的水平速度一直保持到落地，空中的輸入不起作用；
/// 半空撞到牆時位置被擋住但速度還在，升過牆頂後會繼續往前。
/// 所以從站定開始、按時間起跳，就能控制落點。
/// </remarks>
public static class JumpPhysics
{
    public const float Gravity = 30f;
    public const float LiftSpeed = 10.4f;

    /// <summary>起步加速度。</summary>
    public const float Acceleration = 30f;

    /// <summary>按下跳躍到真正離地的時間；這段時間裡仍在地面上加速。</summary>
    public const float LiftDelay = 0.067f;

    /// <summary>不帶任何加速時的跑步速度。</summary>
    public const float RunSpeed = 6f;

    /// <summary>一起步就按跳躍時的離地速度，再低就控制不了。</summary>
    public const float MinSpeed = Acceleration * LiftDelay;

    public const float PeakHeight = LiftSpeed * LiftSpeed / (2 * Gravity);

    /// <summary>離地 <paramref name="time"/> 秒後的高度差。</summary>
    public static float Rise(float time) => LiftSpeed * time - Gravity / 2 * time * time;

    /// <summary>下落到高度差 <paramref name="rise"/> 時已經在空中多久；跳不到這麼高時為 null。</summary>
    public static float? AirTime(float rise)
    {
        var discriminant = LiftSpeed * LiftSpeed - 2 * Gravity * rise;
        return discriminant < 0 ? null : (LiftSpeed + MathF.Sqrt(discriminant)) / Gravity;
    }

    /// <summary>從站定加速到 <paramref name="speed"/> 要跑過的距離。</summary>
    public static float RunUp(float speed) => speed * speed / (2 * Acceleration);

    /// <summary>從起步到按下跳躍該等多久，離地時才剛好是 <paramref name="speed"/>。</summary>
    public static float PressDelay(float speed) => MathF.Max(0, speed / Acceleration - LiftDelay);
}
