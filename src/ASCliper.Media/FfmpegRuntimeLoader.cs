using FFmpeg.AutoGen;

namespace ASCliper.Media;

/// <summary>
/// FFmpeg 7.1 Shared DLL 动态加载器与硬件视频编码器探测。
/// </summary>
public static unsafe class FfmpegRuntimeLoader
{
    private static readonly object SyncRoot = new();
    private static bool _initialized;

    public static bool IsInitialized => _initialized;

    public static string? ConfiguredRootPath { get; private set; }

    public static bool TryInitialize(out string statusMessage, string? ffmpegBinDirectory = null)
    {
        lock (SyncRoot)
        {
            if (_initialized)
            {
                statusMessage = $"FFmpeg 已就绪 (libavcodec {ffmpeg.avcodec_version()})";
                return true;
            }

            try
            {
                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(ffmpegBinDirectory))
                    candidates.Add(ffmpegBinDirectory);

                candidates.Add(Path.Combine(AppContext.BaseDirectory, "runtimes", "ffmpeg"));
                candidates.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
                candidates.Add(AppContext.BaseDirectory);

                var libPattern = OperatingSystem.IsWindows()
                    ? "avcodec-*.dll"
                    : (OperatingSystem.IsMacOS() ? "libavcodec*.dylib" : "libavcodec.so*");
                var resolved = candidates.FirstOrDefault(dir =>
                    Directory.Exists(dir) && Directory.EnumerateFiles(dir, libPattern).Any());

                if (resolved is null)
                {
                    statusMessage = "未找到 FFmpeg 7.1 Shared DLL (avcodec-*.dll)，请放置于 runtimes/ffmpeg/ 目录。";
                    return false;
                }

                ffmpeg.RootPath = resolved;
                ConfiguredRootPath = resolved;

                var avcodecVer = ffmpeg.avcodec_version();
                var avformatVer = ffmpeg.avformat_version();
                _initialized = true;
                statusMessage = $"FFmpeg Shared 运行时就绪 (avcodec={avcodecVer}, avformat={avformatVer})";
                return true;
            }
            catch (Exception ex)
            {
                statusMessage = $"未检测到 FFmpeg 7.1 Shared DLL：{ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// 探测当前 FFmpeg 构建支持的硬件/软件视频编码器优先级列表（NVENC 优先，其次 AMF/QSV，兜底 libx264/libx265）。
    /// </summary>
    public static IReadOnlyList<string> ProbeAvailableVideoEncoders()
    {
        if (!_initialized) return [];

        string[] candidates = ["h264_nvenc", "hevc_nvenc", "h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv", "libx264", "libx265"];
        var available = new List<string>();
        foreach (var name in candidates)
        {
            if (ffmpeg.avcodec_find_encoder_by_name(name) != null)
            {
                available.Add(name);
            }
        }

        return available;
    }
}
