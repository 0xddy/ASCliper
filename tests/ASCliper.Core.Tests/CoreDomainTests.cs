using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Planning;
using ASCliper.Core.Scenes;
using Xunit;

namespace ASCliper.Core.Tests;

public sealed class CoreDomainTests
{
    [Fact]
    public void ShortLabelsCannotBecomeAnExportByJoiningTogether_AndContinuousActionsStayIntact()
    {
        var analysis = new SceneAnalysisResult("fp", "sample", 20, "zh",
        [
            new("a", 0, 2, SceneCategory.Tapping, SceneGroup.Asmr, 1),
            new("b", 2, 4, SceneCategory.EarCleaning, SceneGroup.Asmr, 1),
            new("c", 4, 6, SceneCategory.Tapping, SceneGroup.Asmr, 1),
            new("head", 7.8, 8, SceneCategory.EarCleaning, SceneGroup.Asmr, 1),
            new("d", 8, 12, SceneCategory.Tapping, SceneGroup.Asmr, 1),
            new("e", 12, 12.1, SceneCategory.EarCleaning, SceneGroup.Asmr, 1),
            new("f", 12.1, 16, SceneCategory.Tapping, SceneGroup.Asmr, 1),
            new("tail", 16, 16.6, SceneCategory.EarCleaning, SceneGroup.Asmr, 1),
            new("g", 17, 17.5, SceneCategory.Tapping, SceneGroup.Asmr, 1)
        ]);
        ExportPlanResult Plan(ClipSettings s) =>
            SceneBoundaryPlanner.BuildExportPlan(analysis, analysis.CreateDefaultSelection(), s, []);
        var filtered = Plan(new());
        Assert.Equal(new TimeInterval(8, 16), Assert.Single(filtered.KeepIntervals));
        Assert.Equal(6, filtered.DroppedShortClips);
        Assert.Equal(8, filtered.TotalOutputDurationSeconds);
        Assert.Equal(3, Plan(new() { MinExportClipSeconds = 0 }).KeepIntervals.Count);
        Assert.Equal(3, Plan(new() { BoundaryMode = BoundaryRefinementMode.Exact }).KeepIntervals.Count);
        Assert.NotEmpty(new ClipSettings { MinExportClipSeconds = -1 }.Validate());
    }

    [Fact]
    public void SilenceCompressionCannotLeaveAShortFragmentOrShiftChapterTimes()
    {
        var analysis = new SceneAnalysisResult("fp", "sample", 12, "zh",
            [new("a", 0, 12, SceneCategory.Tapping, SceneGroup.Asmr, 1)]);
        var plan = SceneBoundaryPlanner.BuildExportPlan(analysis, analysis.CreateDefaultSelection(), new(), [new(1, 6)]);
        var remaining = Assert.Single(plan.Mappings);
        Assert.Equal(1, plan.DroppedShortClips);
        Assert.InRange(remaining.SourceStart, 5, 6);
        Assert.Equal(0, remaining.OutputStart);
        Assert.Equal(12 - remaining.SourceStart, remaining.OutputEnd, 6);
    }

    [Fact]
    public void JoinDurationTracksWhichSideIsLouder()
    {
        var levels = Enumerable.Repeat(.01f, 50).Concat(Enumerable.Repeat(.2f, 100)).ToArray();
        var cuts = new ExportCutPolicy(new(), levels, .02);
        Assert.Equal((.018, .3), cuts.Join(new(0, 1), new(1, 2), .3));
        Assert.Equal((.3, .018), cuts.Join(new(1, 2), new(0, 1), .3));
        Assert.Equal((.018, .018), cuts.Join(new(1, 2), new(2, 3), .3));
    }

    [Fact]
    public void IntervalMath_MergeComplementSubtract_ProducesExpectedSegments()
    {
        var merged = IntervalMath.Merge([
            new TimeInterval(10, 15),
            new TimeInterval(2, 5),
            new TimeInterval(5.4, 8)
        ], maxGap: 0.5);

        Assert.Equal(2, merged.Count);
        Assert.Equal(new TimeInterval(2, 8), merged[0]);
        Assert.Equal(new TimeInterval(10, 15), merged[1]);

        var comp = IntervalMath.Complement(merged, totalDuration: 20);
        Assert.Equal([new TimeInterval(0, 2), new TimeInterval(8, 10), new TimeInterval(15, 20)], comp);

        var sub = IntervalMath.Subtract([new TimeInterval(0, 20)], [new TimeInterval(3, 6), new TimeInterval(12, 18)]);
        Assert.Equal([new TimeInterval(0, 3), new TimeInterval(6, 12), new TimeInterval(18, 20)], sub);
    }

    [Fact]
    public void SceneSelection_SupportsCategoryMultiSelectAndPerSegmentOverrides()
    {
        var analysis = new SceneAnalysisResult(
            MediaFingerprint: "fp-demo",
            InputPath: "demo.m4a",
            TotalDurationSeconds: 120,
            DetectedLanguage: "zh",
            Segments:
            [
                new SceneSegment("s1", 0, 25, SceneCategory.Chatting, SceneGroup.NonAsmr, 0.95f, TranscriptSnippet: "大家好欢迎来到直播间"),
                new SceneSegment("s2", 25, 60, SceneCategory.EarCleaning, SceneGroup.Asmr, 0.89f, EvidenceSummary: "棉签掏耳"),
                new SceneSegment("s3", 60, 85, SceneCategory.EarLicking, SceneGroup.Asmr, 0.92f, EvidenceSummary: "舔耳"),
                new SceneSegment("s4", 85, 105, SceneCategory.Whispering, SceneGroup.Asmr, 0.86f, TranscriptSnippet: "放松闭上眼睛"),
                new SceneSegment("s5", 105, 120, SceneCategory.Heartbeat, SceneGroup.Asmr, 0.91f, EvidenceSummary: "心跳")
            ]);

        var summaries = analysis.SummarizeByCategory();
        Assert.Equal(5, summaries.Count);

        // 只选「棉签掏耳 + 心跳」，但单独强制保留某一段低语 s4，同时剔除 s2
        var selection = new SceneExportSelection(
            SelectedCategories: new HashSet<SceneCategory> { SceneCategory.EarCleaning, SceneCategory.Heartbeat },
            IncludeSegmentIds: new HashSet<string> { "s4" },
            ExcludeSegmentIds: new HashSet<string> { "s2" });

        var resolved = selection.ResolveSelectedSegments(analysis);
        Assert.Equal(["s4", "s5"], resolved.Select(x => x.Id));
        Assert.Equal(35.0, selection.EstimateDurationSeconds(analysis), precision: 3);

        // 未勾选聊天杂谈时，应触发成片复核；若用户主动勾选了聊天杂谈，则自动跳过成片说话复核
        var cfg = new ClipSettings { ReviewEnabled = true };
        Assert.True(cfg.ShouldRunSpeechReview(selection));

        var keepChatSelection = selection with
        {
            SelectedCategories = new HashSet<SceneCategory> { SceneCategory.Chatting, SceneCategory.EarCleaning }
        };
        Assert.False(cfg.ShouldRunSpeechReview(keepChatSelection));
    }

    [Fact]
    public void FlatEnergyBeforeChatKeepsNaturalBoundary()
    {
        var analysis = new SceneAnalysisResult("fp", "sample", 20, "zh",
        [
            new("a", 0, 10, SceneCategory.EarCleaning, SceneGroup.Asmr, 1),
            new("b", 10, 20, SceneCategory.Chatting, SceneGroup.NonAsmr, 1)
        ]);
        var plan = ASCliper.Core.Planning.SceneBoundaryPlanner.BuildExportPlan(analysis,
            analysis.CreateDefaultSelection(), new ClipSettings(), [], Enumerable.Repeat(0.2f, 1000).ToArray());
        Assert.Equal(new TimeInterval(0, 10), Assert.Single(plan.KeepIntervals));
    }

    [Fact]
    public void ProgramMenuCsvUsesInvariantSeconds()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("fr-FR");
            var csv = ASCliper.Core.Export.ProgramMenuGenerator.FormatAsCsv([new(1.25, 2.5, "cat", "label", false)]);
            Assert.Contains(",1.25,2.50,cat,", csv);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void ClipSettings_SceneMode_AlwaysRequiresClapAndQwenRequiresAligner()
    {
        var settings = new ClipSettings
        {
            SpeechModel = SpeechModelId.Qwen3Asr17B,
            ReviewEnabled = false
        };

        Assert.True(settings.RequiresClap);
        Assert.True(settings.RequiresQwenForcedAligner);
        Assert.Empty(settings.Validate());
    }

    [Fact]
    public void SpeechQualityRules_RejectsCollapsedAndStretchedQwenAlignments()
    {
        var collapsed = new SpeechSegment(
            Text: "大家好欢迎回来",
            Start: 10.0,
            End: 11.2,
            Backend: "qwen3-asr",
            Language: "Chinese",
            Words: [new WordTimestamp("大", 10.0, 10.2)],
            AlignmentTotalWords: 7);

        Assert.NotEmpty(SpeechQualityRules.CheckQwenAlignmentIssue(collapsed));
        Assert.False(SpeechQualityRules.IsPlausibleSpeech(collapsed, []));

        var stretched = new SpeechSegment(
            Text: "你好",
            Start: 1.0,
            End: 9.0,
            Backend: "qwen3-asr",
            Language: "Chinese",
            Words: [new WordTimestamp("你", 1.0, 8.5), new WordTimestamp("好", 8.5, 9.0)],
            AlignmentTotalWords: 2);

        Assert.Contains("延长", SpeechQualityRules.CheckQwenAlignmentIssue(stretched));
    }

    [Fact]
    public void SpeechQualityRules_FiltersWhisperGenericHallucinationWithoutStrongVad()
    {
        var hallucination = new SpeechSegment(
            Text: "Thanks for watching and subscribe!",
            Start: 5.0,
            End: 6.5,
            Backend: "whisper.net",
            Language: "en",
            Words: [new WordTimestamp("Thanks", 5.0, 5.4, 0.25f)],
            AvgLogProb: -0.7,
            CompressionRatio: 1.1);

        Assert.False(SpeechQualityRules.IsPlausibleSpeech(hallucination, vadIntervals: []));
    }
}
