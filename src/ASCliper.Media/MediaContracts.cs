using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Planning;

namespace ASCliper.Media;

public sealed record MediaInspection(
    string InputPath,
    bool HasVideo,
    int AudioStreamIndex,
    int? VideoStreamIndex,
    int AudioTrackCount,
    string AudioCodec,
    int SampleRate,
    int Channels,
    string? VideoCodec,
    int? Width,
    int? Height,
    double DurationSeconds,
    string RecommendedExtension)
{
    // 由导出阶段附加，底层直接复制指定区间时不做场景筛选。
    public ExportCutPolicy? CutPolicy { get; init; }
}

public sealed record PacketStreamVerification(
    string StreamType,
    string Codec,
    string PayloadSha256,
    int PacketCount,
    double OutputDurationSeconds,
    bool IsPacketLevelVerified);

public sealed record MediaExportResult(
    IReadOnlyList<TimeInterval> ActualKeepIntervals,
    IReadOnlyList<PacketStreamVerification> StreamVerifications,
    bool AudioPayloadUnchanged,
    bool VideoPayloadUnchanged);

public sealed record DecodeValidationResult(
    bool Passed,
    string FileSha256,
    long FileSizeBytes,
    string Message);

public sealed record VideoGopEntry(
    double Start,
    double End,
    int FirstPacketOrdinal,
    int StopPacketOrdinal,
    double MinPts,
    double MaxEnd);

public interface IMediaInspector
{
    MediaInspection Inspect(string inputPath, OutputKind outputKind);
}

public interface IAudioAnalysisExtractor
{
    /// <summary>
    /// 提取保留原声道的 16kHz PCM 分析 WAV。
    /// </summary>
    Task<string> ExtractAnalysisWavAsync(
        MediaInspection inspection,
        string cacheDirectory,
        CancellationToken cancellationToken);
}

public interface IMediaExporter
{
    string ResolveOutputExtension(MediaInspection media, ClipSettings settings);

    /// <summary>
    /// 依据保留区间与配置导出无损原包或单帧精确切割的候选媒体，并输出逐包/文件校验摘要。
    /// </summary>
    Task<MediaExportResult> ExportCandidateAsync(
        MediaInspection inspection,
        IReadOnlyList<TimeInterval> keepIntervals,
        string destinationPath,
        ClipSettings settings,
        CancellationToken cancellationToken,
        Action<string, double>? onProgress = null);
}

public interface IMediaDecodeValidator
{
    Task<DecodeValidationResult> ValidateFullDecodeAsync(
        string mediaPath,
        CancellationToken cancellationToken,
        Action<double>? onMediaSeconds = null);
}
