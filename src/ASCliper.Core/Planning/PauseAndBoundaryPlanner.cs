using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Scenes;

namespace ASCliper.Core.Planning;

public sealed record ExportPlanResult(
    IReadOnlyList<TimeInterval> KeepIntervals,
    IReadOnlyList<TimeInterval> TrimmedSilenceIntervals,
    IReadOnlyList<ClipSegmentMapping> Mappings,
    double TotalOutputDurationSeconds,
    double QuietBudgetSeconds,
    int DroppedShortClips = 0);

/// <summary>
/// 跨片段拼接时钟上的最长空窗期压缩器（1:1 对齐参考项目 pauses.py）。
/// </summary>
public static class PauseCompressor
{
    public static double EffectiveJoinFadeSeconds(ClipSettings settings) =>
        Math.Min(settings.JoinFadeSeconds, settings.MaxPauseSeconds * 0.225);

    public static double ComputeQuietBudget(ClipSettings settings, double frameSeconds = 0.02)
    {
        var limit = settings.MaxPauseSeconds;
        var margin = Math.Min(limit * 0.1, Math.Max(0.1, frameSeconds * 2.0));
        var fades = settings.JoinFadeEnabled ? 2.0 * EffectiveJoinFadeSeconds(settings) : 0.0;
        return Math.Max(frameSeconds, limit - margin - fades);
    }

    /// <summary>
    /// 将源音频上的静音区间投影到拼接后的连续成片播放时钟，跨切口叠加的停顿会自动合并计时。
    /// </summary>
    public static List<TimeInterval> ProjectToJoinedClock(
        IReadOnlyList<TimeInterval> keeps,
        IReadOnlyList<TimeInterval> quietSpans)
    {
        var mergedQuiet = IntervalMath.Merge(quietSpans);
        var projected = new List<TimeInterval>();
        var cursor = 0.0;

        foreach (var seg in keeps)
        {
            foreach (var q in mergedQuiet)
            {
                if (q.End <= seg.Start) continue;
                if (q.Start >= seg.End) break;

                var lo = Math.Max(seg.Start, q.Start);
                var hi = Math.Min(seg.End, q.End);
                if (hi > lo)
                {
                    projected.Add(new TimeInterval(cursor + (lo - seg.Start), cursor + (hi - seg.Start)));
                }
            }

            cursor += seg.Duration;
        }

        return IntervalMath.Merge(projected, maxGap: 1e-6);
    }

    /// <summary>
    /// 裁剪成片播放时钟上超过 budget 的连续静音中间部分，保留两侧各一半自然呼吸余量。
    /// </summary>
    public static (List<TimeInterval> Kept, List<TimeInterval> Removed) TrimExcessSilence(
        IReadOnlyList<TimeInterval> keeps,
        IReadOnlyList<TimeInterval> quietSpans,
        double budgetSeconds)
    {
        if (keeps.Count == 0 || quietSpans.Count == 0 || budgetSeconds <= 0)
        {
            return (keeps.ToList(), []);
        }

        var joinedCuts = new List<TimeInterval>();
        foreach (var q in ProjectToJoinedClock(keeps, quietSpans))
        {
            if (q.Duration > budgetSeconds + 1e-6)
            {
                var leftMargin = budgetSeconds / 2.0;
                var rightMargin = budgetSeconds - leftMargin;
                joinedCuts.Add(new TimeInterval(q.Start + leftMargin, q.End - rightMargin));
            }
        }

        if (joinedCuts.Count == 0)
        {
            return (keeps.ToList(), []);
        }

        var result = new List<TimeInterval>();
        var removed = new List<TimeInterval>();
        var cursor = 0.0;

        foreach (var seg in keeps)
        {
            var segLen = seg.Duration;
            var localCuts = new List<TimeInterval>();
            foreach (var cut in joinedCuts)
            {
                if (cut.End <= cursor || cut.Start >= cursor + segLen) continue;
                var c = Math.Max(0.0, cut.Start - cursor);
                var d = Math.Min(segLen, cut.End - cursor);
                if (d > c)
                {
                    localCuts.Add(new TimeInterval(c, d));
                    removed.Add(new TimeInterval(seg.Start + c, seg.Start + d));
                }
            }

            foreach (var keptLocal in IntervalMath.Complement(localCuts, segLen))
            {
                if (keptLocal.Duration > 1e-4)
                {
                    result.Add(new TimeInterval(seg.Start + keptLocal.Start, seg.Start + keptLocal.End));
                }
            }

            cursor += segLen;
        }

        return (result, removed);
    }
}

/// <summary>
/// 阶段 B 导出计划构建器：将用户多选的场景区间按边界策略微调、压缩超限空窗并生成源/成片时间对照映射。
/// </summary>
public static class SceneBoundaryPlanner
{
    /// <summary>只复查靠近音乐区间的独立短段，尊重精确边界、显式单选和用户保留音乐的选择。</summary>
    public static List<TimeInterval> MusicReviewCandidates(SceneAnalysisResult analysis, SceneExportSelection selection,
        ClipSettings settings)
    {
        if (settings.BoundaryMode == BoundaryRefinementMode.Exact
            || selection.SelectedCategories.Contains(SceneCategory.BackgroundMusic)) return [];
        var music = IntervalMath.Merge(analysis.Segments
            .Where(s => s.Category == SceneCategory.BackgroundMusic)
            .Select(s => new TimeInterval(s.Start - 30, s.End + 30)));
        if (music.Count == 0) return [];

        var selected = selection.ResolveSelectedSegments(analysis);
        var result = new List<TimeInterval>();
        int cursor = 0;
        for (var i = 0; i < selected.Count;)
        {
            var start = selected[i].Start;
            var end = selected[i].End;
            var eligible = true;
            do
            {
                var s = selected[i++];
                end = Math.Max(end, s.End);
                eligible &= s.Group == SceneGroup.Asmr && !selection.IncludeSegmentIds.Contains(s.Id);
            } while (i < selected.Count && selected[i].Start <= end);
            while (cursor < music.Count && music[cursor].End <= start) cursor++;
            if (cursor == music.Count) break;
            if (eligible && end - start >= Math.Max(.1, settings.MinExportClipSeconds)
                && end - start <= 12 && music[cursor].Start < end)
                result.Add(new(start, end));
        }
        return result;
    }

    public static ExportPlanResult BuildExportPlan(
        SceneAnalysisResult analysis,
        SceneExportSelection selection,
        ClipSettings settings,
        IReadOnlyList<TimeInterval> quietSpans,
        ReadOnlySpan<float> frameRms = default,
        double frameSeconds = 0.02,
        ExportCutPolicy? cuts = null)
    {
        cuts ??= new ExportCutPolicy(settings, [], frameSeconds);
        var selected = selection.ResolveSelectedSegments(analysis);
        var baseIntervals = new List<TimeInterval>();
        var runs = new ContinuousClipBuilder();
        foreach (var seg in selected)
        {
            var completed = runs.Append(seg.Interval, cuts.ShouldDrop(seg.Interval));
            if (completed.IsValid) baseIntervals.Add(completed);
        }
        if (runs.Current.IsValid) baseIntervals.Add(runs.Current);
        var dropped = runs.Dropped;
        if (baseIntervals.Count == 0)
        {
            return new ExportPlanResult([], [], [], 0.0, PauseCompressor.ComputeQuietBudget(settings, frameSeconds), dropped);
        }

        var profile = settings.ResolveStrictnessProfile();
        var refined = settings.BoundaryMode switch
        {
            BoundaryRefinementMode.Exact => baseIntervals,
            BoundaryRefinementMode.StrictClean => ApplyContextAnticipation(baseIntervals, analysis, selection, profile, frameRms, frameSeconds, forceStrictMargin: true),
            _ => RefineToLowEnergyValleys(
                ApplyContextAnticipation(baseIntervals, analysis, selection, profile, frameRms, frameSeconds, forceStrictMargin: false),
                frameRms,
                frameSeconds)
        };

        // 严格模式下可选过滤过短碎片（仅在空窗压缩前应用，避免空窗裁短误杀已批准动作）
        if (profile.MinRetainedSectionSeconds > 0 && settings.BoundaryMode != BoundaryRefinementMode.Exact)
        {
            refined = refined.Where(i => i.Duration >= profile.MinRetainedSectionSeconds).ToList();
        }

        var budget = PauseCompressor.ComputeQuietBudget(settings, frameSeconds);
        var (bounded, removedSilence) = PauseCompressor.TrimExcessSilence(refined, quietSpans, budget);
        // 边界内收和静音压缩可能把原本合格的长段再切碎。
        dropped += bounded.RemoveAll(cuts.ShouldDrop);

        var mappings = BuildMappings(bounded);
        return new ExportPlanResult(bounded, removedSilence, mappings, mappings.LastOrDefault()?.OutputEnd ?? 0.0, budget, dropped);
    }

    public static List<ClipSegmentMapping> BuildMappings(IReadOnlyList<TimeInterval> intervals)
    {
        var mappings = new List<ClipSegmentMapping>(intervals.Count);
        var outCursor = 0.0;
        foreach (var interval in intervals)
        {
            var nextCursor = outCursor + interval.Duration;
            mappings.Add(new ClipSegmentMapping(
                SourceStart: interval.Start,
                SourceEnd: interval.End,
                AnalysisStart: interval.Start,
                AnalysisEnd: interval.End,
                OutputStart: outCursor,
                OutputEnd: nextCursor));
            outCursor = nextCursor;
        }

        return mappings;
    }

    /// <summary>
    /// 平滑自然边界：在允许保留区间内部最多向内搜寻 0.35s 内的能量波谷作为切点，绝不越界吞入未勾选场景。
    /// </summary>
    private static List<TimeInterval> RefineToLowEnergyValleys(
        List<TimeInterval> intervals,
        ReadOnlySpan<float> frameRms,
        double frameSeconds)
    {
        if (frameRms.IsEmpty || frameSeconds <= 0)
            return intervals;

        const double maxInwardSearchSeconds = 0.35;
        var result = new List<TimeInterval>(intervals.Count);

        foreach (var seg in intervals)
        {
            if (seg.Duration <= maxInwardSearchSeconds * 3.0)
            {
                result.Add(seg);
                continue;
            }

            var startFrame = Math.Clamp((int)Math.Round(seg.Start / frameSeconds), 0, frameRms.Length - 1);
            var endFrame = Math.Clamp((int)Math.Round(seg.End / frameSeconds), startFrame + 1, frameRms.Length);
            var searchFrames = Math.Max(1, (int)Math.Round(maxInwardSearchSeconds / frameSeconds));

            // 仅在左边界向内 [startFrame, startFrame + searchFrames] 寻波谷
            var bestStart = startFrame;
            var minStartRms = frameRms[startFrame];
            var startLimit = Math.Min(endFrame - 1, startFrame + searchFrames);
            for (var f = startFrame + 1; f <= startLimit; f++)
            {
                if (frameRms[f] < minStartRms)
                {
                    minStartRms = frameRms[f];
                    bestStart = f;
                }
            }

            // 仅在右边界向内 [endFrame - searchFrames, endFrame - 1] 寻波谷
            var bestEnd = endFrame;
            var minEndRms = frameRms[endFrame - 1];
            var endFloor = Math.Max(bestStart + 1, endFrame - searchFrames);
            for (var f = endFrame - 2; f >= endFloor; f--)
            {
                if (frameRms[f] < minEndRms)
                {
                    minEndRms = frameRms[f];
                    bestEnd = f + 1;
                }
            }

            var refinedStart = Math.Max(seg.Start, bestStart * frameSeconds);
            var refinedEnd = Math.Min(seg.End, bestEnd * frameSeconds);
            result.Add(refinedEnd > refinedStart + 0.1 ? new TimeInterval(refinedStart, refinedEnd) : seg);
        }

        return result;
    }

    /// <summary>
    /// 上下文语气预判（Context Anticipation）：
    /// 紧邻被剔除的聊天杂谈/大笑/喝水/撞击时：
    /// - 严格模式 / 强制严格边界：按 profile 规定的前/后语气预判时长收紧边界，避开准备发声吸气与话语拖尾；
    /// - 均衡 / 宽松模式：在 [0, Pre/Post] 预判窗口内向静音谷值动态搜寻，找到自然停顿即止，不盲目一刀切。
    /// </summary>
    private static List<TimeInterval> ApplyContextAnticipation(
        List<TimeInterval> intervals,
        SceneAnalysisResult analysis,
        SceneExportSelection selection,
        StrictnessProfile profile,
        ReadOnlySpan<float> frameRms,
        double frameSeconds,
        bool forceStrictMargin)
    {
        if (profile.PreAnticipationSeconds <= 0 && profile.PostAnticipationSeconds <= 0 && !forceStrictMargin)
            return intervals;

        var excludedDisruptions = analysis.Segments
            .Where(s => !selection.IsSegmentSelected(s)
                        && s.Category is SceneCategory.Chatting or SceneCategory.DrinkingBreak or SceneCategory.SuddenImpact or SceneCategory.LoudLaughter)
            .ToList();

        if (excludedDisruptions.Count == 0) return intervals;

        var preWindow = forceStrictMargin ? Math.Max(0.40, profile.PreAnticipationSeconds) : profile.PreAnticipationSeconds;
        var postWindow = forceStrictMargin ? Math.Max(0.40, profile.PostAnticipationSeconds) : profile.PostAnticipationSeconds;
        var hardPad = profile.Strictness == RecognitionStrictness.Strict || forceStrictMargin;

        var result = new List<TimeInterval>(intervals.Count);
        foreach (var seg in intervals)
        {
            var start = seg.Start;
            var end = seg.End;

            // 上文刚结束聊天/干扰：预判其拖尾与呼吸恢复（PostAnticipation 向保留段内部收紧左边界）
            var followsDisruption = excludedDisruptions.Any(e => Math.Abs(e.End - seg.Start) <= 0.35);
            if (followsDisruption && postWindow > 0)
            {
                start = ResolveAnticipationCut(start, Math.Min(end - 0.5, start + postWindow), fromRightEdge: false, hardPad, frameRms, frameSeconds);
            }

            // 下文即将开始聊天/干扰：预判说话前的准备吸气与语气转折（PreAnticipation 向保留段内部收紧右边界）
            var precedesDisruption = excludedDisruptions.Any(e => Math.Abs(e.Start - seg.End) <= 0.35);
            if (precedesDisruption && preWindow > 0)
            {
                end = ResolveAnticipationCut(Math.Max(start + 0.5, end - preWindow), end, fromRightEdge: true, hardPad, frameRms, frameSeconds);
            }

            if (end - start >= 0.5)
            {
                result.Add(new TimeInterval(start, end));
            }
        }

        return result;
    }

    private static double ResolveAnticipationCut(
        double lo,
        double hi,
        bool fromRightEdge,
        bool hardPad,
        ReadOnlySpan<float> frameRms,
        double frameSeconds)
    {
        if (hi <= lo) return fromRightEdge ? hi : lo;

        // 无帧电平信息时：严格模式按窗口全收紧，均衡/宽松模式按保守 25% 柔和收紧
        if (frameRms.IsEmpty || frameSeconds <= 0)
        {
            var amount = hardPad ? (hi - lo) : (hi - lo) * 0.25;
            return fromRightEdge ? hi - amount : lo + amount;
        }

        var fLo = Math.Clamp((int)Math.Round(lo / frameSeconds), 0, frameRms.Length - 1);
        var fHi = Math.Clamp((int)Math.Round(hi / frameSeconds), fLo, frameRms.Length - 1);

        // 严格模式从最远端（靠保留区内部）向切口搜寻最小能量谷；均衡/宽松模式从切口向内部搜寻最先出现的低能量停顿
        var bestFrame = hardPad ? (fromRightEdge ? fLo : fHi) : (fromRightEdge ? fHi : fLo);
        var minRms = frameRms[bestFrame];
        var step = bestFrame == fLo ? 1 : -1;
        for (var f = bestFrame + step; f >= fLo && f <= fHi; f += step)
        {
            if (frameRms[f] < minRms)
            {
                minRms = frameRms[f];
                bestFrame = f;
            }
        }

        return Math.Clamp(bestFrame * frameSeconds, lo, hi);
    }
}
