// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Nav/Work.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace Saucy.LeapOfFaith.Pathing.Nav;

/// <summary>後臺計算用幾個核。遊戲裡佔滿所有核會掉幀，所以預設只用四分之一。</summary>
public static class Work
{
    public static ParallelOptions Options { get; set; } = new() { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 4) };
}
