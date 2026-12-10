using System.Text;
using System.Text.Json;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Scenes;
using ASCliper.Core.Serialization;

namespace ASCliper.Core.Export;

/// <summary>
/// 同步成片节目单生成器：直接依据选中场景与实际导出时间映射生成节目单，零重复 AI 推理。
/// 支持输出 TXT、CSV（UTF-8 BOM）与 JSON。
/// </summary>
public static class ProgramMenuGenerator
{
    public static List<ProgramMenuChapter> BuildFromMappings(
        SceneAnalysisResult analysis,
        SceneExportSelection selection,
        IReadOnlyList<ClipSegmentMapping> mappings,
        IReadOnlyList<TimeInterval>? reviewFlagIntervals = null)
    {
        var selectedSegments = selection.ResolveSelectedSegments(analysis);
        var flags = reviewFlagIntervals ?? [];
        var rawChapters = new List<ProgramMenuChapter>();

        foreach (var map in mappings.OrderBy(m => m.OutputStart))
        {
            foreach (var seg in selectedSegments)
            {
                if (seg.End <= map.AnalysisStart || seg.Start >= map.AnalysisEnd)
                    continue;

                var lo = Math.Max(seg.Start, map.AnalysisStart);
                var hi = Math.Min(seg.End, map.AnalysisEnd);
                if (hi <= lo) continue;

                var outStart = map.OutputStart + (lo - map.AnalysisStart);
                var outEnd = Math.Min(map.OutputEnd, map.OutputStart + (hi - map.AnalysisStart));
                var chapterSpan = new TimeInterval(outStart, outEnd);
                var hasOverlap = flags.Any(f => f.IsValid && f.Start < chapterSpan.End && f.End > chapterSpan.Start);

                var def = SceneCatalog.Get(seg.Category);
                rawChapters.Add(new ProgramMenuChapter(
                    StartSeconds: outStart,
                    EndSeconds: outEnd,
                    CategoryKey: seg.Category.ToString(),
                    DisplayLabel: def.DisplayName,
                    HasReviewOverlap: hasOverlap));
            }
        }

        if (rawChapters.Count == 0) return [];

        // 合并最终播放轴上连续同类场景
        var merged = new List<ProgramMenuChapter> { rawChapters[0] };
        for (var i = 1; i < rawChapters.Count; i++)
        {
            var cur = rawChapters[i];
            var prev = merged[^1];
            if (string.Equals(cur.CategoryKey, prev.CategoryKey, StringComparison.Ordinal)
                && cur.StartSeconds <= prev.EndSeconds + 0.5)
            {
                merged[^1] = prev with
                {
                    EndSeconds = Math.Max(prev.EndSeconds, cur.EndSeconds),
                    HasReviewOverlap = prev.HasReviewOverlap || cur.HasReviewOverlap
                };
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }

    public static string FormatAsText(IReadOnlyList<ProgramMenuChapter> chapters)
    {
        var sb = new StringBuilder();
        foreach (var ch in chapters)
        {
            var flag = ch.HasReviewOverlap ? "  [含待复听位置]" : string.Empty;
            sb.AppendLine($"{FormatTimestamp(ch.StartSeconds)} - {FormatTimestamp(ch.EndSeconds)}  {ch.DisplayLabel}{flag}");
        }

        return sb.ToString();
    }

    public static string FormatAsCsv(IReadOnlyList<ProgramMenuChapter> chapters)
    {
        var sb = new StringBuilder();
        sb.AppendLine("start_time,end_time,start_seconds,end_seconds,category,label,has_review_overlap");
        foreach (var ch in chapters)
        {
            var label = ch.DisplayLabel.Replace("\"", "\"\"");
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{FormatTimestamp(ch.StartSeconds)},{FormatTimestamp(ch.EndSeconds)},{ch.StartSeconds:0.00},{ch.EndSeconds:0.00},{ch.CategoryKey},\"{label}\",{(ch.HasReviewOverlap ? "true" : "false")}");
        }

        return sb.ToString();
    }

    public static string FormatAsJson(IReadOnlyList<ProgramMenuChapter> chapters) =>
        JsonSerializer.Serialize(chapters, ProgramMenuJsonContext.Pretty.IReadOnlyListProgramMenuChapter);

    public static async Task WriteSidecarFilesAsync(
        string outputDirectory,
        IReadOnlyList<ProgramMenuChapter> chapters,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "节目单.txt"), FormatAsText(chapters), utf8Bom, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "节目单.csv"), FormatAsCsv(chapters), utf8Bom, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "节目单.json"), FormatAsJson(chapters), utf8Bom, cancellationToken);
    }

    public static string FormatTimestamp(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }
}
