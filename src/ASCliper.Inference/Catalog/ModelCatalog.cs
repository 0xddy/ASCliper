using ASCliper.Core.Configuration;
using ASCliper.Core.Ipc;
using ASCliper.Inference.Download;

namespace ASCliper.Inference.Catalog;

public static class ModelComponentIds
{
    public const string SileroVad = "silero-vad";
    public const string AstAudioSet = "ast";
    public const string ClapHtsat = "clap";
    public const string WhisperLargeV3 = "whisper-large-v3";
    public const string WhisperLargeV3Turbo = "whisper-turbo";
    public const string Qwen3Asr17B = "qwen3-asr";
    public const string Qwen3ForcedAligner06B = "qwen3-aligner";
}

public enum ModelDownloadMirror
{
    /// <summary>Hugging Face 官方源（https://huggingface.co）。</summary>
    OfficialHuggingFace,
    /// <summary>HF-Mirror 国内加速镜像（https://hf-mirror.com）。</summary>
    HfMirrorCn
}

public sealed record ModelAssetDescriptor(
    string ComponentId,
    string DisplayName,
    string RelativePath,
    IReadOnlyList<string> RequiredFiles,
    string FormatNote,
    string ApproxSizeText,
    bool SupportsDirectDownload,
    IReadOnlyList<ModelDownloadItem> DefaultDownloadItems,
    string? ManualInstallHint = null,
    IReadOnlyList<string>? AlternateRequiredFiles = null);

/// <summary>
/// 本地模型目录清单、镜像地址解析与按配置依赖解析（彻底替代 Python model_catalog.py + environment.json）。
/// </summary>
public static class ModelCatalog
{
    public const string OfficialHfBase = "https://huggingface.co";
    public const string HfMirrorBase = "https://hf-mirror.com";

    // Installed tools use the adjacent models folder even when launched by the project manager.
    // Development builds can still use a models folder in the caller's working directory.
    public static string DefaultModelsDirectory
    {
        get
        {
            var installed = Path.Combine(AppContext.BaseDirectory, "models");
            return Directory.Exists(installed) ? installed : Path.GetFullPath("models");
        }
    }

    public static string GetMirrorBaseUrl(ModelDownloadMirror mirror) => mirror switch
    {
        ModelDownloadMirror.HfMirrorCn => HfMirrorBase,
        _ => OfficialHfBase
    };

    public static IReadOnlyDictionary<string, ModelAssetDescriptor> All { get; } =
        new Dictionary<string, ModelAssetDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [ModelComponentIds.SileroVad] = new(
                ModelComponentIds.SileroVad,
                "Silero VAD 语音活动检测",
                "silero-vad",
                ["silero_vad.onnx"],
                "ONNX 语音分段检测",
                "~2 MB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.SileroVad,
                        "silero-vad/silero_vad.onnx",
                        $"{OfficialHfBase}/onnx-community/silero-vad/resolve/main/onnx/model.onnx")
                ]),

            [ModelComponentIds.AstAudioSet] = new(
                ModelComponentIds.AstAudioSet,
                "AST AudioSet 527 类声学分类",
                "ast",
                ["config.json", "onnx/model.onnx"],
                "527 类声学事件识别模型（支持导入本地已有权重）",
                "~331 MB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.AstAudioSet,
                        "ast/config.json",
                        $"{OfficialHfBase}/Xenova/ast-finetuned-audioset-10-10-0.4593/resolve/249a1fbf0286b40e7f1ed687a8ae396997bf7dc6/config.json",
                        ExpectedSizeBytes: 26792,
                        ExpectedSha256: "49d0dce922da23685787c73a874d9b1ffa97297f8cc4dc0a4e8bef219725e44d"),
                    new(
                        ModelComponentIds.AstAudioSet,
                        "ast/preprocessor_config.json",
                        $"{OfficialHfBase}/Xenova/ast-finetuned-audioset-10-10-0.4593/resolve/249a1fbf0286b40e7f1ed687a8ae396997bf7dc6/preprocessor_config.json",
                        ExpectedSizeBytes: 297,
                        ExpectedSha256: "8d04ba5a9c6fca5d39d0de2b1fd05ecf79deb589fbba279728bbebac39934231"),
                    new(
                        ModelComponentIds.AstAudioSet,
                        "ast/onnx/model.onnx",
                        $"{OfficialHfBase}/Xenova/ast-finetuned-audioset-10-10-0.4593/resolve/249a1fbf0286b40e7f1ed687a8ae396997bf7dc6/onnx/model.onnx",
                        ExpectedSizeBytes: 346754297,
                        ExpectedSha256: "6ff353b1e809da25f900b54494fd4ac12a6fc7db1e25195e238f21be125bb4bd")
                ]),

            [ModelComponentIds.ClapHtsat] = new(
                ModelComponentIds.ClapHtsat,
                "LAION CLAP 声音语义双塔",
                "clap",
                ["vocab.json", "merges.txt", "onnx/audio_model.onnx", "onnx/text_model.onnx"],
                "ONNX 双塔 (Text Tower 静态预编码缓存)",
                "~590 MB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.ClapHtsat,
                        "clap/vocab.json",
                        $"{OfficialHfBase}/Xenova/clap-htsat-unfused/resolve/main/vocab.json"),
                    new(
                        ModelComponentIds.ClapHtsat,
                        "clap/merges.txt",
                        $"{OfficialHfBase}/Xenova/clap-htsat-unfused/resolve/main/merges.txt"),
                    new(
                        ModelComponentIds.ClapHtsat,
                        "clap/onnx/audio_model.onnx",
                        $"{OfficialHfBase}/Xenova/clap-htsat-unfused/resolve/main/onnx/audio_model.onnx"),
                    new(
                        ModelComponentIds.ClapHtsat,
                        "clap/onnx/text_model.onnx",
                        $"{OfficialHfBase}/Xenova/clap-htsat-unfused/resolve/main/onnx/text_model.onnx")
                ]),

            [ModelComponentIds.WhisperLargeV3] = new(
                ModelComponentIds.WhisperLargeV3,
                "Whisper large-v3 (GGML)",
                "whisper-large-v3",
                ["ggml-large-v3.bin"],
                "GGML (Whisper.net CUDA12 / Vulkan / CPU)",
                "~2.9 GB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.WhisperLargeV3,
                        "whisper-large-v3/ggml-large-v3.bin",
                        $"{OfficialHfBase}/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-large-v3.bin",
                        ExpectedSizeBytes: 3095033483,
                        ExpectedSha256: "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2")
                ]),

            [ModelComponentIds.WhisperLargeV3Turbo] = new(
                ModelComponentIds.WhisperLargeV3Turbo,
                "Whisper large-v3-turbo (GGML)",
                "whisper-turbo",
                ["ggml-large-v3-turbo.bin"],
                "GGML (Whisper.net CUDA12 / Vulkan / CPU)",
                "~1.5 GB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.WhisperLargeV3Turbo,
                        "whisper-turbo/ggml-large-v3-turbo.bin",
                        $"{OfficialHfBase}/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo.bin")
                ]),

            [ModelComponentIds.Qwen3Asr17B] = new(
                ModelComponentIds.Qwen3Asr17B,
                "Qwen3-ASR-1.7B (ONNX)",
                "qwen3-asr",
                [
                    "vocab.json",
                    "merges.txt",
                    "audio_encoder_fp16.onnx",
                    "audio_encoder_fp16.onnx_data",
                    "embed_tokens_q4.onnx",
                    "embed_tokens_q4.onnx_data",
                    "decoder_model_merged_q4.onnx",
                    "decoder_model_merged_q4.onnx_data"
                ],
                "ONNX FP16/Q4 (CUDA / DirectML / CPU · 支持一键下载)",
                "~1.9 GB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/vocab.json",
                        $"{OfficialHfBase}/Qwen/Qwen3-ASR-1.7B/resolve/7278e1e70fe206f11671096ffdd38061171dd6e5/vocab.json",
                        ExpectedSizeBytes: 2776833,
                        ExpectedSha256: "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/merges.txt",
                        $"{OfficialHfBase}/Qwen/Qwen3-ASR-1.7B/resolve/7278e1e70fe206f11671096ffdd38061171dd6e5/merges.txt",
                        ExpectedSizeBytes: 1671853,
                        ExpectedSha256: "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/audio_encoder_fp16.onnx",
                        $"{OfficialHfBase}/subtitleking/qwen3-asr-1.7b-onnx/resolve/c777781bb694c71f85a422df5b4850bc141667fa/onnx/audio_encoder_fp16.onnx",
                        ExpectedSizeBytes: 108938,
                        ExpectedSha256: "f389bd0e12afa5c01e7f8be036031d1232c9b4be716075cefd17ba97e6d1972d"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/audio_encoder_fp16.onnx_data",
                        $"{OfficialHfBase}/subtitleking/qwen3-asr-1.7b-onnx/resolve/c777781bb694c71f85a422df5b4850bc141667fa/onnx/audio_encoder_fp16.onnx_data",
                        ExpectedSizeBytes: 634978752,
                        ExpectedSha256: "1fee3b9a044afb7d2118f497e28fb93a6e6fc35c85d50c4acee1bfac06d410b2"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/embed_tokens_q4.onnx",
                        $"{OfficialHfBase}/subtitleking/qwen3-asr-1.7b-onnx/resolve/c777781bb694c71f85a422df5b4850bc141667fa/onnx/embed_tokens_q4.onnx",
                        ExpectedSizeBytes: 675,
                        ExpectedSha256: "2bbc36b42fcaf7a20a94af525342a2fc63777f9caef665cc750d69254f5f56e0"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/embed_tokens_q4.onnx_data",
                        $"{OfficialHfBase}/subtitleking/qwen3-asr-1.7b-onnx/resolve/c777781bb694c71f85a422df5b4850bc141667fa/onnx/embed_tokens_q4.onnx_data",
                        ExpectedSizeBytes: 194478080,
                        ExpectedSha256: "f8799bd25d1584bc5eff048b4ebd1e3e863d963cacab9e84b6d4c5dd9337a12c"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/decoder_model_merged_q4.onnx",
                        $"{OfficialHfBase}/subtitleking/qwen3-asr-1.7b-onnx/resolve/c777781bb694c71f85a422df5b4850bc141667fa/onnx/decoder_model_merged_q4.onnx",
                        ExpectedSizeBytes: 189661,
                        ExpectedSha256: "e82044dce65a8c59859828c0f1f6fcd6b120b619034566437ea3fc2e4625a64a"),
                    new(
                        ModelComponentIds.Qwen3Asr17B,
                        "qwen3-asr/decoder_model_merged_q4.onnx_data",
                        $"{OfficialHfBase}/subtitleking/qwen3-asr-1.7b-onnx/resolve/c777781bb694c71f85a422df5b4850bc141667fa/onnx/decoder_model_merged_q4.onnx_data",
                        ExpectedSizeBytes: 1084137472,
                        ExpectedSha256: "dc27a3233b1d9e252ceb62083783987ace722398a27dca6f097cee60275dd0c8")
                ],
                AlternateRequiredFiles: ["vocab.json", "merges.txt", "conv_frontend.onnx", "encoder.onnx", "decoder.onnx"]),

            [ModelComponentIds.Qwen3ForcedAligner06B] = new(
                ModelComponentIds.Qwen3ForcedAligner06B,
                "Qwen3-ForcedAligner-0.6B (ONNX)",
                "qwen3-aligner",
                ["vocab.json", "merges.txt", "model.onnx"],
                "ONNX Q4 非自回归 80ms 时间槽对齐（支持一键下载）",
                "~1.0 GB",
                SupportsDirectDownload: true,
                DefaultDownloadItems:
                [
                    new(
                        ModelComponentIds.Qwen3ForcedAligner06B,
                        "qwen3-aligner/vocab.json",
                        $"{OfficialHfBase}/Qwen/Qwen3-ForcedAligner-0.6B/resolve/c7cbfc2048c462b0d63a45797104fc9db3ad62b7/vocab.json",
                        ExpectedSizeBytes: 2776833,
                        ExpectedSha256: "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910"),
                    new(
                        ModelComponentIds.Qwen3ForcedAligner06B,
                        "qwen3-aligner/merges.txt",
                        $"{OfficialHfBase}/Qwen/Qwen3-ForcedAligner-0.6B/resolve/c7cbfc2048c462b0d63a45797104fc9db3ad62b7/merges.txt",
                        ExpectedSizeBytes: 1671853,
                        ExpectedSha256: "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5"),
                    new(
                        ModelComponentIds.Qwen3ForcedAligner06B,
                        "qwen3-aligner/model.onnx",
                        $"{OfficialHfBase}/valoomba/Qwen3-ForcedAligner-0.6B-ONNX/resolve/261c9ed100c1b18a4a1fbc488e05625dc9a4ae5c/onnx/model_q4.onnx",
                        ExpectedSizeBytes: 1048397349,
                        ExpectedSha256: "59b528896d70b34e57838e160d16d5f7cfc02d86c7c6ad46cdc57c25c15497b7")
                ])
        };

    /// <summary>
    /// 按所选镜像源重写模型下载地址（支持 Hugging Face 官方与 HF-Mirror 国内镜像）。
    /// </summary>
    public static IReadOnlyList<ModelDownloadItem> ResolveDownloadItems(
        string componentId,
        ModelDownloadMirror mirror = ModelDownloadMirror.OfficialHuggingFace)
    {
        if (!All.TryGetValue(componentId, out var descriptor))
            return [];

        var targetBase = GetMirrorBaseUrl(mirror);
        return descriptor.DefaultDownloadItems
            .Select(item =>
            {
                var url = item.Url.StartsWith(OfficialHfBase, StringComparison.OrdinalIgnoreCase)
                    ? targetBase + item.Url[OfficialHfBase.Length..]
                    : item.Url;
                return item with { Url = url };
            })
            .ToList();
    }

    public static IReadOnlySet<string> GetRequiredComponents(ClipSettings settings)
    {
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ModelComponentIds.SileroVad,
            ModelComponentIds.AstAudioSet
        };

        AddSpeechModel(required, settings.SpeechModel);
        if (settings.ReviewEnabled)
        {
            AddSpeechModel(required, settings.ReviewModel);
        }

        if (settings.RequiresClap)
        {
            required.Add(ModelComponentIds.ClapHtsat);
        }

        if (settings.RequiresQwenForcedAligner)
        {
            required.Add(ModelComponentIds.Qwen3ForcedAligner06B);
        }

        return required;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, DateTime Modified, string Digest)>
        WhisperDigests = new();

    private static bool IsWhisperDigestValid(FileInfo file, string expected)
    {
        try
        {
            var size = file.Length;
            var modified = file.LastWriteTimeUtc;
            if (!WhisperDigests.TryGetValue(file.FullName, out var cached) || cached.Size != size || cached.Modified != modified)
            {
                using var stream = file.OpenRead();
                cached = (size, modified, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)));
                WhisperDigests[file.FullName] = cached;
            }
            return string.Equals(cached.Digest, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static IReadOnlyList<ComponentCheckItem> InspectModels(ClipSettings settings, string modelsRootDirectory)
    {
        var required = GetRequiredComponents(settings);
        var checks = new List<ComponentCheckItem>();

        foreach (var descriptor in All.Values)
        {
            var baseDir = Path.Combine(modelsRootDirectory, descriptor.RelativePath);
            var missing = descriptor.RequiredFiles
                .Where(f =>
                {
                    var info = new FileInfo(Path.Combine(baseDir, f));
                    var asset = descriptor.DefaultDownloadItems.FirstOrDefault(item =>
                        item.RelativePath == $"{descriptor.RelativePath}/{f}");
                    return !info.Exists || info.Length == 0 || (asset?.ExpectedSizeBytes is long size && info.Length != size)
                        || (descriptor.ComponentId == ModelComponentIds.WhisperLargeV3 && asset?.ExpectedSha256 is string hash
                            && !IsWhisperDigestValid(info, hash));
                })
                .ToList();

            var isReady = missing.Count == 0;
            if (!isReady && descriptor.AlternateRequiredFiles is { Count: > 0 } altFiles)
            {
                var altReady = altFiles.All(f =>
                {
                    var info = new FileInfo(Path.Combine(baseDir, f));
                    return info.Exists && info.Length > 0;
                });
                if (altReady)
                {
                    isReady = true;
                    missing.Clear();
                }
            }

            var isRequired = required.Contains(descriptor.ComponentId);
            var detail = isReady
                ? $"已就绪 · {baseDir}"
                : $"{(isRequired ? "[当前配置必需] " : "[可选] ")}缺失或校验失败：{string.Join(", ", missing)}";

            checks.Add(new ComponentCheckItem(
                descriptor.ComponentId,
                descriptor.DisplayName,
                IsReady: isReady,
                PathOrDetail: detail));
        }

        return checks;
    }

    /// <summary>
    /// 从本地已有目录（例如旧版 ASMRCLIP/models/ast）免下载复用已验证的 AST ONNX 权重。
    /// </summary>
    public static int TryImportExistingModelFiles(string sourceModelDirectory, string targetModelsRootDirectory, string componentId)
    {
        if (!All.TryGetValue(componentId, out var descriptor) || !Directory.Exists(sourceModelDirectory))
            return 0;

        var copied = 0;
        var targetBase = Path.Combine(targetModelsRootDirectory, descriptor.RelativePath);

        foreach (var relFile in descriptor.RequiredFiles)
        {
            var src = Path.Combine(sourceModelDirectory, relFile);
            if (!File.Exists(src)) continue;

            var dst = Path.Combine(targetBase, relFile);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
            copied++;
        }

        return copied;
    }

    private static void AddSpeechModel(ISet<string> target, SpeechModelId modelId)
    {
        switch (modelId)
        {
            case SpeechModelId.WhisperLargeV3:
                target.Add(ModelComponentIds.WhisperLargeV3);
                break;
            case SpeechModelId.WhisperLargeV3Turbo:
                target.Add(ModelComponentIds.WhisperLargeV3Turbo);
                break;
            case SpeechModelId.Qwen3Asr17B:
                target.Add(ModelComponentIds.Qwen3Asr17B);
                target.Add(ModelComponentIds.Qwen3ForcedAligner06B);
                break;
        }
    }
}
