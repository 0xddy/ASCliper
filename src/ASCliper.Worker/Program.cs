using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ASCliper.Core.Configuration;
using ASCliper.Core.Ipc;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Scenes;
using ASCliper.Core.Serialization;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Hardware;
using ASCliper.Inference.Onnx.Runtime;
using ASCliper.Inference.Whisper;
using ASCliper.Media;

namespace ASCliper.Worker;

internal static class Program
{
    private static readonly System.Text.Encoding Utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly object StdoutSync = new();

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        if (args.Contains("--doctor", StringComparer.OrdinalIgnoreCase))
        {
            var doctor = RunDoctor(new ClipSettings { ModelsDirectory = ModelCatalog.DefaultModelsDirectory });
            Console.WriteLine(JsonSerializer.Serialize(doctor, ASCliperCoreJsonContext.Default.WorkerDoctorResponse));
            return 0;
        }

        // Stdio JSON-RPC 循环（供 Avalonia UI 通过重定向管道与 Windows Job Object 托管）
        while (await Console.In.ReadLineAsync() is { } rawLine)
        {
            var line = rawLine.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var envelope = JsonSerializer.Deserialize(line, ASCliperCoreJsonContext.Default.WorkerEnvelope);
                if (envelope is null) continue;

                if (envelope.Method == WorkerRpcMethods.Doctor)
                {
                    var cfg = string.IsNullOrWhiteSpace(envelope.PayloadJson)
                        ? new ClipSettings()
                        : JsonSerializer.Deserialize(envelope.PayloadJson, ASCliperCoreJsonContext.Default.ClipSettings) ?? new ClipSettings();
                    var result = RunDoctor(cfg);
                    EmitEnvelope(envelope.MessageId, "response", result, ASCliperCoreJsonContext.Default.WorkerDoctorResponse);
                }
                else if (envelope.Method == WorkerRpcMethods.AnalyzeScenes)
                {
                    var payload = JsonSerializer.Deserialize(envelope.PayloadJson, ASCliperCoreJsonContext.Default.WorkerAnalyzePayload)
                                  ?? throw new ArgumentException("无效的场景分析请求载荷。");
                    var coordinator = CreateCoordinator(payload.Settings);
                    var sink = new StdioRpcEventSink(envelope.MessageId);
                    var analysis = await coordinator.AnalyzeAsync(new SceneAnalysisRequest(payload.InputPath, payload.Settings, payload.SupplementOnly), sink, CancellationToken.None);
                    EmitEnvelope(envelope.MessageId, "response", analysis, ASCliperCoreJsonContext.Default.SceneAnalysisResult);
                }
                else if (envelope.Method == WorkerRpcMethods.ExportSelection)
                {
                    var payload = JsonSerializer.Deserialize(envelope.PayloadJson, ASCliperCoreJsonContext.Default.WorkerExportPayload)
                                  ?? throw new ArgumentException("无效的场景导出请求载荷。");
                    var coordinator = CreateCoordinator(payload.Settings);
                    var sink = new StdioRpcEventSink(envelope.MessageId);
                    var report = await coordinator.ExportAsync(
                        new SceneExportRequest(payload.Analysis, payload.Selection.ToSelection(), payload.OutputDirectory, payload.Settings, payload.StagingId),
                        sink,
                        CancellationToken.None);
                    EmitEnvelope(envelope.MessageId, "response", report, ASCliperCoreJsonContext.Default.JobExecutionReport);
                }
                else
                {
                    EmitTextEnvelope(envelope.MessageId, "error", $"未实现的方法：{envelope.Method}");
                }
            }
            catch (Exception ex)
            {
                EmitTextEnvelope(string.Empty, "error", ex.Message);
            }
        }

        return 0;
    }

    public static ClipPipelineCoordinator CreateCoordinator(ClipSettings settings)
    {
        var media = new HybridMediaService(settings.FfmpegPath);
        var factory = new DefaultInferenceEngineFactory();
        return new ClipPipelineCoordinator(media, media, media, media, factory);
    }

    private static void EmitTextEnvelope(string id, string method, string text)
    {
        var line = JsonSerializer.Serialize(new WorkerEnvelope(id, method, text), ASCliperCoreJsonContext.Default.WorkerEnvelope);
        lock (StdoutSync)
        {
            Console.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private static void EmitEnvelope<T>(string id, string method, T payload, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(payload, typeInfo);
        var line = JsonSerializer.Serialize(new WorkerEnvelope(id, method, json), ASCliperCoreJsonContext.Default.WorkerEnvelope);
        lock (StdoutSync)
        {
            Console.WriteLine(line);
            Console.Out.Flush();
        }
    }

    public static WorkerDoctorResponse RunDoctor(ClipSettings settings)
    {
        var probe = HardwareAcceleratorDetector.Probe();
        var plan = HardwareAcceleratorDetector.ResolvePlan(settings.Device, probe);
        var activeOnnx = OnnxRuntimeBootstrapper.Initialize(settings.Device);
        var whisperOrder = WhisperRuntimeConfigurator.Configure(settings.Device, probe);
        var ffmpegSharedReady = FfmpegRuntimeLoader.TryInitialize(out var ffmpegMsg);

        var ffmpegReady = ffmpegSharedReady;
        if (!ffmpegReady)
        {
            try
            {
                var cli = new FfmpegCliMediaEngine(settings.FfmpegPath);
                var exe = cli.ResolveExecutablePath();
                ffmpegReady = true;
                ffmpegMsg = $"FFmpeg CLI 就绪 · {exe}";
            }
            catch
            {
                // 保持 ffmpegMsg
            }
        }

        var gpus = new List<string>();
        if (probe.HasNvidiaCudaDriver) gpus.Add($"NVIDIA CUDA Driver (CUDA12 Libs={probe.HasCuda12RuntimeLibs})");
        if (probe.HasDirectX12) gpus.Add("DirectX 12 / DirectML Available");
        if (probe.HasVulkanDriver) gpus.Add("Vulkan Runtime Available");
        if (gpus.Count == 0) gpus.Add("CPU Only");

        var components = new List<ComponentCheckItem>
        {
            new("onnx-cuda", "ONNX Runtime CUDA 12 原生库", probe.HasStagedOnnxCuda, probe.OnnxCudaDirectory),
            new("onnx-directml", "ONNX Runtime DirectML 原生库", probe.HasStagedOnnxDirectMl, probe.OnnxDirectMlDirectory),
            new("ffmpeg", "FFmpeg 音视频运行时", ffmpegReady, ffmpegMsg)
        };
        components.AddRange(ModelCatalog.InspectModels(settings, settings.ModelsDirectory));

        var required = ModelCatalog.GetRequiredComponents(settings);
        var ready = ffmpegReady && components.Where(c => required.Contains(c.Id)).All(c => c.IsReady);

        return new WorkerDoctorResponse(
            Ready: ready,
            RuntimeVersion: Environment.Version.ToString(),
            SelectedOnnxBackend: $"{activeOnnx} ({plan.Summary})",
            SelectedWhisperBackend: string.Join(" -> ", whisperOrder),
            DetectedGpus: gpus,
            Components: components);
    }

    private sealed class StdioRpcEventSink(string messageId) : IJobEventSink
    {
        public void OnLog(string message) => EmitTextEnvelope(messageId, "event/log", message);
        public void OnProgress(PipelineProgressEvent progress) => EmitEnvelope(messageId, "event/progress", progress, ASCliperCoreJsonContext.Default.PipelineProgressEvent);
        public void OnAnalysisReady(SceneAnalysisResult analysis) => EmitEnvelope(messageId, "event/analysis_ready", analysis, ASCliperCoreJsonContext.Default.SceneAnalysisResult);
        public void OnMediaReady(JobExecutionReport report) => EmitEnvelope(messageId, "event/media_ready", report, ASCliperCoreJsonContext.Default.JobExecutionReport);

        public async Task<LanguageConfirmationResponse> RequestLanguageConfirmationAsync(
            LanguageConfirmationRequest request,
            CancellationToken cancellationToken)
        {
            EmitEnvelope(messageId, "event/language_confirm", request, ASCliperCoreJsonContext.Default.LanguageConfirmationRequest);
            var replyLine = await Console.In.ReadLineAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(replyLine))
                return new LanguageConfirmationResponse(false, request.DetectedLanguage);

            var replyEnv = JsonSerializer.Deserialize(replyLine, ASCliperCoreJsonContext.Default.WorkerEnvelope);
            if (replyEnv?.Method == WorkerRpcMethods.LanguageConfirm)
            {
                var parsed = JsonSerializer.Deserialize(replyEnv.PayloadJson, ASCliperCoreJsonContext.Default.LanguageConfirmationResponse);
                if (parsed is not null) return parsed;
            }

            return new LanguageConfirmationResponse(false, request.DetectedLanguage);
        }
    }
}
