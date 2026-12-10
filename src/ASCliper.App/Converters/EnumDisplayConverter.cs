using System.Globalization;
using ASCliper.Core.Configuration;
using ASCliper.Inference.Catalog;
using Avalonia.Data.Converters;

namespace ASCliper.App.Converters;

/// <summary>
/// 将核心枚举与语言代码映射为正式产品级中文选项文案（简洁清晰，不发生省略截断）。
/// </summary>
public sealed class EnumDisplayConverter : IValueConverter
{
    public static EnumDisplayConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        RecognitionStrictness.Relaxed => "宽松 · 保留细节",
        RecognitionStrictness.Balanced => "均衡 · 推荐",
        RecognitionStrictness.Strict => "严格 · 净音优先",

        SpeechModelId.WhisperLargeV3 => "Whisper large-v3",
        SpeechModelId.WhisperLargeV3Turbo => "Whisper Turbo",
        SpeechModelId.Qwen3Asr17B => "Qwen3-ASR 1.7B",

        ExecutionBackendPreference.Auto => "自动优选显卡",
        ExecutionBackendPreference.Cuda => "NVIDIA CUDA",
        ExecutionBackendPreference.DirectMlVulkan => "通用显卡加速",
        ExecutionBackendPreference.Cpu => "仅使用 CPU",

        BoundaryRefinementMode.NaturalSmooth => "自然平滑 · 推荐",
        BoundaryRefinementMode.StrictClean => "严苛净切",
        BoundaryRefinementMode.Exact => "精准原切点",

        OutputKind.Auto => "跟随原素材",
        OutputKind.AudioOnly => "仅导出音频",
        OutputKind.Video => "保留视频画面",

        VideoCutMode.Copy => "优先原编码复制",
        VideoCutMode.Precise => "逐帧精确重编码",

        AudioOutputCodec.Source => "保持原格式",
        AudioOutputCodec.Flac => "FLAC 无损",
        AudioOutputCodec.PcmFloat32Wav => "WAV 无损浮点",
        AudioOutputCodec.Aac => "AAC 高音质",

        ModelDownloadMirror.OfficialHuggingFace => "国际官方源 (Hugging Face)",
        ModelDownloadMirror.HfMirrorCn => "国内加速镜像 (HF-Mirror)",

        string lang => lang.ToLowerInvariant() switch
        {
            "auto" => "自动识别",
            "zh" => "中文",
            "ja" => "日语",
            "ko" => "韩语",
            "en" => "英语",
            _ => lang
        },

        _ => value?.ToString() ?? string.Empty
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
