using Dalamud.Bindings.ImGui;
using ECommons.GameHelpers;
using ECommons.ImGuiMethods;
using System;
using System.Collections.Generic;
using System.Numerics;
namespace Saucy.Framework;

/// <summary>GATE 場內畫在畫面上的「自己走過的路徑」（與手動匯出 JSON 的錄製器無關）：每 200 ms 取樣、移動超過 0.5 米才記、最多 400 點。</summary>
/// <remarks>只在主執行緒用：<see cref="Sample"/> 由 framework 更新呼叫、<see cref="Draw"/> 由 UiBuilder.Draw 呼叫。</remarks>
internal sealed class OwnTrail
{
    private const int MaxPoints = 400;
    private const int SampleIntervalMs = 200;

    /// <summary>前後兩點超過這個距離＝掉下去被送回檢查點，那一段不畫。</summary>
    private const float RespawnGapMeters = 15f;

    private readonly List<Vector3> points = [];
    private DateTime lastSampleUtc;

    public void Clear() => points.Clear();

    /// <summary>呼叫端要先確定 <see cref="Player.Available"/>。</summary>
    public void Sample()
    {
        if ((DateTime.UtcNow - lastSampleUtc).TotalMilliseconds >= SampleIntervalMs)
        {
            lastSampleUtc = DateTime.UtcNow;
            if (points.Count == 0 || Vector3.Distance(points[^1], Player.Position) > 0.5f)
            {
                points.Add(Player.Position);
                if (points.Count > MaxPoints)
                {
                    points.RemoveAt(0);
                }
            }
        }
    }

    /// <summary>逐段畫而不是一條 polyline：被送回檢查點的那一跳才不會畫成橫跨整張圖的直線。</summary>
    public void Draw(string windowName)
    {
        if (points.Count < 2)
        {
            return;
        }

        using var overlay = WorldOverlay.BeginViewport(windowName);
        if (!overlay.Success)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        for (var i = 1; i < points.Count; i++)
        {
            var prev = points[i - 1];
            var curr = points[i];
            if (Vector3.Distance(prev, curr) > RespawnGapMeters)
            {
                continue;
            }

            if (Svc.GameGui.WorldToScreen(prev, out var prevScreen) &&
                Svc.GameGui.WorldToScreen(curr, out var currScreen))
            {
                drawList.AddLine(prevScreen, currScreen, EzColor.Yellow, 2f);
            }
        }
    }
}
