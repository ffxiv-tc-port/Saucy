// 出處：extrant/SirenBox fa13c10 SirenBox/LeapOfFaith/CourseReader.cs（AGPL-3.0-or-later），已改為 Saucy 用；改動見 git 歷史。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using Saucy.LeapOfFaith.Pathing.Nav;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using EventHandler = FFXIVClientStructs.FFXIV.Client.Game.Event.EventHandler;

namespace Saucy.LeapOfFaith.Pathing;

/// <summary>讀出當前這一局的獎盃、終點和機關。</summary>
/// <remarks>
/// 客戶端只生成附近約 100 米內的獎盃，但開局時會收到一張完整的獎盃表（等級 + 圖層編號）並存在副本資料裡。
/// 圖層編號減去固定偏移就是關卡圖層裡的候選點，座標從那裡取，所以一進場就知道全部 10 個獎盃的位置。
/// </remarks>
public static unsafe class CourseReader
{
    public const uint GoldTrophy = 2009588;
    public const uint SilverTrophy = 2009589;
    public const uint BronzeTrophy = 2009590;
    public const uint GoalChest = 2009601;

    private const int TrophyCandidateCount = 16;
    private const float GoalObjectDistance = 3f;
    private const float PadGroupDistance = 1f;
    private const float SamePlace = 1f;

    /// <summary>三張跳跳樂地圖。</summary>
    public static bool IsLeapTerritory(uint territory) => territory is 792 or 899 or 1098;

    /// <summary>27 關的副本編號。</summary>
    public static bool IsLeapContent(uint content) => content is (>= 600 and <= 608) or (>= 705 and <= 713) or (>= 927 and <= 935);

    /// <summary>當前副本編號；不在副本里是 0。</summary>
    public static ushort ContentId => GameMain.Instance()->CurrentContentFinderConditionId;

    /// <summary>讀取關卡圖層。主執行緒呼叫；圖層還沒載入好時返回 null。</summary>
    public static LayoutSnapshot? ReadLayout()
    {
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null || world->ActiveLayout->InitState != 7)
            return null;

        var ranges = new List<LayoutItem>();
        var pops = new List<LayoutItem>();
        var groups = new List<LayoutItem>();
        var objects = new List<LayoutItem>();
        foreach (var (type, instances) in world->ActiveLayout->InstancesByType)
        {
            var target = type switch
            {
                InstanceType.EventRange => ranges,
                InstanceType.PopRange => pops,
                InstanceType.SharedGroup => groups,
                InstanceType.EventObject => objects,
                _ => null,
            };
            if (target is null || instances.Value == null)
                continue;

            foreach (var (key, pointer) in *instances.Value)
            {
                var instance = pointer.Value;
                if (instance == null || (key & 0xFFFFFFFF) != 0)
                    continue;

                var transform = instance->GetTransformImpl();
                if (transform == null)
                    continue;

                var path = type == InstanceType.SharedGroup && instance->GetPrimaryPath() is { HasValue: true } primary ? primary.ToString() : string.Empty;
                target.Add(new LayoutItem((uint)(key >> 32), transform->Translation, transform->Scale, path));
            }
        }

        return new LayoutSnapshot(ranges, pops, groups, objects);
    }

    /// <summary>讀取完整關卡。要在剛進場、還沒走進入場圈時呼叫；主執行緒呼叫，資料沒到齊時返回 null。</summary>
    public static Course? Read(Vector3 player)
    {
        if (ReadLayout() is not { } layout)
            return null;

        var candidates = layout.Ranges.Where(static item => item.Scale.X < 1f).ToDictionary(static item => item.Id);
        if (candidates.Count != TrophyCandidateCount)
            return null;

        var table = FindTrophyTable(candidates.Keys.ToHashSet());
        if (table.Count == 0)
            return null;

        // 終點判定圈旁邊放著寶箱；入場圈旁邊也有物件，但離玩家最近，所以取最遠的那個。
        var goal = layout.Ranges
            .Where(range => range.Scale.X >= 1f && layout.Objects.Any(item => Vector3.Distance(item.Position, range.Position) <= GoalObjectDistance))
            .OrderByDescending(range => Vector3.Distance(range.Position, player))
            .Select(static range => (LayoutItem?)range)
            .FirstOrDefault();

        List<Pad> speed = [], launch = [], other = [];
        foreach (var range in layout.Ranges.Where(range => range.Scale.X >= 1f && range.Id != goal?.Id))
        {
            var near = layout.Groups.Where(item => Vector3.Distance(item.Position, range.Position) <= PadGroupDistance).ToList();
            var target = near.Any(static item => item.Path.Contains("_blu", StringComparison.OrdinalIgnoreCase)) ? speed
                : near.Any(static item => item.Path.Contains("_red", StringComparison.OrdinalIgnoreCase)) ? launch
                : other;
            target.Add(new Pad(range.Position, range.Scale.X));
        }

        // 進場站的平臺和路線不相連：走進入場圈才會被送到真正的起點。
        Pad? gate = other.Count == 0 ? null : other.MinBy(pad => Vector3.Distance(pad.Position, player));
        if (gate is not null)
            other.Remove(gate);

        var arrivals = layout.PopRanges.Select(static item => item.Position).ToList();
        var origin = gate?.Position ?? player;
        var start = arrivals.Count == 0 ? player : arrivals.MinBy(position => Vector3.Distance(position, origin));

        return new Course(
            ContentId,
            gate,
            start,
            [.. table.Select(entry => ToTrophy(candidates[entry.Id], entry.Tier))],
            [.. candidates.Values.OrderBy(static item => item.Id).Select(static item => ToTrophy(item, TrophyTier.Bronze))],
            goal?.Position,
            goal?.Scale.X ?? 0f,
            speed,
            launch,
            other,
            [.. arrivals.Where(position => Vector3.Distance(position, start) > SamePlace)]);
    }

    public static long DirectorCount => EventFramework.Instance()->DirectorModule.DirectorList.Count;

    /// <summary>正常情況下場上最多一兩個副本物件；多出來的是沒被清掉的舊關卡，它們的倒計時和獎盃表都不能信。</summary>
    public static bool HasStaleDirectors => DirectorCount > 3;

    /// <summary>遊戲裡顯示的剩餘時間；讀不到時為空。</summary>
    public static float? TimeLeft
    {
        get
        {
            var framework = EventFramework.Instance();
            if (framework == null || HasStaleDirectors || framework->DirectorModule.ActiveContentDirector == null)
                return null;

            var seconds = framework->DirectorModule.ActiveContentDirector->ContentTimeLeft;
            return seconds is > 0 and <= 3600 ? seconds : null;
        }
    }

    /// <summary>遊戲記下的金、銀、銅已拿個數；讀不到或和 <paramref name="trophies"/> 對不上時為空。</summary>
    /// <remarks>來源是副本物件裡的已拿位元遮罩（第 i 位＝獎盃表第 i 個），<paramref name="trophies"/> 必須照獎盃表順序。</remarks>
    public static (int Gold, int Silver, int Bronze)? Held(IReadOnlyList<Trophy> trophies)
    {
        if (HasStaleDirectors || !TryReadTable(out var table, out _) || table.Entries.Count != trophies.Count)
            return null;

        var (gold, silver, bronze) = (0, 0, 0);
        for (var i = 0; i < table.Entries.Count; i++)
        {
            var (id, tier) = table.Entries[i];
            if (trophies[i].LayoutId != id || trophies[i].Tier != tier)
                return null;

            if ((table.CollectedMask & (1 << i)) == 0)
                continue;

            switch (tier)
            {
                case TrophyTier.Gold: gold++; break;
                case TrophyTier.Silver: silver++; break;
                default: bronze++; break;
            }
        }

        return (gold, silver, bronze);
    }

    /// <summary>讀不出關卡時，說明缺的是哪一項。</summary>
    public static string Describe()
    {
        if (ReadLayout() is not { } layout)
            return "圖層未載入";

        var candidates = layout.Ranges.Count(static item => item.Scale.X < 1f);
        var table = TryReadTable(out var read, out var why) ? $"{read.Entries.Count} 筆" : why;
        return $"判定圈 {layout.Ranges.Count}，候選點 {candidates}，獎盃表 {table}，副本物件 {DirectorCount}";
    }

    private static Trophy ToTrophy(LayoutItem item, TrophyTier tier) => new(item.Id, tier, item.Position, item.Scale.X);

    /// <summary>獎盃表裡有編號不在候選點裡時為空（整張不採用）。</summary>
    private static List<(uint Id, TrophyTier Tier)> FindTrophyTable(HashSet<uint> candidates)
    {
        if (!TryReadTable(out var table, out var why))
        {
            LogTableOnce(why);
            return [];
        }

        if (table.Entries.Any(entry => !candidates.Contains(entry.Id)))
        {
            LogTableOnce("獎盃表的編號對不上關卡圖層");
            return [];
        }

        lastTableProblem = null;
        return [.. table.Entries];
    }

    private static string? lastTableProblem;

    private static void LogTableOnce(string problem)
    {
        if (problem == lastTableProblem)
            return;

        lastTableProblem = problem;
        Svc.Log.Information($"[登高跳跳樂] 讀不懂獎盃表：{problem}");
    }

    // 登高跳跳樂的副本物件（PublicContentDirector 子類，配置 0x1468）在公開結構之後的版面；
    // 位移由台服執行檔離線確認：建構子清零這一段、vtable 248 號依 0x13D8／0x13E2／0x13F4／0x13E0 判斷獎盃，
    // 任務情報函式以 0x13E3 等級與 0x13E0 遮罩計數。改版後要重驗，對不上時下面的型別與值域檢查會擋下來。
    private const int TableLoadedOffset = 0x13D8;
    private const int CollectedMaskOffset = 0x13E0;
    private const int CountOffset = 0x13E2;
    private const int TierOffset = 0x13E3;
    private const int IdOffset = 0x13F4;
    private const int MaxEntries = 15; // 編號陣列 0x13F4..0x1430，之後是別的欄位。
    private const int MinEntries = 3;
    private const uint TrophyLayoutOffset = 0x10;

    /// <summary>27 關在 PublicContent 表裡的列號（台服 EXD：Type＝5）。</summary>
    private static bool IsLeapPublicContentRow(ushort row) => row is (>= 7 and <= 15) or (>= 17 and <= 25) or (>= 34 and <= 42);

    private readonly record struct TrophyTable(IReadOnlyList<(uint Id, TrophyTier Tier)> Entries, ushort CollectedMask);

    /// <summary><see cref="TryReadTable"/> 每次重填的共用緩衝（驗證期每幀讀，不每幀配置）；只在主執行緒用。</summary>
    private static readonly List<(uint Id, TrophyTier Tier)> TableBuffer = new(MaxEntries);

    /// <summary>當幀從現行副本物件抄出獎盃表；不是登高跳跳樂的副本物件、表還沒到或值不合理時回 false。主執行緒呼叫，不保存指標。</summary>
    /// <remarks><c>Entries</c> 是共用緩衝，下次呼叫就被改寫；要留著得自己複製。</remarks>
    private static bool TryReadTable(out TrophyTable table, out string problem)
    {
        table = default;
        var framework = EventFramework.Instance();
        if (framework == null || framework->DirectorModule.ActiveContentDirector == null)
        {
            problem = "沒有副本物件";
            return false;
        }

        var director = framework->DirectorModule.ActiveContentDirector;
        var eventId = ((EventHandler*)director)->Info.EventId;
        if (eventId.ContentId != EventHandlerContent.PublicContentDirector || !IsLeapPublicContentRow(eventId.EntryId)
            || ((PublicContentDirector*)director)->Type != PublicContentDirectorType.LeapOfFaith)
        {
            problem = $"副本物件不是登高跳跳樂（{eventId.Id:X8}）";
            return false;
        }

        if (((PublicContentDirector*)director)->ContentFinderCondition != ContentId)
        {
            problem = "副本物件屬於別的關卡";
            return false;
        }

        var bytes = (byte*)director;
        var count = bytes[CountOffset];
        if (bytes[TableLoadedOffset] == 0 || count is < MinEntries or > MaxEntries)
        {
            problem = bytes[TableLoadedOffset] == 0 ? "獎盃表還沒收到" : $"獎盃數不合理（{count}）";
            return false;
        }

        var entries = TableBuffer;
        entries.Clear();
        for (var i = 0; i < count; i++)
        {
            var tier = (TrophyTier)bytes[TierOffset + i];
            var id = *(uint*)(bytes + IdOffset + i * sizeof(uint));
            if (!Enum.IsDefined(tier) || id <= TrophyLayoutOffset)
            {
                problem = $"第 {i} 筆不合理（等級 {(byte)tier}，編號 {id}）";
                return false;
            }

            entries.Add((id - TrophyLayoutOffset, tier));
        }

        table = new TrophyTable(entries, *(ushort*)(bytes + CollectedMaskOffset));
        problem = string.Empty;
        return true;
    }

    public readonly record struct LayoutItem(uint Id, Vector3 Position, Vector3 Scale, string Path);

    public sealed record LayoutSnapshot(
        IReadOnlyList<LayoutItem> Ranges,
        IReadOnlyList<LayoutItem> PopRanges,
        IReadOnlyList<LayoutItem> Groups,
        IReadOnlyList<LayoutItem> Objects);
}
