using System.Text.RegularExpressions;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;

namespace ASCliper.Core.Analysis;

/// <summary>
/// 独立声学事件规则引擎（1:1 对齐参考项目 exclusions.py，确保人声/气流/饮水/撞击/心跳/敲击边界可靠）。
/// </summary>
public static partial class AcousticEventRules
{
    // 口腔音与背景音乐可能同时获得很高的语义分。要求音乐明显强于近场动作，
    // 不能因为轻微的背景伴奏就把整段正常触发音删掉。
    public static bool IsMusicDominant(AcousticWindowRecord row)
    {
        var foreground = MathF.Max(MathF.Max(row.Mouth, row.Texture),
            MathF.Max(MathF.Max(row.Tapping, row.Heartbeat), MathF.Max(row.Whisper, row.BreathMoan)));
        return !row.Quiet && row.Music >= .30f && row.Music >= foreground + .12f;
    }

    [GeneratedRegex(@"^(?:ha|he|hi|ho|ah|哈|呵|嘻|嘿|하|허|히|호|흐|ㅎ|ㅋ)+$", RegexOptions.IgnoreCase)]
    private static partial Regex LaughSyllableRegex();

    [GeneratedRegex(@"(?:喝|喝点|喝口|喝一口|喝点儿)\s*水|(?:饮水|喝茶)|(?:물|차)(?:을|를)?\s*(?:좀\s*|한\s*(?:모금|잔)\s*)?(?:마시|마실|마셔)|(?:水|お茶)(?:を)?(?:ちょっと|少し|一口|\s)*飲(?:み|む|も|ん)|(?:drink|sip)(?:ing)?\s+(?:some\s+|a\s+little\s+)?water", RegexOptions.IgnoreCase)]
    private static partial Regex DrinkIntentRegex();

    public static string? ClassifyLaughKind(AcousticWindowRecord r)
    {
        if (r.SoftLaugh >= 0.22f && r.SoftLaugh > r.LoudLaugh * 1.5f)
            return "soft_laugh";
        if (r.LoudLaugh >= 0.30f || r.Laughter >= 0.50f)
            return "loud_laugh";
        return null;
    }

    public static bool IsStrongVoice(AcousticWindowRecord r)
    {
        if (r.RetainedWhisper && r.Voiced < 0.35f && r.Expressive < 0.25f)
            return false;

        var nonLexicalLaugh = ClassifyLaughKind(r) is not null;
        return r.Lexical >= 0.62f
               || r.Expressive >= 0.42f
               || (r.Speech >= 0.62f && !nonLexicalLaugh);
    }

    public static bool IsSupportedUtterance(SpeechSegment segment, AcousticWindowRecord record)
    {
        if (segment.CompressionRatio > 2.5 || segment.End <= segment.Start)
            return false;

        var clean = SpeechQualityRules.StripPunctuation(segment.Text).ToLowerInvariant();
        if (clean.Length == 0)
            return false;

        if (ClassifyLaughKind(record) is not null && LaughSyllableRegex().IsMatch(clean))
            return false;

        var prob = segment.Words.Count == 0 ? 0d : segment.Words.Average(w => w.Probability);
        return segment.AvgLogProb > -1.85
               && prob >= 0.25
               && (record.Speech >= 0.24f || record.Expressive >= 0.20f);
    }

    /// <summary>
    /// 检测连续有规律的心跳或道具敲击（拒绝单次偶发磕碰）。
    /// </summary>
    public static List<TimeInterval> DetectRhythmicEvents(IReadOnlyList<AcousticWindowRecord> records, bool isHeartbeat)
    {
        var sorted = records.OrderBy(r => r.Start).ToList();
        var runs = new List<List<AcousticWindowRecord>>();
        var run = new List<AcousticWindowRecord>();

        foreach (var r in sorted)
        {
            var supported = !r.Quiet && (isHeartbeat
                ? r.Heartbeat >= 0.20f
                : r.Tapping >= 0.25f && r.Impact < 0.35f && r.Tapping >= r.Mouth * 0.8f);

            if (run.Count > 0 && (!supported || r.Start > run[^1].End))
            {
                runs.Add(run);
                run = [];
            }

            if (supported) run.Add(r);
        }

        if (run.Count > 0) runs.Add(run);

        return IntervalMath.Merge(
            runs.Where(g => g.Count >= 2).Select(g => new TimeInterval(g[0].Start, g[^1].End)));
    }

    /// <summary>
    /// 检测重复气流释放 + 呼吸上下文（呼气/烟雾类动作，非普通短呼吸或口腔音）。
    /// </summary>
    public static List<TimeInterval> DetectAirflowEvents(IReadOnlyList<AcousticWindowRecord> records)
    {
        var sorted = records.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
        var seeds = new List<TimeInterval>();

        for (var index = 0; index < sorted.Count; index++)
        {
            var r = sorted[index];
            var loIdx = Math.Max(0, index - 6);
            var hiIdx = Math.Min(sorted.Count - 1, index + 6);

            var nearby = new List<AcousticWindowRecord>(hiIdx - loIdx + 1);
            for (var k = loIdx; k <= hiIdx; k++)
            {
                var p = sorted[k];
                if (p.Start <= r.End + 6.0 && p.End >= r.Start - 6.0)
                    nearby.Add(p);
            }

            var respiratory = nearby.Count == 0 ? 0f : nearby.Max(p => p.Breath);
            if (r.Airflow < 0.16f || respiratory < 0.09f || r.Airflow < r.Mouth * 1.7f)
                continue;

            if (r.Spray < 0.12f && r.Steam < 0.10f)
            {
                if (!(r.Hiss >= 0.18f && r.Sizzle >= 0.035f))
                    continue;
            }

            var recurring = nearby.Count(p => p.Airflow >= 0.10f) >= 2;
            if (!recurring)
                continue;

            var lo = r.Start;
            var hi = r.End;
            foreach (var dir in new[] { -1, 1 })
            {
                for (var dist = 1; dist < 7; dist++)
                {
                    var i = index + dir * dist;
                    if (i < 0 || i >= sorted.Count) break;
                    var p = sorted[i];
                    if (p.Start > hi + 2.0 || p.End < lo - 2.0) break;

                    if (p.Texture >= 0.10f && p.Texture > MathF.Max(p.Breath, p.Airflow) * 1.5f)
                        break;
                    if (p.Breath < 0.055f || p.Breath < p.Texture * 1.5f)
                        break;

                    lo = Math.Min(lo, p.Start);
                    hi = Math.Max(hi, p.End);
                }
            }

            seeds.Add(new TimeInterval(lo, hi));
        }

        return IntervalMath.Merge(seeds, maxGap: 2.0);
    }

    /// <summary>
    /// 基于 AST 容器/液体标签或明确饮水话语初筛饮水事件。
    /// </summary>
    public static List<TimeInterval> DetectAcousticDrinkingEvents(
        IReadOnlyList<AcousticWindowRecord> records,
        IReadOnlyList<SpeechSegment> acceptedSpeech)
    {
        var sorted = records.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
        var intentions = acceptedSpeech
            .Where(s => DrinkIntentRegex().IsMatch(s.Text))
            .Select(s => s.End)
            .ToList();

        var events = new List<TimeInterval>();
        for (var index = 0; index < sorted.Count; index++)
        {
            var r = sorted[index];
            var loIdx = Math.Max(0, index - 6);
            var hiIdx = Math.Min(sorted.Count - 1, index + 6);

            var container = 0f;
            var oral = 0f;
            for (var k = loIdx; k <= hiIdx; k++)
            {
                var p = sorted[k];
                if (p.Start <= r.End + 6.0 && p.End >= r.Start - 6.0)
                {
                    if (p.Container > container) container = p.Container;
                    var o = MathF.Max(p.Gargle, p.Mouth);
                    if (o > oral) oral = o;
                }
            }

            var announced = intentions.Any(t => r.Start - t is >= -2.0 and <= 25.0);
            var confirmed = container >= 0.13f && ((r.Liquid >= 0.15f && oral >= 0.10f) || r.Gargle >= 0.16f);
            if (confirmed || (announced && MathF.Max(r.Liquid, r.Gargle) >= 0.075f))
            {
                events.Add(new TimeInterval(r.Start, r.End));
            }
        }

        return IntervalMath.Merge(events, maxGap: 2.0);
    }

    /// <summary>
    /// 沿相邻停顿与休息活动向外延伸事件边界，遇到稳定 ASMR 纹理时立即停止。
    /// </summary>
    public static List<TimeInterval> ExtendBreakEvents(
        IReadOnlyList<TimeInterval> events,
        IReadOnlyList<AcousticWindowRecord> records)
    {
        var result = new List<TimeInterval>();
        foreach (var ev in events)
        {
            var lo = ev.Start;
            var hi = ev.End;

            foreach (var leftSide in new[] { true, false })
            {
                var nearby = leftSide
                    ? records.Where(r => r.End >= ev.Start - 24.0 && r.End <= ev.Start + 2.0).OrderByDescending(r => r.Start)
                    : records.Where(r => r.Start >= ev.End - 2.0 && r.Start <= ev.End + 24.0).OrderBy(r => r.Start);

                foreach (var r in nearby)
                {
                    if (r.Start > hi + 2.0 || r.End < lo - 2.0) break;
                    var competing = new[] { r.Breath, r.Airflow, r.Liquid, r.Gargle, r.Expressive, r.Laughter, r.SoftLaugh, r.LoudLaugh }.Max();
                    if (r.Texture >= 0.12f && r.Texture > competing * 1.5f) break;
                    if (!r.Quiet && competing < 0.055f && r.Container < 0.10f) break;

                    lo = Math.Min(lo, r.Start);
                    hi = Math.Max(hi, r.End);
                }
            }

            result.Add(new TimeInterval(lo, hi));
        }

        return IntervalMath.Merge(result);
    }

    /// <summary>
    /// 检测物品掉落/突兀撞击：必须同时满足 AST 撞击分数与孤立短促波形能量突变，不误伤有规律敲击。
    /// </summary>
    public static List<TimeInterval> DetectImpactEvents(
        IReadOnlyList<AcousticWindowRecord> records,
        ReadOnlySpan<float> pcm16k,
        int sampleRate = 16000)
    {
        var totalSeconds = pcm16k.Length / (double)sampleRate;
        var events = new List<TimeInterval>();
        var step = (int)Math.Round(0.05 * sampleRate);

        foreach (var r in records)
        {
            if (r.Impact < 0.25f) continue;

            var a = Math.Max(0.0, r.Start - 3.0);
            var b = Math.Min(totalSeconds, r.End + 3.0);
            var s0 = Math.Clamp((int)Math.Round(a * sampleRate), 0, pcm16k.Length);
            var s1 = Math.Clamp((int)Math.Round(b * sampleRate), s0, pcm16k.Length);
            var count = (s1 - s0) / step;
            if (count < 10) continue;

            var rms = new float[count];
            var peaks = new float[count];
            for (var i = 0; i < count; i++)
            {
                var block = pcm16k.Slice(s0 + i * step, step);
                var sumSq = 0d;
                var maxAbs = 0f;
                for (var j = 0; j < step; j++)
                {
                    var v = block[j];
                    sumSq += v * v;
                    var abs = MathF.Abs(v);
                    if (abs > maxAbs) maxAbs = abs;
                }

                rms[i] = (float)Math.Sqrt(sumSq / step);
                peaks[i] = maxAbs;
            }

            var sortedRms = (float[])rms.Clone();
            Array.Sort(sortedRms);
            var q65 = sortedRms[Math.Clamp((int)Math.Floor(0.65 * (sortedRms.Length - 1)), 0, sortedRms.Length - 1)];
            var baseline = MathF.Max(q65, 0.0004f);

            var spans = new List<(int Lo, int Hi)>();
            var runStart = -1;
            for (var i = 0; i < count; i++)
            {
                var burst = rms[i] > baseline * 4.0f;
                if (burst)
                {
                    if (runStart < 0) runStart = i;
                }
                else if (runStart >= 0)
                {
                    spans.Add((runStart, i));
                    runStart = -1;
                }
            }

            if (runStart >= 0) spans.Add((runStart, count));
            if (spans.Count > 3) continue; // 超过 3 次连续节拍属于有意敲击而非偶发掉落

            foreach (var (lo, hi) in spans)
            {
                var start = a + lo * 0.05;
                var end = a + hi * 0.05;
                if (end <= r.Start || start >= r.End || (hi - lo) * 0.05 > 0.65) continue;

                var maxPeak = 0f;
                for (var idx = lo; idx < hi; idx++)
                {
                    if (peaks[idx] > maxPeak) maxPeak = peaks[idx];
                }

                if (maxPeak < 0.035f) continue;
                events.Add(new TimeInterval(Math.Max(0.0, start - 0.4), Math.Min(totalSeconds, end + 0.8)));
            }
        }

        return IntervalMath.Merge(events, maxGap: 0.4);
    }
}
