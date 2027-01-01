using Saucy.TripleTriad.Hints;
using System.Collections.Generic;
using System.Text.Json;
namespace Saucy.TripleTriad;

internal static partial class TriadBuddyImport
{
    // 上一次大賽的候選卡片；Saucy 已經讀到過就不動。回傳設定有沒有變。
    private static bool ImportTournamentGroups(JsonElement root, TriadBuddyImportState state)
    {
        if (state.TournamentGroups)
        {
            return false;
        }

        List<List<List<int>>>? groups = null;
        try
        {
            groups = root.TryGetProperty("TournamentGroups", out var prop) ? prop.Deserialize<List<List<List<int>>>>() : null;
        }
        catch (JsonException)
        {
            // 格式讀不懂＝和沒有這個欄位一樣，不匯入。
        }

        if (groups == null || (groups.Count > 0 && !TriadTournamentDecks.HasFullShape(groups)))
        {
            Svc.Log.Information("[TriadBuddyImport] TriadBuddy 的大賽候選沒有、不完整或讀不懂，這次不匯入");
            return false;
        }

        state.TournamentGroups = true;
        var imported = groups.Count > 0 && C.TriadTournamentGroups.Count == 0;
        if (imported)
        {
            C.TriadTournamentGroups = groups;
        }

        Svc.Log.Information($"[TriadBuddyImport] 大賽候選：{(imported ? "已匯入" : groups.Count == 0 ? "TriadBuddy 沒有" : "Saucy 已有，不變")}");
        return true;
    }
}
