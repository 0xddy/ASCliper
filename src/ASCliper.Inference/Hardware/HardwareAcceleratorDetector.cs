using System.Runtime.InteropServices;
using ASCliper.Core.Configuration;

namespace ASCliper.Inference.Hardware;

public enum OnnxBackendKind
{
    Cuda,
    DirectMl,
    Cpu
}

public enum WhisperBackendKind
{
    Cuda,
    Vulkan,
    Cpu
}

public sealed record HardwareProbeResult(
    bool HasNvidiaCudaDriver,
    bool HasCuda12RuntimeLibs,
    bool HasDirectX12,
    bool HasVulkanDriver,
    bool HasStagedOnnxCuda,
    bool HasStagedOnnxDirectMl,
    string OnnxCudaDirectory,
    string OnnxDirectMlDirectory,
    IReadOnlyList<string> CudaRuntimeDirectories);

public sealed record ExecutionBackendPlan(
    ExecutionBackendPreference Requested,
    OnnxBackendKind OnnxBackend,
    IReadOnlyList<WhisperBackendKind> WhisperPriorityOrder,
    IReadOnlyList<string> PreferredVideoEncoders,
    string Summary);

/// <summary>
/// 本地 GPU 与推理后端探测器：
/// 优先检测完整的 NVIDIA CUDA 12 + cuDNN 9 运行时；若用户未安装 CUDA Redistributable 或使用 AMD/Intel 显卡，
/// 则自动无缝路由至 DirectML + Vulkan GPU 加速，最后兜底 CPU。
/// </summary>
public static class HardwareAcceleratorDetector
{
    public static HardwareProbeResult Probe(string? baseDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var cudaDir = Path.Combine(root, "runtimes", "onnx-cuda");
        var dmlDir = Path.Combine(root, "runtimes", "onnx-directml");

        var hasStagedCuda = File.Exists(Path.Combine(cudaDir, "onnxruntime.dll"))
                            && File.Exists(Path.Combine(cudaDir, "onnxruntime_providers_cuda.dll"));
        var hasStagedDml = File.Exists(Path.Combine(dmlDir, "onnxruntime.dll"));

        var hasNvidia = CanLoadSystemLibrary("nvcuda.dll");
        var hasDx12 = OperatingSystem.IsWindows() && CanLoadSystemLibrary("dxgi.dll");
        var hasVulkan = CanLoadSystemLibrary("vulkan-1.dll");

        var (hasCuda12Libs, cudaLibDirs) = ProbeCuda12RuntimeLibraries(root, cudaDir);

        return new HardwareProbeResult(
            HasNvidiaCudaDriver: hasNvidia,
            HasCuda12RuntimeLibs: hasCuda12Libs,
            HasDirectX12: hasDx12,
            HasVulkanDriver: hasVulkan,
            HasStagedOnnxCuda: hasStagedCuda,
            HasStagedOnnxDirectMl: hasStagedDml,
            OnnxCudaDirectory: cudaDir,
            OnnxDirectMlDirectory: dmlDir,
            CudaRuntimeDirectories: cudaLibDirs);
    }

    public static ExecutionBackendPlan ResolvePlan(
        ExecutionBackendPreference preference,
        HardwareProbeResult? probe = null)
    {
        var hw = probe ?? Probe();

        return preference switch
        {
            ExecutionBackendPreference.Cpu => new ExecutionBackendPlan(
                Requested: preference,
                OnnxBackend: OnnxBackendKind.Cpu,
                WhisperPriorityOrder: [WhisperBackendKind.Cpu],
                PreferredVideoEncoders: ["libx264", "libx265"],
                Summary: "CPU 模式（ONNX CPU + Whisper CPU + 软件编码）"),

            ExecutionBackendPreference.Cuda => new ExecutionBackendPlan(
                Requested: preference,
                OnnxBackend: hw.HasNvidiaCudaDriver && hw.HasCuda12RuntimeLibs ? OnnxBackendKind.Cuda : OnnxBackendKind.Cpu,
                WhisperPriorityOrder: [WhisperBackendKind.Cuda],
                PreferredVideoEncoders: ["h264_nvenc", "hevc_nvenc", "libx264", "libx265"],
                Summary: hw.HasNvidiaCudaDriver && hw.HasCuda12RuntimeLibs
                    ? "NVIDIA CUDA 12 强制模式（ONNX CUDA + Whisper CUDA12 + NVENC）"
                    : "请求 CUDA 但缺少 NVIDIA 驱动或 CUDA 12/cuDNN 9 运行库（cublasLt64_12.dll / cudnn64_9.dll）"),

            ExecutionBackendPreference.DirectMlVulkan => new ExecutionBackendPlan(
                Requested: preference,
                OnnxBackend: hw.HasDirectX12 ? OnnxBackendKind.DirectMl : OnnxBackendKind.Cpu,
                WhisperPriorityOrder: hw.HasVulkanDriver
                    ? [WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu]
                    : [WhisperBackendKind.Cpu],
                PreferredVideoEncoders: ["h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv", "libx264", "libx265"],
                Summary: "跨厂商 GPU 兼容模式（ONNX DirectML + Whisper Vulkan + AMF/QSV/CPU）"),

            // Auto: NVIDIA CUDA 12 (驱动+运行库齐全) -> DirectML + Vulkan (零配置全显卡加速) -> CPU 兜底
            _ => ResolveAutoPlan(hw)
        };
    }

    private static ExecutionBackendPlan ResolveAutoPlan(HardwareProbeResult hw)
    {
        if (hw.HasNvidiaCudaDriver && hw.HasCuda12RuntimeLibs && hw.HasStagedOnnxCuda)
        {
            var whisperOrder = hw.HasVulkanDriver
                ? new[] { WhisperBackendKind.Cuda, WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu }
                : new[] { WhisperBackendKind.Cuda, WhisperBackendKind.Cpu };

            return new ExecutionBackendPlan(
                Requested: ExecutionBackendPreference.Auto,
                OnnxBackend: OnnxBackendKind.Cuda,
                WhisperPriorityOrder: whisperOrder,
                PreferredVideoEncoders: ["h264_nvenc", "hevc_nvenc", "libx264", "libx265"],
                Summary: "自动优选 NVIDIA CUDA 12（全速模式，异常回退 Vulkan/DirectML/CPU）");
        }

        if (hw.HasDirectX12)
        {
            var whisperOrder = hw.HasNvidiaCudaDriver && hw.HasCuda12RuntimeLibs
                ? new[] { WhisperBackendKind.Cuda, WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu }
                : hw.HasVulkanDriver
                    ? new[] { WhisperBackendKind.Vulkan, WhisperBackendKind.Cpu }
                    : new[] { WhisperBackendKind.Cpu };

            var videoEncoders = hw.HasNvidiaCudaDriver
                ? new[] { "h264_nvenc", "hevc_nvenc", "libx264", "libx265" }
                : new[] { "h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv", "libx264", "libx265" };

            var note = hw.HasNvidiaCudaDriver && !hw.HasCuda12RuntimeLibs
                ? "自动 GPU 加速（检测到 NVIDIA 显卡但未安装 CUDA 12/cuDNN 9 运行库，自动切换 DirectML + Vulkan/NVENC）"
                : "自动兼容 GPU 加速（ONNX DirectML + Whisper Vulkan）";

            return new ExecutionBackendPlan(
                Requested: ExecutionBackendPreference.Auto,
                OnnxBackend: OnnxBackendKind.DirectMl,
                WhisperPriorityOrder: whisperOrder,
                PreferredVideoEncoders: videoEncoders,
                Summary: note);
        }

        return new ExecutionBackendPlan(
            Requested: ExecutionBackendPreference.Auto,
            OnnxBackend: OnnxBackendKind.Cpu,
            WhisperPriorityOrder: [WhisperBackendKind.Cpu],
            PreferredVideoEncoders: ["libx264", "libx265"],
            Summary: "自动回退 CPU 推理模式");
    }

    private static (bool Ready, List<string> Directories) ProbeCuda12RuntimeLibraries(string appRoot, string onnxCudaDir)
    {
        var candidateDirs = new List<string>();
        var customEnv = Environment.GetEnvironmentVariable("ASCLIPER_CUDA_DLL_DIRS");
        if (!string.IsNullOrWhiteSpace(customEnv))
        {
            candidateDirs.AddRange(customEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        candidateDirs.Add(Path.Combine(appRoot, "runtimes", "cuda12-libs"));
        candidateDirs.Add(onnxCudaDir);

        var cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaPath))
        {
            candidateDirs.Add(Path.Combine(cudaPath, "bin"));
        }

        var foundDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasCublas = CanLoadSystemLibrary("cublasLt64_12.dll");
        var hasCudnn = CanLoadSystemLibrary("cudnn64_9.dll");
        var hasCufft = CanLoadSystemLibrary("cufft64_11.dll");

        foreach (var dir in candidateDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;

            var localCublas = File.Exists(Path.Combine(dir, "cublasLt64_12.dll"));
            var localCudnn = File.Exists(Path.Combine(dir, "cudnn64_9.dll"));
            var localCufft = File.Exists(Path.Combine(dir, "cufft64_11.dll"));
            var localNvrtc = File.Exists(Path.Combine(dir, "nvrtc64_120_0.dll"));

            if (localCublas || localCudnn || localCufft || localNvrtc)
            {
                foundDirs.Add(dir);
            }

            if (localCublas) hasCublas = true;
            if (localCudnn) hasCudnn = true;
            if (localCufft) hasCufft = true;
        }

        return (hasCublas && hasCudnn && hasCufft, foundDirs.ToList());
    }

    private static bool CanLoadSystemLibrary(string libraryName)
    {
        if (NativeLibrary.TryLoad(libraryName, out var handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }
}
