using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ASCliper.Core.Analysis;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Export;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Planning;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using ASCliper.Dsp.Analysis;
using ASCliper.Dsp.Audio;
using ASCliper.Inference.Abstractions;
using ASCliper.Media;

namespace ASCliper.Worker;

/// <summary>
/// 两阶段场景驱动工作流完整编排器：
/// - 阶段 A（AnalyzeAsync）：音轨提取 -> VAD + ASR -> AST -> CLAP 细粒度场景分类 -> 融合并缓存 scene-analysis.json；
/// - 阶段 B（ExportAsync）：上下文语气预判 + 空窗压缩 -> 音视频导出 -> 可选复核 -> 完整解码校验 -> 同步节目单 & 原子发布。
/// </summary>
public sealed partial class ClipPipelineCoordinator : ISceneAnalysisPipeline, ISceneExportPipeline
{
    private const int AnalysisSampleRate = 16000;
    private const int FrameSamples = 320; // 20 ms
    private const double FrameSeconds = FrameSamples / (double)AnalysisSampleRate;

    private readonly IMediaInspector _mediaInspector;
    private readonly IAudioAnalysisExtractor _audioExtractor;
    private readonly IMediaExporter _mediaExporter;
    private readonly IMediaDecodeValidator _decodeValidator;
    private readonly IInferenceEngineFactory _inferenceFactory;

    public ClipPipelineCoordinator(
        IMediaInspector mediaInspector,
        IAudioAnalysisExtractor audioExtractor,
        IMediaExporter mediaExporter,
        IMediaDecodeValidator decodeValidator,
        IInferenceEngineFactory inferenceFactory)
    {
        _mediaInspector = mediaInspector;
        _audioExtractor = audioExtractor;
        _mediaExporter = mediaExporter;
        _decodeValidator = decodeValidator;
        _inferenceFactory = inferenceFactory;
    }

    public async Task<SceneAnalysisResult> AnalyzeAsync(
        SceneAnalysisRequest request,
        IJobEventSink sink,
        CancellationToken cancellationToken)
    {
        var settings = request.Settings;
        if (request.SupplementOnly)
            return await SupplementScenesAsync(request, sink, cancellationToken);
        var errors = settings.Validate();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors));

        // 前置校验：在探测/提取大文件音轨前先检查必需离线模型，缺失时立即提示
        if (_inferenceFactory is DefaultInferenceEngineFactory)
        {
            DefaultInferenceEngineFactory.EnsureRequiredModelsInstalled(settings);
        }

        var fingerprint = TaskCacheManager.ComputeMediaFingerprint(request.InputPath);
        var cacheDir = Path.Combine(settings.CacheDirectory, fingerprint);

        using var cacheLock = TaskCacheManager.AcquireLock(cacheDir);

        // 阶段 A1：媒体探测与 16kHz 分析 WAV 提取
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.InspectAndExtractAudio, 5, "探测媒体并提取分析音轨", Path.GetFileName(request.InputPath), 5));

        var media = _mediaInspector.Inspect(request.InputPath, settings.OutputKind);
        sink.OnLog($"已探测媒体：{(media.HasVideo ? $"视频 {media.VideoCodec} {media.Width}x{media.Height}" : "纯音频")} · 音轨 {media.AudioCodec} {media.SampleRate}Hz/{media.Channels}ch · 时长 {media.DurationSeconds:0.0}s");

        var analysisWav = await _audioExtractor.ExtractAnalysisWavAsync(media, cacheDir, cancellationToken);
        var (pcm, frameLevels) = WavAudioIo.ReadAnalysis(analysisWav, FrameSamples, cancellationToken: cancellationToken);
        var totalDuration = pcm.Length / (double)AnalysisSampleRate;

        var quietIntervals = MultiChannelQuietMeter.DetectQuietIntervals(frameLevels, FrameSeconds, settings.SilenceDb);
        var spectralTrace = SpectralTransitionAnalyzer.ComputeTrace(pcm);
        var transitionCandidates = SpectralTransitionAnalyzer.FindCandidates(spectralTrace);
        sink.OnLog($"分析轨就绪：{totalDuration:0.0}s，检测到 {quietIntervals.Count} 段静音与 {transitionCandidates.Count} 处音色突降候选。");

        // 阶段 A2：Silero VAD + 主力语音识别（完成后立刻释放显存）
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.SpeechRecognition, 5, "语音活动检测 (Silero VAD)", "0%", 22));

        var speechResult = await RunSpeechScanStageAsync(pcm, totalDuration, settings, sink, cancellationToken);
        sink.OnLog($"语音扫描完成（语言={speechResult.Language}）：检出 {speechResult.Accepted.Count} 段有效话语，{speechResult.Uncertain.Count} 段待核对片段。");

        // 阶段 A3：AST 527 类声学事件扫描（完成后立刻释放显存）
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.AcousticEventScanning, 5, "加载 AST 527 类声学分类模型", "正在初始化 AST AudioSet ONNX 引擎…", 48));
        sink.OnLog("正在加载 AST 527 类声学分类模型…");

        var scanWindows = BuildSlidingWindows(totalDuration, settings.SceneWindowSeconds, settings.SceneStepSeconds);
        IReadOnlyList<AcousticWindowRecord> astRecords;
        List<TimeInterval> whisperWindows;
        var transitionWindows = transitionCandidates.ToDictionary(c => c, c => BuildTransitionWindows(c, totalDuration));
        Dictionary<TimeInterval, AcousticWindowRecord> probes;
        await using (var ast = _inferenceFactory.CreateAcousticClassifier(settings))
        {
            sink.OnProgress(new PipelineProgressEvent(
                PipelinePhase.AcousticEventScanning, 5, "运行 AST 527 类声学事件分类", $"共 {scanWindows.Count} 个分析窗口", 49, WorkDone: 0, WorkTotal: scanWindows.Count));
            var progress = new ThrottledProgress(p =>
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.AcousticEventScanning, 5, "运行 AST 527 类声学事件分类", $"窗口 {p.Done}/{p.Total}",
                    49 + 19.0 * p.Done / Math.Max(1, p.Total), WorkDone: p.Done, WorkTotal: p.Total)));

            astRecords = await ast.ClassifyWindowsAsync(pcm, scanWindows, progress, cancellationToken);
            probes = astRecords.ToDictionary(r => new TimeInterval(r.Start, r.End));
            var candidates = IntervalMath.Merge(astRecords.Where(WhisperSceneVerifier.IsAcousticCandidate)
                .Select(r => new TimeInterval(r.Start, r.End)));
            whisperWindows = candidates.SelectMany(c => WindowsWithin(c, 3, 1)).ToList();
            var extra = whisperWindows.Concat(transitionWindows.Values.SelectMany(w => w)).Except(probes.Keys).ToList();
            if (extra.Count > 0)
            {
                foreach (var row in await ast.ClassifyWindowsAsync(pcm, extra, null, cancellationToken))
                    probes.Add(new TimeInterval(row.Start, row.End), row);
            }
        }

        var musicIntervals = IntervalMath.Merge(
            astRecords.Where(r => r.Music > 0.55f && r.Texture < 0.12f).Select(r => new TimeInterval(r.Start, r.End)));
        var airflowIntervals = AcousticEventRules.ExtendBreakEvents(AcousticEventRules.DetectAirflowEvents(astRecords), astRecords);
        var acousticDrinking = AcousticEventRules.ExtendBreakEvents(
            AcousticEventRules.DetectAcousticDrinkingEvents(astRecords, speechResult.Accepted), astRecords);
        var impactIntervals = AcousticEventRules.DetectImpactEvents(astRecords, pcm, AnalysisSampleRate);

        // 阶段 A4：CLAP 双塔细粒度场景语义分类（棉签掏耳/舔耳/低语/娇喘/心跳/杂谈/饮水等）
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.SceneSemanticClassification, 5, "加载 CLAP 声音语义双塔模型", "正在初始化 CLAP ONNX 并编码场景提示词…", 70));
        sink.OnLog("正在加载 LAION CLAP 声音语义双塔模型…");

        var (sceneWindows, confirmedWhispers, clapDrinking, confirmedTransitions) =
            await RunClapSceneStageAsync(pcm, astRecords, probes, whisperWindows, transitionWindows, settings, sink, cancellationToken);

        var allDrinking = IntervalMath.Merge(acousticDrinking.Concat(clapDrinking));

        // 阶段 A5：多模态融合并持久化 scene-analysis.json
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.SceneTimelineSynthesis, 5, "融合多模态场景时间轴并缓存分析结果", $"严格程度：{settings.Strictness}", 92));

        var synthesisInput = new SceneSynthesisInput(
            MediaFingerprint: fingerprint,
            InputPath: request.InputPath,
            TotalDurationSeconds: totalDuration,
            DetectedLanguage: speechResult.Language,
            Speech: speechResult,
            Windows: sceneWindows,
            ConfirmedWhispers: confirmedWhispers,
            ConfirmedDrinking: allDrinking,
            ConfirmedMusic: musicIntervals,
            ConfirmedAirflow: airflowIntervals,
            ConfirmedImpacts: impactIntervals,
            ConfirmedTransitionResidues: confirmedTransitions,
            QuietIntervals: quietIntervals,
            MinSceneDurationSeconds: settings.MinSceneDurationSeconds,
            StrictnessProfile: settings.ResolveStrictnessProfile());

        var analysis = SceneTimelineSynthesizer.Synthesize(synthesisInput) with { CatalogRevision = SceneSupplement.CurrentRevision };
        if (media.Channels == 2)
        {
            var stereo = Array.ConvertAll(frameLevels, f => f.Stereo);
            var quietPower = Math.Pow(10, settings.SilenceDb / 10);
            analysis = analysis with { Segments = analysis.Segments.Select(s =>
            {
                var start = Math.Clamp((int)Math.Ceiling(s.Start / FrameSeconds), 0, stereo.Length);
                var end = Math.Clamp((int)Math.Floor(s.End / FrameSeconds), start, stereo.Length);
                return s with { StereoBalance = StereoEnergy.Balance(stereo.AsSpan(start, end - start), quietPower) };
            }).ToArray() };
        }
        await TaskCacheManager.SaveSceneAnalysisAtomicAsync(cacheDir, analysis, cancellationToken);

        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.SceneTimelineSynthesis, 5, "场景分析完成", $"共生成 {analysis.Segments.Count} 个可自由多选的场景片段", 100));
        sink.OnAnalysisReady(analysis);
        return analysis;
    }

    public async Task<JobExecutionReport> ExportAsync(
        SceneExportRequest request,
        IJobEventSink sink,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var settings = request.Settings;
        var errors = settings.Validate();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors));

        var selectedSegments = request.Selection.ResolveSelectedSegments(request.Analysis);
        if (selectedSegments.Count == 0)
            throw new InvalidOperationException("请至少勾选一个需要保留的场景或片段后再导出。");

        if (File.Exists(request.Analysis.InputPath) && !string.IsNullOrWhiteSpace(request.Analysis.MediaFingerprint)
            && TaskCacheManager.ComputeMediaFingerprint(request.Analysis.InputPath) != request.Analysis.MediaFingerprint)
            throw new InvalidOperationException("源素材已变更，请重新分析后导出。");

        var cacheDir = Path.Combine(settings.CacheDirectory, request.Analysis.MediaFingerprint);
        using var cacheLock = TaskCacheManager.AcquireLock(cacheDir);

        // 阶段 B1：构建边界计划（上下文语气预判 + 空窗压缩）
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.BuildExportPlan, 4, "构建选中场景导出计划（含语气预判与空窗压缩）",
            $"已选 {selectedSegments.Count} 个片段", 10));

        var media = _mediaInspector.Inspect(request.Analysis.InputPath, settings.OutputKind);
        var outExt = _mediaExporter.ResolveOutputExtension(media, settings);
        var analysisWav = await _audioExtractor.ExtractAnalysisWavAsync(media, cacheDir, cancellationToken);
        var filterShort = settings.MinExportClipSeconds > 0 && settings.BoundaryMode != BoundaryRefinementMode.Exact;
        var (_, frameLevels) = WavAudioIo.ReadAnalysis(analysisWav, FrameSamples, includeMono: false,
            cancellationToken: cancellationToken, measureBands: filterShort);
        var frameRms = Array.ConvertAll(frameLevels, f => f.MaxChannelRms);
        var cuts = new ExportCutPolicy(settings, frameRms, FrameSeconds,
            filterShort ? Array.ConvertAll(frameLevels, f => f.ExtremeBand) : null,
            settings.JoinFadeEnabled && media.Channels == 2 ? Array.ConvertAll(frameLevels, f => f.Stereo) : null);
        media = media with { CutPolicy = cuts };
        var quietIntervals = MultiChannelQuietMeter.DetectQuietIntervals(frameLevels, FrameSeconds, settings.SilenceDb);

        var reviewedSelection = await ExcludeMusicLeaksAsync(request, analysisWav, sink, cancellationToken);
        var exportPlan = SceneBoundaryPlanner.BuildExportPlan(
            request.Analysis,
            reviewedSelection,
            settings,
            quietIntervals,
            frameRms,
            FrameSeconds,
            cuts);

        if (filterShort)
            sink.OnLog($"短段过滤：最短 {cuts.MinimumSeconds:0.##} 秒，偏高频或低频的短段按 {cuts.MinimumSeconds * 1.5:0.##} 秒筛选，已丢弃 {exportPlan.DroppedShortClips} 段。");
        if (settings.JoinFadeEnabled && exportPlan.KeepIntervals.Count > 1)
            sink.OnLog($"自适应音频过渡已开启，按相邻切口电平调整，最长 {PauseCompressor.EffectiveJoinFadeSeconds(settings):0.###} 秒。");
        if (exportPlan.KeepIntervals.Count == 0)
            throw new InvalidOperationException("过滤后没有可保留的片段。请调低「最短片段」或设为 0，也可以选择「精准原界」再导出。");

        // 阶段 B2：在临时 staging 目录导出候选成片
        var baseName = ShortenSafeFileName(Path.GetFileNameWithoutExtension(request.Analysis.InputPath));
        var timestampTag = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var finalDir = AllocateUniqueDirectory(request.OutputDirectory, $"{baseName}_{timestampTag}");
        var stagingDir = SceneExportRequest.StagingPath(request.OutputDirectory, request.StagingId ?? Guid.NewGuid());
        if (Directory.Exists(stagingDir)) throw new IOException("导出暂存目录已被占用。");
        Directory.CreateDirectory(stagingDir);

        var stagedMediaPath = Path.Combine(stagingDir, $"{baseName}_clip{outExt}");

        try
        {
            sink.OnProgress(new PipelineProgressEvent(
                PipelinePhase.BuildExportPlan, 4, "导出选中场景成片",
                $"{exportPlan.KeepIntervals.Count} 段 · 预计 {exportPlan.TotalOutputDurationSeconds:0.0}s", 35));

            var lastUpdate = Stopwatch.StartNew();
            string? lastTitle = null;
            void ReportMediaProgress(PipelinePhase phase, string title, double percent, string detail)
            {
                if (title == lastTitle && lastUpdate.ElapsedMilliseconds < 750) return;
                lastTitle = title;
                lastUpdate.Restart();
                sink.OnProgress(new PipelineProgressEvent(phase, 4, title, detail, percent));
            }

            var exported = await _mediaExporter.ExportCandidateAsync(
                media, exportPlan.KeepIntervals, stagedMediaPath, settings, cancellationToken,
                (title, fraction) => ReportMediaProgress(PipelinePhase.BuildExportPlan, title, 35 + 29 * fraction,
                    $"候选成片 {fraction:P0} · 计划 {exportPlan.KeepIntervals.Count} 段"));

            // 阶段 B3：可选成片人声复核（仅当用户未勾选「聊天杂谈」且开启复核时）
            var reviewStatus = ReviewOutcome.Disabled;
            var remainingFindings = new List<SpeechSegment>();

            if (settings.ShouldRunSpeechReview(request.Selection))
            {
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.CandidateReviewLoop, 4, "执行成片语音复核", settings.ReviewModel.ToString(), 65,
                    ReviewRound: 1, ReviewRoundLimit: settings.ReviewMaxPasses));

                var reviewDir = Path.Combine(stagingDir, "review-pass");
                Directory.CreateDirectory(reviewDir);
                try
                {
                    (reviewStatus, remainingFindings) = await RunCandidateReviewPassAsync(
                        stagedMediaPath, request.Analysis.DetectedLanguage, reviewDir, settings, cancellationToken);
                }
                finally
                {
                    Directory.Delete(reviewDir, recursive: true);
                }

                if (remainingFindings.Count > 0)
                {
                    await WriteReviewFindingsCsvAsync(Path.Combine(stagingDir, "人声复核.csv"), remainingFindings, cancellationToken);
                }
            }

            // 阶段 B4：独立完整解码校验
            sink.OnProgress(new PipelineProgressEvent(
                PipelinePhase.FinalizeAndValidateExport, 4, "执行成片完整解码校验", Path.GetFileName(stagedMediaPath), 82));

            var duration = exported.ActualKeepIntervals.Sum(iv => iv.Duration);
            var decodeCheck = await _decodeValidator.ValidateFullDecodeAsync(stagedMediaPath, cancellationToken, seconds =>
                ReportMediaProgress(PipelinePhase.FinalizeAndValidateExport, "执行成片完整解码校验",
                    82 + 9 * Math.Clamp(seconds / Math.Max(duration, .001), 0, 1), $"已读取 {seconds:0} / {duration:0} 秒"));
            if (!decodeCheck.Passed)
            {
                throw new InvalidOperationException($"成片导出解码校验失败，已中止发布：{decodeCheck.Message}");
            }

            // 阶段 B5：直接基于选中场景与导出映射生成同步节目单 & 原子发布
            var mappings = SceneBoundaryPlanner.BuildMappings(exported.ActualKeepIntervals);
            var chapters = settings.GenerateProgramMenu
                ? ProgramMenuGenerator.BuildFromMappings(
                    request.Analysis,
                    reviewedSelection,
                    mappings,
                    remainingFindings.Select(f => new TimeInterval(f.Start, f.End)).ToList())
                : [];

            if (settings.GenerateProgramMenu)
            {
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.GenerateProgramMenu, 4, "写入同步场景节目单与剪辑报告", $"{chapters.Count} 个节目章节", 92));
                await ProgramMenuGenerator.WriteSidecarFilesAsync(stagingDir, chapters, cancellationToken);
            }

            await WriteMappingCsvAsync(Path.Combine(stagingDir, "剪辑对照.csv"), mappings, cancellationToken);

            sw.Stop();
            var finalMediaPath = Path.Combine(finalDir, Path.GetFileName(stagedMediaPath));
            var report = new JobExecutionReport(
                InputPath: request.Analysis.InputPath,
                OutputPath: finalMediaPath,
                OutputDirectory: finalDir,
                OutputDurationSeconds: Math.Round(mappings.LastOrDefault()?.OutputEnd ?? 0, 3),
                ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 2),
                SpeechReviewStatus: reviewStatus,
                RemainingSpeechCount: remainingFindings.Count,
                AudioPayloadUnchanged: exported.AudioPayloadUnchanged,
                VideoPayloadUnchanged: exported.VideoPayloadUnchanged,
                Mappings: mappings,
                ProgramMenu: chapters);

            var fullReportPayload = new ExportValidationReportDocument(
                Report: report,
                Strictness: settings.Strictness.ToString(),
                ContextAnticipation: settings.EnableContextAnticipation,
                DecodeValidation: decodeCheck,
                StreamVerifications: exported.StreamVerifications);

            await File.WriteAllTextAsync(
                Path.Combine(stagingDir, "校验报告.json"),
                JsonSerializer.Serialize(fullReportPayload, WorkerReportJsonContext.Pretty.ExportValidationReportDocument),
                Encoding.UTF8,
                cancellationToken);

            // 保留场景缓存，后续导出只需按需复查局部窗口。
            Directory.Move(stagingDir, finalDir);
            _ = TaskCacheManager.PurgeHeavyScratchFiles(settings.CacheDirectory, cacheDir, removeSceneAnalysis: false);

            sink.OnProgress(new PipelineProgressEvent(
                PipelinePhase.GenerateProgramMenu, 4, "导出完成", finalMediaPath, 100));
            sink.OnMediaReady(report);
            return report;
        }
        catch
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            throw;
        }
    }

    private async Task<SpeechScanResult> RunSpeechScanStageAsync(
        float[] pcm,
        double totalDuration,
        ClipSettings settings,
        IJobEventSink sink,
        CancellationToken cancellationToken)
    {
        var allVad = new List<TimeInterval>();
        var vadSw = Stopwatch.StartNew();
        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.SpeechRecognition, 5, "加载 Silero VAD 语音检测模型", "正在初始化本地 ONNX 推理会话…", 22));
        sink.OnLog("正在加载 Silero VAD 语音活动检测模型…");
        await using (var vad = _inferenceFactory.CreateVadDetector(settings))
        {
            var vadProgress = new ThrottledProgress(p =>
            {
                var ratio = p.Done / (double)Math.Max(1, p.Total);
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.SpeechRecognition, 5, "执行语音活动检测 (Silero VAD)", $"已检测 {ratio * 100.0:0}%（{p.Done:N0} / {p.Total:N0} 帧）",
                    22.0 + 5.0 * ratio, WorkDone: p.Done, WorkTotal: p.Total));
            });
            var vadResult = await vad.DetectSpeechAsync(pcm, new VadOptions(), vadProgress, cancellationToken);
            allVad.AddRange(vadResult);
        }
        vadSw.Stop();
        sink.OnLog($"Silero VAD 扫描完成：检出 {allVad.Count} 个语音活动片段（耗时 {vadSw.Elapsed.TotalSeconds:0.1}s）。");

        var accepted = new List<SpeechSegment>();
        var uncertain = new List<SpeechSegment>();
        var resolvedLang = settings.Language;
        var speechModelLabel = settings.SpeechModel switch
        {
            SpeechModelId.WhisperLargeV3 => "Whisper large-v3",
            SpeechModelId.WhisperLargeV3Turbo => "Whisper large-v3-turbo",
            SpeechModelId.Qwen3Asr17B => "Qwen3-ASR-1.7B",
            _ => settings.SpeechModel.ToString()
        };

        sink.OnProgress(new PipelineProgressEvent(
            PipelinePhase.SpeechRecognition, 5, $"加载语音识别模型 ({speechModelLabel})", "正在载入本地权重并初始化加速后端…", 27));
        sink.OnLog($"正在加载语音识别模型：{speechModelLabel}…");

        await using (var recognizer = _inferenceFactory.CreateSpeechRecognizer(settings.SpeechModel, settings))
        {
            if (string.Equals(resolvedLang, "auto", StringComparison.OrdinalIgnoreCase))
            {
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.SpeechRecognition, 5, $"自动检测语音语言 ({speechModelLabel})", "分析音频前段采样以确定语种…", 28));
                var detected = await recognizer.DetectLanguageAsync(pcm, cancellationToken);
                resolvedLang = detected.LanguageCode;
                sink.OnLog($"自动识别语言：{resolvedLang}{detected.Detail}");

                if (settings.ConfirmDetectedLanguage)
                {
                    var confirmation = await sink.RequestLanguageConfirmationAsync(
                        new LanguageConfirmationRequest(resolvedLang, detected.Detail),
                        cancellationToken);
                    if (!confirmation.Confirmed)
                        throw new OperationCanceledException("用户取消了语言确认。");
                    resolvedLang = confirmation.SelectedLanguage;
                }
            }

            // Pass 1: VAD 切片 + Pass 2: 28s 连续覆盖切片
            var continuousClips = BuildSlidingWindows(totalDuration, 28.0, 28.0);
            IReadOnlyList<SpeechSegment> vadSegs = [];
            if (allVad.Count > 0)
            {
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.SpeechRecognition, 5, $"识别人声片段 ({speechModelLabel} · Pass 1)", $"VAD 片段 0 / {allVad.Count}", 29, WorkDone: 0, WorkTotal: allVad.Count));
                var pass1Progress = new ThrottledProgress(p =>
                    sink.OnProgress(new PipelineProgressEvent(
                        PipelinePhase.SpeechRecognition, 5, $"识别人声片段 ({speechModelLabel} · Pass 1)", $"VAD 片段 {p.Done} / {p.Total}",
                        29.0 + 9.0 * p.Done / Math.Max(1, p.Total), WorkDone: p.Done, WorkTotal: p.Total)));
                vadSegs = await recognizer.TranscribeClipsAsync(pcm, allVad, resolvedLang, 0.0, pass1Progress, cancellationToken);
                sink.OnLog($"语音转写 Pass 1（VAD {allVad.Count} 段）完成，检出 {vadSegs.Count} 条文本。");
            }

            sink.OnProgress(new PipelineProgressEvent(
                PipelinePhase.SpeechRecognition, 5, $"连续扫描全片语音 ({speechModelLabel} · Pass 2)", $"切片 0 / {continuousClips.Count}", 38, WorkDone: 0, WorkTotal: continuousClips.Count));
            var pass2Progress = new ThrottledProgress(p =>
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.SpeechRecognition, 5, $"连续扫描全片语音 ({speechModelLabel} · Pass 2)", $"切片 {p.Done} / {p.Total}",
                    38.0 + 10.0 * p.Done / Math.Max(1, p.Total), WorkDone: p.Done, WorkTotal: p.Total)));
            var contSegs = await recognizer.TranscribeClipsAsync(pcm, continuousClips, resolvedLang, 0.0, pass2Progress, cancellationToken);
            sink.OnLog($"语音转写 Pass 2（连续扫描 {continuousClips.Count} 段）完成，检出 {contSegs.Count} 条文本。");

            foreach (var seg in vadSegs)
            {
                if (SpeechQualityRules.IsPlausibleSpeech(seg, allVad, continuousPass: false))
                    accepted.Add(seg);
                else if (seg.End > seg.Start && !string.IsNullOrWhiteSpace(seg.Text))
                    uncertain.Add(seg);
            }

            foreach (var seg in contSegs)
            {
                if (SpeechQualityRules.IsPlausibleSpeech(seg, allVad, continuousPass: true))
                    accepted.Add(seg);
                else if (seg.End > seg.Start && !string.IsNullOrWhiteSpace(seg.Text))
                    uncertain.Add(seg);
            }
        }

        var spoken = SpeechQualityRules.BuildWordIntervals(accepted);
        return new SpeechScanResult(resolvedLang, settings.SpeechModel.ToString(), accepted, uncertain, spoken, IntervalMath.Merge(allVad));
    }

    private sealed class ThrottledProgress(Action<(int Done, int Total)> callback, int minIntervalMs = 250) : IProgress<(int Done, int Total)>
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private long _lastMs = -10000;

        public void Report((int Done, int Total) value)
        {
            var now = _sw.ElapsedMilliseconds;
            if (value.Done <= 1 || value.Done >= value.Total || now - _lastMs >= minIntervalMs)
            {
                _lastMs = now;
                callback(value);
            }
        }
    }

    private async Task<(
        List<SceneWindowEvidence> SceneWindows,
        List<TimeInterval> ConfirmedWhispers,
        List<TimeInterval> ConfirmedDrinking,
        List<TimeInterval> ConfirmedTransitions)>
        RunClapSceneStageAsync(
            float[] pcm,
            IReadOnlyList<AcousticWindowRecord> astRecords,
            IReadOnlyDictionary<TimeInterval, AcousticWindowRecord> probes,
            IReadOnlyList<TimeInterval> whisperWindows,
            IReadOnlyDictionary<TransitionCandidate, List<TimeInterval>> transitionWindows,
            ClipSettings settings,
            IJobEventSink sink,
            CancellationToken cancellationToken)
    {
        // 汇总所有配置了 CLAP Prompt 的场景提示词（一次性由 Text Tower 编码并缓存）
        var promptGroups = SceneCatalog.All.Where(d => d.ClapPrompts.Count > 0).ToList();
        var flatPrompts = promptGroups.SelectMany(g => g.ClapPrompts).ToList();

        var liveIntervals = astRecords.Where(r => !r.Quiet).Select(r => new TimeInterval(r.Start, r.End))
            .Concat(whisperWindows).Concat(transitionWindows.Values.SelectMany(w => w)).Distinct().ToList();

        IReadOnlyList<float[]> scoreRows;
        await using (var matcher = _inferenceFactory.CreateSemanticMatcher(settings))
        {
            var progress = new ThrottledProgress(p =>
                sink.OnProgress(new PipelineProgressEvent(
                    PipelinePhase.SceneSemanticClassification, 5, "运行 CLAP 细分场景语义匹配",
                    $"窗口 {p.Done}/{p.Total}", 70 + 20.0 * p.Done / Math.Max(1, p.Total),
                    WorkDone: p.Done, WorkTotal: p.Total)));

            scoreRows = liveIntervals.Count > 0
                ? await matcher.ScorePromptsAsync(pcm, liveIntervals, flatPrompts, progress, cancellationToken)
                : [];
        }

        var scoresBySpan = new Dictionary<TimeInterval, Dictionary<SceneCategory, float>>();
        for (var i = 0; i < liveIntervals.Count; i++)
        {
            var row = scoreRows[i];
            var map = new Dictionary<SceneCategory, float>();
            var cursor = 0;
            foreach (var group in promptGroups)
            {
                var maxScore = 0f;
                for (var p = 0; p < group.ClapPrompts.Count && cursor + p < row.Length; p++)
                {
                    if (row[cursor + p] > maxScore) maxScore = row[cursor + p];
                }

                map[group.Category] = maxScore;
                cursor += group.ClapPrompts.Count;
            }

            scoresBySpan[liveIntervals[i]] = map;
        }

        var sceneWindows = new List<SceneWindowEvidence>(astRecords.Count);
        var whisperProbes = new List<WhisperProbeRow>();
        var drinkingProbes = new List<DrinkingProbeRow>();

        foreach (var r in astRecords)
        {
            var catMap = scoresBySpan.TryGetValue(new TimeInterval(r.Start, r.End), out var found)
                ? found
                : new Dictionary<SceneCategory, float>();
            sceneWindows.Add(new SceneWindowEvidence(r.Start, r.End, r, catMap));

            var sem = MapToLegacySemanticScores(catMap, r.Container);
            if (WhisperSceneVerifier.IsAcousticCandidate(r))
            {
                whisperProbes.Add(new WhisperProbeRow(r, sem, HasWhisperContext: true));
            }

            // 开瓶、喝水、吞咽采用不同证据，避免一次吞咽同时满足三项判断。
            drinkingProbes.Add(new DrinkingProbeRow(r.Start, r.End, r.Quiet, sem));
        }

        var whisperContexts = IntervalMath.Merge(
            whisperProbes.Where(WhisperSceneVerifier.IsPositiveWhisper).Select(w => new TimeInterval(w.Acoustic.Start, w.Acoustic.End)));
        var fineRows = whisperWindows.Select(w => new WhisperProbeRow(probes[w],
            MapToLegacySemanticScores(scoresBySpan[w]), HasWhisperContext: true)).ToList();
        var confirmedWhispers = WhisperSceneVerifier.ConfirmRegions(fineRows, whisperContexts);
        var (confirmedDrinking, _) = DrinkingSceneVerifier.VerifySequences(drinkingProbes);

        // 对频谱突降候选执行声学 + 语义确认
        var confirmedTransitions = new List<TimeInterval>();
        foreach (var (candidate, windows) in transitionWindows)
        {
            var evidence = windows.Select(w => (probes[w], MapToLegacySemanticScores(scoresBySpan[w]))).ToList();
            if (TransitionResidueVerifier.Decide(evidence).Kind == TransitionDecisionKind.RemoveResidue)
                confirmedTransitions.Add(new TimeInterval(candidate.Start, candidate.End));
        }

        return (sceneWindows, confirmedWhispers, confirmedDrinking, IntervalMath.Merge(confirmedTransitions));
    }

    private async Task<SceneExportSelection> ExcludeMusicLeaksAsync(SceneExportRequest request, string analysisWav,
        IJobEventSink sink, CancellationToken ct)
    {
        var candidates = SceneBoundaryPlanner.MusicReviewCandidates(request.Analysis, request.Selection, request.Settings);
        if (candidates.Count == 0) return request.Selection;
        sink.OnProgress(new(PipelinePhase.BuildExportPlan, 4, "复查背景音乐附近的短片段", $"共 {candidates.Count} 段", 20));
        var excluded = new List<TimeInterval>();
        try
        {
            await using var ast = _inferenceFactory.CreateAcousticClassifier(request.Settings);
            foreach (var batch in candidates.Chunk(32))
            {
                ct.ThrowIfCancellationRequested();
                var (pcm, windows) = WavAudioIo.ReadMonoWindows16k(analysisWav, batch, ct);
                var rows = await ast.ClassifyWindowsAsync(pcm, windows, null, ct);
                for (var i = 0; i < batch.Length; i++)
                    if (AcousticEventRules.IsMusicDominant(rows[i])) excluded.Add(batch[i]);
            }
        }
        catch (FileNotFoundException ex) when (File.Exists(analysisWav))
        {
            sink.OnLog($"缺少 AST 模型，已跳过背景音乐复查，沿用场景缓存。{ex.Message}");
            return request.Selection;
        }

        sink.OnLog($"背景音乐复查共 {candidates.Count} 段，排除 {excluded.Count} 段。");
        if (excluded.Count == 0) return request.Selection;
        var ids = request.Selection.ExcludeSegmentIds.ToHashSet(StringComparer.Ordinal);
        var cursor = 0;
        foreach (var s in request.Selection.ResolveSelectedSegments(request.Analysis))
        {
            while (cursor < excluded.Count && excluded[cursor].End <= s.Start) cursor++;
            if (cursor == excluded.Count) break;
            if (s.End > excluded[cursor].Start) ids.Add(s.Id);
        }
        return request.Selection with { ExcludeSegmentIds = ids };
    }

    private async Task<(ReviewOutcome Status, List<SpeechSegment> Findings)> RunCandidateReviewPassAsync(
        string candidateMediaPath,
        string language,
        string reviewCacheDir,
        ClipSettings settings,
        CancellationToken cancellationToken)
    {
        var candidateMedia = _mediaInspector.Inspect(candidateMediaPath, OutputKind.AudioOnly);
        var reviewWav = await _audioExtractor.ExtractAnalysisWavAsync(candidateMedia, reviewCacheDir, cancellationToken);
        var (pcm, _) = WavAudioIo.ReadAnalysis(reviewWav, FrameSamples, includeLevels: false, cancellationToken: cancellationToken);
        var duration = pcm.Length / (double)AnalysisSampleRate;

        var clips = BuildSlidingWindows(duration, 28.0, 26.0);
        var findings = new List<SpeechSegment>();

        await using var reviewer = _inferenceFactory.CreateSpeechRecognizer(settings.ReviewModel, settings);
        var segments = await reviewer.TranscribeClipsAsync(pcm, clips, language, 0.0, null, cancellationToken);
        foreach (var seg in segments)
        {
            if (SpeechQualityRules.IsPlausibleSpeech(seg, [], continuousPass: true))
            {
                findings.Add(seg);
            }
        }

        findings = SpeechQualityRules.ConsolidateReviewRepetitions(findings);
        var status = findings.Count == 0 ? ReviewOutcome.Passed : ReviewOutcome.NeedsReview;
        return (status, findings);
    }

    private static SemanticWindowScores MapToLegacySemanticScores(IReadOnlyDictionary<SceneCategory, float> map, float container = 0)
    {
        float Get(SceneCategory c) => map.GetValueOrDefault(c, 0f);
        float MaxOf(params SceneCategory[] cats)
        {
            var m = 0f;
            foreach (var c in cats) m = MathF.Max(m, Get(c));
            return m;
        }

        var mouth = MaxOf(SceneCategory.EarLicking, SceneCategory.MouthClicks, SceneCategory.MouthSuction,
            SceneCategory.Kissing, SceneCategory.EatingCrunching);
        var surface = MaxOf(
            SceneCategory.EarCleaning,
            SceneCategory.EarBlowing,
            SceneCategory.EarMassage,
            SceneCategory.Brushing,
            SceneCategory.PropVibration,
            SceneCategory.PropFriction,
            SceneCategory.RubbingScratching,
            SceneCategory.Crinkling,
            SceneCategory.WritingPageTurn,
            SceneCategory.ScissorsHaircut,
            SceneCategory.SprayingFizz);
        var breakMax = MaxOf(
            SceneCategory.DrinkingBreak,
            SceneCategory.VapingAirflow,
            SceneCategory.LoudLaughter,
            SceneCategory.SuddenImpact,
            SceneCategory.CoughSneeze,
            SceneCategory.AlertNotification,
            SceneCategory.ChairMicHandling,
            SceneCategory.KeyboardMouse,
            SceneCategory.SingingHumming);

        return new SemanticWindowScores(
            Mouth: mouth,
            Surface: surface,
            Tapping: Get(SceneCategory.Tapping),
            Heartbeat: Get(SceneCategory.Heartbeat),
            Speech: MathF.Max(Get(SceneCategory.Chatting), Get(SceneCategory.SingingHumming)),
            WhisperAsmr: Get(SceneCategory.Whispering),
            NormalSpeech: MathF.Max(Get(SceneCategory.Chatting), Get(SceneCategory.SingingHumming)),
            Break: breakMax,
            Other: MaxOf(SceneCategory.BackgroundMusic, SceneCategory.FanAmbientNoise, SceneCategory.SilenceOrNoise, SceneCategory.AlertNotification, SceneCategory.KeyboardMouse),
            Background: MathF.Max(Get(SceneCategory.SilenceOrNoise), Get(SceneCategory.FanAmbientNoise)),
            BottleCap: container,
            Drinking: Get(SceneCategory.DrinkingBreak),
            Swallow: Get(SceneCategory.Swallowing),
            Handling: MathF.Max(Get(SceneCategory.Crinkling), Get(SceneCategory.ChairMicHandling)),
            Water: MathF.Max(Get(SceneCategory.WaterLiquid), Get(SceneCategory.SprayingFizz)));
    }

    private static IEnumerable<TimeInterval> WindowsWithin(TimeInterval region, double width, double step) =>
        BuildSlidingWindows(region.Duration, width, step)
            .Select(w => new TimeInterval(region.Start + w.Start, Math.Min(region.End, region.Start + w.End)));

    private static List<TimeInterval> BuildTransitionWindows(TransitionCandidate candidate, double duration)
    {
        if (candidate.Start <= 0 || candidate.End >= duration) return [];
        return [
            new(Math.Max(0, candidate.Start - 2), candidate.Start),
            new(candidate.End, Math.Min(duration, candidate.End + 2)),
            .. WindowsWithin(new TimeInterval(candidate.Start, candidate.End), 3, 1)
        ];
    }

    private static List<TimeInterval> BuildSlidingWindows(double duration, double width, double step)
    {
        var list = new List<TimeInterval>();
        if (duration <= 0) return list;

        for (var t = 0.0; t < duration; t += step)
        {
            var end = Math.Min(duration, t + width);
            if (end - t >= 0.4)
            {
                list.Add(new TimeInterval(t, end));
            }

            if (end >= duration) break;
        }

        return list;
    }

    private static string ShortenSafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "asmr";
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private static string AllocateUniqueDirectory(string rootDir, string baseFolderName)
    {
        var candidate = Path.Combine(rootDir, baseFolderName);
        if (!Directory.Exists(candidate)) return candidate;
        for (var i = 2; i < 1000; i++)
        {
            var next = Path.Combine(rootDir, $"{baseFolderName}-{i}");
            if (!Directory.Exists(next)) return next;
        }

        return Path.Combine(rootDir, $"{baseFolderName}-{Guid.NewGuid():N}"[..8]);
    }

    private static async Task WriteMappingCsvAsync(string path, IReadOnlyList<ClipSegmentMapping> mappings, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine("index,source_start,source_end,output_start,output_end,duration");
        for (var i = 0; i < mappings.Count; i++)
        {
            var m = mappings[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"{i + 1},{m.SourceStart:0.000},{m.SourceEnd:0.000},{m.OutputStart:0.000},{m.OutputEnd:0.000},{m.OutputEnd - m.OutputStart:0.000}");
        }

        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true), ct);
    }

    private static async Task WriteReviewFindingsCsvAsync(string path, IReadOnlyList<SpeechSegment> findings, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine("start,end,text,backend,issue");
        foreach (var f in findings)
        {
            var text = f.Text.Replace("\"", "\"\"");
            var issue = (f.AlignmentIssue ?? string.Empty).Replace("\"", "\"\"");
            sb.AppendLine(CultureInfo.InvariantCulture, $"{f.Start:0.00},{f.End:0.00},\"{text}\",{f.Backend},\"{issue}\"");
        }

        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true), ct);
    }
}
