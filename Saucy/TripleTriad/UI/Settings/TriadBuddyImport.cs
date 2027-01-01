using ECommons.LanguageHelpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
namespace Saucy.TripleTriad;

[Serializable]
public class TriadBuddyImportState
{
    public bool Stats { get; set; }
    public bool MoveHint { get; set; }
    public bool PvpOpponentCards { get; set; }
    public bool TournamentGroups { get; set; }
}

/// <summary>
/// 登入後一次性從 TriadBuddy 的設定檔匯入 NPC 戰績、「遊戲內出牌提示」開關、手填的對手牌組與大賽候選卡片；每組各一個旗標，該組讀完整才設。
/// 只讀、不寫也不刪 TriadBuddy 的檔；檔案不在、讀不到或任何一筆解析失敗＝該組不動、不設旗標，下次載入再試。
/// 戰績重疊的 NPC 逐欄取較大值：兩個插件同時開著時記的是同一批對局，相加會重複算。
/// ShowSolverHintsInGame 只對應 NPC 提示 <see cref="Configuration.TriadMoveHint"/>，刻意不碰 PvP 提示（PvP 提示預設關是使用者裁定）。
/// </summary>
internal static partial class TriadBuddyImport
{
    private const string TriadBuddyConfigFile = "TriadBuddy.json";

    private static bool attempted;

    public static void Tick()
    {
        if (attempted || !Svc.ClientState.IsLoggedIn)
        {
            return;
        }

        attempted = true;
        try
        {
            C.TriadBuddyImport ??= new();
            if (C.TriadBuddyImport is not { Stats: true, MoveHint: true, PvpOpponentCards: true, TournamentGroups: true })
            {
                Run(C.TriadBuddyImport);
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[TriadBuddyImport] 匯入 TriadBuddy 設定失敗，下次載入再試");
        }
    }

    private static void Run(TriadBuddyImportState state)
    {
        var dir = Svc.PluginInterface.ConfigFile.DirectoryName;
        var path = dir == null ? null : Path.Combine(dir, TriadBuddyConfigFile);
        if (path == null || !File.Exists(path))
        {
            return;
        }

        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            text = reader.ReadToEnd();
        }

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            Svc.Log.Information("[TriadBuddyImport] TriadBuddy 設定檔不是物件，略過匯入");
            return;
        }

        var notices = new List<string>();
        var changed = false;
        if (!state.Stats)
        {
            if (TryParseStats(root, out var imported))
            {
                MergeStats(imported, out var added, out var merged);
                state.Stats = true;
                changed = true;
                Svc.Log.Information($"[TriadBuddyImport] NPC 戰績：TriadBuddy {imported.Count} 筆，新增 {added}、合併 {merged}");
                if (imported.Count > 0)
                {
                    notices.Add("Imported NPC match stats from TriadBuddy: ?? NPCs (?? new, ?? merged by keeping the larger numbers).".Loc(imported.Count, added, merged));
                }
            }
            else
            {
                Svc.Log.Information("[TriadBuddyImport] TriadBuddy 的 NPC 戰績有欄位讀不懂，這次不匯入");
            }
        }

        if (!state.MoveHint)
        {
            if (!root.TryGetProperty("ShowSolverHintsInGame", out var hintProp) ||
                hintProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Svc.Log.Information("[TriadBuddyImport] TriadBuddy 設定檔沒有出牌提示開關，這次不匯入");
            }
            else
            {
                var tbHint = hintProp.GetBoolean();
                var turnedOn = tbHint && !C.TriadMoveHint;
                if (turnedOn)
                {
                    C.TriadMoveHint = true;
                    notices.Add("TriadBuddy had in-game move hints on, so \"Move hints in NPC matches\" is now on in Saucy.".Loc());
                }

                state.MoveHint = true;
                changed = true;
                Svc.Log.Information($"[TriadBuddyImport] 出牌提示：TriadBuddy {(tbHint ? "開" : "關")}，NPC 牌局提示{(turnedOn ? "已開啟" : "不變")}");
            }
        }

        changed |= ImportPvpOpponentCards(root, state, notices);
        changed |= ImportTournamentGroups(root, state);
        if (changed)
        {
            C.Save();
        }

        foreach (var notice in notices)
        {
            Svc.Chat.Print("[Saucy] " + notice);
        }
    }

    // 一筆讀不懂就整組放棄，不做部分匯入。
    private static bool TryParseStats(JsonElement root, out Dictionary<int, TriadNpcStatRecord> result)
    {
        result = [];
        if (!root.TryGetProperty("NpcStats", out var stats) || stats.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (stats.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var entry in stats.EnumerateObject())
        {
            if (entry.Name == "$type")
            {
                continue;
            }

            if (!int.TryParse(entry.Name, out var triadId) || triadId <= 0 || entry.Value.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var record = new TriadNpcStatRecord();
            if (!TryReadCount(entry.Value, "NumCoins", out var coins) ||
                !TryReadCount(entry.Value, "NumWins", out var wins) ||
                !TryReadCount(entry.Value, "NumDraws", out var draws) ||
                !TryReadCount(entry.Value, "NumLosses", out var losses))
            {
                return false;
            }

            record.NumCoins = coins;
            record.NumWins = wins;
            record.NumDraws = draws;
            record.NumLosses = losses;
            if (entry.Value.TryGetProperty("Cards", out var cards) && cards.ValueKind != JsonValueKind.Null)
            {
                if (cards.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                foreach (var card in cards.EnumerateObject())
                {
                    if (card.Name == "$type")
                    {
                        continue;
                    }

                    if (!int.TryParse(card.Name, out var cardId) || cardId <= 0 ||
                        card.Value.ValueKind != JsonValueKind.Number || !card.Value.TryGetInt32(out var count) || count < 0)
                    {
                        return false;
                    }

                    if (count > 0)
                    {
                        record.Cards[cardId] = count;
                    }
                }
            }

            result[triadId] = record;
        }

        return true;
    }

    private static bool TryReadCount(JsonElement obj, string name, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var prop))
        {
            return true;
        }

        return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value) && value >= 0;
    }

    private static void MergeStats(Dictionary<int, TriadNpcStatRecord> imported, out int added, out int merged)
    {
        added = 0;
        merged = 0;
        var target = C.TriadCollection.NpcStats;
        foreach (var (triadId, src) in imported)
        {
            if (!target.TryGetValue(triadId, out var dst) || dst == null)
            {
                target[triadId] = src;
                added++;
                continue;
            }

            dst.NumCoins = Math.Max(dst.NumCoins, src.NumCoins);
            dst.NumWins = Math.Max(dst.NumWins, src.NumWins);
            dst.NumDraws = Math.Max(dst.NumDraws, src.NumDraws);
            dst.NumLosses = Math.Max(dst.NumLosses, src.NumLosses);
            dst.Cards ??= [];
            foreach (var (cardId, count) in src.Cards)
            {
                dst.Cards[cardId] = Math.Max(dst.Cards.GetValueOrDefault(cardId), count);
            }

            merged++;
        }
    }
}
