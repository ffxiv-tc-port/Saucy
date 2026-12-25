// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/MotionRecorder.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Conditions;

namespace Saucy.LeapOfFaith.Pathing;

/// <summary>逐幀記錄角色位置，用來量跳躍的真實軌跡。</summary>
public sealed class MotionRecorder(JournalChannel journal)
{
    private readonly Stopwatch clock = new();
    private readonly StringBuilder lines = new();

    public bool IsRecording => clock.IsRunning;

    public double Elapsed => clock.Elapsed.TotalSeconds;

    public void Start()
    {
        lines.Clear().AppendLine("t,x,y,z,rotation,jumping,note");
        clock.Restart();
    }

    public void Sample(Vector3 position, float rotation, string note)
    {
        if (!IsRecording)
            return;

        var jumping = Svc.Condition[ConditionFlag.Jumping] || Svc.Condition[ConditionFlag.Jumping61];
        lines.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{Elapsed:F5},{position.X:F4},{position.Y:F4},{position.Z:F4},{rotation:F4},{(jumping ? 1 : 0)},{note}"));
    }

    public string Stop(string name)
    {
        clock.Reset();
        var path = Path.Combine(journal.Folder, $"{name}.csv");
        try
        {
            Directory.CreateDirectory(journal.Folder);
            File.WriteAllText(path, lines.ToString());
            return Path.GetFileName(path); // 只回檔名：完整路徑含帳號名，會被寫進 log。
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[{journal.Label}] 軌跡寫入失敗");
            return "（軌跡未寫入）";
        }
    }
}
