using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;

namespace ASCliper.Inference.Abstractions;

public sealed record VadOptions(
    float Threshold = 0.35f,
    int MinSpeechDurationMs = 180,
    int MinSilenceDurationMs = 350,
    int SpeechPadMs = 350,
    double MaxSpeechDurationSeconds = 28.0);

public sealed record LanguageDetectionResult(
    string LanguageCode,
    float Confidence,
    string Detail);

public interface IVadDetector : IAsyncDisposable
{
    Task<IReadOnlyList<TimeInterval>> DetectSpeechAsync(
        ReadOnlyMemory<float> pcm16k,
        VadOptions options,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<TimeInterval>> DetectSpeechAsync(
        ReadOnlyMemory<float> pcm16k,
        VadOptions options,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken) =>
        DetectSpeechAsync(pcm16k, options, cancellationToken);
}

public interface ISpeechRecognizer : IAsyncDisposable
{
    string BackendName { get; }

    Task<LanguageDetectionResult> DetectLanguageAsync(
        ReadOnlyMemory<float> pcm16k,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SpeechSegment>> TranscribeClipsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> clips,
        string? languageCode,
        double timelineOffsetSeconds,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken);
}

public sealed record WordAlignment(IReadOnlyList<WordTimestamp> Words, int TotalWords);

public interface IForcedAligner : IAsyncDisposable
{
    Task<WordAlignment> AlignAsync(
        ReadOnlyMemory<float> pcm16k,
        string transcript,
        string? languageCode,
        double clipStartOffsetSeconds,
        CancellationToken cancellationToken);
}

public interface IAcousticClassifier : IAsyncDisposable
{
    Task<IReadOnlyList<AcousticWindowRecord>> ClassifyWindowsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> windows,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken);
}

public interface ISemanticMatcher : IAsyncDisposable
{
    Task<IReadOnlyList<float[]>> ScorePromptsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> windows,
        IReadOnlyList<string> prompts,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken);
}

public interface IInferenceEngineFactory
{
    ISpeechRecognizer CreateSpeechRecognizer(SpeechModelId modelId, ClipSettings settings);
    IVadDetector CreateVadDetector(ClipSettings settings);
    IAcousticClassifier CreateAcousticClassifier(ClipSettings settings);
    ISemanticMatcher CreateSemanticMatcher(ClipSettings settings);
}
