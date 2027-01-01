using Dalamud.Bindings.ImGui;
using ECommons.LanguageHelpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 九宮幻卡大賽的選牌視窗：在背景估哪一種選法平均最好，把三組各框一個。只畫建議，不點選也不確定。
/// 任何一張卡片或規則讀不出來就不給建議。對玩家牌局的提示也用這裡讀到的候選，所以兩個開關有一個開著就會讀。
/// </summary>
internal static class TriadTournamentHintOverlay
{
    private const long RereadIntervalMs = 500;

    // 視窗剛開時圖示還在載入，這段時間內讀不完整不算失敗。
    private const long LoadingGraceMs = 3000;

    private static readonly Vector4 PickColor = new(1f, 0.85f, 0.2f, 1f);
    private static readonly Vector4 StatusColor = new(0.8f, 0.8f, 0.8f, 1f);

    private static readonly TriadHintWorker<TriadTournamentPick> Worker = new();

    private static long openedAtMs;
    private static long nextReadAtMs;
    private static List<List<List<int>>>? groups;
    private static List<string>? rules;
    private static bool submitted;
    private static bool solveFailed;
    private static TriadTournamentPick? pick;
    private static bool unreadableLogged;
    private static bool failureLogged;

    private static bool IsOpen => openedAtMs != 0;

    public static void Tick()
    {
        try
        {
            if (!(C.TriadTournamentHint || C.TriadPvPMoveHint) || !TriadTournamentReader.IsOpen())
            {
                Reset();
                return;
            }

            var now = Environment.TickCount64;
            if (!IsOpen)
            {
                openedAtMs = now;
            }

            if (Worker.TryTake(out var solved, out var failure))
            {
                pick = solved;
                solveFailed = failure != null;
                LogFailure(failure);
            }

            if (now >= nextReadAtMs)
            {
                nextReadAtMs = now + RereadIntervalMs;
                Reread(now);
            }

            if (C.TriadTournamentHint && !submitted && groups != null)
            {
                Submit();
            }
        }
        catch (Exception ex)
        {
            Forget();
            solveFailed = true;
            LogFailure(ex);
        }
    }

    /// <summary>視窗關閉、開關關閉或插件卸載：進行中的估算作廢。</summary>
    public static void Reset()
    {
        Forget();
        openedAtMs = 0;
        nextReadAtMs = 0;
        unreadableLogged = false;
    }

    private static void Forget()
    {
        groups = null;
        rules = null;
        submitted = false;
        solveFailed = false;
        pick = null;
        Worker.Invalidate();
    }

    private static void Reread(long now)
    {
        var read = TriadTournamentReader.Read();
        if (read?.Rules is not { Count: > 0 } || ParseRules(read.Rules) == null || TriadTournamentDecks.ToCards(read.Groups) == null)
        {
            // 這個視窗已經完整讀到過就沿用那一份，不因為一次沒讀齊就閃掉建議。
            if (groups == null && !unreadableLogged && now - openedAtMs > LoadingGraceMs)
            {
                unreadableLogged = true;
                Svc.Log.Information($"[TriadTournamentHint] 選牌視窗讀不完整，不出建議：各組張數 " +
                                    $"[{string.Join(" ", read?.Groups.Select(group => string.Join("/", group.Select(option => option.Count))) ?? [])}]，" +
                                    $"規則 [{(read?.Rules == null ? "讀不到" : string.Join(",", read.Rules))}]");
            }

            return;
        }

        if (groups != null && rules != null && SameGroups(groups, read.Groups) && rules.SequenceEqual(read.Rules))
        {
            return;
        }

        Forget();
        (groups, rules) = (read.Groups, read.Rules);
        Svc.Log.Information($"[TriadTournamentHint] 讀到大賽候選 {groups.Sum(group => group.Sum(option => option.Count))} 張，規則 [{string.Join(",", rules)}]");
        if (!SameGroups(C.TriadTournamentGroups, groups))
        {
            C.TriadTournamentGroups = groups;
            C.Save();
        }
    }

    private static void Submit()
    {
        submitted = true;
        var cards = TriadTournamentDecks.ToCards(groups!)!;
        var simulation = new TriadGameSimulation();
        simulation.Initialize(ParseRules(rules!));
        Worker.Submit(job => PublishPick(job, TriadTournamentSolver.Solve(cards, simulation, () => job.IsStale)));
    }

    private static void PublishPick(TriadHintWorker<TriadTournamentPick>.HintJob job, TriadTournamentPick? solved)
    {
        if (solved != null)
        {
            job.Publish(solved);
        }
    }

    // 有一條規則認不得就回 null：少算一條規則的建議看起來一樣正常，卻可能完全相反。
    private static List<TriadGameModifier>? ParseRules(List<string> names)
    {
        var parser = new GameUIParser();
        var mods = names.Select(name => parser.ParseModifier(name, false)).OfType<TriadGameModifier>().ToList();
        return mods.Count == names.Count ? mods : null;
    }

    private static bool SameGroups(List<List<List<int>>> a, List<List<List<int>>> b) =>
        a.Count == b.Count && a.Zip(b).All(group => group.First.Count == group.Second.Count &&
                                                    group.First.Zip(group.Second).All(option => option.First.SequenceEqual(option.Second)));

    private static void LogFailure(Exception? ex)
    {
        if (ex != null && !failureLogged)
        {
            failureLogged = true;
            Svc.Log.Warning(ex, "[TriadTournamentHint] 大賽選牌建議失敗，這次載入不再記錄");
        }
    }

    public static void Draw()
    {
        try
        {
            if (!C.TriadTournamentHint || !IsOpen || !TriadTournamentReader.TryGetOptionRect(0, 0, out var labelPos, out _))
            {
                return;
            }

            if (pick == null)
            {
                DrawLabel(labelPos, StatusText().Loc(), StatusColor);
                return;
            }

            for (var group = 0; group < pick.Options.Length; group++)
            {
                if (TriadTournamentReader.TryGetOptionRect(group, pick.Options[group], out var pos, out var size))
                {
                    TriadHintDraw.DrawOutline(pos, size, PickColor);
                }
            }

            DrawLabel(labelPos, "Suggested picks outlined (about ??% to win)".Loc((int)MathF.Round(pick.WinChance * 100)), PickColor);
        }
        catch (Exception ex)
        {
            LogFailure(ex);
        }
    }

    private static string StatusText() =>
        solveFailed ? "No suggestion: calculation failed" :
        groups != null ? "Calculating a suggestion..." :
        Environment.TickCount64 - openedAtMs > LoadingGraceMs ? "No suggestion: some cards or rules cannot be read" :
        "Reading the cards...";

    private static void DrawLabel(Vector2 above, string text, Vector4 color)
    {
        var drawList = ImGui.GetForegroundDrawList();
        var pos = above - new Vector2(0, ImGui.GetFontSize() * 1.4f);
        var shadow = ImGui.GetColorU32(new Vector4(0, 0, 0, 1));
        var offset = MathF.Max(1f, ImGui.GetFontSize() / 16);
        foreach (var direction in (ReadOnlySpan<Vector2>)[new(-1, 0), new(1, 0), new(0, -1), new(0, 1)])
        {
            drawList.AddText(pos + (direction * offset), shadow, text);
        }

        drawList.AddText(pos, ImGui.GetColorU32(color), text);
    }
}
