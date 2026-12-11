using ASCliper.Core.Configuration;
using ASCliper.Core.Models;
using ASCliper.Core.Scenes;

namespace ASCliper.Core.Pipeline;

public enum PipelinePhase
{
    // === 阶段 A：场景分析 ===
    InspectAndExtractAudio = 1,
    SpeechRecognition = 2,
    AcousticEventScanning = 3,
    SceneSemanticClassification = 4,
    SceneTimelineSynthesis = 5,

    // === 阶段 B：按用户勾选导出 ===
    BuildExportPlan = 6,
    CandidateReviewLoop = 7,
    FinalizeAndValidateExport = 8,
    GenerateProgramMenu = 9
}

public sealed record PipelineProgressEvent(
    PipelinePhase Phase,
    int TotalPhases,
    string Title,
    string Detail,
    double Percent,
    int? ReviewRound = null,
    int? ReviewRoundLimit = null,
    int? WorkDone = null,
    int? WorkTotal = null);

public sealed record LanguageConfirmationRequest(
    string DetectedLanguage,
    string ConfidenceDetail);

public sealed record LanguageConfirmationResponse(
    bool Confirmed,
    string SelectedLanguage);

public interface IJobEventSink
{
    void OnLog(string message);
    void OnProgress(PipelineProgressEvent progress);
    void OnAnalysisReady(SceneAnalysisResult analysis);
    void OnMediaReady(JobExecutionReport report);
    Task<LanguageConfirmationResponse> RequestLanguageConfirmationAsync(
        LanguageConfirmationRequest request,
        CancellationToken cancellationToken);
}

public sealed record SceneAnalysisRequest(
    string InputPath,
    ClipSettings Settings,
    bool SupplementOnly = false);

public sealed record SceneExportRequest(
    SceneAnalysisResult Analysis,
    SceneExportSelection Selection,
    string OutputDirectory,
    ClipSettings Settings,
    Guid? StagingId = null)
{
    public static string StagingPath(string outputDirectory, Guid id) =>
        Path.Combine(outputDirectory, $".staging-{id:N}");
}

/// <summary>
/// 阶段 A：全片场景智能分析管线（输出结果可缓存并反复用于多方案导出）。
/// </summary>
public interface ISceneAnalysisPipeline
{
    Task<SceneAnalysisResult> AnalyzeAsync(
        SceneAnalysisRequest request,
        IJobEventSink sink,
        CancellationToken cancellationToken);
}

/// <summary>
/// 阶段 B：根据用户自由勾选的场景/片段执行剪辑、可选复核、导出与节目单生成。
/// </summary>
public interface ISceneExportPipeline
{
    Task<JobExecutionReport> ExportAsync(
        SceneExportRequest request,
        IJobEventSink sink,
        CancellationToken cancellationToken);
}
