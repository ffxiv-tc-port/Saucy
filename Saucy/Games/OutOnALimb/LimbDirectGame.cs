using System;
namespace Saucy.OutOnALimb;

internal enum LimbDirectKind
{
    Wait,
    Send,
    Finish,
    Abort
}

/// <summary>狀態機給呼叫端的下一步。</summary>
/// <param name="Param">-1＝不帶參數（參數個數 0）。</param>
internal readonly record struct LimbDirectStep(LimbDirectKind Kind, byte Code = 0, int Param = -1, string Reason = "");

/// <summary>
/// 孤樹無援直送一局的協定狀態機：純運算，不碰遊戲、不碰時鐘（時間一律由呼叫端傳入）。
/// 契約：嚴格一問一答——有一包在等回應時 <see cref="Next"/> 只回 Wait 或逾時 Abort；
/// <see cref="Next"/> 回 Send 後，呼叫端真的送出了才呼叫 <see cref="MarkSent"/>；
/// <see cref="OnResponse"/> 回非 null＝中止原因，呼叫端要立刻停送並結束這一局。
/// 順序：07[0]→0x15、09[區段]→0x17、反覆 0A[位置]→0x18；樹倒了且還能翻倍、時間夠才 0B→0x19，否則收工。
/// 0x18 的 params[5]＝1 只是「這棵樹結束」，params[2]（剩餘耐久）＝0 才是砍倒（與礦脈探索同一 handler 類別）；結束卻沒歸零＝收工、絕不送翻倍。
/// </summary>
internal sealed class LimbDirectGame
{
    internal const byte CodeStart = 0x07;
    internal const byte CodeZone = 0x09;
    internal const byte CodeSwing = 0x0A;
    internal const byte CodeContinue = 0x0B;

    internal const byte YieldStart = 0x15;
    internal const byte YieldZone = 0x17;
    internal const byte YieldSwing = 0x18;
    internal const byte YieldContinue = 0x19;

    /// <summary>伺服器每個 07 只回一次 0x15，直送每局只送一次 07 ⇒ 多出來的 0x15＝遊戲自己又送了 07（選單的「是」）。</summary>
    internal const string MenuPressedReason = "機台選單的「是」被按了，遊戲又開了一局、多收了一次金碟幣（直送進行中不要按機台選單）";

    /// <summary>同理，多出來的 0x17＝遊戲自己送了停力量表（09）。</summary>
    internal const string MeterPressedReason = "力量表被按停了，遊戲自己又送了一次停表（直送進行中不要按力量表）";

    internal const int ResponseTimeoutMs = 2000;
    internal const int MaxIntervalMs = 3400;

    /// <summary>伺服器把每刀的處理間隔壓在約 0.3 秒以上（側錄推定），估時間一律加這麼多。</summary>
    internal const int ServerPaceMs = 350;

    /// <summary>每砍一刀前，剩餘時間至少要多出這麼多才送：超時後還砍的伺服器反應不明。</summary>
    internal const int SwingSafetyMs = 1500;

    /// <summary>決定要不要翻倍時，估完下一棵樹還要再留這麼多：翻倍失敗＝這局什麼都拿不到。</summary>
    internal const int TreeSafetyMs = 3000;

    /// <summary>每棵樹的刀數（介面版實機揮擊計數器 10→1）。用完沒砍倒就收工，不送第 11 刀。</summary>
    internal const int MaxSwingsPerTree = 10;

    /// <summary>估下一棵樹要幾刀的下限。DR 七局平均約 3.5 刀一棵，寧可估多。</summary>
    internal const int MinExpectedSwingsPerTree = 4;

    private enum Phase
    {
        Start,
        Zone,
        Chop,
        Felled,
        Done
    }

    private readonly int intervalMs;
    private readonly int zone;
    private readonly int maxDoubles;
    private readonly int solverStep;
    private readonly LimbSolver solver = new();

    private Phase phase = Phase.Start;
    private byte? awaiting;
    private long awaitingSinceMs;
    private long lastResponseMs;
    private byte pendingCode;
    private int pendingParam = -1;
    private int lastSwingPosition;

    private int serverDoubles;
    private long timeLimitMs;
    private long clockStartMs;
    private long? serverDeadlineMs;
    private int swingsOnFelledTrees;
    private string finishReason = string.Empty;

    internal LimbDirectGame(int intervalMs, int zone, int maxDoubles, int solverStep)
    {
        this.intervalMs = Math.Clamp(intervalMs, 0, MaxIntervalMs);
        this.zone = Math.Clamp(zone, 0, 2);
        this.maxDoubles = Math.Clamp(maxDoubles, 0, 5);
        this.solverStep = solverStep;
        solver.Reset(solverStep);
    }

    internal int Zone => zone;
    internal int IntervalMs => intervalMs;
    internal int TreesFelled { get; private set; }
    internal int TotalSwings { get; private set; }
    internal int SwingsThisTree { get; private set; }
    internal int DoublesUsed { get; private set; }
    internal byte? AwaitingYield => awaiting;

    /// <summary>每刀實際花的時間估計：設定的間隔加上伺服器的節奏。</summary>
    internal int PerSwingMs => intervalMs + ServerPaceMs;

    internal static int ExpectedCount(byte yieldId) => yieldId switch
    {
        YieldStart => 3,
        YieldZone => 9,
        YieldSwing => 9,
        YieldContinue => 7,
        var _ => -1
    };

    internal static byte ExpectedYieldFor(byte code) => code switch
    {
        CodeStart => YieldStart,
        CodeZone => YieldZone,
        CodeSwing => YieldSwing,
        CodeContinue => YieldContinue,
        var _ => 0
    };

    /// <summary>剩餘毫秒；收到時限（0x17）之前回 null。</summary>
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

    /// <summary>下一棵樹預估要幾刀：已砍倒的樹平均刀數＋1，夾在 <see cref="MinExpectedSwingsPerTree"/>～<see cref="MaxSwingsPerTree"/>。</summary>
    internal int ExpectedSwingsNextTree()
    {
        if (TreesFelled <= 0)
        {
            return MaxSwingsPerTree;
        }

        var average = (int)Math.Ceiling(swingsOnFelledTrees / (double)TreesFelled);
        return Math.Clamp(average + 1, MinExpectedSwingsPerTree, MaxSwingsPerTree);
    }

    internal bool HasTimeForAnotherTree(long nowMs)
    {
        var remaining = RemainingMs(nowMs);
        return remaining != null &&
               remaining.Value >= ((long)ExpectedSwingsNextTree() * PerSwingMs) + TreeSafetyMs;
    }

    internal LimbDirectStep Next(long nowMs)
    {
        if (awaiting is { } waitingFor)
        {
            return nowMs - awaitingSinceMs > ResponseTimeoutMs
                ? Abort($"送出後 {ResponseTimeoutMs / 1000} 秒沒有收到回應（等的是 0x{waitingFor:X2}）")
                : new(LimbDirectKind.Wait);
        }

        switch (phase)
        {
            case Phase.Start:
                return Send(CodeStart, 0);
            case Phase.Zone:
                return Send(CodeZone, zone);
            case Phase.Chop:
                if (SwingsThisTree >= MaxSwingsPerTree)
                {
                    return Finish($"第 {TreesFelled + 1} 棵樹 {MaxSwingsPerTree} 刀用完沒有砍倒");
                }

                var remaining = RemainingMs(nowMs);
                if (remaining == null || remaining.Value < PerSwingMs + SwingSafetyMs)
                {
                    return Finish("剩餘時間不夠再砍一刀");
                }

                if (nowMs - lastResponseMs < intervalMs)
                {
                    return new(LimbDirectKind.Wait);
                }

                var target = Math.Clamp(solver.GetNextTargetCursorPos() ?? 50, LimbSolver.MinPosition, LimbSolver.MaxPosition);
                return Send(CodeSwing, target);
            case Phase.Felled:
                var allowed = Math.Min(maxDoubles, serverDoubles);
                if (DoublesUsed >= allowed)
                {
                    return Finish(DoublesUsed >= maxDoubles ? "已達設定的翻倍次數" : "已達這一局可翻倍的次數");
                }

                return HasTimeForAnotherTree(nowMs)
                    ? Send(CodeContinue, -1)
                    : Finish("剩餘時間不夠再砍一棵，提早收工");
            default:
                return new(LimbDirectKind.Finish, Reason: finishReason);
        }
    }

    /// <summary>呼叫端已經把 <see cref="Next"/> 回的那一包送出去了。</summary>
    internal void MarkSent(long nowMs)
    {
        awaiting = ExpectedYieldFor(pendingCode);
        awaitingSinceMs = nowMs;
        if (pendingCode == CodeSwing)
        {
            lastSwingPosition = pendingParam;
        }
    }

    /// <returns>null＝照預期；否則是中止原因。</returns>
    internal string? OnResponse(byte yieldId, int count, int[] values, long nowMs)
    {
        if (awaiting is not { } expected)
        {
            return UnsolicitedReason(yieldId) ?? $"沒有在等回應時收到 0x{yieldId:X2}";
        }

        awaiting = null;
        lastResponseMs = nowMs;
        if (yieldId != expected)
        {
            return UnsolicitedReason(yieldId) ?? $"等的是 0x{expected:X2}，收到的是 0x{yieldId:X2}";
        }

        var wantCount = ExpectedCount(yieldId);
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
            case YieldStart:
                phase = Phase.Zone;
                return null;
            case YieldZone:
                return OnZone(values, nowMs);
            case YieldSwing:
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
        timeLimitMs = limitSeconds * 1000L;
        clockStartMs = nowMs;
        solver.Reset(solverStep);
        phase = Phase.Chop;
        return null;
    }

    private string? OnSwing(int[] values)
    {
        var result = values[1];
        if (result is < 0 or > 3)
        {
            return $"揮斧結果代碼 {result} 不在 0～3";
        }

        if (values[5] is not (0 or 1))
        {
            return $"樹倒了的旗標是 {values[5]}，不是 0／1";
        }

        solver.Record(lastSwingPosition, (HitPower)(result + 1));
        SwingsThisTree++;
        TotalSwings++;
        if (values[5] == 1 && values[2] != 0)
        {
            Finish($"第 {TreesFelled + 1} 棵樹結束了沒有砍倒（剩餘耐久 {values[2]}）");
            return null;
        }

        if (values[5] == 1)
        {
            TreesFelled++;
            swingsOnFelledTrees += SwingsThisTree;
            phase = Phase.Felled;
        }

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
        SwingsThisTree = 0;
        solver.Reset(solverStep);
        phase = Phase.Chop;
        return null;
    }

    /// <summary>沒在等卻收到的開局／停表回應換成白話原因；其他 yieldId 回 null（照原本的訊息）。</summary>
    internal static string? UnsolicitedReason(byte yieldId) => yieldId switch
    {
        YieldStart => MenuPressedReason,
        YieldZone => MeterPressedReason,
        var _ => null
    };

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

    private static LimbDirectStep Abort(string reason) => new(LimbDirectKind.Abort, Reason: reason);
}
