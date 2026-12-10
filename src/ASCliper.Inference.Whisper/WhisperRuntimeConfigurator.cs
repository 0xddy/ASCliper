using ASCliper.Core.Configuration;
using ASCliper.Inference.Hardware;
using Whisper.net.LibraryLoader;

namespace ASCliper.Inference.Whisper;

/// <summary>
/// 配置 Whisper.net 多原生运行时优先级：CUDA12 优先 -> Vulkan 兼容 -> CPU 兜底。
/// </summary>
public static class WhisperRuntimeConfigurator
{
    private static readonly object SyncRoot = new();

    public static IReadOnlyList<RuntimeLibrary> Configure(
        ExecutionBackendPreference preference,
        HardwareProbeResult? probe = null)
    {
        var plan = HardwareAcceleratorDetector.ResolvePlan(preference, probe);
        var mapped = plan.WhisperPriorityOrder
            .Select(MapLibrary)
            .Distinct()
            .ToList();

        lock (SyncRoot)
        {
            RuntimeOptions.RuntimeLibraryOrder = mapped;
        }

        return mapped;
    }

    private static RuntimeLibrary MapLibrary(WhisperBackendKind kind) => kind switch
    {
        WhisperBackendKind.Cuda => RuntimeLibrary.Cuda12,
        WhisperBackendKind.Vulkan => RuntimeLibrary.Vulkan,
        _ => RuntimeLibrary.Cpu
    };
}
