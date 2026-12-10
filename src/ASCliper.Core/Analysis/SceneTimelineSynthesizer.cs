using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Scenes;

namespace ASCliper.Core.Analysis;

/// <summary>
/// 单个时间窗口的 CLAP 细粒度场景相似度快照（涵盖棉签掏耳、舔耳、低语、娇喘、心跳、聊天杂谈等）。
/// </summary>
public sealed record SceneWindowEvidence(
    double Start,
    double End,
    AcousticWindowRecord Acoustic,
    IReadOnlyDictionary<SceneCategory, float> CategoryScores);

public sealed record SceneSynthesisInput(
    string MediaFingerprint,
    string InputPath,
    double TotalDurationSeconds,
    string DetectedLanguage,
    SpeechScanResult Speech,
    IReadOnlyList<SceneWindowEvidence> Windows,
    IReadOnlyList<TimeInterval> ConfirmedWhispers,
    IReadOnlyList<TimeInterval> ConfirmedDrinking,
    IReadOnlyList<TimeInterval> ConfirmedMusic,
    IReadOnlyList<TimeInterval> ConfirmedAirflow,
    IReadOnlyList<TimeInterval> ConfirmedImpacts,
    IReadOnlyList<TimeInterval> ConfirmedTransitionResidues,
    IReadOnlyList<TimeInterval> QuietIntervals,
    double MinSceneDurationSeconds = 1.5,
    StrictnessProfile? StrictnessProfile = null);

/// <summary>
/// 阶段 A 核心多模态场景时间轴融合引擎：
/// 将 ASR 话语、AST 声学分类、CLAP 细粒度场景语义与静音/中断证据融合为不重叠、带标签和文本摘要的 SceneAnalysisResult。
/// 支持宽松 / 均衡 / 严格三级识别门槛与密集聊天密度合并。
/// </summary>
public static class SceneTimelineSynthesizer
{
    private static readonly SceneCategory[] AsmrCandidateCategories = SceneCatalog.All
        .Where(d => d.Group == SceneGroup.Asmr && d.Category is not (SceneCategory.Whispering or SceneCategory.MixedAsmr))
        .Select(d => d.Category)
        .ToArray();

    private static readonly SceneCategory[] SemanticNonAsmrCategories =
    [
        SceneCategory.CoughSneeze,
        SceneCategory.AlertNotification,
        SceneCategory.ChairMicHandling,
        SceneCategory.KeyboardMouse,
        SceneCategory.SingingHumming
    ];

    public static SceneAnalysisResult Synthesize(SceneSynthesisInput input)
    {
        if (input.TotalDurationSeconds <= 0)
        {
            return new SceneAnalysisResult(input.MediaFingerprint, input.InputPath, 0, input.DetectedLanguage, []);
        }

        var profile = input.StrictnessProfile ?? new ClipSettings().ResolveStrictnessProfile();

        // 1. 收集所有事件边界点，构建基础原子切分网格（确保任意两个输出片段严密不重叠）
        var confirmedWhispers = IntervalMath.Merge(input.ConfirmedWhispers);
        var speechSpoken = IntervalMath.Subtract(input.Speech.SpokenIntervals, confirmedWhispers);
        var acousticVoice = IntervalMath.Subtract(
            IntervalMath.Merge(input.Windows.Where(w => AcousticEventRules.IsStrongVoice(w.Acoustic)).Select(w => new TimeInterval(w.Start, w.End)), 0.5),
            confirmedWhispers);
        var chattingIntervals = IntervalMath.Merge(speechSpoken.Concat(acousticVoice), 0.5);

        // 严格模式：检查实际话语时长与密度后合并密集聊天，避免零散短音误吞长段 ASMR
        if (profile.MergeDenseChat && profile.DenseChatMergeGapSeconds > 0 && chattingIntervals.Count >= 2)
        {
            chattingIntervals = MergeDenseChattingWithDensityGuard(chattingIntervals, profile.DenseChatMergeGapSeconds);
        }

        var loudLaughIntervals = IntervalMath.Merge(
            input.Windows.Where(w => AcousticEventRules.ClassifyLaughKind(w.Acoustic) == "loud_laugh")
                .Select(w => new TimeInterval(w.Start, w.End)), 0.5);

        var longQuietIntervals = input.QuietIntervals
            .Where(q => q.Duration >= Math.Max(input.MinSceneDurationSeconds, 1.5))
            .Concat(input.ConfirmedTransitionResidues)
            .ToList();
        var mergedSilence = IntervalMath.Merge(longQuietIntervals);
        var music = IntervalMath.Merge(input.ConfirmedMusic);
        var drinking = IntervalMath.Merge(input.ConfirmedDrinking);
        var airflow = IntervalMath.Merge(input.ConfirmedAirflow);
        var impacts = IntervalMath.Merge(input.ConfirmedImpacts);

        var boundaries = new SortedSet<double> { 0.0, input.TotalDurationSeconds };
        void AddBounds(IEnumerable<TimeInterval> items)
        {
            foreach (var it in items)
            {
                if (!it.IsValid) continue;
                boundaries.Add(Math.Clamp(it.Start, 0.0, input.TotalDurationSeconds));
                boundaries.Add(Math.Clamp(it.End, 0.0, input.TotalDurationSeconds));
            }
        }

        AddBounds(confirmedWhispers);
        AddBounds(chattingIntervals);
        AddBounds(input.ConfirmedMusic);
        AddBounds(input.ConfirmedDrinking);
        AddBounds(input.ConfirmedAirflow);
        AddBounds(input.ConfirmedImpacts);
        AddBounds(loudLaughIntervals);
        AddBounds(mergedSilence);
        foreach (var w in input.Windows)
        {
            boundaries.Add(Math.Clamp(w.Start, 0.0, input.TotalDurationSeconds));
            boundaries.Add(Math.Clamp(w.End, 0.0, input.TotalDurationSeconds));
        }

        var ticks = boundaries.ToList();
        var rawCells = new List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)>();

        for (var i = 0; i < ticks.Count - 1; i++)
        {
            var a = ticks[i];
            var b = ticks[i + 1];

            var cell = new TimeInterval(a, b);
            var (cat, conf, evidence) = ClassifyCell(
                cell,
                confirmedWhispers,
                chattingIntervals,
                music,
                drinking,
                airflow,
                impacts,
                loudLaughIntervals,
                mergedSilence,
                input.Windows,
                profile);

            var snippet = cat is SceneCategory.Chatting or SceneCategory.Whispering
                ? ExtractTranscriptSnippet(cell, input.Speech.Accepted)
                : null;

            rawCells.Add((a, b, cat, conf, snippet, evidence));
        }

        // 2. 合并相邻同类原子段，并对极短噪声毛刺做平滑吸收（保护强非 ASMR 场景不被吞并）
        var merged = MergeAdjacentCells(rawCells);
        var smoothed = AbsorbTinyGlitches(merged, input.MinSceneDurationSeconds);

        var segments = new List<SceneSegment>(smoothed.Count);
        for (var i = 0; i < smoothed.Count; i++)
        {
            var c = smoothed[i];
            var def = SceneCatalog.Get(c.Category);
            segments.Add(new SceneSegment(
                Id: $"seg-{i + 1:D4}",
                Start: c.Start,
                End: c.End,
                Category: c.Category,
                Group: def.Group,
                Confidence: Math.Clamp(c.Confidence, 0f, 1f),
                TranscriptSnippet: c.Transcript,
                EvidenceSummary: c.Evidence));
        }

        return new SceneAnalysisResult(
            MediaFingerprint: input.MediaFingerprint,
            InputPath: input.InputPath,
            TotalDurationSeconds: input.TotalDurationSeconds,
            DetectedLanguage: input.DetectedLanguage,
            Segments: segments);
    }

    private static (SceneCategory Category, float Confidence, string Evidence) ClassifyCell(
        TimeInterval cell,
        IReadOnlyList<TimeInterval> confirmedWhispers,
        IReadOnlyList<TimeInterval> chatting,
        IReadOnlyList<TimeInterval> music,
        IReadOnlyList<TimeInterval> drinking,
        IReadOnlyList<TimeInterval> airflow,
        IReadOnlyList<TimeInterval> impacts,
        IReadOnlyList<TimeInterval> loudLaugh,
        IReadOnlyList<TimeInterval> silence,
        IReadOnlyList<SceneWindowEvidence> windows,
        StrictnessProfile profile)
    {
        bool MostlyCoveredBy(IReadOnlyList<TimeInterval> spans, double ratio = 0.5) =>
            IntervalMath.OverlapWithMerged(cell, spans) >= cell.Duration * ratio;

        // 优先级 1：确认的耳语/低语（明确独立于普通聊天杂谈）
        if (MostlyCoveredBy(confirmedWhispers))
            return (SceneCategory.Whispering, 0.90f, "AST + CLAP 联合确认耳语/低语");

        // 优先级 2：明确的非 ASMR 干扰/杂谈/休息事件
        if (MostlyCoveredBy(chatting))
            return (SceneCategory.Chatting, 0.92f, "ASR 词级语音定位 / 强人声");
        if (MostlyCoveredBy(music))
            return (SceneCategory.BackgroundMusic, 0.88f, "AST 背景音乐特征");
        if (MostlyCoveredBy(drinking))
            return (SceneCategory.DrinkingBreak, 0.87f, "饮水与吞咽/瓶盖联合确认");
        if (MostlyCoveredBy(impacts, 0.4))
            return (SceneCategory.SuddenImpact, 0.85f, "AST 撞击 + 孤立能量突变");
        if (MostlyCoveredBy(loudLaugh))
            return (SceneCategory.LoudLaughter, 0.86f, "AST 大笑/高情绪发声");
        if (MostlyCoveredBy(airflow))
            return (SceneCategory.VapingAirflow, 0.84f, "AST 连续气流与呼吸循环");
        if (MostlyCoveredBy(silence, 0.75))
            return (SceneCategory.SilenceOrNoise, 0.90f, "连续低电平静音 / 过渡背景残留");

        // 优先级 3：聚合覆盖本时间格的 CLAP + AST 细分 ASMR 场景分数
        var overlapping = windows.Where(w => w.Start < cell.End && w.End > cell.Start).ToList();
        if (overlapping.Count == 0)
            return (SceneCategory.Uncertain, 0.30f, "缺少声音语义覆盖窗口");

        // 中等音乐分需要两种模型在同一窗口内提供支持；相邻窗口多数同意才归类。
        var musicVotes = overlapping.Count(w => AcousticEventRules.IsMusicDominant(w.Acoustic)
            && w.CategoryScores.GetValueOrDefault(SceneCategory.BackgroundMusic) >= .30f);
        if (musicVotes * 2 > overlapping.Count)
            return (SceneCategory.BackgroundMusic, .82f, "AST 与 CLAP 均检测到以音乐为主的声音");

        var avgScores = new Dictionary<SceneCategory, float>();
        foreach (var cat in AsmrCandidateCategories)
        {
            var vals = overlapping
                .Select(w => w.CategoryScores.GetValueOrDefault(cat, 0f))
                .ToList();
            avgScores[cat] = vals.Count > 0 ? vals.Average() : 0f;
        }

        // 用 AST 轻笑/心跳/敲击/娇喘喘息声学先验适度加权，防止纯语义漂移
        var avgSoftLaugh = overlapping.Average(w => w.Acoustic.SoftLaugh);
        var avgHeartbeat = overlapping.Average(w => w.Acoustic.Heartbeat);
        var avgTapping = overlapping.Average(w => w.Acoustic.Tapping);
        var avgBreathMoan = overlapping.Average(w => w.Acoustic.BreathMoan);
        var avgTexture = overlapping.Average(w => w.Acoustic.Texture);
        var avgAmbientNoise = overlapping.Average(w => w.Acoustic.AmbientNoise);
        var maxHardExpressive = overlapping.Max(w => w.Acoustic.Expressive);

        if (avgSoftLaugh >= 0.25f) avgScores[SceneCategory.SoftLaughter] = MathF.Max(avgScores[SceneCategory.SoftLaughter], avgSoftLaugh);
        if (avgHeartbeat >= 0.25f) avgScores[SceneCategory.Heartbeat] = MathF.Max(avgScores[SceneCategory.Heartbeat], avgHeartbeat * 0.9f);
        if (avgTapping >= 0.28f) avgScores[SceneCategory.Tapping] = MathF.Max(avgScores[SceneCategory.Tapping], avgTapping * 0.85f);
        if (avgBreathMoan >= 0.22f && maxHardExpressive < 0.30f)
        {
            avgScores[SceneCategory.BreathMoan] = MathF.Max(avgScores[SceneCategory.BreathMoan], avgBreathMoan * 0.88f);
        }

        var ranked = avgScores.OrderByDescending(kv => kv.Value).ToList();
        var best = ranked[0];
        var second = ranked.Count > 1 ? ranked[1] : default;

        // 评估 CLAP 直播与环境干扰类非 ASMR 场景（咳嗽/礼物音效/挪椅调麦/键鼠/唱歌）
        var bestSemanticNonAsmr = (Category: SceneCategory.Uncertain, Score: 0f);
        foreach (var nonAsmrCat in SemanticNonAsmrCategories)
        {
            var avg = overlapping.Average(w => w.CategoryScores.GetValueOrDefault(nonAsmrCat, 0f));
            if (avg > bestSemanticNonAsmr.Score)
            {
                bestSemanticNonAsmr = (nonAsmrCat, avg);
            }
        }

        if (bestSemanticNonAsmr.Score >= 0.28f && bestSemanticNonAsmr.Score >= best.Value + 0.04f)
        {
            return (
                bestSemanticNonAsmr.Category,
                MathF.Min(0.95f, bestSemanticNonAsmr.Score + 0.28f),
                $"CLAP 识别非 ASMR 场景：{SceneCatalog.Get(bestSemanticNonAsmr.Category).DisplayName} ({bestSemanticNonAsmr.Score:0.00})");
        }

        // 评估电脑风扇 / 空调稳态背景噪声：加触发音优先保护，避免空调垫底时误剪清晰近场 ASMR 触发音
        var avgFanClap = overlapping.Average(w => w.CategoryScores.GetValueOrDefault(SceneCategory.FanAmbientNoise, 0f));
        var combinedFanNoise = MathF.Max(avgFanClap, avgAmbientNoise * 0.85f);
        if (best.Key == SceneCategory.PropVibration && avgAmbientNoise >= .25f && avgFanClap >= best.Value - .03f)
            return (SceneCategory.FanAmbientNoise, MathF.Min(.94f, combinedFanNoise + .28f),
                "稳态底噪与道具振动相似，风扇或空调声证据更充分");
        var strongForegroundAsmr = best.Value >= 0.36f || (best.Value >= profile.AsmrMinScore && avgTexture >= 0.14f);
        if (combinedFanNoise >= 0.30f
            && combinedFanNoise >= best.Value + 0.06f
            && (!strongForegroundAsmr || combinedFanNoise >= best.Value + 0.14f))
        {
            return (
                SceneCategory.FanAmbientNoise,
                MathF.Min(0.94f, combinedFanNoise + 0.28f),
                $"AST + CLAP 识别风扇/空调背景噪声 ({combinedFanNoise:0.00})");
        }

        var competingNonAsmr = MathF.Max(
            MathF.Max(bestSemanticNonAsmr.Score, avgFanClap),
            overlapping.Max(w =>
                MathF.Max(
                    w.CategoryScores.GetValueOrDefault(SceneCategory.Chatting, 0f),
                    MathF.Max(
                        w.CategoryScores.GetValueOrDefault(SceneCategory.SilenceOrNoise, 0f),
                        w.CategoryScores.GetValueOrDefault(SceneCategory.DrinkingBreak, 0f)))));

        var hasRepeatedWindowSupport = !profile.RequireMultiWindowAsmr
                                       || overlapping.Count(w => w.CategoryScores.GetValueOrDefault(best.Key, 0f) >= profile.AsmrMinScore) >= 2
                                       || cell.Duration >= 4.0;

        var positive = best.Value >= profile.AsmrMinScore
                       && hasRepeatedWindowSupport
                       && (best.Value >= competingNonAsmr + profile.AsmrMarginOverRival
                           || (profile.Strictness != RecognitionStrictness.Strict && avgTexture >= 0.08f));

        if (!positive)
        {
            var allQuiet = overlapping.All(w => w.Acoustic.Quiet);
            if (allQuiet)
            {
                return (SceneCategory.SilenceOrNoise, 0.80f, "窗口能量低于静音阈值");
            }

            if (combinedFanNoise >= 0.24f || avgAmbientNoise >= 0.22f)
            {
                return (
                    SceneCategory.FanAmbientNoise,
                    MathF.Min(0.90f, MathF.Max(combinedFanNoise, avgAmbientNoise) + 0.28f),
                    $"AST + CLAP 识别持续风扇/空调底噪 ({MathF.Max(combinedFanNoise, avgAmbientNoise):0.00})");
            }

            return (SceneCategory.Uncertain, MathF.Max(0.25f, best.Value), "ASMR 正向证据不足或存在竞争声音");
        }

        if (second.Value >= 0.22f && best.Value - second.Value < 0.020f)
        {
            return (
                SceneCategory.MixedAsmr,
                MathF.Min(0.95f, best.Value + 0.25f),
                $"混合 ASMR（{SceneCatalog.Get(best.Key).DisplayName} + {SceneCatalog.Get(second.Key).DisplayName}）");
        }

        return (
            best.Key,
            MathF.Min(0.98f, best.Value + 0.30f),
            $"CLAP + AST 确认 {SceneCatalog.Get(best.Key).DisplayName} ({best.Value:0.00})");
    }

    private static string? ExtractTranscriptSnippet(TimeInterval cell, IReadOnlyList<SpeechSegment> accepted)
    {
        var texts = accepted
            .Where(s => s.Start < cell.End && s.End > cell.Start && !string.IsNullOrWhiteSpace(s.Text))
            .OrderBy(s => s.Start)
            .Select(s => s.Text.Trim())
            .ToList();

        if (texts.Count == 0) return null;
        var joined = string.Join(" ", texts);
        return joined.Length > 60 ? joined[..57] + "…" : joined;
    }

    private static List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)> MergeAdjacentCells(
        List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)> cells)
    {
        if (cells.Count == 0) return [];
        var merged = new List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)> { cells[0] };

        for (var i = 1; i < cells.Count; i++)
        {
            var cur = cells[i];
            var prev = merged[^1];
            if (cur.Category == prev.Category && cur.Start <= prev.End + 0.08)
            {
                var prevDur = Math.Max(0.01, prev.End - prev.Start);
                var curDur = Math.Max(0.01, cur.End - cur.Start);
                var avgConf = (float)((prev.Confidence * prevDur + cur.Confidence * curDur) / (prevDur + curDur));
                var combinedText = CombineSnippets(prev.Transcript, cur.Transcript);
                merged[^1] = (prev.Start, cur.End, prev.Category, avgConf, combinedText, prev.Evidence ?? cur.Evidence);
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }

    private static List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)> AbsorbTinyGlitches(
        List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)> cells,
        double minDuration)
    {
        if (cells.Count < 3 || minDuration <= 0) return cells;
        var result = new List<(double Start, double End, SceneCategory Category, float Confidence, string? Transcript, string? Evidence)>(cells);

        var changed = true;
        while (changed && result.Count >= 3)
        {
            changed = false;
            for (var i = 1; i < result.Count - 1; i++)
            {
                var mid = result[i];
                var dur = mid.End - mid.Start;
                // 绝不吞并聊天杂谈、突兀撞击、提示音、咳嗽或背景音乐等强非 ASMR 事件
                if (mid.Category is SceneCategory.Chatting
                    or SceneCategory.SuddenImpact
                    or SceneCategory.BackgroundMusic
                    or SceneCategory.DrinkingBreak
                    or SceneCategory.AlertNotification
                    or SceneCategory.CoughSneeze)
                    continue;

                if (dur < minDuration && result[i - 1].Category == result[i + 1].Category)
                {
                    var left = result[i - 1];
                    var right = result[i + 1];
                    result[i - 1] = (left.Start, right.End, left.Category, MathF.Max(left.Confidence, right.Confidence),
                        CombineSnippets(left.Transcript, right.Transcript), left.Evidence);
                    result.RemoveRange(i, 2);
                    changed = true;
                    break;
                }
            }
        }

        return result;
    }

    private static string? CombineSnippets(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b;
        if (string.IsNullOrWhiteSpace(b) || string.Equals(a, b, StringComparison.Ordinal)) return a;
        var combined = $"{a} {b}";
        return combined.Length > 60 ? combined[..57] + "…" : combined;
    }

    /// <summary>
    /// 严格模式密集聊天合并（带实际话语密度保护，避免几次零散短音连带吞掉中间的长段 ASMR）。
    /// </summary>
    private static List<TimeInterval> MergeDenseChattingWithDensityGuard(IReadOnlyList<TimeInterval> chatting, double maxGap)
    {
        var sorted = chatting.OrderBy(c => c.Start).ToList();
        var groups = new List<List<TimeInterval>> { new() { sorted[0] } };

        for (var i = 1; i < sorted.Count; i++)
        {
            var cur = sorted[i];
            var last = groups[^1][^1];
            if (cur.Start - last.End <= maxGap)
            {
                groups[^1].Add(cur);
            }
            else
            {
                groups.Add([cur]);
            }
        }

        var result = new List<TimeInterval>();
        foreach (var group in groups)
        {
            if (group.Count == 1)
            {
                result.Add(group[0]);
                continue;
            }

            var span = group[^1].End - group[0].Start;
            var speechSum = group.Sum(x => x.Duration);
            var density = speechSum / Math.Max(span, 1e-6);

            // 只有话语总占比 >= 20% 或间隔极短 (< 6s) 时才作为连续密集聊天合并
            if (density >= 0.20 || span <= 12.0)
            {
                result.Add(new TimeInterval(group[0].Start, group[^1].End));
            }
            else
            {
                result.AddRange(IntervalMath.Merge(group, maxGap: 6.0));
            }
        }

        return IntervalMath.Merge(result);
    }
}
