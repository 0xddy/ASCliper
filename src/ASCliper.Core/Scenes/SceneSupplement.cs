using ASCliper.Core.Domain;

namespace ASCliper.Core.Scenes;

public sealed record SceneLabelUpdate(string Id, SceneCategory Category, float Score);

/// <summary>仅记录新增类别的判定，不覆盖旧时间轴或原有证据。</summary>
public sealed record SceneSupplement(string BaseSha256, int Revision, int Processed, bool Complete,
    List<SceneLabelUpdate> Updates)
{
    public const int CurrentRevision = 1;

    public static readonly SceneCategory[] Added =
        [SceneCategory.MouthSuction, SceneCategory.Swallowing, SceneCategory.PropVibration, SceneCategory.PropFriction];

    public static bool IsCandidate(SceneSegment s) => s.Duration >= .1
        && ((s.Group == SceneGroup.Asmr && s.Category != SceneCategory.Whispering && !Added.Contains(s.Category))
            || s.Category == SceneCategory.Uncertain);

    public static IEnumerable<TimeInterval> Windows(SceneSegment segment)
    {
        // 均分长动作，末尾不额外制造极短窗口；最终仍保留原片段的 ID 和边界。
        var count = (int)Math.Ceiling(segment.Duration / 6);
        for (int i = 0; i < count; i++)
            yield return new(segment.Start + segment.Duration * i / count,
                i + 1 == count ? segment.End : segment.Start + segment.Duration * (i + 1) / count);
    }

    public SceneAnalysisResult Apply(SceneAnalysisResult original)
    {
        if (!Complete) return original;
        var byId = Updates.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var segments = original.Segments.Select(s => byId.TryGetValue(s.Id, out var u)
            ? s with
            {
                Category = u.Category, Group = SceneGroup.Asmr,
                Confidence = Math.Clamp(u.Score + .30f, 0f, .98f),
                EvidenceSummary = $"CLAP 补充识别 {SceneCatalog.Get(u.Category).DisplayName} ({u.Score:0.00}) · 原分类 {SceneCatalog.Get(s.Category).DisplayName}"
            }
            : s).ToArray();
        return original with { Segments = segments, CatalogRevision = Revision };
    }
}
