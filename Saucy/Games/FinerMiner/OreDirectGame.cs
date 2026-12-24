using Saucy.OutOnALimb;
using System;
namespace Saucy.FinerMiner;

/// <summary>
/// 礦脈探索直送一局的協定狀態機：純運算，不碰遊戲、不碰時鐘（時間一律由呼叫端傳入）。
/// 協定與孤樹無援相同（代碼、回應編號、參數個數沿用 <see cref="LimbDirectGame"/>），差別在挖掘回應 0x18 的結束判定：
/// params[5]＝1 是「這條礦脈結束」，params[2]（剩餘耐久）＝0 才是挖到；耐久沒歸零＝失敗，這一局就收工、絕不送翻倍。
/// 翻倍前再交叉驗證：這條礦脈每次的剩餘耐久都要等於「前一次耐久 − 手感傷害」（夾在 0），有一次不符就收工、不送翻倍。
/// 契約同 <see cref="LimbDirectGame"/>：嚴格一問一答；回 Send 後呼叫端真的送出了才 <see cref="MarkSent"/>；<see cref="OnResponse"/> 回非 null＝中止。
/// </summary>
internal sealed class OreDirectGame
{
    /// <summary>每條礦脈的次數安全上限（伺服器的結束旗標才是準的，這只防回應異常時一直送）。</summary>
    internal const int MaxSwingsPerVein = 10;

    /// <summary>每次挖掘間隔的下限（毫秒）：直送例外的核准條件是 0.33～3.4 秒。</summary>
    internal const int MinIntervalMs = 330;

    private enum Phase
    {
        Start,
        Zone,
        Dig,
        Struck,
        Done
    }

    private readonly int intervalMs;
    private readonly int zone;
    private readonly int maxDoubles;
    private readonly OreSolver solver = new();

    private Phase phase = Phase.Start;
    private byte? awaiting;
    private long awaitingSinceMs;
    private long lastResponseMs;
    private byte pendingCode;
    private int pendingParam = -1;
    private int lastSwingPosition;
    private int durability = OreSolver.FullDurability;
    private bool durabilityMismatch;

    private int serverDoubles;
    private long timeLimitMs;
    private long clockStartMs;
    private long? serverDeadlineMs;
    private string finishReason = string.Empty;

    internal OreDirectGame(int intervalMs, int zone, int maxDoubles)
    {
        this.intervalMs = Math.Clamp(intervalMs, MinIntervalMs, LimbDirectGame.MaxIntervalMs);
        this.zone = Math.Clamp(zone, 0, 2);
        this.maxDoubles = Math.Clamp(maxDoubles, 0, 4);
    }

    internal int Zone => zone;
    internal int IntervalMs => intervalMs;
    internal int VeinsStruck { get; private set; }
    internal int TotalSwings { get; private set; }
    internal int SwingsThisVein { get; private set; }
    internal int DoublesUsed { get; private set; }

    /// <summary>目前這條礦脈的剩餘耐久（下一個 0x18 前＝上次回報值）。只寫進 log 對照。</summary>
    internal int Durability => durability;

    /// <summary>照手感傷害推算這次挖完的剩餘耐久（夾在 0）。</summary>
    internal static int ExpectedDurability(int before, int result) => Math.Max(0, before - OreSolver.DamageOf(result));

    /// <summary>0x17 的 params[2]（推測是每條礦脈的次數）；收到前 -1。只寫進 log 對照。</summary>
    internal int ServerZoneParam { get; private set; } = -1;

    /// <summary>這條礦脈的次數：資料表說力量表決定次數（泰坦 4／毛爾波爾 5／仙人掌怪 6），區段比照孤樹無援推 0＝6 次、2＝4 次。只給解題器排策略用。</summary>
    internal int SwingsPerVein => 6 - zone;

    internal int PerSwingMs => intervalMs + LimbDirectGame.ServerPaceMs;

    internal long? RemainingMs(long nowMs)
    {
        if (timeLimitMs <= 0)
        {
            return null;
        }

        var remaining = timeLimitMs - (nowMs - clockStartMs);
        if (serverDeadlineMs is { } deadline)
        {
            remaining = Math.Min(remaining, deadline - nowMs);
        }

        return remaining;
    }

    internal bool HasTimeForAnotherVein(long nowMs)
    {
        var remaining = RemainingMs(nowMs);
        return remaining != null &&
               remaining.Value >= ((long)SwingsPerVein * PerSwingMs) + LimbDirectGame.TreeSafetyMs;
    }

    internal LimbDirectStep Next(long nowMs)
    {
        if (awaiting is { } waitingFor)
        {
            return nowMs - awaitingSinceMs > LimbDirectGame.ResponseTimeoutMs
                ? new(LimbDirectKind.Abort, Reason: $"送出後 {LimbDirectGame.ResponseTimeoutMs / 1000} 秒沒有收到回應（等的是 0x{waitingFor:X2}）")
                : new(LimbDirectKind.Wait);
        }

        switch (phase)
        {
            case Phase.Start:
                return Send(LimbDirectGame.CodeStart, 0);
            case Phase.Zone:
                return Send(LimbDirectGame.CodeZone, zone);
            case Phase.Dig:
                if (SwingsThisVein >= MaxSwingsPerVein)
                {
                    return Finish($"第 {VeinsStruck + 1} 條礦脈挖了 {MaxSwingsPerVein} 次伺服器還沒結束，收工");
                }

                var remaining = RemainingMs(nowMs);
                if (remaining == null || remaining.Value < PerSwingMs + LimbDirectGame.SwingSafetyMs)
                {
                    return Finish("剩餘時間不夠再挖一次");
                }

                if (nowMs - lastResponseMs < intervalMs)
                {
                    return new(LimbDirectKind.Wait);
                }

                var left = Math.Max(1, SwingsPerVein - SwingsThisVein);
                return Send(LimbDirectGame.CodeSwing, solver.Next(durability, left));
            case Phase.Struck:
                if (durabilityMismatch)
                {
                    return Finish($"第 {VeinsStruck} 條礦脈的耐久變化和挖掘手感對不上，不翻倍、收工");
                }

                var allowed = Math.Min(maxDoubles, serverDoubles);
                if (DoublesUsed >= allowed)
                {
                    return Finish(DoublesUsed >= maxDoubles ? "已達設定的翻倍次數" : "已達這一局可翻倍的次數");
                }

                return HasTimeForAnotherVein(nowMs)
                    ? Send(LimbDirectGame.CodeContinue, -1)
                    : Finish("剩餘時間不夠再挖一條，提早收工");
            default:
                return new(LimbDirectKind.Finish, Reason: finishReason);
        }
    }

    internal void MarkSent(long nowMs)
    {
        awaiting = LimbDirectGame.ExpectedYieldFor(pendingCode);
        awaitingSinceMs = nowMs;
        if (pendingCode == LimbDirectGame.CodeSwing)
        {
            lastSwingPosition = pendingParam;
        }
    }

    /// <returns>null＝照預期；否則是中止原因。</returns>
    internal string? OnResponse(byte yieldId, int count, int[] values, long nowMs)
    {
        if (awaiting is not { } expected)
        {
            return LimbDirectGame.UnsolicitedReason(yieldId) ?? $"沒有在等回應時收到 0x{yieldId:X2}";
        }

        awaiting = null;
        lastResponseMs = nowMs;
        if (yieldId != expected)
        {
            return LimbDirectGame.UnsolicitedReason(yieldId) ?? $"等的是 0x{expected:X2}，收到的是 0x{yieldId:X2}";
        }

        var wantCount = LimbDirectGame.ExpectedCount(yieldId);
        if (count != wantCount || values.Length < wantCount)
        {
            return $"0x{yieldId:X2} 的參數個數是 {count}，預期 {wantCount}";
        }

        if (values[0] != 1)
        {
            return $"伺服器回報 0x{yieldId:X2} 失敗（第一個參數 {values[0]}）";
        }

        switch (yieldId)
        {
            case LimbDirectGame.YieldStart:
                phase = Phase.Zone;
                return null;
            case LimbDirectGame.YieldZone:
                return OnZone(values, nowMs);
            case LimbDirectGame.YieldSwing:
                return OnSwing(values);
            default:
                return OnContinue(values, nowMs);
        }
    }

    private string? OnZone(int[] values, long nowMs)
    {
        var limitSeconds = values[8];
        if (limitSeconds is < 10 or > 600)
        {
            return $"時限參數 {limitSeconds} 秒不合理";
        }

        if (values[5] is < 0 or > 10)
        {
            return $"可翻倍次數參數 {values[5]} 不合理";
        }

        serverDoubles = values[5];
        ServerZoneParam = values[2];
        timeLimitMs = limitSeconds * 1000L;
        clockStartMs = nowMs;
        StartVein();
        return null;
    }

    private string? OnSwing(int[] values)
    {
        var result = values[1];
        if (result is < 0 or > 3)
        {
            return $"挖掘結果代碼 {result} 不在 0～3";
        }

        var left = values[2];
        if (left is < 0 or > OreSolver.FullDurability)
        {
            return $"礦脈剩餘耐久 {left} 不在 0～{OreSolver.FullDurability}";
        }

        if (values[5] is not (0 or 1))
        {
            return $"礦脈結束旗標是 {values[5]}，不是 0／1";
        }

        solver.Record(lastSwingPosition, result);
        durabilityMismatch |= left != ExpectedDurability(durability, result);
        durability = left;
        SwingsThisVein++;
        TotalSwings++;
        if (values[5] == 0)
        {
            return left == 0 ? "伺服器回報耐久歸零卻沒有結束這條礦脈" : null;
        }

        if (left != 0)
        {
            Finish($"第 {VeinsStruck + 1} 條礦脈次數用完沒挖到（剩餘耐久 {left}）");
            return null;
        }

        VeinsStruck++;
        phase = Phase.Struck;
        return null;
    }

    private string? OnContinue(int[] values, long nowMs)
    {
        var limitSeconds = timeLimitMs / 1000;
        var remainingSeconds = values[6];
        if (remainingSeconds >= 0 && remainingSeconds <= limitSeconds)
        {
            serverDeadlineMs = nowMs + (remainingSeconds * 1000L);
        }

        DoublesUsed++;
        StartVein();
        return null;
    }

    private void StartVein()
    {
        SwingsThisVein = 0;
        durability = OreSolver.FullDurability;
        durabilityMismatch = false;
        solver.Reset();
        phase = Phase.Dig;
    }

    private LimbDirectStep Send(byte code, int param)
    {
        pendingCode = code;
        pendingParam = param;
        return new(LimbDirectKind.Send, code, param);
    }

    private LimbDirectStep Finish(string reason)
    {
        phase = Phase.Done;
        finishReason = reason;
        return new(LimbDirectKind.Finish, Reason: reason);
    }
}
