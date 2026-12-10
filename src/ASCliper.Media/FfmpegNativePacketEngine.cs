using System.Security.Cryptography;
using ASCliper.Core.Domain;
using FFmpeg.AutoGen;

namespace ASCliper.Media;

/// <summary>
/// 基于 FFmpeg.AutoGen 7.1 的原生进程内包级引擎：
/// 提供完整 GOP 索引、Open-GOP 防护、无损原包拼接（微秒 timescale + faststart）与逐包 SHA-256 核验。
/// </summary>
public sealed unsafe class FfmpegNativePacketEngine
{
    public List<VideoGopEntry> IndexVideoGops(string sourcePath, int videoStreamIndex, CancellationToken cancellationToken = default,
        Action<double>? onProgress = null)
    {
        if (!FfmpegRuntimeLoader.TryInitialize(out var message))
            throw new InvalidOperationException(message);

        AVFormatContext* fmtCtx = null;
        if (ffmpeg.avformat_open_input(&fmtCtx, sourcePath, null, null) < 0 || fmtCtx == null)
            throw new InvalidOperationException($"无法打开视频文件进行 GOP 索引：{sourcePath}");

        var groups = new List<VideoGopEntry>();
        var packet = ffmpeg.av_packet_alloc();
        try
        {
            if (ffmpeg.avformat_find_stream_info(fmtCtx, null) < 0)
                throw new InvalidDataException("无法读取 GOP 索引所需的流信息。");
            var origin = AnalysisOriginSeconds(fmtCtx);
            var stream = fmtCtx->streams[videoStreamIndex];
            var tb = ffmpeg.av_q2d(stream->time_base);
            var avgRate = ffmpeg.av_q2d(stream->avg_frame_rate);
            var fallbackDur = avgRate > 0 ? 1.0 / avgRate : 0.04;

            var ordinal = -1;
            var fileSize = Math.Max(1L, new FileInfo(sourcePath).Length);
            double? curStart = null;
            int curFirst = 0;
            double curMinPts = double.MaxValue;
            double curMaxEnd = 0;

            while (ReadPacket(fmtCtx, packet, cancellationToken))
            {
                try
                {
                    if (packet->stream_index != videoStreamIndex || packet->size <= 0)
                        continue;

                    ordinal++;
                    if ((ordinal & 1023) == 0 && packet->pos >= 0)
                        onProgress?.Invoke(Math.Clamp((double)packet->pos / fileSize, 0, 1));
                    if (packet->pts == ffmpeg.AV_NOPTS_VALUE)
                        throw new InvalidOperationException("视频缺少 PTS 时间戳，无法保证原编码无损对齐。");

                    var pts = packet->pts * tb - origin;
                    var dur = packet->duration > 0 ? packet->duration * tb : fallbackDur;
                    var end = pts + dur;
                    var isKey = (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;

                    if (isKey)
                    {
                        if (curStart.HasValue)
                        {
                            groups.Add(new VideoGopEntry(curStart.Value, pts, curFirst, ordinal, curMinPts, curMaxEnd));
                        }

                        curStart = pts;
                        curFirst = ordinal;
                        curMinPts = pts;
                        curMaxEnd = end;
                    }
                    else if (curStart.HasValue)
                    {
                        if (pts < curMinPts) curMinPts = pts;
                        if (end > curMaxEnd) curMaxEnd = end;
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            if (curStart.HasValue)
            {
                groups.Add(new VideoGopEntry(curStart.Value, curMaxEnd, curFirst, ordinal + 1, curMinPts, curMaxEnd));
            }

            return groups;
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avformat_close_input(&fmtCtx);
        }
    }

    /// <summary>
    /// 将期望保留区间向内收紧到完整闭合 GOP（拒绝跨越切口的 Open-GOP 前导/尾随画面）。
    /// </summary>
    public static List<(TimeInterval Interval, int FirstPacket, int StopPacket)> AlignIntervalsToCompleteGops(
        IReadOnlyList<TimeInterval> intervals,
        IReadOnlyList<VideoGopEntry> groups)
    {
        var aligned = new List<(TimeInterval Interval, int FirstPacket, int StopPacket)>();
        var cursor = 0;

        foreach (var g in groups)
        {
            while (cursor < intervals.Count && intervals[cursor].End < g.End - 1e-7)
                cursor++;
            if (cursor >= intervals.Count) break;

            var target = intervals[cursor];
            if (g.Start < target.Start - 1e-7
                || g.End > target.End + 1e-7
                || g.MinPts < g.Start - 1e-7
                || g.MaxEnd > g.End + 1e-5)
            {
                continue;
            }

            if (aligned.Count > 0 && aligned[^1].StopPacket == g.FirstPacketOrdinal && Math.Abs(aligned[^1].Interval.End - g.Start) < 1e-4)
            {
                var prev = aligned[^1];
                aligned[^1] = (new TimeInterval(prev.Interval.Start, g.End), prev.FirstPacket, g.StopPacketOrdinal);
            }
            else
            {
                aligned.Add((new TimeInterval(g.Start, g.End), g.FirstPacketOrdinal, g.StopPacketOrdinal));
            }
        }

        if (aligned.Count == 0)
        {
            throw new InvalidOperationException("保留区间内没有可完整复制的视频关键帧片段，请选择“视频（精确切割）”或“仅音频”。");
        }

        return aligned;
    }

    /// <summary>
    /// 逐包无损复制指定区间音视频包，并实时计算每流 SHA-256 校验值。
    /// </summary>
    public MediaExportResult CopyPacketsLossless(
        string sourcePath,
        string destinationPath,
        MediaInspection media,
        IReadOnlyList<TimeInterval> keepIntervals,
        CancellationToken cancellationToken = default,
        Action<string, double>? onProgress = null, bool videoOnly = false)
    {
        if (!FfmpegRuntimeLoader.TryInitialize(out var message))
            throw new InvalidOperationException(message);

        List<(TimeInterval Interval, int FirstPacket, int StopPacket)>? videoAligned = null;
        if (media.HasVideo && media.VideoStreamIndex.HasValue)
        {
            onProgress?.Invoke("扫描视频关键帧", 0);
            var gops = IndexVideoGops(sourcePath, media.VideoStreamIndex.Value, cancellationToken,
                f => onProgress?.Invoke("扫描视频关键帧", f * .4));
            videoAligned = AlignIntervalsToCompleteGops(keepIntervals, gops);
            if (media.CutPolicy is { MinimumSeconds: > 0 } cuts)
            {
                var removed = videoAligned.RemoveAll(g => cuts.ShouldDrop(g.Interval));
                if (videoAligned.Count == 0)
                    throw new InvalidOperationException("对齐视频关键帧后，所有片段都短于保留阈值。请调低「最短片段」或改用精确切割。");
                if (removed > 0) onProgress?.Invoke($"关键帧对齐后已过滤 {removed} 个短片段", .4);
            }
        }

        var effectiveIntervals = videoAligned is not null
            ? videoAligned.Select(x => x.Interval).ToList()
            : keepIntervals.ToList();

        var outOffsets = new double[effectiveIntervals.Count];
        var totalDuration = 0.0;
        var ordered = true;
        for (var i = 0; i < effectiveIntervals.Count; i++)
        {
            if (i > 0 && effectiveIntervals[i].Start < effectiveIntervals[i - 1].End) ordered = false;
            outOffsets[i] = totalDuration;
            totalDuration += effectiveIntervals[i].Duration;
        }

        AVFormatContext* inCtx = null;
        AVFormatContext* outCtx = null;
        var packet = ffmpeg.av_packet_alloc();
        var hashers = new Dictionary<int, IncrementalHash>();

        try
        {
            if (ffmpeg.avformat_open_input(&inCtx, sourcePath, null, null) < 0 || inCtx == null)
                throw new InvalidOperationException($"无法打开输入媒体：{sourcePath}");
            if (ffmpeg.avformat_find_stream_info(inCtx, null) < 0)
                throw new InvalidDataException("无法读取无损复制所需的流信息。");
            var origin = AnalysisOriginSeconds(inCtx);
            var ext = Path.GetExtension(destinationPath).ToLowerInvariant();
            var fmtName = ext switch
            {
                ".mp4" => "mp4",
                ".mov" => "mov",
                ".m4a" => "ipod",
                ".webm" => "webm",
                _ => "matroska"
            };

            if (ffmpeg.avformat_alloc_output_context2(&outCtx, null, fmtName, destinationPath) < 0 || outCtx == null)
                throw new InvalidOperationException($"无法创建输出容器上下文：{destinationPath}");

            var streamMap = new Dictionary<int, int>();
            var pktCounts = new Dictionary<int, int>();
            var lastDts = new Dictionary<int, long>();

            if (!videoOnly)
                AddCopiedStream(inCtx, outCtx, media.AudioStreamIndex, streamMap, hashers, pktCounts, lastDts);
            if (media.HasVideo && media.VideoStreamIndex.HasValue)
            {
                AddCopiedStream(inCtx, outCtx, media.VideoStreamIndex.Value, streamMap, hashers, pktCounts, lastDts);
            }

            if ((outCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                if (ffmpeg.avio_open(&outCtx->pb, destinationPath, ffmpeg.AVIO_FLAG_WRITE) < 0)
                    throw new InvalidOperationException($"无法打开输出文件写入：{destinationPath}");
            }

            AVDictionary* muxOpts = null;
            if (fmtName is "mp4" or "mov" or "ipod")
            {
                ffmpeg.av_dict_set(&muxOpts, "movflags", "+faststart", 0);
                ffmpeg.av_dict_set(&muxOpts, "movie_timescale", "1000000", 0);
                ffmpeg.av_dict_set(&muxOpts, "write_tmcd", "0", 0);
            }

            try
            {
                if (ffmpeg.avformat_write_header(outCtx, &muxOpts) < 0)
                    throw new InvalidOperationException($"写入输出容器头失败：{destinationPath}");
            }
            finally
            {
                if (muxOpts != null) ffmpeg.av_dict_free(&muxOpts);
            }

            var videoOrdinal = -1;
            var copiedAudio = new List<TimeInterval>();
            var lastAudioSegment = -1;
            var audioOutputStart = 0d;
            var videoCut = 0;
            var audioCut = 0;
            var previousAudioPts = double.NegativeInfinity;
            var scanned = 0;
            var fileSize = Math.Max(1L, new FileInfo(sourcePath).Length);
            var copyStart = videoAligned is null ? 0d : .4;
            onProgress?.Invoke("复制原始媒体包", copyStart);
            while (ReadPacket(inCtx, packet, cancellationToken))
            {
                try
                {
                    if ((++scanned & 2047) == 0 && packet->pos >= 0)
                        onProgress?.Invoke("复制原始媒体包", copyStart + (.9 - copyStart) * Math.Clamp((double)packet->pos / fileSize, 0, 1));
                    if (!streamMap.TryGetValue(packet->stream_index, out var dstStreamIdx) || packet->size <= 0)
                        continue;

                    var srcIdx = packet->stream_index;
                    var srcStream = inCtx->streams[srcIdx];
                    var dstStream = outCtx->streams[dstStreamIdx];
                    var tb = ffmpeg.av_q2d(srcStream->time_base);

                    if (packet->pts == ffmpeg.AV_NOPTS_VALUE) continue;
                    var ptsSec = packet->pts * tb - origin;
                    var durSec = packet->duration > 0 ? packet->duration * tb : 0.0;
                    if (durSec == 0 && srcIdx == media.AudioStreamIndex && srcStream->codecpar->sample_rate > 0)
                        durSec = Math.Max(0, ffmpeg.av_get_audio_frame_duration2(srcStream->codecpar, packet->size))
                            / (double)srcStream->codecpar->sample_rate;

                    var segIdx = -1;
                    if (media.VideoStreamIndex.HasValue && srcIdx == media.VideoStreamIndex.Value && videoAligned is not null)
                    {
                        videoOrdinal++;
                        while (videoCut < videoAligned.Count && videoOrdinal >= videoAligned[videoCut].StopPacket) videoCut++;
                        if (videoCut < videoAligned.Count && videoOrdinal >= videoAligned[videoCut].FirstPacket)
                            segIdx = videoCut;
                    }
                    else
                    {
                        if (ordered)
                        {
                            if (ptsSec < previousAudioPts) audioCut = 0;
                            previousAudioPts = ptsSec;
                            while (audioCut < effectiveIntervals.Count && effectiveIntervals[audioCut].End + 1e-5 < ptsSec)
                                audioCut++;
                        }
                        for (var k = audioCut; k < effectiveIntervals.Count; k++)
                        {
                            var iv = effectiveIntervals[k];
                            if (ordered && ptsSec < iv.Start - 1e-6) break;
                            if (ptsSec >= iv.Start - 1e-6 && ptsSec + durSec <= iv.End + 1e-5)
                            {
                                segIdx = k;
                                break;
                            }
                        }
                    }

                    if (segIdx < 0) continue;

                    var shiftSec = outOffsets[segIdx] - effectiveIntervals[segIdx].Start - origin;
                    if (videoAligned is null)
                    {
                        // Packet copies can only retain complete packets. Join and report the
                        // material actually present, including cuts between packet boundaries.
                        if (lastAudioSegment != segIdx)
                        {
                            if (copiedAudio.Count > 0) audioOutputStart += copiedAudio[^1].Duration;
                            copiedAudio.Add(new TimeInterval(ptsSec, ptsSec + durSec));
                            lastAudioSegment = segIdx;
                        }
                        else
                        {
                            var current = copiedAudio[^1];
                            copiedAudio[^1] = current with { End = Math.Max(current.End, ptsSec + durSec) };
                        }
                        shiftSec = audioOutputStart - copiedAudio[^1].Start - origin;
                    }
                    var shiftTicks = (long)Math.Round(shiftSec / tb);

                    hashers[srcIdx].AppendData(new ReadOnlySpan<byte>(packet->data, packet->size));
                    pktCounts[srcIdx]++;

                    packet->pts += shiftTicks;
                    packet->dts = packet->dts != ffmpeg.AV_NOPTS_VALUE ? packet->dts + shiftTicks : packet->pts;
                    if (packet->dts <= lastDts[srcIdx])
                    {
                        packet->dts = lastDts[srcIdx] + 1;
                        if (packet->pts < packet->dts) packet->pts = packet->dts;
                    }

                    lastDts[srcIdx] = packet->dts;
                    packet->stream_index = dstStreamIdx;
                    packet->pos = -1;
                    ffmpeg.av_packet_rescale_ts(packet, srcStream->time_base, dstStream->time_base);

                    if (ffmpeg.av_interleaved_write_frame(outCtx, packet) < 0)
                        throw new InvalidOperationException("写入无损媒体包失败。");
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            if (ffmpeg.av_write_trailer(outCtx) < 0 || ffmpeg.avio_closep(&outCtx->pb) < 0)
                throw new IOException("无法完成无损媒体文件写入。");

            var expected = streamMap.ToDictionary(pair => pair.Value, pair =>
            {
                var isVideo = pair.Key == media.VideoStreamIndex;
                return new PacketStreamVerification(isVideo ? "video" : "audio", isVideo ? media.VideoCodec! : media.AudioCodec,
                    Convert.ToHexStringLower(hashers[pair.Key].GetHashAndReset()), pktCounts[pair.Key], totalDuration, false);
            });
            // A temporary video stream is checked against the source packets after the final audio mux.
            if (videoOnly) return new MediaExportResult(effectiveIntervals, expected.Values.ToList(), false, false);
            onProgress?.Invoke("核对原始媒体包", .9);
            var verifications = ReadBackStreams(destinationPath, expected, cancellationToken,
                f => onProgress?.Invoke("核对原始媒体包", .9 + f * .1));
            return new MediaExportResult(videoAligned is null ? copiedAudio : effectiveIntervals, verifications,
                verifications.Any(v => v.StreamType == "audio" && v.IsPacketLevelVerified),
                verifications.Any(v => v.StreamType == "video" && v.IsPacketLevelVerified));
        }
        finally
        {
            foreach (var hasher in hashers.Values) hasher.Dispose();
            ffmpeg.av_packet_free(&packet);
            if (outCtx != null)
            {
                if ((outCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0 && outCtx->pb != null)
                    ffmpeg.avio_closep(&outCtx->pb);
                ffmpeg.avformat_free_context(outCtx);
            }

            ffmpeg.avformat_close_input(&inCtx);
        }
    }

    private static double AnalysisOriginSeconds(AVFormatContext* context)
    {
        // The extracted WAV starts at the first audio sample, even if the source
        // starts at a nonzero PTS or the video has an earlier start time.
        for (var i = 0; i < context->nb_streams; i++)
        {
            var stream = context->streams[i];
            if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO) continue;
            if (stream->start_time != ffmpeg.AV_NOPTS_VALUE)
                return stream->start_time * ffmpeg.av_q2d(stream->time_base);
            break;
        }
        return context->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : context->start_time / (double)ffmpeg.AV_TIME_BASE;
    }

    private static bool ReadPacket(AVFormatContext* context, AVPacket* packet, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var error = ffmpeg.av_read_frame(context, packet);
        if (error == ffmpeg.AVERROR_EOF) return false;
        if (error < 0) throw new IOException($"读取媒体包失败 (FFmpeg err={error})。");
        return true;
    }

    internal static List<PacketStreamVerification> ReadBackStreams(string path,
        Dictionary<int, PacketStreamVerification> expected, CancellationToken cancellationToken, Action<double>? onProgress)
    {
        // Compare raw demuxed packet payloads. Container conversions (e.g. ADTS to
        // M4A) can change headers legitimately. In that case report the output hash
        // and leave the byte-identical flag clear.
        var hashers = expected.ToDictionary(pair => pair.Key, _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256));
        var fileSize = Math.Max(1L, new FileInfo(path).Length);
        var scanned = 0;
        AVFormatContext* context = null;
        var packet = ffmpeg.av_packet_alloc();
        try
        {
            if (ffmpeg.avformat_open_input(&context, path, null, null) < 0 || ffmpeg.avformat_find_stream_info(context, null) < 0)
                throw new InvalidDataException("无法回读导出的媒体流。");
            var counts = new int[context->nb_streams];
            var ends = new double[context->nb_streams];
            while (ReadPacket(context, packet, cancellationToken))
            {
                var index = packet->stream_index;
                if ((++scanned & 2047) == 0 && packet->pos >= 0)
                    onProgress?.Invoke(Math.Clamp((double)packet->pos / fileSize, 0, 1));
                if (packet->size > 0 && hashers.TryGetValue(index, out var hasher))
                {
                    hasher.AppendData(new ReadOnlySpan<byte>(packet->data, packet->size));
                    counts[index]++;
                    if (packet->pts != ffmpeg.AV_NOPTS_VALUE)
                        ends[index] = Math.Max(ends[index], (packet->pts + packet->duration) * ffmpeg.av_q2d(context->streams[index]->time_base));
                }
                ffmpeg.av_packet_unref(packet);
            }
            var checks = new List<PacketStreamVerification>(expected.Count);
            foreach (var (output, source) in expected)
            {
                if (output >= counts.Length || counts[output] == 0) throw new InvalidDataException("所选区间内没有可导出的完整媒体包。");
                var actual = Convert.ToHexStringLower(hashers[output].GetHashAndReset());
                checks.Add(source with { PayloadSha256 = actual, PacketCount = counts[output], OutputDurationSeconds = ends[output],
                    IsPacketLevelVerified = source.PacketCount == counts[output] && source.PayloadSha256 == actual });
            }
            return checks;
        }
        finally
        {
            foreach (var hasher in hashers.Values) hasher.Dispose();
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avformat_close_input(&context);
        }
    }

    private static void AddCopiedStream(
        AVFormatContext* inCtx,
        AVFormatContext* outCtx,
        int srcIndex,
        Dictionary<int, int> streamMap,
        Dictionary<int, IncrementalHash> hashers,
        Dictionary<int, int> pktCounts,
        Dictionary<int, long> lastDts)
    {
        var srcStream = inCtx->streams[srcIndex];
        var dstStream = ffmpeg.avformat_new_stream(outCtx, null);
        if (dstStream == null || ffmpeg.avcodec_parameters_copy(dstStream->codecpar, srcStream->codecpar) < 0)
            throw new InvalidOperationException("无法复制源媒体流参数。");
        dstStream->codecpar->codec_tag = 0;
        dstStream->time_base = srcStream->time_base;
        streamMap[srcIndex] = dstStream->index;
        hashers[srcIndex] = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        pktCounts[srcIndex] = 0;
        lastDts[srcIndex] = long.MinValue;
    }
}
