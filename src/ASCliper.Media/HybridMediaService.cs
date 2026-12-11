using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;

namespace ASCliper.Media;

/// <summary>
/// 混合媒体服务门面：
/// 优先使用进程内 FFmpeg.AutoGen 7.1 Shared DLL 执行探测与包级无损复制；
/// 若运行环境仅提供 ffmpeg.exe，则透明回退至 FfmpegCliMediaEngine，并在导出后统一执行完整解码校验。
/// </summary>
public sealed class HybridMediaService : IMediaInspector, IAudioAnalysisExtractor, IMediaExporter, IMediaDecodeValidator
{
    private readonly FfmpegMediaInspector _nativeInspector = new();
    private readonly FfmpegNativePacketEngine _nativePacketEngine = new();
    private readonly FfmpegCliMediaEngine _cliEngine;
    private readonly string? _ffmpegBinDirectory;

    public HybridMediaService(string? ffmpegExecutablePath = null)
    {
        _cliEngine = new FfmpegCliMediaEngine(ffmpegExecutablePath);
        _ffmpegBinDirectory = string.IsNullOrWhiteSpace(ffmpegExecutablePath)
            ? null
            : Path.GetDirectoryName(Path.GetFullPath(ffmpegExecutablePath));
    }

    public MediaInspection Inspect(string inputPath, OutputKind outputKind)
    {
        if (FfmpegRuntimeLoader.TryInitialize(out _, _ffmpegBinDirectory))
        {
            return _nativeInspector.Inspect(inputPath, outputKind);
        }

        return _cliEngine.Inspect(inputPath, outputKind);
    }

    public Task<string> ExtractAnalysisWavAsync(
        MediaInspection inspection,
        string cacheDirectory,
        CancellationToken cancellationToken) =>
        _cliEngine.ExtractAnalysisWavAsync(inspection, cacheDirectory, cancellationToken);

    private bool CanCopyNative(MediaInspection media, ClipSettings settings) =>
        !settings.EdgeFadeEnabled && !settings.JoinFadeEnabled && settings.AudioOutputCodec == AudioOutputCodec.Source
        && (!media.HasVideo || settings.VideoCutMode == VideoCutMode.Copy)
        && FfmpegRuntimeLoader.TryInitialize(out _, _ffmpegBinDirectory);

    public string ResolveOutputExtension(MediaInspection media, ClipSettings settings)
    {
        if (media.HasVideo && settings.VideoCutMode == VideoCutMode.Copy &&
            !FfmpegRuntimeLoader.TryInitialize(out _, _ffmpegBinDirectory))
            throw new InvalidOperationException(FfmpegCliMediaEngine.VideoCopyRequiresShared);
        return CanCopyNative(media, settings) ? media.RecommendedExtension : _cliEngine.ResolveOutputExtension(media, settings);
    }

    public async Task<MediaExportResult> ExportCandidateAsync(
        MediaInspection inspection,
        IReadOnlyList<TimeInterval> keepIntervals,
        string destinationPath,
        ClipSettings settings,
        CancellationToken cancellationToken, Action<string, double>? onProgress = null)
    {
        if (CanCopyNative(inspection, settings))
        {
            return _nativePacketEngine.CopyPacketsLossless(inspection.InputPath, destinationPath, inspection, keepIntervals, cancellationToken, onProgress);
        }

        if (inspection.HasVideo && settings.VideoCutMode == VideoCutMode.Copy &&
            FfmpegRuntimeLoader.TryInitialize(out _, _ffmpegBinDirectory))
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath))!;
            Directory.CreateDirectory(directory);
            var videoPath = Path.Combine(directory, $".ascliper-video-{Guid.NewGuid():N}{inspection.RecommendedExtension}");
            try
            {
                var video = _nativePacketEngine.CopyPacketsLossless(inspection.InputPath, videoPath, inspection, keepIntervals,
                    cancellationToken, (title, f) => onProgress?.Invoke(title, f * .5), videoOnly: true);
                var audio = await _cliEngine.MuxCopiedVideoAsync(inspection, videoPath, video.ActualKeepIntervals, destinationPath,
                    settings, cancellationToken, f => onProgress?.Invoke("处理音频并封装原画面", .5 + f * .45));
                onProgress?.Invoke("核对成片视频原包", .95);
                var check = FfmpegNativePacketEngine.ReadBackStreams(destinationPath, new() { [0] = video.StreamVerifications.Single() },
                    cancellationToken, f => onProgress?.Invoke("核对成片视频原包", .95 + f * .05)).Single();
                return new MediaExportResult(video.ActualKeepIntervals, [audio, check], false, check.IsPacketLevelVerified);
            }
            finally { File.Delete(videoPath); }
        }

        return await _cliEngine.ExportCandidateAsync(inspection, keepIntervals, destinationPath, settings, cancellationToken, onProgress);
    }

    public Task<DecodeValidationResult> ValidateFullDecodeAsync(string mediaPath, CancellationToken cancellationToken,
        Action<double>? onMediaSeconds = null) =>
        _cliEngine.ValidateFullDecodeAsync(mediaPath, cancellationToken, onMediaSeconds);
}
