using Saucy.OutOnALimb;
using System;
namespace Saucy.FinerMiner;

[Serializable]
public class OreSettings
{
    /// <summary>力量表要停的格（依當下三段寬度排名，最窄＝泰坦）。資料表：泰坦 4 次、毛爾波爾 5 次、仙人掌怪 6 次，次數越少金碟幣越多。</summary>
    public LimbDifficulty Difficulty { get; set; } = LimbDifficulty.Cactuar;

    /// <summary>挖掘時指針掃過目標的容許誤差（0–100 顯示刻度，1～4）。</summary>
    public int Tolerance { get; set; } = 2;

    /// <summary>自動停力量表（只在附近認出礦脈探索機台、而且附近沒有孤樹無援機台時）。</summary>
    public bool AutoPowerMeter { get; set; } = true;

    /// <summary>直送模式。預設關；打開後還要在面板按「開始直送」才會動作，每次執行都要手動按。</summary>
    public bool DirectMode { get; set; }

    /// <summary>直送每次挖掘的間隔（毫秒，從收到上一次的回應起算），330～3400。</summary>
    public int DirectSwingIntervalMs { get; set; } = 1000;

    /// <summary>直送開局時送給伺服器的力量表區段（0／1／2）。</summary>
    public int DirectZone { get; set; }

    /// <summary>直送最多翻倍幾次（0～4）。</summary>
    public int DirectMaxDoubles { get; set; } = 4;

    public int DirectMaxGames { get; set; } = 5;

    /// <summary>金碟幣低於這個數就不開下一局（0＝只要夠付這一局）。</summary>
    public int DirectMgpFloor { get; set; }

    /// <summary>把機台面板 AtkValue[0..15] 節流寫進 log（Information）。診斷用。</summary>
    public bool LogBoardDiagnostics { get; set; }
}
