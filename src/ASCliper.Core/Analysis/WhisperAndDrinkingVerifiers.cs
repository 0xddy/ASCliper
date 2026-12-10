using ASCliper.Core.Domain;
using ASCliper.Core.Models;

namespace ASCliper.Core.Analysis;

public sealed record WhisperProbeRow(
    AcousticWindowRecord Acoustic,
    SemanticWindowScores Semantic,
    bool HasWhisperContext = false);

public sealed record DrinkingProbeRow(
    double Start,
    double End,
    bool Quiet,
    SemanticWindowScores Semantic);

public sealed record DrinkingVerificationDecision(
    double Start,
    double End,
    string Decision, // "remove" | "uncertain"
    string Reason,
    int StrongWindows,
    bool HasPrecedingCap,
    bool HasAdjacentCap);

/// <summary>
/// 低语/耳语场景联合复核器（1:1 对齐 whispering.py：完整上下文确认 + 3s/1s 连续中心窗口赋权）。
/// </summary>
public static class WhisperSceneVerifier
{
    public static bool IsAcousticCandidate(AcousticWindowRecord r) =>
        !r.Quiet
        && r.Whisper >= 0.12f
        && r.Whisper >= r.Voiced * 0.8f
        && r.Expressive < 0.30f;

    public static bool IsPositiveWhisper(WhisperProbeRow row)
    {
        var r = row.Acoustic;
        if (r.Quiet) return false;

        var s = row.Semantic;
        var rival = new[] { s.NormalSpeech, s.Mouth, s.Surface, s.Tapping, s.Heartbeat, s.Break, s.Other }.Max();
        var styleOk = (r.Whisper >= 0.25f && r.Whisper >= r.Voiced * 1.2f)
                      || (row.HasWhisperContext && r.Voiced < 0.35f);

        return styleOk
               && MathF.Max(r.Expressive, MathF.Max(r.Impact, r.LoudLaugh)) < 0.25f
               && s.WhisperAsmr >= 0.23f
               && s.WhisperAsmr - rival >= 0.025f;
    }

    public static List<TimeInterval> ConfirmRegions(
        IReadOnlyList<WhisperProbeRow> fineRows,
        IReadOnlyList<TimeInterval> contextRegions)
    {
        var result = new List<TimeInterval>();
        var sorted = fineRows.OrderBy(x => x.Acoustic.Start).ToList();

        foreach (var region in contextRegions)
        {
            var run = new List<WhisperProbeRow>();

            void FinishRun()
            {
                if (run.Count < 2) return;
                var a = run[0].Acoustic.Start + (Math.Abs(run[0].Acoustic.Start - region.Start) < 1e-6 ? 0.0 : 1.0);
                var b = run[^1].Acoustic.End - (Math.Abs(run[^1].Acoustic.End - region.End) < 1e-6 ? 0.0 : 1.0);
                if (b - a >= 1.0)
                {
                    result.Add(new TimeInterval(a, b));
                }
            }

            foreach (var row in sorted)
            {
                if (row.Acoustic.Start < region.Start - 1e-6 || row.Acoustic.End > region.End + 1e-6)
                    continue;

                var ok = IsPositiveWhisper(row);
                if (!ok || (run.Count > 0 && row.Acoustic.Start > run[^1].Acoustic.Start + 1.01))
                {
                    FinishRun();
                    run.Clear();
                }

                if (ok) run.Add(row);
            }

            FinishRun();
        }

        return IntervalMath.Merge(result);
    }
}

/// <summary>
/// 饮水与拧瓶盖休息场景联合复核器（1:1 对齐 drinking.py，支持直接复用 drinking-scores.json 固件回归）。
/// </summary>
public static class DrinkingSceneVerifier
{
    private static float MaxAsmr(SemanticWindowScores s) =>
        MathF.Max(MathF.Max(s.Mouth, s.Surface), MathF.Max(s.Tapping, s.Heartbeat));

    private static float MaxRival(SemanticWindowScores s) =>
        MathF.Max(MaxAsmr(s), MathF.Max(MathF.Max(s.Speech, s.Other), MathF.Max(s.Handling, s.Water)));

    public static bool IsDrinkWindow(DrinkingProbeRow row, bool strong = false)
    {
        if (row.Quiet) return false;
        var s = row.Semantic;
        var asmr = MaxAsmr(s);
        var rival = MaxRival(s);

        return s.Drinking >= 0.30f
               && (s.BottleCap >= .10f || s.Drinking >= s.Swallow + .025f)
               && s.Drinking - rival >= (strong ? 0.06f : 0.015f)
               && s.Swallow >= 0.28f
               && s.Swallow - asmr >= (strong ? 0.035f : -0.015f);
    }

    public static bool IsCoarseCandidate(DrinkingProbeRow row)
    {
        if (row.Quiet) return false;
        var s = row.Semantic;
        return s.Drinking >= 0.30f
               && s.Swallow >= 0.28f
               && s.Drinking >= MaxRival(s) - 0.08f
               && s.Swallow >= MaxAsmr(s) - 0.12f;
    }

    public static bool IsBottleCapWindow(DrinkingProbeRow row, bool attached = false)
    {
        if (row.Quiet) return false;
        var s = row.Semantic;
        if (!attached)
        {
            return s.BottleCap >= 0.28f && s.BottleCap - MaxRival(s) >= 0.025f;
        }

        return s.BottleCap >= 0.32f
               && s.BottleCap >= MathF.Max(s.Handling, s.Water) + 0.025f
               && s.BottleCap >= MathF.Max(MaxAsmr(s), s.Speech) - 0.12f;
    }

    public static bool IsAsmrReturn(DrinkingProbeRow row)
    {
        if (row.Quiet) return false;
        var s = row.Semantic;
        var asmr = MaxAsmr(s);
        var drinkGroup = MathF.Max(s.Drinking, MathF.Max(s.BottleCap, s.Swallow));
        return asmr >= 0.28f && asmr - drinkGroup >= 0.06f;
    }

    public static (List<TimeInterval> ConfirmedIntervals, List<DrinkingVerificationDecision> Decisions) VerifySequences(
        IReadOnlyList<DrinkingProbeRow> fineRows)
    {
        var rows = fineRows.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
        var strongIndices = new List<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (IsDrinkWindow(rows[i], strong: true))
                strongIndices.Add(i);
        }

        var runs = new List<List<int>>();
        foreach (var idx in strongIndices)
        {
            var prev = runs.Count > 0 ? runs[^1][^1] : -1;
            var connected = prev >= 0 && rows[idx].Start <= rows[prev].End + 1e-6;
            if (connected)
            {
                for (var k = prev + 1; k < idx; k++)
                {
                    var mid = rows[k];
                    if (IsAsmrReturn(mid) || !(IsDrinkWindow(mid) || IsBottleCapWindow(mid, attached: true) || mid.Quiet))
                    {
                        connected = false;
                        break;
                    }
                }
            }

            if (connected) runs[^1].Add(idx);
            else runs.Add([idx]);
        }

        var events = new List<TimeInterval>();
        var decisions = new List<DrinkingVerificationDecision>();

        foreach (var run in runs)
        {
            var first = run[0];
            var last = run[^1];
            var a = rows[first].Start;
            var b = rows[last].End;

            var repeated = run.Count >= 2 && (b - a) >= 4.0 && (rows[last].Start - a) >= 1.0;
            var preceding = new List<int>();
            var quietSpan = 0.0;

            for (var i = first - 1; i >= 0; i--)
            {
                var r = rows[i];
                if (a - r.Start > 18.0 || r.End < rows[i + 1].Start || IsAsmrReturn(r))
                    break;

                if (r.Quiet)
                {
                    quietSpan += rows[i + 1].Start - r.Start;
                    if (quietSpan > 2.0) break;
                }
                else if (IsDrinkWindow(r) || IsBottleCapWindow(r, attached: true) || IsBottleCapWindow(r, attached: false))
                {
                    quietSpan = 0.0;
                }
                else
                {
                    break;
                }

                if (IsBottleCapWindow(r, attached: false) && r.End <= a + 1.0)
                    preceding.Add(i);
            }

            if (!repeated && preceding.Count == 0)
            {
                decisions.Add(new DrinkingVerificationDecision(
                    a, b, "uncertain",
                    "只有单个饮水样窗口，缺少连续吞咽或先前开瓶证据",
                    run.Count, false, false));
                continue;
            }

            var lo = preceding.Count > 0 ? Math.Min(first, preceding.Min()) : first;
            var hi = last;

            foreach (var dir in new[] { -1, 1 })
            {
                var index = dir < 0 ? lo - 1 : hi + 1;
                quietSpan = 0.0;
                while (index >= 0 && index < rows.Count)
                {
                    var r = rows[index];
                    var left = rows[lo].Start;
                    var right = rows[hi].End;
                    if (r.Start > right + 1e-6 || r.End < left - 1e-6) break;
                    if (r.Start < a - 18.0 || r.End > b + 18.0 || IsAsmrReturn(r)) break;

                    if (r.Quiet)
                    {
                        quietSpan += 1.0;
                        if (quietSpan > 2.0) break;
                    }
                    else if (IsDrinkWindow(r) || IsBottleCapWindow(r, attached: true))
                    {
                        quietSpan = 0.0;
                    }
                    else
                    {
                        break;
                    }

                    lo = Math.Min(lo, index);
                    hi = Math.Max(hi, index);
                    index += dir;
                }
            }

            var start = rows[lo].Start;
            var end = rows[hi].End;
            var hasCap = false;
            for (var k = lo; k <= hi; k++)
            {
                if (IsBottleCapWindow(rows[k], attached: true) || IsBottleCapWindow(rows[k], attached: false))
                {
                    hasCap = true;
                    break;
                }
            }

            events.Add(new TimeInterval(start, end));
            decisions.Add(new DrinkingVerificationDecision(
                start, end, "remove",
                (repeated ? "连续饮水与吞咽证据" : "开瓶后出现饮水与吞咽证据")
                + (hasCap ? "；前后按声音证据包含疑似相连瓶盖动作" : "；前后按声音证据确定边界"),
                run.Count, preceding.Count > 0, hasCap));
        }

        return (IntervalMath.Merge(events), decisions);
    }
}
