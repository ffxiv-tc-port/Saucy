using ECommons.LanguageHelpers;
using System.Collections.Generic;
using System.Text.Json;
namespace Saucy.TripleTriad;

internal static partial class TriadBuddyImport
{
    // 只搬牌，不開提示開關；Saucy 已經填過就以 Saucy 的為準。回傳設定有沒有變。
    private static bool ImportPvpOpponentCards(JsonElement root, TriadBuddyImportState state, List<string> notices)
    {
        if (state.PvpOpponentCards)
        {
            return false;
        }

        if (!root.TryGetProperty("PvpOpponentCardIds", out var prop) || !TryReadCardIds(prop, out var cardIds))
        {
            Svc.Log.Information("[TriadBuddyImport] TriadBuddy 的對手牌組沒有或讀不懂，這次不匯入");
            return false;
        }

        state.PvpOpponentCards = true;
        if (cardIds.Count > 0 && C.TriadPvpOpponentCardIds.Count == 0)
        {
            C.TriadPvpOpponentCardIds = cardIds;
            notices.Add("Imported ?? opponent cards you entered in TriadBuddy (used by the player-match hint).".Loc(cardIds.Count));
        }

        Svc.Log.Information($"[TriadBuddyImport] 對手牌組：TriadBuddy 填了 {cardIds.Count} 張");
        return true;
    }

    // TriadBuddy 的空格是 -1；任何一格不是整數就整組放棄。
    private static bool TryReadCardIds(JsonElement array, out List<int> cardIds)
    {
        cardIds = [];
        if (array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var cardId))
            {
                return false;
            }

            if (cardId > 0 && !cardIds.Contains(cardId))
            {
                cardIds.Add(cardId);
            }
        }

        return true;
    }
}
