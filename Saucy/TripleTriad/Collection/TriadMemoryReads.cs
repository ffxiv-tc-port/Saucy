using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using ECommons.LanguageHelpers;
using System;
using System.Collections.Generic;
namespace Saucy.TripleTriad;

public static class TriadMemoryReads
{
    private const uint QuestRowIdOffset = 65536;
    public static bool IsAvailable
        => Svc.ClientState.IsLoggedIn && Svc.Objects.LocalPlayer != null;

    public static unsafe bool TryIsCardOwned(int cardId)
    {
        if (cardId is <= 0 or > ushort.MaxValue)
        {
            return false;
        }

        try
        {
            var uiState = UIState.Instance();
            if (uiState == null)
            {
                return false;
            }

            return uiState->IsTripleTriadCardUnlocked((ushort)cardId);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "TryIsCardOwned failed for card {CardId}", cardId);
            return false;
        }
    }

    // 遊戲自己的「幻卡 NPC 擊敗過沒」查詢（rcx=UIState*、edx=TripleTriad 列號，回 bool）。CS 沒有這個成員。
    // 語意錨：開頭 lea eax,[rdx-0x230002] 減的是 TripleTriad 表第一個 NPC 列號，之後查 TripleTriadResident.Order、
    // 測 UIState 內的位元陣列；遊戲呼叫它時傳的 rcx 就是 UIState.Instance()。
    // 只認 .text 恰好 1 處命中；0 或多處＝停用、回「不知道」，不猜第一個。
    private const string IsNpcBeatenSignature = "40 53 48 83 EC 20 8D 82 FE FF DC FF";
    private static unsafe delegate* unmanaged<UIState*, int, byte> isNpcBeatenFn;
    private static int isNpcBeatenResolveState;
    private static bool beatenDiagLogged;

    /// <summary>
    /// 這個 NPC 擊敗過沒。<c>null</c>＝不知道（遊戲函式找不到、未登入、不在框架執行緒），
    /// 呼叫端不可把 <c>null</c> 當成「沒擊敗」顯示。
    /// </summary>
    public static unsafe bool? TryIsNpcBeatenOnce(int triadSheetRowId)
    {
        if (triadSheetRowId < 0x230002)
        {
            return false;
        }

        // 遊戲函式內部會查 Excel 表；只在框架執行緒呼叫。
        if (!Svc.Framework.IsInFrameworkUpdateThread || !IsAvailable || !EnsureIsNpcBeatenResolved())
        {
            return null;
        }

        try
        {
            var uiState = UIState.Instance();
            if (uiState == null || isNpcBeatenFn == null)
            {
                return null;
            }

            return isNpcBeatenFn(uiState, triadSheetRowId) != 0;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "TryIsNpcBeatenOnce failed for triad {TriadId}", triadSheetRowId);
            return null;
        }
    }

    private static unsafe bool EnsureIsNpcBeatenResolved()
    {
        if (isNpcBeatenResolveState != 0)
        {
            return isNpcBeatenResolveState == 1;
        }

        nint[] hits = [];
        try
        {
            hits = Svc.SigScanner.ScanAllText(IsNpcBeatenSignature);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[TriadBeaten] 掃描已擊敗判定函式失敗");
        }

        if (hits.Length == 1 && hits[0] != 0)
        {
            isNpcBeatenFn = (delegate* unmanaged<UIState*, int, byte>)hits[0];
            isNpcBeatenResolveState = 1;
            return true;
        }

        isNpcBeatenResolveState = 2;
        var hitCount = hits.Length;
        // 呼叫端可能在鎖內（牌組摘要），聊天與 log 排到下一幀。
        Svc.Framework.RunOnTick(() =>
        {
            Svc.Log.Warning("[TriadBeaten] 已擊敗判定函式命中 {Hits} 處（要剛好 1 處），NPC 是否擊敗過一律當成不知道", hitCount);
            Svc.Chat.Print("[Saucy] " + "Triple Triad: cannot find the game function that tells which NPCs you have beaten, so beaten NPCs are treated as unknown (filters will not hide them).".Loc());
        }, delayTicks: 1);
        return false;
    }

    /// <summary>
    /// 每次載入、登入且資料備妥後寫一行 Information：新讀法（遊戲函式）與舊讀法（任務完成位元）各判出幾個已擊敗。
    /// 舊讀法只留在這裡當實機對照，判定一律走 <see cref="TryIsNpcBeatenOnce"/>。
    /// </summary>
    public static void TickBeatenDiag()
    {
        if (beatenDiagLogged || !IsAvailable || !dataLoader.IsDataReady)
        {
            return;
        }

        var npcs = GameNpcDB.Get().mapNpcs;
        if (npcs.Count == 0)
        {
            return;
        }

        beatenDiagLogged = true;
        int newBeaten = 0, unknown = 0, oldBeaten = 0, differ = 0;
        foreach (var info in npcs.Values)
        {
            var now = TryIsNpcBeatenOnce(info.triadId);
            bool old;
            try
            {
                old = info.triadId >= 0x230002 && QuestManager.IsQuestComplete((uint)info.triadId);
            }
            catch (Exception)
            {
                old = false;
            }

            newBeaten += now == true ? 1 : 0;
            unknown += now == null ? 1 : 0;
            oldBeaten += old ? 1 : 0;
            differ += now != null && now != old ? 1 : 0;
        }

        Svc.Log.Information(
            "[TriadBeaten] 已擊敗 NPC：遊戲函式判 {New} 個、不知道 {Unknown} 個；舊讀法（任務完成位元）判 {Old} 個；兩者不同 {Differ} 個；共 {Total} 個",
            newBeaten, unknown, oldBeaten, differ, npcs.Count);
    }

    public static IEnumerable<uint> EnumerateQuestCompletionIds(uint questRowId)
    {
        if (questRowId == 0)
        {
            yield break;
        }

        yield return questRowId;

        var shortId = (ushort)(questRowId & 0xFFFF);
        yield return shortId;

        if (questRowId > QuestRowIdOffset)
        {
            yield return questRowId - QuestRowIdOffset;
        }
        else if (questRowId + QuestRowIdOffset != questRowId)
        {
            yield return questRowId + QuestRowIdOffset;
        }
    }

    public static unsafe bool IsQuestCompleteOrUnneeded(uint questId)
    {
        if (questId == 0)
        {
            return true;
        }

        try
        {
            foreach (var candidate in EnumerateQuestCompletionIds(questId))
            {
                if (QuestManager.IsQuestComplete(candidate))
                {
                    return true;
                }
            }

            var uiState = UIState.Instance();
            if (uiState != null)
            {
                foreach (var candidate in EnumerateQuestCompletionIds(questId))
                {
                    if (uiState->IsUnlockLinkUnlockedOrQuestCompleted(candidate))
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "IsQuestCompleteOrUnneeded failed for quest {QuestId}", questId);
        }

        return false;
    }

    public static bool HasAnyNpcRewardCard(GameNpcInfo info)
    {
        foreach (var cardId in info.rewardCards)
        {
            if (TryIsCardOwned(cardId))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsNpcUnlockedByProgress(GameNpcInfo info) =>
        info.triadId > 0 &&
        (TryIsNpcBeatenOnce(info.triadId) == true || HasAnyNpcRewardCard(info));
}
