using ASCliper.Core.Configuration;
using FFmpeg.AutoGen;

namespace ASCliper.Media;

/// <summary>
/// 基于 FFmpeg.AutoGen 的原生媒体流探测器，复刻 ASMRCLIP media.inspect_media 规则（忽略封面轨）。
/// </summary>
public sealed unsafe class FfmpegMediaInspector : IMediaInspector
{
    public MediaInspection Inspect(string inputPath, OutputKind outputKind)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("请选择存在的音频或视频文件。", inputPath);

        if (!FfmpegRuntimeLoader.TryInitialize(out var message))
            throw new InvalidOperationException(message);

        AVFormatContext* fmtCtx = null;
        var openResult = ffmpeg.avformat_open_input(&fmtCtx, inputPath, null, null);
        if (openResult < 0 || fmtCtx == null)
            throw new InvalidOperationException($"无法打开媒体文件：{inputPath} (FFmpeg err={openResult})");

        try
        {
            var infoResult = ffmpeg.avformat_find_stream_info(fmtCtx, null);
            if (infoResult < 0)
                throw new InvalidOperationException($"无法读取媒体流信息：{inputPath} (FFmpeg err={infoResult})");

            var audioIndex = -1;
            var audioTrackCount = 0;
            int? videoIndex = null;

            for (var i = 0; i < fmtCtx->nb_streams; i++)
            {
                var stream = fmtCtx->streams[i];
                var codecType = stream->codecpar->codec_type;
                if (codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    audioTrackCount++;
                    if (audioIndex < 0) audioIndex = i;
                }
                else if (codecType == AVMediaType.AVMEDIA_TYPE_VIDEO
                         && videoIndex is null
                         && (stream->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0)
                {
                    videoIndex = i;
                }
            }

            if (audioIndex < 0)
                throw new InvalidOperationException("文件没有音轨，无法根据声音进行 ASMR 剪辑。");

            var useVideo = videoIndex.HasValue && outputKind != OutputKind.AudioOnly;
            if (outputKind == OutputKind.Video && !videoIndex.HasValue)
                throw new InvalidOperationException("当前文件没有视频画面，请选择“跟随输入”或“仅音频”。");

            var audioPar = fmtCtx->streams[audioIndex]->codecpar;
            var audioCodec = ffmpeg.avcodec_get_name(audioPar->codec_id) ?? "unknown";
            var sampleRate = audioPar->sample_rate;
            var channels = audioPar->ch_layout.nb_channels;

            string? videoCodec = null;
            int? width = null;
            int? height = null;
            if (useVideo && videoIndex.HasValue)
            {
                var videoPar = fmtCtx->streams[videoIndex.Value]->codecpar;
                videoCodec = ffmpeg.avcodec_get_name(videoPar->codec_id);
                width = videoPar->width;
                height = videoPar->height;
            }

            var durationSec = fmtCtx->duration > 0 ? fmtCtx->duration / (double)ffmpeg.AV_TIME_BASE : 0d;
            var ext = Path.GetExtension(inputPath).ToLowerInvariant();
            var recommendedExt = useVideo
                ? (ext is ".mp4" or ".mov" or ".mkv" or ".webm" ? ext : ".mkv")
                : (audioCodec == "aac" ? ".m4a" : ".mka");

            return new MediaInspection(
                InputPath: inputPath,
                HasVideo: useVideo,
                AudioStreamIndex: audioIndex,
                VideoStreamIndex: useVideo ? videoIndex : null,
                AudioTrackCount: audioTrackCount,
                AudioCodec: audioCodec,
                SampleRate: sampleRate,
                Channels: channels,
                VideoCodec: videoCodec,
                Width: width,
                Height: height,
                DurationSeconds: durationSec,
                RecommendedExtension: recommendedExt);
        }
        finally
        {
            ffmpeg.avformat_close_input(&fmtCtx);
        }
    }
}
