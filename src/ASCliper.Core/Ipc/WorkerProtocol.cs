using ASCliper.Core.Configuration;
using ASCliper.Core.Scenes;

namespace ASCliper.Core.Ipc;

/// <summary>
/// UI 宿主进程与同源 C# Worker 进程之间的 JSON-RPC 协议契约（支持两阶段场景分析与导出）。
/// </summary>
public static class WorkerRpcMethods
{
    public const string AnalyzeScenes = "scene/analyze";
    public const string ExportSelection = "scene/export";
    public const string CancelJob = "job/cancel";
    public const string Doctor = "env/doctor";
    public const string LanguageConfirm = "interaction/language_confirm";
}

public sealed record WorkerEnvelope(
    string MessageId,
    string Method,
    string PayloadJson);

public sealed record WorkerDoctorResponse(
    bool Ready,
    string RuntimeVersion,
    string SelectedOnnxBackend,
    string SelectedWhisperBackend,
    IReadOnlyList<string> DetectedGpus,
    IReadOnlyList<ComponentCheckItem> Components);

public sealed record ComponentCheckItem(
    string Id,
    string Name,
    bool IsReady,
    string PathOrDetail);

public sealed record WorkerAnalyzePayload(
    string InputPath,
    ClipSettings Settings,
    bool SupplementOnly = false);

public sealed record WorkerExportSelection(SceneCategory[] SelectedCategories, string[] IncludeSegmentIds, string[] ExcludeSegmentIds)
{
    public static WorkerExportSelection From(SceneExportSelection selection) =>
        new([.. selection.SelectedCategories], [.. selection.IncludeSegmentIds], [.. selection.ExcludeSegmentIds]);

    public SceneExportSelection ToSelection() =>
        new(SelectedCategories.ToHashSet(), IncludeSegmentIds.ToHashSet(StringComparer.Ordinal), ExcludeSegmentIds.ToHashSet(StringComparer.Ordinal));
}

public sealed record WorkerExportPayload(
    SceneAnalysisResult Analysis,
    WorkerExportSelection Selection,
    string OutputDirectory,
    ClipSettings Settings,
    Guid? StagingId = null);
