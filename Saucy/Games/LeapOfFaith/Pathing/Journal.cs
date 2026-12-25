// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/Journal.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;

namespace Saucy.LeapOfFaith.Pathing;

/// <summary>預算路線的執行日誌：照常寫進插件日誌，另存一份到插件設定目錄；排查一次失敗的跳躍需要完整過程。</summary>
/// <remarks>頻道只分開 log 前綴和存檔資料夾，寫法共用；預設頻道是登高跳跳樂。</remarks>
public sealed class JournalChannel(string label, string folderName, string fileName)
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private readonly Lock gate = new();

    public string Label => label;

    /// <summary>日誌和每一段路的軌跡都放這裡。</summary>
    public string Folder => Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), folderName);

    public string FilePath => Path.Combine(Folder, fileName);

    public void Write(string message)
    {
        Svc.Log.Information($"[{label}] {message}");
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                    file.MoveTo(FilePath + ".old", overwrite: true);

                File.AppendAllText(FilePath, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"));
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[{label}] 日誌寫入失敗");
        }
    }
}

public static class Journal
{
    public static readonly JournalChannel Leap = new("登高跳跳樂", "leap", "leap.log");

    public static string Folder => Leap.Folder;

    public static string FilePath => Leap.FilePath;

    public static void Write(string message) => Leap.Write(message);
}
