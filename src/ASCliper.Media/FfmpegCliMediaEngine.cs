using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Planning;

namespace ASCliper.Media;

/// <summary>
/// FFmpeg CLI 兼容引擎与独立完整解码校验器：
/// 使用 ProcessStartInfo.ArgumentList（零 Shell 拼接风险，原生支持中文与空格路径），
/// 可在未部署 FFmpeg 7.1 Shared DLL 时无缝接管分析提取、淡化编码、NVENC/x264 精确切割与最终完整解码校验。
/// </summary>
public sealed partial class FfmpegCliMediaEngine : IMediaInspector, IAudioAnalysisExtractor, IMediaExporter, IMediaDecodeValidator
{
    internal const string VideoCopyRequiresShared = "视频无损快切需要 FFmpeg 7.1 Shared DLL。请安装共享运行库，或选择「逐帧精切」后导出（CLI 使用 --precise）。";
    private readonly string? _configuredExecutablePath;

    public FfmpegCliMediaEngine(string? configuredExecutablePath = null)
    {
        _configuredExecutablePath = configuredExecutablePath;
    }

    public string ResolveExecutablePath()
    {
        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = new List<string?>
        {
            _configuredExecutablePath,
            Environment.GetEnvironmentVariable("ASCLIPER_FFMPEG_PATH"),
            Path.Combine(AppContext.BaseDirectory, "runtimes", "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "runtimes", "tools", exeName),
            Path.Combine(AppContext.BaseDirectory, exeName)
        };

        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return Path.GetFullPath(c);
        }

        // 检查系统 PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var probe = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(probe)) return probe;
        }

        throw new FileNotFoundException("未检测到本地 FFmpeg 组件，请在软件内点击一键下载自动安装，或将其配置到系统 PATH。");
    }

    public MediaInspection Inspect(string inputPath, OutputKind outputKind)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("请选择存在的音频或视频文件。", inputPath);

        var ffmpegExe = ResolveExecutablePath();
        var (_, stderr) = RunFfmpegSync(ffmpegExe, ["-hide_banner", "-i", inputPath], allowNonZeroExit: true);

        var duration = ParseDuration(stderr);
        var audioMatch = AudioStreamRegex().Match(stderr);
        if (!audioMatch.Success)
            throw new InvalidOperationException("文件没有音轨，无法进行 ASMR 场景分析。");

        var audioIndex = int.Parse(audioMatch.Groups["idx"].Value, CultureInfo.InvariantCulture);
        var audioCodec = audioMatch.Groups["codec"].Value.Trim().ToLowerInvariant();
        var sampleRate = int.Parse(audioMatch.Groups["sr"].Value, CultureInfo.InvariantCulture);
        var channels = ParseChannels(audioMatch.Groups["ch"].Value);
        var audioTrackCount = AudioStreamRegex().Matches(stderr).Count;

        int? videoIndex = null;
        string? videoCodec = null;
        int? width = null;
        int? height = null;

        foreach (Match vm in VideoStreamRegex().Matches(stderr))
        {
            if (vm.Value.Contains("attached pic", StringComparison.OrdinalIgnoreCase))
                continue;

            videoIndex = int.Parse(vm.Groups["idx"].Value, CultureInfo.InvariantCulture);
            videoCodec = vm.Groups["codec"].Value.Trim().ToLowerInvariant();
            var dim = ResolutionRegex().Match(vm.Value);
            if (dim.Success)
            {
                width = int.Parse(dim.Groups["w"].Value, CultureInfo.InvariantCulture);
                height = int.Parse(dim.Groups["h"].Value, CultureInfo.InvariantCulture);
            }

            break;
        }

        var useVideo = videoIndex.HasValue && outputKind != OutputKind.AudioOnly;
        if (outputKind == OutputKind.Video && !videoIndex.HasValue)
            throw new InvalidOperationException("当前文件没有视频画面，请选择“跟随输入”或“仅音频”。");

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
            DurationSeconds: duration,
            RecommendedExtension: recommendedExt);
    }

    public async Task<string> ExtractAnalysisWavAsync(
        MediaInspection inspection,
        string cacheDirectory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(cacheDirectory);
        var finalWav = Path.Combine(cacheDirectory, "analysis-16k-ch.wav");
        if (File.Exists(finalWav) && new FileInfo(finalWav).Length > 44)
        {
            return finalWav;
        }

        var tempWav = Path.Combine(cacheDirectory, "analysis-16k-ch.part.wav");
        var ffmpegExe = ResolveExecutablePath();

        string[] args =
        [
            "-y", "-hide_banner", "-v", "error",
            "-threads", "2",
            "-i", inspection.InputPath,
            "-vn", "-sn", "-dn",
            "-map", "0:a:0",
            "-rf64", "auto",
            "-ar", "16000",
            "-c:a", "pcm_s16le",
            "-f", "wav",
            tempWav
        ];

        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegExe, args, cancellationToken);
        if (exitCode != 0 || !File.Exists(tempWav))
        {
            TryDeleteFile(tempWav);
            throw new InvalidOperationException($"提取 16kHz 分析音轨失败：{stderr}");
        }

        File.Move(tempWav, finalWav, overwrite: true);
        return finalWav;
    }

    public async Task<MediaExportResult> ExportCandidateAsync(
        MediaInspection inspection,
        IReadOnlyList<TimeInterval> keepIntervals,
        string destinationPath,
        ClipSettings settings,
        CancellationToken cancellationToken, Action<string, double>? onProgress = null)
    {
        if (keepIntervals.Count == 0)
            throw new InvalidOperationException("没有可导出的片段。");
        if (inspection.HasVideo && settings.VideoCutMode == VideoCutMode.Copy)
            throw new InvalidOperationException(VideoCopyRequiresShared);

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var ffmpegExe = ResolveExecutablePath();
        var fadesEnabled = settings.EdgeFadeEnabled || settings.JoinFadeEnabled;
        var reencodeAudio = fadesEnabled || settings.AudioOutputCodec != AudioOutputCodec.Source;
        var totalDuration = keepIntervals.Sum(i => i.Duration);

        // 单段且无淡化且源编码时直接走无损包复制
        var useStreamCopyAudio = !inspection.HasVideo && !reencodeAudio && keepIntervals.Count == 1;
        var audioStartUs = inspection.HasVideo || useStreamCopyAudio
            ? await ReadAudioStartMicrosecondsAsync(ffmpegExe, inspection.InputPath, cancellationToken) : 0L;
        var audioEncoder = ResolveAudioEncoder(inspection, settings);
        string? filterFile = null;
        try
        {
            if (!useStreamCopyAudio)
            {
                filterFile = Path.Combine(Path.GetTempPath(), $"ascliper-{Guid.NewGuid():N}.ffgraph");
                var graph = BuildFilterComplex(inspection, keepIntervals, settings, totalDuration, audioStartUs);
                await File.WriteAllTextAsync(filterFile, graph, cancellationToken);
            }
            return await ExportWithEncodersAsync(inspection, keepIntervals, destinationPath, settings, ffmpegExe,
                audioEncoder, totalDuration, filterFile, audioStartUs, cancellationToken, onProgress);
        }
        finally
        {
            if (filterFile is not null) TryDeleteFile(filterFile);
        }
    }

    private static async Task<MediaExportResult> ExportWithEncodersAsync(
        MediaInspection inspection, IReadOnlyList<TimeInterval> keepIntervals, string destinationPath,
        ClipSettings settings, string ffmpegExe, string audioEncoder, double totalDuration,
        string? filterFile, long audioStartUs, CancellationToken cancellationToken, Action<string, double>? onProgress)
    {
        var useStreamCopyAudio = filterFile is null;
        var tryEncoders = inspection.HasVideo
            ? GetVideoEncoderFallbackChain(inspection, settings)
            : ["none"];

        string lastError = string.Empty;
        foreach (var videoEncoder in tryEncoders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = new List<string> { "-y", "-hide_banner", "-v", "error", "-i", inspection.InputPath };

            if (useStreamCopyAudio)
            {
                var iv = keepIntervals[0];
                args.AddRange([
                    "-ss", (iv.Start + audioStartUs / 1e6).ToString("0.######", CultureInfo.InvariantCulture), "-t", FormatSec(iv.Duration),
                    "-vn", "-map", "0:a:0", "-c:a", "copy", destinationPath
                ]);
            }
            else
            {
                args.AddRange(["-filter_complex_script", filterFile!]);
                if (inspection.HasVideo)
                {
                    args.AddRange(["-map", "[vout]", "-map", "[aout]", "-fps_mode:v", "passthrough", "-enc_time_base:v", "filter"]);
                    AppendVideoEncoderArgs(args, videoEncoder);
                }
                else
                {
                    args.AddRange(["-vn", "-map", "[aout]"]);
                }

                AppendAudioEncoderArgs(args, audioEncoder);
                if (Path.GetExtension(destinationPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(destinationPath).Equals(".m4a", StringComparison.OrdinalIgnoreCase))
                {
                    args.AddRange(["-movflags", "+faststart"]);
                }

                args.Add(destinationPath);
            }

            var action = inspection.HasVideo ? $"重新编码画面（{videoEncoder}）" : (useStreamCopyAudio ? "复制音频" : "编码音频");
            var (exitCode, stderr) = await RunExportFfmpegAsync(ffmpegExe, args, totalDuration, cancellationToken, action, onProgress);
            if (exitCode == 0 && File.Exists(destinationPath))
            {
                var verifications = new List<PacketStreamVerification>
                {
                    new("audio", useStreamCopyAudio ? inspection.AudioCodec : audioEncoder, string.Empty, 0, totalDuration, false)
                };
                if (inspection.HasVideo)
                {
                    verifications.Add(new("video", videoEncoder, string.Empty, 0, totalDuration, false));
                }

                return new MediaExportResult(keepIntervals, verifications, useStreamCopyAudio, false);
            }

            lastError = stderr;
            TryDeleteFile(destinationPath);
        }

        throw new InvalidOperationException($"媒体导出失败：{lastError}");
    }

    internal async Task<PacketStreamVerification> MuxCopiedVideoAsync(MediaInspection source, string copiedVideo,
        IReadOnlyList<TimeInterval> intervals, string destination, ClipSettings settings, CancellationToken ct, Action<double> progress)
    {
        // Trim original audio at sample boundaries, including the samples that straddle a video cut.
        var total = intervals.Sum(iv => iv.Duration);
        var encoder = ResolveAudioEncoder(source, settings);
        var script = Path.Combine(Path.GetTempPath(), $"ascliper-{Guid.NewGuid():N}.ffgraph");
        try
        {
            var graph = BuildFilterComplex(source with { HasVideo = false }, intervals, settings, total);
            await File.WriteAllTextAsync(script, graph, ct);
            var args = new List<string> { "-y", "-hide_banner", "-v", "error", "-vn", "-sn", "-dn", "-i", source.InputPath,
                "-i", copiedVideo, "-filter_complex_script", script, "-map", "1:v:0", "-map", "[aout]", "-c:v", "copy" };
            AppendAudioEncoderArgs(args, encoder);
            if (Path.GetExtension(destination).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                args.AddRange(["-movflags", "+faststart"]);
            args.Add(destination);
            var (code, error) = await RunExportFfmpegAsync(ResolveExecutablePath(), args, total, ct,
                "处理音频并封装原画面", (_, fraction) => progress(fraction));
            if (code != 0) throw new InvalidOperationException($"音频处理或视频封装失败：{error}");
            return new PacketStreamVerification("audio", encoder, string.Empty, 0, total, false);
        }
        finally { TryDeleteFile(script); }
    }

    private static Task<(int ExitCode, string Stderr)> RunExportFfmpegAsync(string exe, List<string> args, double total,
        CancellationToken ct, string action, Action<string, double>? progress)
    {
        if (progress is null) return RunFfmpegAsync(exe, args, ct);
        progress(action, 0);
        args.InsertRange(0, ["-nostats", "-progress", "pipe:1"]);
        return RunFfmpegAsync(exe, args, ct, line =>
        {
            const string prefix = "out_time_us=";
            if (total > 0 && line.StartsWith(prefix, StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(prefix.Length), CultureInfo.InvariantCulture, out var micros))
                progress(action, Math.Clamp(micros / 1_000_000d / total, 0, 1));
        });
    }

    public async Task<DecodeValidationResult> ValidateFullDecodeAsync(string mediaPath, CancellationToken cancellationToken,
        Action<double>? onMediaSeconds = null)
    {
        if (!File.Exists(mediaPath))
            return new DecodeValidationResult(false, string.Empty, 0, "导出文件不存在。");

        var ffmpegExe = ResolveExecutablePath();
        string[] args =
        [
            "-hide_banner", "-v", "error",
            "-threads", "2",
            "-i", mediaPath,
            // The null output also encodes frames. Preserve the input time base so distinct
            // VFR timestamps cannot round to the same tick at the nominal frame rate.
            "-map", "0:V:0?", "-map", "0:a:0",
            "-fps_mode:v", "passthrough", "-enc_time_base:v", "demux",
            "-f", "null", "-",
            // Read packet PTS and duration from the same demux pass as the full decode.
            "-map", "0:a:0", "-map", "0:V:0?", "-c", "copy", "-f", "framecrc", "pipe:1"
        ];

        var audio = new PacketClock();
        var video = new PacketClock();
        var audioPackets = 0;
        void ReadClock(string line)
        {
            if (line.StartsWith("#tb 0:", StringComparison.Ordinal)) audio.ReadTimeBase(line.AsSpan(6));
            else if (line.StartsWith("#tb 1:", StringComparison.Ordinal)) video.ReadTimeBase(line.AsSpan(6));
            else if (line.StartsWith("0,", StringComparison.Ordinal))
            {
                audio.ReadPacket(line);
                if ((++audioPackets & 255) == 0) onMediaSeconds?.Invoke(audio.End);
            }
            else if (line.StartsWith("1,", StringComparison.Ordinal)) video.ReadPacket(line);
        }
        var (exitCode, stderr) = await RunFfmpegAsync(ffmpegExe, args, cancellationToken, ReadClock);
        var sha = await ComputeFileSha256Async(mediaPath, cancellationToken);
        var size = new FileInfo(mediaPath).Length;

        var ok = exitCode == 0 && string.IsNullOrWhiteSpace(stderr);
        if (ok && (!audio.HasPackets || (video.Present && !video.HasPackets)))
        {
            ok = false;
            stderr = "成片中缺少有效的媒体包时间戳。";
        }
        if (ok && video.Present && Math.Abs(video.End - audio.End) > Math.Max(0.05, video.LastDuration + audio.LastDuration))
        {
            ok = false;
            stderr = $"音画结束时间不一致：视频 {video.End:F3}s，音频 {audio.End:F3}s。";
        }
        return new DecodeValidationResult(
            Passed: ok,
            FileSha256: sha,
            FileSizeBytes: size,
            Message: ok ? "完整解码校验通过" : $"解码校验发现错误：{stderr.Trim()}");
    }

    private sealed class PacketClock
    {
        private double _timeBase;
        public bool Present => _timeBase > 0;
        public bool HasPackets { get; private set; }
        public double End { get; private set; }
        public double LastDuration { get; private set; }

        public void ReadTimeBase(ReadOnlySpan<char> value)
        {
            var slash = value.IndexOf('/');
            if (slash > 0 && long.TryParse(value[..slash], CultureInfo.InvariantCulture, out var num)
                && long.TryParse(value[(slash + 1)..], CultureInfo.InvariantCulture, out var den) && den > 0)
                _timeBase = (double)num / den;
        }

        public void ReadPacket(ReadOnlySpan<char> line)
        {
            Span<Range> fields = stackalloc Range[5];
            if (!Present || line.Split(fields, ',') < 4
                || !long.TryParse(line[fields[2]], CultureInfo.InvariantCulture, out var pts)
                || !long.TryParse(line[fields[3]], CultureInfo.InvariantCulture, out var duration)) return;
            var end = (pts + duration) * _timeBase;
            if (!HasPackets || end > End)
            {
                End = end;
                LastDuration = duration * _timeBase;
            }
            HasPackets = true;
        }
    }

    private static string BuildFilterComplex(
        MediaInspection inspection,
        IReadOnlyList<TimeInterval> keepIntervals,
        ClipSettings settings,
        double totalDuration, long audioStartUs = 0)
    {
        var sb = new StringBuilder();
        var joinFade = settings.JoinFadeEnabled ? PauseCompressor.EffectiveJoinFadeSeconds(settings) : 0.0;
        var fadeIn = 0.0;
        var groupOrigins = AppendAudioTrimGroups(sb, keepIntervals, inspection.SampleRate);

        for (var i = 0; i < keepIntervals.Count; i++)
        {
            var iv = keepIntervals[i];
            var segDur = iv.Duration;

            // 音频裁剪与时间基归零
            var origin = groupOrigins?[i] ?? 0;
            var firstSample = (long)Math.Round(iv.Start * inspection.SampleRate) - origin;
            var endSample = (long)Math.Round(iv.End * inspection.SampleRate) - origin;
            sb.Append(groupOrigins is null ? "[0:a:0]" : $"[slice{i}]");
            sb.Append(CultureInfo.InvariantCulture, $"atrim=start_sample={firstSample}:end_sample={endSample},asettb=1/sr,asetpts=N");

            // 对最终切口两侧分别施加平滑包络，不叠加、挪动或引入被剪掉的声音。
            if (joinFade > 0 && keepIntervals.Count > 1)
            {
                var incoming = Math.Min(fadeIn, segDur / 4);
                if (incoming >= .001)
                    sb.Append($",afade=t=in:st=0:d={FormatSec(incoming)}:curve=hsin");
                if (i + 1 < keepIntervals.Count)
                {
                    var (outgoing, nextIn) = inspection.CutPolicy?.Join(iv, keepIntervals[i + 1], joinFade)
                        ?? (joinFade, joinFade);
                    fadeIn = nextIn;
                    outgoing = Math.Min(outgoing, segDur / 4);
                    if (outgoing >= .001)
                        sb.Append($",afade=t=out:st={FormatSec(segDur - outgoing)}:d={FormatSec(outgoing)}:curve=hsin");
                }
            }

            sb.Append($"[a{i}];");
        }

        // 拼接各片段
        if (keepIntervals.Count == 1)
        {
            sb.Append("[a0]anull[acat];");
        }
        else
        {
            for (var i = 0; i < keepIntervals.Count; i++) sb.Append($"[a{i}]");
            sb.Append($"concat=n={keepIntervals.Count}:v=0:a=1[acat];");
        }

        if (inspection.HasVideo)
            AppendVideoTimeline(sb, inspection.VideoStreamIndex!.Value, keepIntervals, audioStartUs);

        // 成片首尾淡化（单段同样生效，最多占首尾段 1/4 且受空窗约束）
        sb.Append("[acat]");
        if (settings.EdgeFadeEnabled && totalDuration > 0.1)
        {
            var edgeMax = Math.Min(settings.EdgeFadeSeconds, settings.MaxPauseSeconds * 0.45);
            var inDur = Math.Min(edgeMax, keepIntervals[0].Duration / 4.0);
            var outDur = Math.Min(edgeMax, keepIntervals[^1].Duration / 4.0);
            sb.Append($"afade=t=in:st=0:d={FormatSec(inDur)},afade=t=out:st={FormatSec(Math.Max(0, totalDuration - outDur))}:d={FormatSec(outDur)}");
        }
        else
        {
            sb.Append("anull");
        }

        sb.Append("[aout]");
        return sb.ToString();
    }

    // Trim a group's envelope before feeding its children. Leaf trims count samples from the group start.
    private static long[]? AppendAudioTrimGroups(StringBuilder graph, IReadOnlyList<TimeInterval> intervals, int rate)
    {
        const int maxLeafSize = 16;
        if (intervals.Count <= maxLeafSize) return null;
        for (int i = 0; i < intervals.Count; i++)
        {
            var interval = intervals[i];
            if (!interval.IsValid || interval.Start < 0 || (i > 0 && interval.Start < intervals[i - 1].End)
                || Math.Round(interval.Start * rate) == Math.Round(interval.End * rate))
                return null;
        }
        var origins = new long[intervals.Count];
        void Split(int first, int stop, string input, long parentOrigin)
        {
            var start = (long)Math.Round(intervals[first].Start * rate);
            var end = (long)Math.Round(intervals[stop - 1].End * rate);
            graph.Append(input);
            graph.Append(CultureInfo.InvariantCulture, $"atrim=start_sample={start - parentOrigin}:end_sample={end - parentOrigin},");
            var count = stop - first;
            if (count <= maxLeafSize)
            {
                graph.Append($"asplit={count}");
                for (int i = first; i < stop; i++)
                {
                    graph.Append($"[slice{i}]");
                    origins[i] = start;
                }
                graph.Append(';');
                return;
            }
            var mid = first + count / 2;
            graph.Append($"asplit=2[left{mid}][right{mid}];");
            Split(first, mid, $"[left{mid}]", start);
            Split(mid, stop, $"[right{mid}]", start);
        }
        Split(0, intervals.Count, "[0:a:0]", 0);
        return origins;
    }

    // Map source frames directly onto the joined audio clock. Rounding at a cut can
    // move a frame by one display interval, but cannot shift any subsequent cut.
    private static void AppendVideoTimeline(StringBuilder graph, int videoStream, IReadOnlyList<TimeInterval> intervals, long audioStartUs)
    {
        var starts = new long[intervals.Count];
        var ends = new long[intervals.Count];
        var removed = new long[intervals.Count];
        var ordered = true;
        long outputTime = 0;
        for (var i = 0; i < intervals.Count; i++)
        {
            starts[i] = audioStartUs + (long)Math.Round(intervals[i].Start * 1_000_000);
            ends[i] = audioStartUs + (long)Math.Round(intervals[i].End * 1_000_000);
            removed[i] = starts[i] - outputTime;
            outputTime += ends[i] - starts[i];
            if (i > 0 && starts[i] < ends[i - 1]) ordered = false;
        }

        // Direct callers can request a replay or a different clip order. Those
        // frames have multiple possible output times, so map each copy separately.
        if (!ordered)
        {
            for (var i = 0; i < intervals.Count; i++)
                graph.Append(CultureInfo.InvariantCulture,
                    $"[0:{videoStream}]settb=AVTB,trim=start_pts={starts[i]}:end_pts={ends[i]},setpts=PTS-({removed[i]})[v{i}];");
            for (var i = 0; i < intervals.Count; i++) graph.Append($"[v{i}]");
            graph.Append($"interleave=nb_inputs={intervals.Count}:duration=longest[vout];");
            return;
        }

        // One balanced expression keeps lookup logarithmic even for many cuts.
        void AppendRange(int first, int last)
        {
            if (first == last)
            {
                graph.Append(CultureInfo.InvariantCulture,
                    $"if(between(PTS,{starts[first]},{ends[first] - 1}),PTS-({removed[first]}),-1)");
                return;
            }
            var mid = first + (last - first + 1) / 2;
            graph.Append(CultureInfo.InvariantCulture, $"if(lt(PTS,{starts[mid]}),");
            AppendRange(first, mid - 1);
            graph.Append(',');
            AppendRange(mid, last);
            graph.Append(')');
        }

        graph.Append(CultureInfo.InvariantCulture,
            $"[0:{videoStream}]settb=AVTB,trim=start_pts={starts[0]}:end_pts={ends[^1]},setpts='");
        AppendRange(0, intervals.Count - 1);
        graph.Append("',select='gte(pts,0)'[vout];");
    }

    private static List<string> GetVideoEncoderFallbackChain(MediaInspection inspection, ClipSettings settings)
    {
        var useHevc = string.Equals(inspection.VideoCodec, "hevc", StringComparison.OrdinalIgnoreCase);
        if (settings.Device == ExecutionBackendPreference.Cpu)
            return [useHevc ? "libx265" : "libx264"];

        return useHevc
            ? ["hevc_nvenc", "hevc_amf", "hevc_qsv", "libx265"]
            : ["h264_nvenc", "h264_amf", "h264_qsv", "libx264"];
    }

    private static void AppendVideoEncoderArgs(List<string> args, string encoder)
    {
        args.AddRange(["-c:v", encoder]);
        if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
        {
            args.AddRange(["-preset", "p5", "-rc", "vbr", "-cq", "18", "-bf", "0"]);
        }
        else if (encoder is "libx264" or "libx265")
        {
            args.AddRange(["-preset", "fast", "-crf", "18", "-threads", "2"]);
        }
    }

    private static string ResolveAudioEncoder(MediaInspection media, ClipSettings settings) =>
        settings.AudioOutputCodec switch
        {
            AudioOutputCodec.Flac => "flac",
            AudioOutputCodec.PcmFloat32Wav => "pcm_f32le",
            AudioOutputCodec.Aac => "aac",
            _ => media.AudioCodec switch { "aac" => "aac", "flac" => "flac", "opus" => "libopus", _ => "pcm_f32le" }
        };

    private static void AppendAudioEncoderArgs(List<string> args, string encoder)
    {
        args.AddRange(["-c:a", encoder]);
        if (encoder == "aac") args.AddRange(["-b:a", "320k"]);
        if (encoder == "libopus") args.AddRange(["-b:a", "192k"]);
        if (encoder == "pcm_f32le") args.AddRange(["-rf64", "auto"]);
    }

    public string ResolveOutputExtension(MediaInspection media, ClipSettings settings) =>
        settings.AudioOutputCodec switch
        {
            AudioOutputCodec.Source when media.HasVideo && media.RecommendedExtension == ".webm" => ".mkv",
            AudioOutputCodec.Source => media.RecommendedExtension,
            AudioOutputCodec.Flac when !media.HasVideo => ".flac",
            AudioOutputCodec.PcmFloat32Wav when !media.HasVideo => ".wav",
            AudioOutputCodec.Aac when !media.HasVideo => ".m4a",
            AudioOutputCodec.Flac or AudioOutputCodec.PcmFloat32Wav => ".mkv",
            AudioOutputCodec.Aac when media.RecommendedExtension == ".webm" => ".mkv",
            _ => media.RecommendedExtension
        };

    private static async Task<(int ExitCode, string Stderr)> RunFfmpegAsync(
        string exe,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken,
        Action<string>? onOutput = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 FFmpeg：{exe}");
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        async Task DrainOutputAsync()
        {
            while (await proc.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
                onOutput?.Invoke(line);
        }
        var stdoutTask = DrainOutputAsync();

        try
        {
            await proc.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        await stdoutTask;
        var stderr = await stderrTask;
        return (proc.ExitCode, stderr);
    }

    private static (int ExitCode, string Stderr) RunFfmpegSync(string exe, IReadOnlyList<string> args, bool allowNonZeroExit)
    {
        var result = RunFfmpegAsync(exe, args, CancellationToken.None).GetAwaiter().GetResult();
        if (!allowNonZeroExit && result.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg 执行失败：{result.Stderr}");
        return result;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // Measure the first decoded sample on the same rebased clock used by FFmpeg's
    // filters and seeks. Container start_time alone cannot account for delayed audio.
    public static async Task<long> ReadAudioStartMicrosecondsAsync(string exe, string inputPath, CancellationToken ct)
    {
        var (code, log) = await RunFfmpegAsync(exe, ["-hide_banner", "-nostats", "-v", "info",
            "-i", inputPath, "-map", "0:a:0", "-af", "asettb=1/1000000,ashowinfo",
            "-frames:a", "1", "-f", "null", "-"], ct);
        var match = FirstAudioPtsRegex().Match(log);
        if (code != 0 || !match.Success)
            throw new InvalidDataException("无法读取首个音频样本的时间戳。");
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"\[Parsed_ashowinfo_[^\]]+\]\s+n:0\s+pts:(-?\d+)")]
    private static partial Regex FirstAudioPtsRegex();

    private static string FormatSec(double seconds) =>
        Math.Max(0.0, seconds).ToString("0.######", CultureInfo.InvariantCulture);

    private static double ParseDuration(string stderr)
    {
        var m = DurationRegex().Match(stderr);
        if (!m.Success) return 0d;
        var h = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var min = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        var s = double.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
        return h * 3600.0 + min * 60.0 + s;
    }

    private static int ParseChannels(string channelToken)
    {
        var c = channelToken.Trim().ToLowerInvariant();
        if (c.Contains("mono") || c.StartsWith("1 ")) return 1;
        if (c.Contains("stereo") || c.StartsWith("2 ")) return 2;
        if (c.Contains("5.1")) return 6;
        if (c.Contains("7.1")) return 8;
        return 2;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    [GeneratedRegex(@"Duration:\s*(?<h>\d+):(?<m>\d+):(?<s>\d+(?:\.\d+)?)")]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"Stream\s+#0:(?<idx>\d+)(?:\[[^\]]*\])?(?:\([^)]*\))?:\s*Audio:\s*(?<codec>[a-zA-Z0-9_]+).*?(?<sr>\d+)\s*Hz,\s*(?<ch>[^,]+)")]
    private static partial Regex AudioStreamRegex();

    [GeneratedRegex(@"Stream\s+#0:(?<idx>\d+)(?:\[[^\]]*\])?(?:\([^)]*\))?:\s*Video:\s*(?<codec>[a-zA-Z0-9_]+)[^\r\n]*")]
    private static partial Regex VideoStreamRegex();

    [GeneratedRegex(@",\s*(?<w>\d{2,5})x(?<h>\d{2,5})(?:[\s,\[]|$)")]
    private static partial Regex ResolutionRegex();
}
