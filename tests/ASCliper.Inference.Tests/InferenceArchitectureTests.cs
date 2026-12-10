using ASCliper.Core.Configuration;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Hardware;
using ASCliper.Inference.Onnx.Models;
using ASCliper.Inference.Whisper;
using Whisper.net.LibraryLoader;
using Xunit;

namespace ASCliper.Inference.Tests;

public sealed class InferenceArchitectureTests
{
    [Fact]
    public void HardwareDetector_AutoMode_PrefersNvidiaCudaWhenRuntimeLibsPresent()
    {
        var probe = new HardwareProbeResult(
            HasNvidiaCudaDriver: true,
            HasCuda12RuntimeLibs: true,
            HasDirectX12: true,
            HasVulkanDriver: true,
            HasStagedOnnxCuda: true,
            HasStagedOnnxDirectMl: true,
            OnnxCudaDirectory: "runtimes/onnx-cuda",
            OnnxDirectMlDirectory: "runtimes/onnx-directml",
            CudaRuntimeDirectories: ["runtimes/cuda12-libs"]);

        var plan = HardwareAcceleratorDetector.ResolvePlan(ExecutionBackendPreference.Auto, probe);

        Assert.Equal(OnnxBackendKind.Cuda, plan.OnnxBackend);
        Assert.Equal(RuntimeLibrary.Cuda12, WhisperRuntimeConfigurator.Configure(ExecutionBackendPreference.Cuda, probe)[0]);
        Assert.Equal([WhisperBackendKind.Cuda, WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu], plan.WhisperPriorityOrder);
        Assert.Equal("h264_nvenc", plan.PreferredVideoEncoders[0]);
    }

    [Fact]
    public void HardwareDetector_NvidiaWithoutCudaRedist_AutomaticallyUsesDirectMlAndNvenc()
    {
        var probe = new HardwareProbeResult(
            HasNvidiaCudaDriver: true,
            HasCuda12RuntimeLibs: false,
            HasDirectX12: true,
            HasVulkanDriver: true,
            HasStagedOnnxCuda: true,
            HasStagedOnnxDirectMl: true,
            OnnxCudaDirectory: "runtimes/onnx-cuda",
            OnnxDirectMlDirectory: "runtimes/onnx-directml",
            CudaRuntimeDirectories: []);

        var plan = HardwareAcceleratorDetector.ResolvePlan(ExecutionBackendPreference.Auto, probe);

        Assert.Equal(OnnxBackendKind.DirectMl, plan.OnnxBackend);
        Assert.Equal([WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu], plan.WhisperPriorityOrder);
        Assert.Equal("h264_nvenc", plan.PreferredVideoEncoders[0]);
    }

    [Fact]
    public void HardwareDetector_NonNvidiaGpu_FallsBackToDirectMlAndVulkan()
    {
        var probe = new HardwareProbeResult(
            HasNvidiaCudaDriver: false,
            HasCuda12RuntimeLibs: false,
            HasDirectX12: true,
            HasVulkanDriver: true,
            HasStagedOnnxCuda: true,
            HasStagedOnnxDirectMl: true,
            OnnxCudaDirectory: "runtimes/onnx-cuda",
            OnnxDirectMlDirectory: "runtimes/onnx-directml",
            CudaRuntimeDirectories: []);

        var plan = HardwareAcceleratorDetector.ResolvePlan(ExecutionBackendPreference.Auto, probe);

        Assert.Equal(OnnxBackendKind.DirectMl, plan.OnnxBackend);
        Assert.Equal([WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu], plan.WhisperPriorityOrder);

        var whisperOrder = WhisperRuntimeConfigurator.Configure(ExecutionBackendPreference.DirectMlVulkan, probe);
        Assert.Equal([RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu], whisperOrder);
    }

    [Theory]
    [InlineData(99, 13)]
    [InlineData(100, 13)]
    [InlineData(101, 14)]
    [InlineData(2800, 364)]
    public void AudioTokenCountUsesHundredFrameBlocks(int frames, int expected) =>
        Assert.Equal(expected, OnnxQwen3ForcedAligner.AudioTokenCount(frames));

    [Fact]
    public void ModelCatalog_Qwen3Asr_RequiresBothAsrAndForcedAligner()
    {
        var settings = new ClipSettings
        {
            SpeechModel = SpeechModelId.Qwen3Asr17B,
            ReviewModel = SpeechModelId.WhisperLargeV3
        };

        var required = ModelCatalog.GetRequiredComponents(settings);

        Assert.Contains(ModelComponentIds.SileroVad, required);
        Assert.Contains(ModelComponentIds.AstAudioSet, required);
        Assert.Contains(ModelComponentIds.ClapHtsat, required);
        Assert.Contains(ModelComponentIds.Qwen3Asr17B, required);
        Assert.Contains(ModelComponentIds.Qwen3ForcedAligner06B, required);
        Assert.Contains(ModelComponentIds.WhisperLargeV3, required);
    }

    [Fact]
    public async Task Qwen3ForcedAligner_WordSplitterAndSlotDecoding_WorksForCjkAndEnglish()
    {
        using var splitter = new MultilingualWordSplitter();
        var mixed = splitter.SplitWords("你好 ASMR world！", "zh");
        Assert.Equal(["你", "好", "ASMR", "world"], mixed);

        var korean = splitter.SplitWords("안녕하세요 오늘 방송", "ko");
        Assert.Equal(["안녕하세요", "오늘", "방송"], korean);

        await using var aligner = new OnnxQwen3ForcedAligner("models/qwen3-aligner", ExecutionBackendPreference.Cpu);
        var (tokenIds, slots) = aligner.BuildAlignmentPrompt("你好 world", "zh", w => [w.Length + 100]);

        Assert.Equal(3, slots.Count);
        Assert.Equal(OnnxQwen3ForcedAligner.TimestampTokenId, tokenIds[slots[0].StartSlotPos]);
        Assert.Equal(OnnxQwen3ForcedAligner.TimestampTokenId, tokenIds[slots[0].EndSlotPos]);

        var timestamps = OnnxQwen3ForcedAligner.DecodeSlotIndices(
            [("你", 10, 15), ("好", 15, 22)],
            clipStartOffsetSeconds: 100.0,
            clipDurationSeconds: 5.0);

        Assert.Equal(2, timestamps.Count);
        Assert.Equal(100.8, timestamps[0].Start, precision: 3);
        Assert.Equal(101.2, timestamps[0].End, precision: 3);
    }
}
