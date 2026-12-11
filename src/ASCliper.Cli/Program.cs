using System.Diagnostics;
using System.Text.Json;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Scenes;
using ASCliper.Core.Serialization;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Hardware;
using ASCliper.Inference.Onnx.Models;
using ASCliper.Inference.Onnx.Runtime;
using ASCliper.Inference.Whisper;
using ASCliper.Media;
using ASCliper.Worker;

namespace ASCliper.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var command = args.Length > 0 ? args[0].ToLowerInvariant() : "doctor";

        return command switch
        {
            "doctor" => RunDoctor(args),
            "models" => PrintModels(),
            "scenes" => PrintScenes(),
            "verify-ast" => await RunVerifyAstAsync(args),
            "analyze" => await RunAnalyzeAsync(args),
            "export" => await RunExportAsync(args),
            "help" or "--help" or "-h" => PrintHelp(),
            _ => PrintUnknown(command)
        };
    }

    private static ExecutionBackendPreference ParseBackendPreference(string[] args)
    {
        if (args.Contains("--cuda", StringComparer.OrdinalIgnoreCase)) return ExecutionBackendPreference.Cuda;
        if (args.Contains("--directml", StringComparer.OrdinalIgnoreCase)) return ExecutionBackendPreference.DirectMlVulkan;
        if (args.Contains("--cpu", StringComparer.OrdinalIgnoreCase)) return ExecutionBackendPreference.Cpu;
        return ExecutionBackendPreference.Auto;
    }

    private static RecognitionStrictness ParseStrictness(string[] args)
    {
        var raw = GetOptionValue(args, "--strictness");
        return raw?.ToLowerInvariant() switch
        {
            "relaxed" => RecognitionStrictness.Relaxed,
            "strict" => RecognitionStrictness.Strict,
            _ => RecognitionStrictness.Balanced
        };
    }

    private static string? GetOptionValue(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }

        return null;
    }

    private static async Task<int> RunAnalyzeAsync(string[] args)
    {
        var inputPath = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            Console.Error.WriteLine("请指定有效的输入音视频文件：ascliper analyze <input-file> [--strictness relaxed|balanced|strict] [--ffmpeg <path>]");
            return 2;
        }

        var settings = new ClipSettings
        {
            Device = ParseBackendPreference(args),
            Strictness = ParseStrictness(args),
            ConfirmDetectedLanguage = false,
            ModelsDirectory = GetOptionValue(args, "--models") ?? ModelCatalog.DefaultModelsDirectory,
            FfmpegPath = GetOptionValue(args, "--ffmpeg")
        };

        var media = new HybridMediaService(settings.FfmpegPath);
        var coordinator = new ClipPipelineCoordinator(media, media, media, media, new DefaultInferenceEngineFactory());
        var sink = new ConsoleJobEventSink();

        settings.CacheDirectory = GetOptionValue(args, "--cache") ?? Path.Combine(AppContext.BaseDirectory, "data", "cache");
        var supplement = args.Contains("--supplement", StringComparer.OrdinalIgnoreCase);
        var analysis = await coordinator.AnalyzeAsync(new SceneAnalysisRequest(inputPath, settings, supplement), sink, CancellationToken.None);
        Console.WriteLine();
        Console.WriteLine($"=== 场景分析摘要（共 {analysis.Segments.Count} 段 · 严格程度={settings.Strictness}）===");
        foreach (var s in analysis.SummarizeByCategory())
        {
            Console.WriteLine($"  [{(s.DefaultSelected ? "x" : " ")}] {s.DisplayName,-16} ({s.Category,-18}) | {s.SegmentCount,3} 段 | {s.TotalDurationSeconds,7:0.0}s");
        }

        var outJson = GetOptionValue(args, "--out");
        if (!string.IsNullOrWhiteSpace(outJson))
        {
            await File.WriteAllTextAsync(outJson, JsonSerializer.Serialize(analysis, ASCliperCoreJsonContext.Indented.SceneAnalysisResult));
            Console.WriteLine($"已保存场景分析结果：{outJson}");
        }

        return 0;
    }

    private static async Task<int> RunExportAsync(string[] args)
    {
        var analysisJsonPath = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(analysisJsonPath) || !File.Exists(analysisJsonPath))
        {
            Console.Error.WriteLine("请指定场景分析 JSON：ascliper export <scene-analysis.json> --out <output-dir> [--keep EarCleaning,EarLicking,BreathMoan]");
            return 2;
        }

        var analysis = JsonSerializer.Deserialize(await File.ReadAllTextAsync(analysisJsonPath), ASCliperCoreJsonContext.Indented.SceneAnalysisResult)
                       ?? throw new InvalidDataException("无法解析场景分析 JSON。");

        var keepArg = GetOptionValue(args, "--keep");
        var selectedCategories = string.IsNullOrWhiteSpace(keepArg)
            ? SceneCatalog.DefaultSelectedCategories()
            : keepArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(name => Enum.Parse<SceneCategory>(name, ignoreCase: true))
                .ToHashSet();

        var selection = new SceneExportSelection(selectedCategories, new HashSet<string>(), new HashSet<string>());
        if (!double.TryParse(GetOptionValue(args, "--min-clip") ?? "3", System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var minimum)
            || !double.IsFinite(minimum) || minimum is < 0 or > 30)
        {
            Console.Error.WriteLine("--min-clip 需要 0 到 30 之间的秒数。");
            return 2;
        }
        var outDir = GetOptionValue(args, "--out") ?? Path.Combine(AppContext.BaseDirectory, "output");
        var settings = new ClipSettings
        {
            Device = ParseBackendPreference(args),
            Strictness = ParseStrictness(args),
            ReviewEnabled = !args.Contains("--no-review", StringComparer.OrdinalIgnoreCase),
            VideoCutMode = args.Contains("--precise", StringComparer.OrdinalIgnoreCase) ? VideoCutMode.Precise : VideoCutMode.Copy,
            MinExportClipSeconds = minimum,
            JoinFadeEnabled = !args.Contains("--no-join-fade", StringComparer.OrdinalIgnoreCase),
            ModelsDirectory = GetOptionValue(args, "--models") ?? ModelCatalog.DefaultModelsDirectory,
            FfmpegPath = GetOptionValue(args, "--ffmpeg")
        };

        var media = new HybridMediaService(settings.FfmpegPath);
        var coordinator = new ClipPipelineCoordinator(media, media, media, media, new DefaultInferenceEngineFactory());
        var report = await coordinator.ExportAsync(
            new SceneExportRequest(analysis, selection, outDir, settings),
            new ConsoleJobEventSink(),
            CancellationToken.None);

        Console.WriteLine($"导出成功：{report.OutputPath}（时长 {report.OutputDurationSeconds:0.0}s，节目单 {report.ProgramMenu.Count} 项）");
        return 0;
    }

    private static async Task<int> RunVerifyAstAsync(string[] args)
    {
        var modelDir = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
                       ?? Path.Combine(ModelCatalog.DefaultModelsDirectory, "ast");
        var preference = ParseBackendPreference(args);

        if (!File.Exists(Path.Combine(modelDir, "onnx", "model.onnx")))
        {
            Console.Error.WriteLine($"未找到 AST ONNX 模型：{Path.Combine(modelDir, "onnx", "model.onnx")}");
            return 2;
        }

        var activeBackend = OnnxRuntimeBootstrapper.Initialize(preference);
        Console.WriteLine($"=== AST ONNX 实测验证 · 请求={preference} · 实际路由={activeBackend} ===");
        Console.WriteLine($"模型目录: {modelDir}");
        Console.WriteLine($"原生库目录: {OnnxRuntimeBootstrapper.ActiveNativeDirectory ?? "default"}");

        const int sr = 16000;
        var pcm = new float[sr * 12];
        for (var i = sr * 4; i < sr * 8; i++)
        {
            var t = i / (double)sr;
            pcm[i] = (float)(0.18 * Math.Sin(2 * Math.PI * 261.63 * t)
                             + 0.15 * Math.Sin(2 * Math.PI * 329.63 * t)
                             + 0.14 * Math.Sin(2 * Math.PI * 392.00 * t)
                             + 0.10 * Math.Sin(2 * Math.PI * 523.25 * t));
        }

        var rng = new Random(42);
        for (var i = sr * 8; i < sr * 12; i++)
        {
            var env = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 3.0 * i / sr);
            pcm[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.08 * env);
        }

        IReadOnlyList<TimeInterval> windows = [new(0, 4), new(4, 8), new(8, 12)];

        var sw = Stopwatch.StartNew();
        await using var classifier = new OnnxAstClassifier(modelDir, preference);
        var records = await classifier.ClassifyWindowsAsync(pcm, windows, progress: null, CancellationToken.None);
        sw.Stop();

        Console.WriteLine($"总耗时（含首次模型加载 + 特征提取 + 推理）: {sw.ElapsedMilliseconds} ms");
        var swWarm = Stopwatch.StartNew();
        _ = await classifier.ClassifyWindowsAsync(pcm, windows, progress: null, CancellationToken.None);
        swWarm.Stop();
        Console.WriteLine($"预热后推理耗时（3 窗口）: {swWarm.ElapsedMilliseconds} ms");

        foreach (var r in records)
        {
            Console.WriteLine($"  [{r.Start:0.0}s - {r.End:0.0}s] Quiet={r.Quiet,-5} Music={r.Music:0.0000} Texture={r.Texture:0.0000} Speech={r.Speech:0.0000} Whisper={r.Whisper:0.0000} BreathMoan={r.BreathMoan:0.0000}");
        }

        return 0;
    }

    private static int RunDoctor(string[] args)
    {
        var preference = ParseBackendPreference(args);
        var settings = new ClipSettings
        {
            Device = preference, FfmpegPath = GetOptionValue(args, "--ffmpeg"),
            ModelsDirectory = GetOptionValue(args, "--models") ?? ModelCatalog.DefaultModelsDirectory
        };
        var probe = HardwareAcceleratorDetector.Probe();
        var plan = HardwareAcceleratorDetector.ResolvePlan(preference, probe);
        var activeOnnx = OnnxRuntimeBootstrapper.Initialize(preference);
        var whisperOrder = WhisperRuntimeConfigurator.Configure(preference, probe);
        var ffmpegShared = FfmpegRuntimeLoader.TryInitialize(out var ffmpegMsg);
        var ffmpegReady = ffmpegShared;
        if (!ffmpegReady)
        {
            try
            {
                var exe = new FfmpegCliMediaEngine(settings.FfmpegPath).ResolveExecutablePath();
                ffmpegReady = true;
                ffmpegMsg = $"FFmpeg CLI 就绪 · {exe}";
            }
            catch { }
        }

        var modelChecks = ModelCatalog.InspectModels(settings, settings.ModelsDirectory);

        Console.WriteLine("=== ASCliper (.NET 10 纯 C# 无 Python 架构) 环境诊断 ===");
        Console.WriteLine($"运行环境      : .NET {Environment.Version} ({Environment.OSVersion})");
        Console.WriteLine($"硬件探测      : NVIDIA CUDA Driver={probe.HasNvidiaCudaDriver}, CUDA12 Libs={probe.HasCuda12RuntimeLibs}, DX12/DirectML={probe.HasDirectX12}, Vulkan={probe.HasVulkanDriver}");
        Console.WriteLine($"ONNX 双运行时 : Staged CUDA={probe.HasStagedOnnxCuda}, Staged DirectML={probe.HasStagedOnnxDirectMl}");
        Console.WriteLine($"当前 ONNX 路由: {activeOnnx} ({OnnxRuntimeBootstrapper.ActiveNativeDirectory ?? "default"})");
        Console.WriteLine($"Whisper 路由  : {string.Join(" -> ", whisperOrder)}");
        Console.WriteLine($"视频编码优先级: {string.Join(" -> ", plan.PreferredVideoEncoders)}");
        Console.WriteLine($"FFmpeg        : {(ffmpegReady ? "OK" : "MISSING")} - {ffmpegMsg}");
        Console.WriteLine();
        Console.WriteLine("--- 本地模型清单 ---");
        foreach (var item in modelChecks)
        {
            Console.WriteLine($"[{(item.IsReady ? "OK" : "--")}] {item.Name,-30} | {item.PathOrDetail}");
        }

        return 0;
    }

    private static int PrintModels()
    {
        Console.WriteLine("=== ASCliper 支持的 5 类无 Python 本地 AI 模型 ===");
        foreach (var m in ModelCatalog.All.Values)
            Console.WriteLine($"- {m.ComponentId,-16} | {m.DisplayName,-28} | {m.FormatNote}");
        return 0;
    }

    private static int PrintScenes()
    {
        Console.WriteLine("=== ASCliper 内置可多选场景清单 ===");
        foreach (var d in SceneCatalog.All)
            Console.WriteLine($"[{(d.DefaultSelected ? "x" : " ")}] {d.Group,-9} | {d.Category,-18} | {d.DisplayName,-14} | {d.ShortDescription}");
        return 0;
    }

    private static int PrintHelp()
    {
        Console.WriteLine("ASCliper CLI (.NET 10)");
        Console.WriteLine("用法:");
        Console.WriteLine("  ascliper doctor [--cuda|--directml|--cpu] [--ffmpeg <path>]");
        Console.WriteLine("  ascliper scenes                                               列出全部内置 ASMR / 非 ASMR 场景");
        Console.WriteLine("  ascliper models                                               列出全部本地 AI 模型");
        Console.WriteLine("  ascliper verify-ast <ast-model-dir> [--cuda|--directml|--cpu] 实测 AST ONNX 多后端推理");
        Console.WriteLine("  ascliper analyze <input> [--supplement] [--cache dir] [--strictness relaxed|balanced|strict] [--out analysis.json]");
        Console.WriteLine("  ascliper export <analysis.json> --out <dir> [--keep EarCleaning,EarLicking,BreathMoan] [--min-clip 3] [--no-join-fade] [--precise]");
        return 0;
    }

    private static int PrintUnknown(string cmd)
    {
        Console.Error.WriteLine($"未知命令：{cmd}，使用 `help` 查看用法。");
        return 1;
    }

    private sealed class ConsoleJobEventSink : IJobEventSink
    {
        public void OnLog(string message) => Console.WriteLine($"[LOG] {message}");
        public void OnProgress(PipelineProgressEvent p)
        {
            var phase = p.TotalPhases == 3
                ? p.Phase switch { PipelinePhase.SceneSemanticClassification => 2, PipelinePhase.SceneTimelineSynthesis => 3, _ => 1 }
                : p.Phase >= PipelinePhase.BuildExportPlan ? (int)p.Phase - 5 : (int)p.Phase;
            Console.WriteLine($"[{p.Percent,5:0.0}%] 阶段 {phase}/{p.TotalPhases} · {p.Title} {p.Detail}");
        }
        public void OnAnalysisReady(SceneAnalysisResult analysis) => Console.WriteLine($"[DONE] 场景分析完成：{analysis.Segments.Count} 段");
        public void OnMediaReady(JobExecutionReport report) => Console.WriteLine($"[DONE] 成片发布：{report.OutputPath}");
        public Task<LanguageConfirmationResponse> RequestLanguageConfirmationAsync(LanguageConfirmationRequest request, CancellationToken ct) =>
            Task.FromResult(new LanguageConfirmationResponse(true, request.DetectedLanguage));
    }
}
