using System.Text.RegularExpressions;
using ASCliper.Core.Domain;

namespace ASCliper.Core.Models;

public sealed record WordTimestamp(
    string Word,
    double Start,
    double End,
    float Probability = 1.0f);

public sealed record SpeechSegment(
    string Text,
    double Start,
    double End,
    string Backend,
    string? Language,
    IReadOnlyList<WordTimestamp> Words,
    double AvgLogProb = 0d,
    double CompressionRatio = 1d,
    double NoSpeechProbability = 0d,
    int AlignmentTotalWords = 0,
    bool ReviewOnly = false,
    string? AlignmentIssue = null);

public sealed record SpeechScanResult(
    string Language,
    string ModelId,
    IReadOnlyList<SpeechSegment> Accepted,
    IReadOnlyList<SpeechSegment> Uncertain,
    IReadOnlyList<TimeInterval> SpokenIntervals,
    IReadOnlyList<TimeInterval> VadIntervals);

/// <summary>
/// ASR 幻觉过滤与 Qwen3-ForcedAligner 异常定位防护规则。
/// 1:1 复刻 ASMRCLIP recognition.py 中的核心质量校验逻辑。
/// </summary>
public static partial class SpeechQualityRules
{
    [GeneratedRegex(@"다음\s*영상|시청.*감사|영상.{0,25}감사|봐주.{0,15}감사|구독|자막|영상.*만나요|thanks?\s+for\s+watching|subscribe|ご視聴|字幕|感谢观看|謝謝觀看", RegexOptions.IgnoreCase)]
    private static partial Regex GenericOutroRegex();

    [GeneratedRegex(@"^[으음어아오우흐흠하헤히헉휴후응웅잉에엥크킁흫와예악윽앗헐야ㅎㅋ]+$|^(?:[aumoh]+|ah|uh|hmm|ha)+$|^(?:he|hi|ho){2,}$|^[啊嗯哦呃唔哈呵嘻嘿はあうんえお]+$", RegexOptions.IgnoreCase)]
    private static partial Regex NonLexicalRegex();

    [GeneratedRegex(@"[\W_]+")]
    private static partial Regex PunctuationRegex();

    public static string StripPunctuation(string text) => PunctuationRegex().Replace(text ?? string.Empty, string.Empty);

    public static bool IsQwenLexical(SpeechSegment segment)
    {
        var clean = StripPunctuation(segment.Text);
        return clean.Length > 0
               && !NonLexicalRegex().IsMatch(clean)
               && !GenericOutroRegex().IsMatch(segment.Text);
    }

    /// <summary>
    /// 检查 Qwen3-ForcedAligner 的词级时间戳是否存在塌缩、异常拉长或密度失真。
    /// 返回空字符串表示定位可靠；非空字符串为原因说明（仅记入待复听，不扩大删除）。
    /// </summary>
    public static string CheckQwenAlignmentIssue(SpeechSegment segment)
    {
        var words = segment.Words;
        if (words.Count == 0
            || !double.IsFinite(segment.Start)
            || !double.IsFinite(segment.End)
            || segment.End <= segment.Start)
        {
            return "话语时间定位无效";
        }

        var valid = words
            .Where(w => double.IsFinite(w.Start) && double.IsFinite(w.End) && w.End > w.Start)
            .ToList();

        var total = segment.AlignmentTotalWords > 0 ? segment.AlignmentTotalWords : words.Count;
        if (valid.Count < total * 0.6)
        {
            return "多数词的时间定位塌缩";
        }

        foreach (var word in valid)
        {
            var maxAllowed = Math.Max(6.0, StripPunctuation(word.Word).Length * 1.5);
            if (word.End - word.Start > maxAllowed)
            {
                return "单个短词被错误延长到多个秒段";
            }
        }

        var clean = StripPunctuation(segment.Text);
        var covered = IntervalMath.Merge(valid.Select(w => new TimeInterval(w.Start, w.End)))
            .Sum(i => i.Duration);

        if (segment.End - segment.Start < 0.18 || clean.Length / Math.Max(covered, 1e-6) > 30.0)
        {
            return "识别文字与定位时长不匹配";
        }

        return string.Empty;
    }

    public static bool IsPlausibleSpeech(SpeechSegment segment, IReadOnlyList<TimeInterval> vadIntervals, bool continuousPass = false)
    {
        if (string.Equals(segment.Backend, "qwen3-asr", StringComparison.OrdinalIgnoreCase))
        {
            return IsQwenLexical(segment) && string.IsNullOrEmpty(CheckQwenAlignmentIssue(segment));
        }

        var text = segment.Text.Trim();
        var clean = StripPunctuation(text);
        if (clean.Length == 0
            || NonLexicalRegex().IsMatch(clean)
            || segment.End <= segment.Start
            || segment.CompressionRatio > 2.5)
        {
            return false;
        }

        var words = segment.Words;
        var wordProb = words.Count == 0 ? 0d : words.Average(w => w.Probability);
        var overlap = IntervalMath.OverlapDuration(new TimeInterval(segment.Start, segment.End), vadIntervals);

        if (GenericOutroRegex().IsMatch(text) && (overlap < 0.5 || words.Count == 0 || words[0].Probability < 0.4f))
        {
            return false;
        }

        var lp = segment.AvgLogProb;
        if (continuousPass)
        {
            return (lp > -1.2 && wordProb > 0.35 && clean.Length >= 4)
                   || (lp > -0.8 && wordProb > 0.50)
                   || (overlap > 0.5 && lp > -1.65 && wordProb > 0.25);
        }

        return (lp > -1.65 && wordProb > 0.18) || (wordProb > 0.35 && lp > -1.85);
    }

    // 连续解码可能把同一句话重复铺满整窗。仅合并复核提示，保留整个可疑范围，不能据此删除原声。
    public static List<SpeechSegment> ConsolidateReviewRepetitions(IReadOnlyList<SpeechSegment> findings)
    {
        var result = new List<SpeechSegment>();
        for (var i = 0; i < findings.Count;)
        {
            var first = findings[i];
            var key = StripPunctuation(first.Text);
            var end = first.End;
            var j = i + 1;
            while (key.Length is > 0 and <= 12 && j < findings.Count
                && findings[j].Start >= first.Start && findings[j].Start <= end + .25
                && findings[j].Backend == first.Backend && StripPunctuation(findings[j].Text) == key)
            {
                end = Math.Max(end, findings[j].End);
                j++;
            }
            if (j - i >= 3)
                result.Add(first with { End = end, ReviewOnly = true,
                    AlignmentIssue = $"连续重复识别 {j - i} 次，可能为误识别，请复听" });
            else
                for (var k = i; k < j; k++) result.Add(findings[k]);
            i = j;
        }
        return result;
    }

    public static List<TimeInterval> BuildWordIntervals(IEnumerable<SpeechSegment> segments, double mergeGap = 0.65)
    {
        var ranges = new List<TimeInterval>();
        foreach (var s in segments)
        {
            var groups = new List<TimeInterval>();
            foreach (var w in s.Words)
            {
                if (w.End <= w.Start) continue;
                if (groups.Count > 0 && w.Start - groups[^1].End <= 0.9)
                {
                    groups[^1] = new TimeInterval(groups[^1].Start, Math.Max(groups[^1].End, w.End));
                }
                else
                {
                    groups.Add(new TimeInterval(w.Start, w.End));
                }
            }

            if (groups.Count > 0)
                ranges.AddRange(groups);
            else if (s.End > s.Start)
                ranges.Add(new TimeInterval(s.Start, s.End));
        }

        return IntervalMath.Merge(ranges, mergeGap);
    }
}
