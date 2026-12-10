using ASCliper.Core.Domain;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using ASCliper.Media;

namespace ASCliper.Worker;

public sealed partial class ClipPipelineCoordinator
{
    private async Task<SceneAnalysisResult> SupplementScenesAsync(SceneAnalysisRequest request, IJobEventSink sink,
        CancellationToken ct)
    {
        var settings = request.Settings;
        sink.OnProgress(new(PipelinePhase.InspectAndExtractAudio, 3, "核对素材与旧缓存", "", 1));
        var fp = TaskCacheManager.ComputeMediaFingerprint(request.InputPath);
        var directory = Path.Combine(settings.CacheDirectory, fp);
        using var cacheLock = TaskCacheManager.AcquireLock(directory);
        var (original, patch) = await TaskCacheManager.ReadSceneCacheAsync(directory, fp, ct)
            ?? throw new InvalidOperationException("未找到与当前素材匹配的场景缓存。补跑已停止，未启动全片分析。");
        original = original with { InputPath = request.InputPath };
        if (original.CatalogRevision >= SceneSupplement.CurrentRevision || patch.Complete)
        {
            var cached = patch.Apply(original);
            sink.OnProgress(new(PipelinePhase.SceneTimelineSynthesis, 3, "已从缓存恢复全部分类", "无需重复推理", 100));
            sink.OnAnalysisReady(cached);
            return cached;
        }

        var candidates = original.Segments.Where(SceneSupplement.IsCandidate).ToArray();
        sink.OnLog($"复用原时间轴 {original.Segments.Count} 段。只检查 {candidates.Length} 个候选段，已处理 {patch.Processed} 段。");
        if (patch.Processed < candidates.Length)
        {
            sink.OnProgress(new(PipelinePhase.InspectAndExtractAudio, 3, "准备补跑所需的分析音轨", "复用语音和声学识别结果", 5));
            var media = _mediaInspector.Inspect(request.InputPath, settings.OutputKind);
            var wav = await _audioExtractor.ExtractAnalysisWavAsync(media, directory, ct);
            var prompts = SceneSupplement.Added.SelectMany(c => SceneCatalog.Get(c).ClapPrompts).ToArray();
            await using var matcher = _inferenceFactory.CreateSemanticMatcher(settings);
            while (patch.Processed < candidates.Length)
            {
                ct.ThrowIfCancellationRequested();
                var batch = candidates.AsSpan(patch.Processed, Math.Min(32, candidates.Length - patch.Processed)).ToArray();
                var windows = batch.Select(s => SceneSupplement.Windows(s).ToArray()).ToArray();
                var source = windows.SelectMany(w => w).ToArray();
                var (pcm, compact) = WavAudioIo.ReadMonoWindows16k(wav, source, ct);
                if (compact.Where((w, i) => Math.Abs(w.Duration - source[i].Duration) > .01).Any())
                    throw new InvalidDataException("分析音轨不完整，补跑已暂停。原场景缓存未被修改。");
                var progress = new ThrottledProgress(p =>
                {
                    var fraction = (patch.Processed + batch.Length * p.Done / (double)p.Total) / candidates.Length;
                    sink.OnProgress(new(PipelinePhase.SceneSemanticClassification, 3, "补跑 4 类声音（CLAP）",
                        $"已保存 {patch.Processed:N0} / {candidates.Length:N0} 段 · 本批窗口 {p.Done} / {p.Total}", 10 + 87 * fraction));
                });
                progress.Report((0, compact.Count));
                var rows = await matcher.ScorePromptsAsync(pcm, compact, prompts, progress, ct);
                if (rows.Count != compact.Count || rows.Any(r => r.Length != prompts.Length || r.Any(v => !float.IsFinite(v))))
                    throw new InvalidDataException("补充分类模型返回的窗口或分数无效。");
                int cursor = 0;
                for (var i = 0; i < batch.Length; i++)
                {
                    var change = ResolveNewLabel(batch[i], rows, cursor, windows[i].Length);
                    if (change is not null) patch.Updates.Add(change);
                    cursor += windows[i].Length;
                }
                patch = patch with { Processed = patch.Processed + batch.Length };
                await TaskCacheManager.WriteSupplementAsync(directory, patch, ct);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (TaskCacheManager.ComputeMediaFingerprint(request.InputPath) != fp)
            throw new InvalidOperationException("补跑期间源文件已更改，未发布补跑结果。");
        patch = patch with { Complete = true };
        var result = patch.Apply(original);
        await TaskCacheManager.WriteSupplementAsync(directory, patch, ct);
        var summary = $"已复用 {original.Segments.Count} 段，更新 {patch.Updates.Count} 个标签";
        sink.OnLog(summary);
        sink.OnProgress(new(PipelinePhase.SceneTimelineSynthesis, 3, "新增分类已保存", summary, 100));
        sink.OnAnalysisReady(result);
        return result;
    }

    private static SceneLabelUpdate? ResolveNewLabel(SceneSegment segment, IReadOnlyList<float[]> rows,
        int start, int count)
    {
        // 同一类别的多个描述取最高分，再按原片段平均。旧版语义标签置信度含固定偏移，
        // 只对有可比较依据的标签还原该分数，候选之外的片段保持原标签。
        var scores = new float[SceneSupplement.Added.Length];
        for (var w = start; w < start + count; w++)
        {
            var cursor = 0;
            for (var c = 0; c < scores.Length; c++)
            {
                var peak = 0f;
                foreach (var _ in SceneCatalog.Get(SceneSupplement.Added[c]).ClapPrompts)
                    peak = Math.Max(peak, rows[w][cursor++]);
                scores[c] += peak / count;
            }
        }
        var best = Array.IndexOf(scores, scores.Max());
        var score = scores[best];
        scores[best] = 0;
        var oldScore = segment.Category switch
        {
            SceneCategory.MixedAsmr => segment.Confidence - .25f,
            SceneCategory.Uncertain => segment.Confidence,
            _ => segment.Confidence - .30f
        };
        if (score < .33f || score < oldScore + .02f || score < scores.Max() + .015f) return null;
        return new(segment.Id, SceneSupplement.Added[best], Math.Min(1f, score));
    }
}
