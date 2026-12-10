using System.Text.Json;
using ASCliper.Core.Analysis;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Export;
using ASCliper.Core.Models;
using ASCliper.Core.Planning;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using Xunit;

namespace ASCliper.Core.Tests;

public sealed class M1SceneEngineAndFixtureTests
{
    [Theory]
    [InlineData(SceneCategory.MouthSuction)]
    [InlineData(SceneCategory.Swallowing)]
    [InlineData(SceneCategory.PropFriction)]
    [InlineData(SceneCategory.PropVibration)]
    public void NewTriggersRemainSelectableAndConfirmedDrinkStillTakesPriority(SceneCategory category)
    {
        var def = SceneCatalog.Get(category);
        Assert.True(def.DefaultSelected);
        Assert.NotEmpty(def.ClapPrompts);
        var ast = new AcousticWindowRecord(0, 12, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .2f, .15f, 0, 0, 0);
        var analysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            "fp", "test.wav", 12, "zh", new("zh", "", [], [], [], []),
            [new(0, 12, ast, new Dictionary<SceneCategory, float> { [category] = .53f, [SceneCategory.DrinkingBreak] = .31f })],
            [], [new(6, 12)], [], [], [], [], []));
        Assert.Equal([category, SceneCategory.DrinkingBreak], analysis.Segments.Select(s => s.Category));
        var selection = analysis.CreateDefaultSelection();
        var plan = SceneBoundaryPlanner.BuildExportPlan(analysis, selection, new() { EnableContextAnticipation = false }, []);
        Assert.Equal(new TimeInterval(0, 6), Assert.Single(plan.KeepIntervals));
        Assert.Equal(def.DisplayName, Assert.Single(ProgramMenuGenerator.BuildFromMappings(analysis, selection, plan.Mappings)).DisplayLabel);
    }

    [Fact]
    public void MusicCanOutrankSpuriousKissingButDoesNotEraseStrongForegroundSounds()
    {
        var ast = new AcousticWindowRecord(0, 6, false, .1f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .01f, .01f, .41f, 0, 0);
        var scores = new Dictionary<SceneCategory, float> { [SceneCategory.Kissing] = .51f, [SceneCategory.BackgroundMusic] = .42f };
        var result = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput("fp", "test.wav", 12, "zh",
            new("zh", "", [], [], [], []), [new(0, 6, ast, scores), new(6, 12, ast with { Start = 6, End = 12, Mouth = .49f }, scores)],
            [], [], [], [], [], [], []));
        Assert.Equal([SceneCategory.BackgroundMusic, SceneCategory.Kissing], result.Segments.Select(s => s.Category));
        var selection = result.CreateDefaultSelection();
        Assert.Equal(new TimeInterval(6, 12), Assert.Single(SceneBoundaryPlanner.MusicReviewCandidates(result, selection, new())));
        Assert.Empty(SceneBoundaryPlanner.MusicReviewCandidates(result, selection, new() { BoundaryMode = BoundaryRefinementMode.Exact }));
        Assert.Empty(SceneBoundaryPlanner.MusicReviewCandidates(result,
            selection with { IncludeSegmentIds = new HashSet<string> { result.Segments[1].Id } }, new()));
        Assert.Empty(SceneBoundaryPlanner.MusicReviewCandidates(result,
            selection with { SelectedCategories = new HashSet<SceneCategory> { SceneCategory.Kissing, SceneCategory.BackgroundMusic } }, new()));
    }

    [Fact]
    public void RepeatedReviewTextIsOneWarningAndDoesNotFlagAChapterEndingAtItsStart()
    {
        var findings = Enumerable.Range(1, 12).Select(i => new SpeechSegment("同一句", i * 2, i * 2 + 2, "whisper.net", "zh", [])).ToArray();
        var issue = Assert.Single(SpeechQualityRules.ConsolidateReviewRepetitions(findings));
        Assert.Equal((2d, 26d, true), (issue.Start, issue.End, issue.ReviewOnly));
        Assert.Contains("12", issue.AlignmentIssue);
        var analysis = new SceneAnalysisResult("fp", "test.wav", 6, "zh", [
            new("a", 0, 2, SceneCategory.Tapping, SceneGroup.Asmr, 1),
            new("b", 2, 6, SceneCategory.Brushing, SceneGroup.Asmr, 1)]);
        var chapters = ProgramMenuGenerator.BuildFromMappings(analysis, analysis.CreateDefaultSelection(),
            SceneBoundaryPlanner.BuildMappings([new(0, 6)]), [new(issue.Start, issue.End)]);
        Assert.False(chapters[0].HasReviewOverlap);
        Assert.True(chapters[1].HasReviewOverlap);
    }

    [Fact]
    public void ShortImpactRemainsSelectableAndCanBeExcludedFromAnExactExport()
    {
        var impact = new TimeInterval(1, 1.03);
        var music = new TimeInterval[] { new(0, impact.Start), new(impact.End, 6) };
        var speech = new SpeechScanResult("en", "", [], [], [], []);
        var analysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            "id", "audio.wav", 6, "en", speech, [], [], [], music, [], [impact], [], []));
        Assert.Equal(new[] { music[0], impact, music[1] }, analysis.Segments.Select(s => s.Interval));
        Assert.Equal(SceneCategory.SuddenImpact, analysis.Segments[1].Category);

        var settings = new ClipSettings { BoundaryMode = BoundaryRefinementMode.Exact };
        var selection = new SceneExportSelection(new HashSet<SceneCategory> { SceneCategory.BackgroundMusic },
            new HashSet<string>(), new HashSet<string>());
        Assert.Equal(music, SceneBoundaryPlanner.BuildExportPlan(analysis, selection, settings, []).KeepIntervals);
        selection = selection with { SelectedCategories = new HashSet<SceneCategory> { SceneCategory.SuddenImpact } };
        var plan = SceneBoundaryPlanner.BuildExportPlan(analysis, selection, settings, []);
        Assert.Equal(impact, Assert.Single(plan.KeepIntervals));
        var chapter = Assert.Single(ProgramMenuGenerator.BuildFromMappings(analysis, selection, plan.Mappings));
        Assert.Equal(impact.Duration, chapter.EndSeconds, 8);
    }

    [Fact]
    public void DrinkingFixture_RealListenerConfirmedScores_DetectsDrinkBreakAndProtectsMouthAsmr()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "drinking-scores.json");
        Assert.True(File.Exists(path), $"缺少回归固件：{path}");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var rows = new List<DrinkingProbeRow>();
        foreach (var el in doc.RootElement.GetProperty("rows").EnumerateArray())
        {
            var s = el.GetProperty("semantic");
            float Get(string name) => s.TryGetProperty(name, out var v) ? v.GetSingle() : 0f;

            rows.Add(new DrinkingProbeRow(
                Start: el.GetProperty("start").GetDouble(),
                End: el.GetProperty("end").GetDouble(),
                Quiet: false,
                Semantic: new SemanticWindowScores(
                    Mouth: Get("mouth"), Surface: Get("surface"), Tapping: Get("tapping"), Heartbeat: Get("heartbeat"),
                    Speech: Get("speech"), WhisperAsmr: Get("whisper_asmr"), NormalSpeech: Get("normal_speech"),
                    Break: Get("break"), Other: Get("other"), Background: Get("background"),
                    BottleCap: Get("bottle_cap"), Drinking: Get("drinking"), Swallow: Get("swallow"),
                    Handling: Get("handling"), Water: Get("water"))));
        }

        var (confirmed, decisions) = DrinkingSceneVerifier.VerifySequences(rows);

        Assert.NotEmpty(confirmed);
        Assert.Contains(decisions, d => d.Decision == "remove" && d.StrongWindows >= 2);
        // 真实饮水段位于中间 (~9s–21s)，前后纯口腔音 (0–6s / 24–31s) 必须得到保护
        Assert.True(confirmed[0].Start >= 7.0);
        Assert.True(confirmed[^1].End <= 23.0);
    }

    [Fact]
    public void AirflowFixture_RealReportedScores_DetectsVapingCycleAndProtectsCrunchAsmr()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "reported-airflow-scores.json");
        Assert.True(File.Exists(path), $"缺少回归固件：{path}");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var records = new List<AcousticWindowRecord>();

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var top = el.GetProperty("top").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.GetSingle());
            float Peak(params string[] keys) => keys.Select(k => top.GetValueOrDefault(k)).DefaultIfEmpty(0f).Max();

            records.Add(new AcousticWindowRecord(
                Start: el.GetProperty("start").GetDouble(),
                End: el.GetProperty("end").GetDouble(),
                Quiet: false,
                Speech: Peak("Speech", "Whispering"),
                SpeechBase: top.GetValueOrDefault("Speech"),
                Expressive: Peak("Wail, moan", "Whimper"),
                Whisper: top.GetValueOrDefault("Whispering"),
                Voiced: 0f,
                Lexical: top.GetValueOrDefault("Whispering"),
                SoftLaugh: 0f,
                LoudLaugh: 0f,
                Laughter: 0f,
                Impact: 0f,
                Heartbeat: 0f,
                Tapping: 0f,
                Breath: Peak("Breathing", "Gasp", "Sigh", "Pant", "Snort", "Wheeze", "Sneeze", "Cough"),
                Airflow: Peak("Spray", "Steam", "Hiss", "Sizzle"),
                Mouth: Peak("Chewing, mastication", "Biting", "Crunch", "Squish", "Squelch"),
                Texture: Peak("Chewing, mastication", "Biting", "Crunch", "Scrape", "Rub", "Crackle", "Crumpling, crinkling"),
                Music: top.GetValueOrDefault("Music"),
                Liquid: 0f,
                Container: 0f,
                Spray: top.GetValueOrDefault("Spray"),
                Hiss: top.GetValueOrDefault("Hiss"),
                Steam: top.GetValueOrDefault("Steam"),
                Sizzle: top.GetValueOrDefault("Sizzle")));
        }

        var airflowIntervals = AcousticEventRules.DetectAirflowEvents(records);

        Assert.NotEmpty(airflowIntervals);
        // 确认覆盖核心喷雾/吸吐气区间 (4950-4978)，不误删前后的口腔咀嚼 ASMR (4930 / 5005)
        Assert.Contains(airflowIntervals, i => i.Start <= 4960 && i.End >= 4976);
        Assert.DoesNotContain(airflowIntervals, i => i.Start <= 4932);
        Assert.DoesNotContain(airflowIntervals, i => i.End >= 5000);
    }

    [Fact]
    public void WhisperVerifier_AssignsOnlyInteriorCentersAndBlocksNormalSpeech()
    {
        AcousticWindowRecord MakeAst(double s, double e, float whisper, float voiced) =>
            new(s, e, false, whisper, whisper, 0.05f, whisper, voiced, whisper, 0, 0, 0, 0, 0, 0, 0.1f, 0, 0, 0.1f, 0, 0, 0);

        SemanticWindowScores MakeSem(float whisperAsmr, float normalSpeech) =>
            new(0.1f, 0.1f, 0.05f, 0.05f, 0.15f, whisperAsmr, normalSpeech, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f);

        var rows = new List<WhisperProbeRow>
        {
            new(MakeAst(10, 13, 0.05f, 0.65f), MakeSem(0.15f, 0.48f), true), // 普通说话
            new(MakeAst(11, 14, 0.35f, 0.10f), MakeSem(0.42f, 0.15f), true),
            new(MakeAst(12, 15, 0.40f, 0.12f), MakeSem(0.45f, 0.14f), true),
            new(MakeAst(13, 16, 0.38f, 0.11f), MakeSem(0.41f, 0.16f), true),
            new(MakeAst(14, 17, 0.08f, 0.60f), MakeSem(0.12f, 0.50f), true)  // 普通说话
        };

        var confirmed = WhisperSceneVerifier.ConfirmRegions(rows, [new TimeInterval(10, 17)]);

        Assert.Single(confirmed);
        // 内缩 1 秒，保护首尾相邻普通说话不被误豁免
        Assert.Equal(12.0, confirmed[0].Start, precision: 3);
        Assert.Equal(15.0, confirmed[0].End, precision: 3);
    }

    [Fact]
    public void TransitionVerifier_ProtectsLowFrequencyAsmrAndRemovesBackgroundResidue()
    {
        AcousticWindowRecord AsmrAst(double s, double e, float mouth) =>
            new(s, e, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, mouth, MathF.Max(mouth, 0.15f), 0, 0, 0);
        AcousticWindowRecord EmptyAst(double s, double e) =>
            new(s, e, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.01f, 0.02f, 0, 0, 0);

        SemanticWindowScores AsmrSem() => new(0.42f, 0.25f, 0.1f, 0.1f, 0.1f, 0.05f, 0.05f, 0.05f, 0.1f, 0.08f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f);
        SemanticWindowScores BgSem() => new(0.08f, 0.09f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.28f, 0.32f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f);

        var residueDecision = TransitionResidueVerifier.Decide([
            (AsmrAst(0, 4, 0.3f), AsmrSem()),
            (AsmrAst(8, 12, 0.3f), AsmrSem()),
            (EmptyAst(4, 6), BgSem()),
            (EmptyAst(6, 8), BgSem())
        ]);
        Assert.Equal(TransitionDecisionKind.RemoveResidue, residueDecision.Kind);

        var lowFreqAsmrDecision = TransitionResidueVerifier.Decide([
            (AsmrAst(0, 4, 0.3f), AsmrSem()),
            (AsmrAst(8, 12, 0.3f), AsmrSem()),
            (AsmrAst(4, 6, 0.25f), AsmrSem())
        ]);
        Assert.Equal(TransitionDecisionKind.KeepAsmr, lowFreqAsmrDecision.Kind);
    }

    [Fact]
    public void SceneTimelineSynthesizer_FusesMultiModalScenesAndExportsSynchronizedMenu()
    {
        AcousticWindowRecord QuietFalseAst(double s, double e, float texture = 0.2f, float heartbeat = 0f) =>
            new(s, e, false, 0.05f, 0.05f, 0, 0, 0, 0, 0, 0, 0, 0, heartbeat, 0, 0, 0, 0.1f, texture, 0, 0, 0);

        var speech = new SpeechScanResult(
            Language: "zh",
            ModelId: "whisper-large-v3",
            Accepted:
            [
                new SpeechSegment("大家好今天来做棉签掏耳", 0, 10, "whisper.net", "zh", []),
                new SpeechSegment("放松睡吧晚安", 40, 50, "whisper.net", "zh", [])
            ],
            Uncertain: [],
            SpokenIntervals: [new TimeInterval(0, 10), new TimeInterval(40, 50)],
            VadIntervals: [new TimeInterval(0, 10), new TimeInterval(40, 50)]);

        var windows = new List<SceneWindowEvidence>
        {
            new(0, 10, QuietFalseAst(0, 10, 0.02f), new Dictionary<SceneCategory, float> { [SceneCategory.Chatting] = 0.60f }),
            new(10, 25, QuietFalseAst(10, 25, 0.25f), new Dictionary<SceneCategory, float> { [SceneCategory.EarCleaning] = 0.52f, [SceneCategory.EarLicking] = 0.18f }),
            new(25, 40, QuietFalseAst(25, 40, 0.30f), new Dictionary<SceneCategory, float> { [SceneCategory.EarLicking] = 0.58f, [SceneCategory.EarCleaning] = 0.20f }),
            new(40, 50, QuietFalseAst(40, 50, 0.12f), new Dictionary<SceneCategory, float> { [SceneCategory.Whispering] = 0.48f }),
            new(50, 65, QuietFalseAst(50, 65, 0.22f, heartbeat: 0.40f), new Dictionary<SceneCategory, float> { [SceneCategory.Heartbeat] = 0.55f }),
            new(65, 75, QuietFalseAst(65, 75, 0.02f), new Dictionary<SceneCategory, float> { [SceneCategory.DrinkingBreak] = 0.60f })
        };

        var analysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            MediaFingerprint: "abcdef0123456789abcdef01",
            InputPath: "live.m4a",
            TotalDurationSeconds: 75,
            DetectedLanguage: "zh",
            Speech: speech,
            Windows: windows,
            ConfirmedWhispers: [new TimeInterval(40, 50)],
            ConfirmedDrinking: [new TimeInterval(65, 75)],
            ConfirmedMusic: [],
            ConfirmedAirflow: [],
            ConfirmedImpacts: [],
            ConfirmedTransitionResidues: [],
            QuietIntervals: [new TimeInterval(18, 22)]));

        // [10..25] 内部存在 4 秒长静音 [18..22]，融合引擎自动切分为 棉签掏耳(10-18) / 长静音(18-22) / 棉签掏耳(22-25)，共 8 段
        Assert.Equal(8, analysis.Segments.Count);
        Assert.Equal(SceneCategory.Chatting, analysis.Segments[0].Category);
        Assert.Equal("大家好今天来做棉签掏耳", analysis.Segments[0].TranscriptSnippet);
        Assert.Equal(SceneCategory.EarCleaning, analysis.Segments[1].Category);
        Assert.Equal(SceneCategory.SilenceOrNoise, analysis.Segments[2].Category);
        Assert.Equal(SceneCategory.EarCleaning, analysis.Segments[3].Category);
        Assert.Equal(SceneCategory.EarLicking, analysis.Segments[4].Category);
        Assert.Equal(SceneCategory.Whispering, analysis.Segments[5].Category);
        Assert.Equal("放松睡吧晚安", analysis.Segments[5].TranscriptSnippet);
        Assert.Equal(SceneCategory.Heartbeat, analysis.Segments[6].Category);
        Assert.Equal(SceneCategory.DrinkingBreak, analysis.Segments[7].Category);

        // 用户勾选「棉签掏耳 + 心跳」，并在接缝处模拟叠加空窗 [23.8..25] (1.2s) + [50..51.2] (1.2s) = 2.4s (> 1.5s 上限)
        var selection = new SceneExportSelection(
            SelectedCategories: new HashSet<SceneCategory> { SceneCategory.EarCleaning, SceneCategory.Heartbeat },
            IncludeSegmentIds: new HashSet<string>(),
            ExcludeSegmentIds: new HashSet<string>());

        var settings = new ClipSettings
        {
            BoundaryMode = BoundaryRefinementMode.Exact,
            MaxPauseSeconds = 1.5,
            JoinFadeEnabled = false
        };

        var plan = SceneBoundaryPlanner.BuildExportPlan(
            analysis,
            selection,
            settings,
            quietSpans: [new TimeInterval(23.8, 25.0), new TimeInterval(50.0, 51.2)]);

        Assert.NotEmpty(plan.TrimmedSilenceIntervals);
        // 未压缩前保留 8 + 3 + 15 = 26s；跨切口 2.4s 静音压缩至 <= 1.35s 预算，总时长缩减
        Assert.True(plan.TotalOutputDurationSeconds < 25.2);

        var menu = ProgramMenuGenerator.BuildFromMappings(analysis, selection, plan.Mappings);
        Assert.Equal(2, menu.Count);
        Assert.Equal("棉签掏耳 / 采耳", menu[0].DisplayLabel);
        Assert.Equal("心跳", menu[1].DisplayLabel);
        Assert.Contains("棉签掏耳", ProgramMenuGenerator.FormatAsText(menu));
        Assert.Contains("EarCleaning", ProgramMenuGenerator.FormatAsCsv(menu));
    }

    [Fact]
    public async Task TaskCacheManager_EnforcesLockAtomicSaveAndAllowlistPurge()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ascliper-cache-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var dummyMedia = Path.Combine(tempRoot, "sample.wav");
            await File.WriteAllBytesAsync(dummyMedia, new byte[128 * 1024]);
            var fp = TaskCacheManager.ComputeMediaFingerprint(dummyMedia);
            Assert.Equal(24, fp.Length);

            var cacheDir = Path.Combine(tempRoot, fp);
            using (var firstLock = TaskCacheManager.AcquireLock(cacheDir))
            {
                Assert.Throws<CacheBusyException>(() => TaskCacheManager.AcquireLock(cacheDir));

                var analysis = new SceneAnalysisResult(fp, dummyMedia, 60, "zh",
                    [new SceneSegment("seg-0001", 0, 60, SceneCategory.EarCleaning, SceneGroup.Asmr, 0.9f)]);
                await TaskCacheManager.SaveSceneAnalysisAtomicAsync(cacheDir, analysis);

                var loaded = await TaskCacheManager.TryLoadSceneAnalysisAsync(cacheDir);
                Assert.NotNull(loaded);
                Assert.Single(loaded!.Segments);

                // 创建可清理中间缓存 + 不应误删的自定义文件
                await File.WriteAllBytesAsync(Path.Combine(cacheDir, "analysis.wav"), new byte[1024]);
                await File.WriteAllTextAsync(Path.Combine(cacheDir, "user-note.txt"), "keep me");

                var cleanup = TaskCacheManager.PurgeHeavyScratchFiles(tempRoot, cacheDir, removeSceneAnalysis: false);
                Assert.Equal(1, cleanup.RemovedFiles);
                Assert.False(File.Exists(Path.Combine(cacheDir, "analysis.wav")));
                Assert.True(File.Exists(Path.Combine(cacheDir, "scene-analysis.json")));
                Assert.True(File.Exists(Path.Combine(cacheDir, "user-note.txt")));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void StrictnessAndContextAnticipation_ControlsBreathMoanDenseChatAndBoundaryTrim()
    {
        // 验证 1：BreathMoan (娇喘/喘息) 被识别为独立 ASMR 场景，不被强人声误吞
        var moanAst = new AcousticWindowRecord(10, 20, false, 0.08f, 0.08f, 0.05f, 0.06f, 0.08f, 0.08f, 0, 0, 0, 0, 0, 0, 0.25f, 0, 0, 0.12f, 0, 0, 0, BreathMoan: 0.42f);
        Assert.False(AcousticEventRules.IsStrongVoice(moanAst));

        // 验证 2：严格模式合并高密度密集聊天，而宽松模式保留中间 ASMR 短段
        var denseSpeech = new SpeechScanResult(
            "zh", "whisper", [], [],
            SpokenIntervals: [new TimeInterval(0, 6), new TimeInterval(12, 18)],
            VadIntervals: [new TimeInterval(0, 6), new TimeInterval(12, 18)]);

        var windows = new List<SceneWindowEvidence>
        {
            new(0, 6, new AcousticWindowRecord(0, 6, false, 0.8f, 0.8f, 0, 0, 0.8f, 0.8f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new Dictionary<SceneCategory, float> { [SceneCategory.Chatting] = 0.6f }),
            new(6, 12, moanAst with { Start = 6, End = 12 }, new Dictionary<SceneCategory, float> { [SceneCategory.BreathMoan] = 0.50f }),
            new(12, 18, new AcousticWindowRecord(12, 18, false, 0.8f, 0.8f, 0, 0, 0.8f, 0.8f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new Dictionary<SceneCategory, float> { [SceneCategory.Chatting] = 0.6f }),
            new(18, 45, moanAst with { Start = 18, End = 45 }, new Dictionary<SceneCategory, float> { [SceneCategory.BreathMoan] = 0.52f })
        };

        var relaxedCfg = new ClipSettings { Strictness = RecognitionStrictness.Relaxed };
        var strictCfg = new ClipSettings { Strictness = RecognitionStrictness.Strict, EnableContextAnticipation = true, DenseChatMergeGapSeconds = 20 };

        var relaxedAnalysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            "fp", "a.wav", 45, "zh", denseSpeech, windows, [], [], [], [], [], [], [],
            StrictnessProfile: relaxedCfg.ResolveStrictnessProfile()));
        var strictAnalysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            "fp", "a.wav", 45, "zh", denseSpeech, windows, [], [], [], [], [], [], [],
            StrictnessProfile: strictCfg.ResolveStrictnessProfile()));

        // 宽松模式保留 6-12s 夹缝娇喘，严格模式将其合并进 0-18s 密集聊天块
        Assert.Contains(relaxedAnalysis.Segments, s => s.Category == SceneCategory.BreathMoan && s.Start <= 7 && s.End >= 11);
        Assert.Equal(SceneCategory.Chatting, strictAnalysis.Segments[0].Category);
        Assert.Equal(18.0, strictAnalysis.Segments[0].End, precision: 2);

        // 验证 3：上下文语气预判在严格模式下对聊天后的保留段 (18-45s) 做更大范围的拖尾内收
        var sel = new SceneExportSelection(new HashSet<SceneCategory> { SceneCategory.BreathMoan }, new HashSet<string>(), new HashSet<string>());
        var relaxedPlan = SceneBoundaryPlanner.BuildExportPlan(strictAnalysis, sel, relaxedCfg, []);
        var strictPlan = SceneBoundaryPlanner.BuildExportPlan(strictAnalysis, sel, strictCfg, []);

        Assert.True(strictPlan.KeepIntervals[0].Start > relaxedPlan.KeepIntervals[0].Start + 3.0);
    }

    [Fact]
    public void SceneCatalogAndSynthesizer_CoverExpandedAsmrAndLivestreamInterferenceScenes()
    {
        // 验证全部 33 个枚举值均已注册在 SceneCatalog 中且非混合/未知类均配备 CLAP 提示词
        var enumValues = Enum.GetValues<SceneCategory>();
        Assert.Equal(enumValues.Length, SceneCatalog.All.Count);
        foreach (var cat in enumValues)
        {
            var def = SceneCatalog.Get(cat);
            if (cat is not (SceneCategory.MixedAsmr or SceneCategory.Uncertain))
            {
                Assert.NotEmpty(def.ClapPrompts);
            }
        }

        // 验证新增 ASMR 触发音（吹耳/揉耳/亲吻）与直播干扰（礼物提示音/咳嗽清嗓）均可正确融合且短促提示音不被吞并
        var calmAst = new AcousticWindowRecord(0, 6, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.25f, 0);
        var windows = new List<SceneWindowEvidence>
        {
            new(0, 6, calmAst with { Start = 0, End = 6 }, new Dictionary<SceneCategory, float> { [SceneCategory.EarBlowing] = 0.56f }),
            new(6, 7, calmAst with { Start = 6, End = 7 }, new Dictionary<SceneCategory, float> { [SceneCategory.AlertNotification] = 0.62f, [SceneCategory.EarBlowing] = 0.12f }),
            new(7, 13, calmAst with { Start = 7, End = 13 }, new Dictionary<SceneCategory, float> { [SceneCategory.EarBlowing] = 0.58f }),
            new(13, 19, calmAst with { Start = 13, End = 19 }, new Dictionary<SceneCategory, float> { [SceneCategory.EarMassage] = 0.55f }),
            new(19, 25, calmAst with { Start = 19, End = 25 }, new Dictionary<SceneCategory, float> { [SceneCategory.CoughSneeze] = 0.60f, [SceneCategory.EarMassage] = 0.10f }),
            new(25, 31, calmAst with { Start = 25, End = 31 }, new Dictionary<SceneCategory, float> { [SceneCategory.Kissing] = 0.54f })
        };

        var analysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            "fp-expanded", "stream.mkv", 31, "zh",
            new SpeechScanResult("zh", "whisper", [], [], [], []),
            windows, [], [], [], [], [], [], [],
            MinSceneDurationSeconds: 1.5));

        Assert.Equal(6, analysis.Segments.Count);
        Assert.Equal(SceneCategory.EarBlowing, analysis.Segments[0].Category);
        Assert.Equal(SceneCategory.AlertNotification, analysis.Segments[1].Category);
        Assert.Equal(SceneCategory.EarBlowing, analysis.Segments[2].Category);
        Assert.Equal(SceneCategory.EarMassage, analysis.Segments[3].Category);
        Assert.Equal(SceneCategory.CoughSneeze, analysis.Segments[4].Category);
        Assert.Equal(SceneCategory.Kissing, analysis.Segments[5].Category);

        // 默认勾选保留 ASMR 触发音，剪除直播提示音与咳嗽
        var defSel = analysis.CreateDefaultSelection();
        Assert.Contains(SceneCategory.EarBlowing, defSel.SelectedCategories);
        Assert.Contains(SceneCategory.EarMassage, defSel.SelectedCategories);
        Assert.Contains(SceneCategory.Kissing, defSel.SelectedCategories);
        Assert.DoesNotContain(SceneCategory.AlertNotification, defSel.SelectedCategories);
        Assert.DoesNotContain(SceneCategory.CoughSneeze, defSel.SelectedCategories);
        Assert.DoesNotContain(SceneCategory.KeyboardMouse, defSel.SelectedCategories);
        Assert.DoesNotContain(SceneCategory.FanAmbientNoise, defSel.SelectedCategories);
    }

    [Fact]
    public void FanAmbientNoise_DetectedInIdleGapsWithoutDroppingForegroundAsmr()
    {
        var baseAst = new AcousticWindowRecord(0, 6, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var windows = new List<SceneWindowEvidence>
        {
            // 0-6s: 空调垫底（AmbientNoise=0.38）但前景有清晰棉签掏耳 -> 必须保护触发音，判定为 EarCleaning
            new(0, 6, baseAst with { Start = 0, End = 6, Texture = 0.22f, AmbientNoise = 0.38f },
                new Dictionary<SceneCategory, float> { [SceneCategory.EarCleaning] = 0.46f, [SceneCategory.FanAmbientNoise] = 0.24f }),
            // 6-12s: 主播停手，仅剩电脑风扇/空调嗡鸣（非静音电平，伴轻微伪吹耳分）-> 准确判为 FanAmbientNoise
            new(6, 12, baseAst with { Start = 6, End = 12, AmbientNoise = 0.45f },
                new Dictionary<SceneCategory, float> { [SceneCategory.FanAmbientNoise] = 0.36f, [SceneCategory.EarBlowing] = 0.18f }),
            // 12-18s: CLAP 分均偏低，但 AST 检测到持续空调底噪（非静音）-> 归入 FanAmbientNoise 而非 Uncertain
            new(12, 18, baseAst with { Start = 12, End = 18, AmbientNoise = 0.34f },
                new Dictionary<SceneCategory, float> { [SceneCategory.EarBlowing] = 0.14f, [SceneCategory.FanAmbientNoise] = 0.20f })
        };

        var analysis = SceneTimelineSynthesizer.Synthesize(new SceneSynthesisInput(
            "fp-fan", "ac_room.mp4", 18, "zh",
            new SpeechScanResult("zh", "whisper", [], [], [], []),
            windows, [], [], [], [], [], [], [],
            MinSceneDurationSeconds: 1.5));

        Assert.Equal(2, analysis.Segments.Count);
        Assert.Equal(SceneCategory.EarCleaning, analysis.Segments[0].Category);
        Assert.Equal(0.0, analysis.Segments[0].Start, precision: 2);
        Assert.Equal(6.0, analysis.Segments[0].End, precision: 2);

        Assert.Equal(SceneCategory.FanAmbientNoise, analysis.Segments[1].Category);
        Assert.Equal(6.0, analysis.Segments[1].Start, precision: 2);
        Assert.Equal(18.0, analysis.Segments[1].End, precision: 2);
    }

    [Fact]
    public void ClipSettings_SourceGeneratedJson_PreservesDefaultsForOmittedFields()
    {
        var parsed = JsonSerializer.Deserialize("{}", ASCliper.Core.Serialization.ASCliperCoreJsonContext.Default.ClipSettings);
        Assert.NotNull(parsed);
        Assert.Equal("auto", parsed!.Language);
        Assert.Equal("models", parsed.ModelsDirectory);
        Assert.Equal("data/cache", parsed.CacheDirectory);
        Assert.Equal(RecognitionStrictness.Balanced, parsed.Strictness);
        Assert.Equal(1.5, parsed.MaxPauseSeconds, precision: 2);
        Assert.True(parsed.ReviewEnabled);
        Assert.True(parsed.EdgeFadeEnabled);
        Assert.Empty(parsed.Validate());
    }
}
