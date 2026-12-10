using ASCliper.Core.Configuration;
using ASCliper.Inference.Abstractions;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Onnx.Models;
using ASCliper.Inference.Whisper;

namespace ASCliper.Worker;

/// <summary>
/// 统一 AI 推理工厂：按配置路由 Whisper.net (CUDA12/Vulkan/CPU) 与 ONNX Runtime (CUDA/DirectML/CPU)。
/// </summary>
public sealed class DefaultInferenceEngineFactory : IInferenceEngineFactory
{
    /// <summary>
    /// 在执行耗时的音轨提取前先快速核验当前配置所需的全部本地离线模型，避免分析数分钟后才报缺模型。
    /// </summary>
    public static IReadOnlyList<string> FindMissingRequiredModels(ClipSettings settings)
    {
        var required = ModelCatalog.GetRequiredComponents(settings);
        var checks = ModelCatalog.InspectModels(settings, settings.ModelsDirectory);
        var missing = new List<string>();
        foreach (var item in checks)
        {
            if (required.Contains(item.Id) && !item.IsReady)
            {
                missing.Add(item.Name);
            }
        }

        return missing;
    }

    public static string FormatMissingModelsMessage(IReadOnlyList<string> missingModelNames) =>
        missingModelNames.Count == 1
            ? $"{missingModelNames[0]} 尚未安装。"
            : $"以下必需模型尚未安装：{string.Join("、", missingModelNames)}。";

    public static void EnsureRequiredModelsInstalled(ClipSettings settings)
    {
        var missing = FindMissingRequiredModels(settings);
        if (missing.Count > 0)
        {
            throw new FileNotFoundException(FormatMissingModelsMessage(missing));
        }
    }

    public ISpeechRecognizer CreateSpeechRecognizer(SpeechModelId modelId, ClipSettings settings)
    {
        return modelId switch
        {
            SpeechModelId.WhisperLargeV3 => new WhisperSpeechRecognizer(
                Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.WhisperLargeV3].RelativePath, "ggml-large-v3.bin"),
                settings.Device),

            SpeechModelId.WhisperLargeV3Turbo => new WhisperSpeechRecognizer(
                Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.WhisperLargeV3Turbo].RelativePath, "ggml-large-v3-turbo.bin"),
                settings.Device),

            SpeechModelId.Qwen3Asr17B => new OnnxQwen3AsrRecognizer(
                Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.Qwen3Asr17B].RelativePath),
                new OnnxQwen3ForcedAligner(
                    Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.Qwen3ForcedAligner06B].RelativePath),
                    settings.Device),
                settings.Device),

            _ => throw new ArgumentOutOfRangeException(nameof(modelId), modelId, "未知的语音识别模型。")
        };
    }

    public IVadDetector CreateVadDetector(ClipSettings settings)
    {
        var path = Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.SileroVad].RelativePath, "silero_vad.onnx");
        return new OnnxSileroVadDetector(path, settings.Device);
    }

    public IAcousticClassifier CreateAcousticClassifier(ClipSettings settings)
    {
        var dir = Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.AstAudioSet].RelativePath);
        return new OnnxAstClassifier(dir, settings.Device);
    }

    public ISemanticMatcher CreateSemanticMatcher(ClipSettings settings)
    {
        var dir = Path.Combine(settings.ModelsDirectory, ModelCatalog.All[ModelComponentIds.ClapHtsat].RelativePath);
        return new OnnxClapSemanticMatcher(dir, settings.Device);
    }
}
