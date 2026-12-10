using System.IO.Compression;
using System.Text;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Inference.Abstractions;
using Whisper.net;

namespace ASCliper.Inference.Whisper;

/// <summary>
/// 基于 Whisper.net (whisper.cpp GGML) 的纯 C# 语音识别器。
/// 支持 CUDA12 / Vulkan / CPU 自动路由、语言自动检测与 Token/DTW 词级时间戳。
/// </summary>
public sealed class WhisperSpeechRecognizer : ISpeechRecognizer
{
    private readonly string _modelPath;
    private readonly ExecutionBackendPreference _devicePreference;
    private WhisperFactory? _factory;

    public WhisperSpeechRecognizer(string modelPath, ExecutionBackendPreference devicePreference)
    {
        _modelPath = modelPath;
        _devicePreference = devicePreference;
    }

    public string BackendName => "whisper.net";

    private WhisperFactory EnsureFactoryLoaded()
    {
        if (_factory is not null)
            return _factory;

        if (!File.Exists(_modelPath))
            throw new FileNotFoundException($"Whisper GGML 模型尚未安装：{_modelPath}", _modelPath);

        WhisperRuntimeConfigurator.Configure(_devicePreference);

        var options = new WhisperFactoryOptions
        {
            UseGpu = _devicePreference != ExecutionBackendPreference.Cpu,
            UseFlashAttention = _devicePreference != ExecutionBackendPreference.Cpu
        };

        _factory = WhisperFactory.FromPath(_modelPath, options);
        return _factory;
    }

    public Task<LanguageDetectionResult> DetectLanguageAsync(
        ReadOnlyMemory<float> pcm16k,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var factory = EnsureFactoryLoaded();
        using var processor = factory.CreateBuilder()
            .WithLanguage("auto")
            .Build();

        // Whisper 语言检测最多取前 30 秒窗口（或由上层传入 VAD 过滤后的语段）
        var sampleCount = Math.Min(pcm16k.Length, 16000 * 30);
        var (language, probability) = processor.DetectLanguageWithProbability(pcm16k.Span[..sampleCount]);
        var code = string.IsNullOrWhiteSpace(language) ? "auto" : language;
        return Task.FromResult(new LanguageDetectionResult(
            LanguageCode: code,
            Confidence: probability,
            Detail: $"（置信度 {probability:P0}）"));
    }

    public async Task<IReadOnlyList<SpeechSegment>> TranscribeClipsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> clips,
        string? languageCode,
        double timelineOffsetSeconds,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        if (clips.Count == 0) return [];

        var factory = EnsureFactoryLoaded();
        var builder = factory.CreateBuilder()
            .WithTokenTimestamps()
            .WithProbabilities()
            .WithTemperature(0f)
            .WithNoContext();

        if (!string.IsNullOrWhiteSpace(languageCode) && !string.Equals(languageCode, "auto", StringComparison.OrdinalIgnoreCase))
        {
            builder = builder.WithLanguage(languageCode);
        }
        else
        {
            builder = builder.WithLanguageDetection();
        }

        await using var processor = builder.Build();
        var results = new List<SpeechSegment>();

        for (var i = 0; i < clips.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = clips[i];
            var startSample = Math.Clamp((int)Math.Round(clip.Start * 16000), 0, pcm16k.Length);
            var endSample = Math.Clamp((int)Math.Round(clip.End * 16000), startSample, pcm16k.Length);

            if (endSample - startSample < 1600)
            {
                progress?.Report((i + 1, clips.Count));
                continue;
            }

            var slice = pcm16k.Slice(startSample, endSample - startSample);
            var baseOffset = timelineOffsetSeconds + clip.Start;

            await foreach (var seg in processor.ProcessAsync(slice, cancellationToken))
            {
                var words = BuildWordTimestamps(seg, baseOffset);
                var text = seg.Text.Trim();
                var compressionRatio = ComputeZlibCompressionRatio(text);
                var avgLogProb = seg.Probability > 1e-6f ? Math.Log(seg.Probability) : -9.0;

                results.Add(new SpeechSegment(
                    Text: text,
                    Start: baseOffset + seg.Start.TotalSeconds,
                    End: baseOffset + seg.End.TotalSeconds,
                    Backend: BackendName,
                    Language: seg.Language,
                    Words: words,
                    AvgLogProb: avgLogProb,
                    CompressionRatio: compressionRatio,
                    NoSpeechProbability: seg.NoSpeechProbability));
            }

            progress?.Report((i + 1, clips.Count));
        }

        return results;
    }

    private static List<WordTimestamp> BuildWordTimestamps(SegmentData segment, double baseOffset)
    {
        var words = new List<WordTimestamp>();
        if (segment.Tokens is null || segment.Tokens.Length == 0)
        {
            return words;
        }

        foreach (var token in segment.Tokens)
        {
            if (string.IsNullOrWhiteSpace(token.Text) || token.Text.StartsWith("[_", StringComparison.Ordinal))
            {
                continue;
            }

            var start = baseOffset + token.Start / 100.0;
            var end = baseOffset + token.End / 100.0;
            if (end > start)
            {
                words.Add(new WordTimestamp(token.Text, start, end, token.Probability));
            }
        }

        return words;
    }

    public static double ComputeZlibCompressionRatio(string text)
    {
        if (string.IsNullOrEmpty(text)) return 1.0;
        var utf8 = Encoding.UTF8.GetBytes(text);
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(utf8);
        }

        return (double)utf8.Length / Math.Max(1, ms.Length);
    }

    public ValueTask DisposeAsync()
    {
        _factory?.Dispose();
        _factory = null;
        return ValueTask.CompletedTask;
    }
}
