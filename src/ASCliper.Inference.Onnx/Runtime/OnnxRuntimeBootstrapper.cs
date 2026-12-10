using System.Runtime.InteropServices;
using ASCliper.Core.Configuration;
using ASCliper.Inference.Hardware;
using Microsoft.ML.OnnxRuntime;

namespace ASCliper.Inference.Onnx.Runtime;

/// <summary>
/// ONNX Runtime 双 GPU 原生库隔离与动态路由引导器：
/// 在同一份纯 C# 进程中无冲突支持 NVIDIA CUDA (onnx-cuda) 与 AMD/Intel DirectML (onnx-directml) 并兜底 CPU。
/// </summary>
public static class OnnxRuntimeBootstrapper
{
    private static readonly object SyncRoot = new();
    private static bool _resolverRegistered;
    private static OnnxBackendKind _activeBackend = OnnxBackendKind.Cpu;
    private static string? _activeNativeDirectory;

    public static OnnxBackendKind ActiveBackend => _activeBackend;

    public static string? ActiveNativeDirectory => _activeNativeDirectory;

    public static OnnxBackendKind Initialize(
        ExecutionBackendPreference preference,
        string? baseDirectory = null)
    {
        lock (SyncRoot)
        {
            if (_resolverRegistered)
            {
                return _activeBackend;
            }

            var probe = HardwareAcceleratorDetector.Probe(baseDirectory);
            var plan = HardwareAcceleratorDetector.ResolvePlan(preference, probe);

            string? chosenDir = plan.OnnxBackend switch
            {
                OnnxBackendKind.Cuda when probe.HasStagedOnnxCuda => probe.OnnxCudaDirectory,
                OnnxBackendKind.DirectMl when probe.HasStagedOnnxDirectMl => probe.OnnxDirectMlDirectory,
                _ when probe.HasStagedOnnxDirectMl => probe.OnnxDirectMlDirectory,
                _ when probe.HasStagedOnnxCuda => probe.OnnxCudaDirectory,
                _ => null
            };

            _activeBackend = plan.OnnxBackend switch
            {
                OnnxBackendKind.Cuda when probe.HasStagedOnnxCuda => OnnxBackendKind.Cuda,
                OnnxBackendKind.DirectMl when probe.HasStagedOnnxDirectMl => OnnxBackendKind.DirectMl,
                OnnxBackendKind.Cuda when preference == ExecutionBackendPreference.Auto && probe.HasStagedOnnxDirectMl => OnnxBackendKind.DirectMl,
                _ => OnnxBackendKind.Cpu
            };

            _activeNativeDirectory = chosenDir;

            if (_activeBackend == OnnxBackendKind.Cuda && probe.CudaRuntimeDirectories.Count > 0)
            {
                RegisterProcessDllSearchPaths(probe.CudaRuntimeDirectories);
            }

            if (!string.IsNullOrWhiteSpace(chosenDir))
            {
                var nativeDir = chosenDir;
                NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (libraryName, assembly, searchPath) =>
                {
                    if (libraryName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
                    {
                        var fileName = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                            ? libraryName
                            : libraryName + ".dll";

                        var candidate = Path.Combine(nativeDir, fileName);
                        if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                        {
                            return handle;
                        }
                    }

                    return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallback)
                        ? fallback
                        : nint.Zero;
                });
            }

            _resolverRegistered = true;
            return _activeBackend;
        }
    }

    /// <summary>
    /// 按当前选定的 GPU/CPU 后端构建 ONNX SessionOptions（CUDA 优先 -> DirectML 兼容 -> CPU 限线程兜底）。
    /// </summary>
    public static SessionOptions CreateSessionOptions(
        ExecutionBackendPreference preference,
        bool forceCpu = false,
        int intraOpThreads = 6)
    {
        var backend = Initialize(preference);
        var opts = new SessionOptions
        {
            IntraOpNumThreads = intraOpThreads,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };

        if (forceCpu || backend == OnnxBackendKind.Cpu)
        {
            return opts;
        }

        if (backend == OnnxBackendKind.Cuda)
        {
            try
            {
                opts.AppendExecutionProvider_CUDA(0);
                return opts;
            }
            catch when (preference == ExecutionBackendPreference.Auto)
            {
                // Auto 模式下 CUDA EP 初始化失败，优雅降级至 CPU（或下次重启切 DirectML）
                return opts;
            }
        }

        if (backend == OnnxBackendKind.DirectMl)
        {
            try
            {
                opts.EnableMemoryPattern = false;
                opts.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                opts.AppendExecutionProvider_DML(0);
                return opts;
            }
            catch when (preference == ExecutionBackendPreference.Auto)
            {
                return opts;
            }
        }

        return opts;
    }

    private static void RegisterProcessDllSearchPaths(IReadOnlyList<string> directories)
    {
        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var existing = new HashSet<string>(
            currentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        var additions = directories.Where(d => Directory.Exists(d) && !existing.Contains(d)).ToList();
        if (additions.Count > 0)
        {
            var merged = string.Join(Path.PathSeparator, additions) + Path.PathSeparator + currentPath;
            Environment.SetEnvironmentVariable("PATH", merged);
        }
    }
}
