// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Nav/Correction.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using System.Text.Json;

namespace Saucy.LeapOfFaith.Pathing.Nav;

/// <summary>
/// 按關卡手工加的修正，改 輸出目錄的 <c>Data/Leap/fixes.json</c> 就生效，不用重算路線圖。
/// <paramref name="Walk"/>：走到這裡會卡住，繞開；<paramref name="From"/> + <paramref name="To"/>：這一跳容易失敗，換別的跳法；
/// <paramref name="Skip"/>：這裡的獎盃實際拿不到，不專門去拿。
/// </summary>
public sealed record Correction(Vector3? Walk = null, Vector3? From = null, Vector3? To = null, Vector3? Skip = null, string? Note = null)
{
    public const string FileName = "fixes.json";

    public static IReadOnlyList<Correction> Load(string directory, ushort content)
    {
        var path = Path.Combine(directory, FileName);
        return File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, List<Correction>>>(File.ReadAllText(path), Course.Options)!.TryGetValue(content.ToString(), out var list) ? list : [];
    }
}
