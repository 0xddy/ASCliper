using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ASCliper.Core.Configuration;
using ASCliper.Core.Ipc;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Scenes;
using ASCliper.Core.Serialization;

namespace ASCliper.App.Services;

public interface IWorkerClient
{
    Task<WorkerDoctorResponse> RunDoctorAsync(ClipSettings settings, CancellationToken cancellationToken);

    Task<SceneAnalysisResult> AnalyzeScenesAsync(
        string inputPath,
        ClipSettings settings,
        Action<string> onLog,
        Action<PipelineProgressEvent> onProgress,
        Func<LanguageConfirmationRequest, Task<LanguageConfirmationResponse>> onLanguageConfirm,
        CancellationToken cancellationToken,
        bool supplementOnly = false);

    Task<JobExecutionReport> ExportSelectionAsync(
        SceneAnalysisResult analysis,
        SceneExportSelection selection,
        string outputDirectory,
        ClipSettings settings,
        Action<string> onLog,
        Action<PipelineProgressEvent> onProgress,
        CancellationToken cancellationToken);
}

/// <summary>
/// 独立 ASCliper.Worker 子进程 RPC 客户端：
/// 通过 UTF-8 JSON Lines 管道通信，并绑定 WindowsJobObject 实现取消秒杀与 GPU 显存 100% 回收。
/// </summary>
public sealed class WorkerProcessClient : IWorkerClient
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly string? _explicitWorkerPath;

    public WorkerProcessClient(string? explicitWorkerPath = null)
    {
        _explicitWorkerPath = explicitWorkerPath;
    }

    public string ResolveWorkerExecutable()
    {
        var candidates = new List<string?>
        {
            _explicitWorkerPath,
            Path.Combine(AppContext.BaseDirectory, "ASCliper.Worker.exe"),
            Path.Combine(AppContext.BaseDirectory, "ASCliper.Worker.dll")
        };

        // 开发期及测试期向上回溯定位 src/ASCliper.Worker 输出目录（兼容 Native AOT publish 与常规 bin 输出）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            foreach (var subRoot in new[] { Path.Combine(dir.FullName, "src", "ASCliper.Worker"), Path.Combine(dir.FullName, "ASCliper.Worker") })
            {
                foreach (var config in new[] { "Release", "Debug" })
                {
                    candidates.Add(Path.Combine(subRoot, "bin", config, "net10.0", "win-x64", "publish", "ASCliper.Worker.exe"));
                    candidates.Add(Path.Combine(subRoot, "bin", config, "net10.0", "ASCliper.Worker.exe"));
                    candidates.Add(Path.Combine(subRoot, "bin", config, "net10.0", "ASCliper.Worker.dll"));
                }
            }
        }

        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return c;
        }

        throw new FileNotFoundException("未找到 ASCliper.Worker 可执行文件，请先编译 ASCliper.Worker 工程。");
    }

    public Task<WorkerDoctorResponse> RunDoctorAsync(ClipSettings settings, CancellationToken cancellationToken) =>
        InvokeSingleRequestAsync(
            WorkerRpcMethods.Doctor,
            settings,
            ASCliperCoreJsonContext.Default.ClipSettings,
            ASCliperCoreJsonContext.Default.WorkerDoctorResponse,
            onLog: _ => { },
            onProgress: _ => { },
            onLanguageConfirm: null,
            cancellationToken);

    public Task<SceneAnalysisResult> AnalyzeScenesAsync(
        string inputPath,
        ClipSettings settings,
        Action<string> onLog,
        Action<PipelineProgressEvent> onProgress,
        Func<LanguageConfirmationRequest, Task<LanguageConfirmationResponse>> onLanguageConfirm,
        CancellationToken cancellationToken,
        bool supplementOnly = false) =>
        InvokeSingleRequestAsync(
            WorkerRpcMethods.AnalyzeScenes,
            new WorkerAnalyzePayload(inputPath, settings, supplementOnly),
            ASCliperCoreJsonContext.Default.WorkerAnalyzePayload,
            ASCliperCoreJsonContext.Default.SceneAnalysisResult,
            onLog,
            onProgress,
            onLanguageConfirm,
            cancellationToken);

    public async Task<JobExecutionReport> ExportSelectionAsync(
        SceneAnalysisResult analysis,
        SceneExportSelection selection,
        string outputDirectory,
        ClipSettings settings,
        Action<string> onLog,
        Action<PipelineProgressEvent> onProgress,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var root = Path.GetFullPath(outputDirectory);
        var stage = SceneExportRequest.StagingPath(root, id);
        try
        {
            return await InvokeSingleRequestAsync(
                WorkerRpcMethods.ExportSelection,
                new WorkerExportPayload(analysis, WorkerExportSelection.From(selection), root, settings, id),
                ASCliperCoreJsonContext.Default.WorkerExportPayload,
                ASCliperCoreJsonContext.Default.JobExecutionReport,
                onLog, onProgress, onLanguageConfirm: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            for (var attempt = 0; Directory.Exists(stage); attempt++)
            {
                try { Directory.Delete(stage, recursive: true); break; }
                catch (IOException) when (attempt < 5) { await Task.Delay(100).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    onLog($"无法清理导出暂存目录 {stage}：{ex.Message}");
                    break;
                }
            }
        }
    }

    private Task<TResult> InvokeSingleRequestAsync<TPayload, TResult>(
        string method,
        TPayload payload,
        JsonTypeInfo<TPayload> payloadTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        Action<string> onLog,
        Action<PipelineProgressEvent> onProgress,
        Func<LanguageConfirmationRequest, Task<LanguageConfirmationResponse>>? onLanguageConfirm,
        CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var workerPath = ResolveWorkerExecutable();
            var useDotnetHost = workerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

            var psi = new ProcessStartInfo
            {
                FileName = useDotnetHost ? "dotnet" : workerPath,
                WorkingDirectory = Path.GetDirectoryName(workerPath) ?? AppContext.BaseDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom
            };

            if (useDotnetHost) psi.ArgumentList.Add(workerPath);

            using var jobObject = new WindowsJobObject();
            using var process = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动工作进程：{workerPath}");
            jobObject.TryAssignProcess(process);

            using var cancelReg = cancellationToken.Register(() =>
            {
                try
                {
                    jobObject.Dispose();
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch { }
            });

            using var drainCts = new CancellationTokenSource();
            var errorTail = DrainStandardErrorAsync(process.StandardError, drainCts.Token);
            try
            {
                var messageId = Guid.NewGuid().ToString("N")[..12];
                var envelope = new WorkerEnvelope(messageId, method, JsonSerializer.Serialize(payload, payloadTypeInfo));
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(envelope, ASCliperCoreJsonContext.Default.WorkerEnvelope)).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);

                while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } rawLine)
                {
                    var line = rawLine.TrimStart('\uFEFF');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    WorkerEnvelope? msg;
                    try
                    {
                        msg = JsonSerializer.Deserialize(line, ASCliperCoreJsonContext.Default.WorkerEnvelope);
                    }
                    catch
                    {
                        onLog(line);
                        continue;
                    }

                    if (msg is null) continue;

                    switch (msg.Method)
                    {
                        case "event/log":
                            onLog(msg.PayloadJson);
                            break;

                        case "event/progress":
                            var prog = JsonSerializer.Deserialize(msg.PayloadJson, ASCliperCoreJsonContext.Default.PipelineProgressEvent);
                            if (prog is not null) onProgress(prog);
                            break;

                        case "event/language_confirm":
                            var langReq = JsonSerializer.Deserialize(msg.PayloadJson, ASCliperCoreJsonContext.Default.LanguageConfirmationRequest);
                            if (langReq is not null)
                            {
                                var langResp = onLanguageConfirm is not null
                                    ? await onLanguageConfirm(langReq).ConfigureAwait(false)
                                    : new LanguageConfirmationResponse(true, langReq.DetectedLanguage);
                                var reply = new WorkerEnvelope(msg.MessageId, WorkerRpcMethods.LanguageConfirm, JsonSerializer.Serialize(langResp, ASCliperCoreJsonContext.Default.LanguageConfirmationResponse));
                                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(reply, ASCliperCoreJsonContext.Default.WorkerEnvelope)).ConfigureAwait(false);
                                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                            }

                            break;

                        case "response":
                            var parsed = JsonSerializer.Deserialize(msg.PayloadJson, resultTypeInfo)
                                         ?? throw new InvalidDataException($"Worker 返回空响应：{method}");
                            return parsed;

                        case "error":
                            throw new InvalidOperationException(msg.PayloadJson);
                    }
                }

                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var stderr = await errorTail.ConfigureAwait(false);
                throw new InvalidOperationException($"ASCliper.Worker 异常退出（ExitCode={process.ExitCode}）：{stderr.Trim()}");
            }
            finally
            {
                cancelReg.Dispose();
                try { process.StandardInput.Close(); } catch (IOException) { }
                jobObject.Dispose();
                await process.WaitForExitAsync().ConfigureAwait(false);
                await drainCts.CancelAsync().ConfigureAwait(false);
                await errorTail.ConfigureAwait(false);
            }
        }, cancellationToken);

    private static async Task<string> DrainStandardErrorAsync(StreamReader reader, CancellationToken ct)
    {
        const int limit = 8192;
        var tail = new StringBuilder(limit);
        var buffer = new char[2048];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > limit) tail.Remove(0, tail.Length - limit);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return tail.ToString();
    }
}
