using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Ipc;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Scenes;

namespace ASCliper.Core.Serialization;

/// <summary>
/// 面向 Native AOT 与零反射序列化的 Core 层 JSON 源生成上下文（Web 驼峰命名）。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ClipSettings))]
[JsonSerializable(typeof(SceneAnalysisResult))]
[JsonSerializable(typeof(SceneSupplement))]
[JsonSerializable(typeof(WorkerEnvelope))]
[JsonSerializable(typeof(WorkerDoctorResponse))]
[JsonSerializable(typeof(WorkerAnalyzePayload))]
[JsonSerializable(typeof(WorkerExportPayload))]
[JsonSerializable(typeof(WorkerExportSelection))]
[JsonSerializable(typeof(PipelineProgressEvent))]
[JsonSerializable(typeof(LanguageConfirmationRequest))]
[JsonSerializable(typeof(LanguageConfirmationResponse))]
[JsonSerializable(typeof(JobExecutionReport))]
[JsonSerializable(typeof(List<JobExecutionReport>))]
[JsonSerializable(typeof(IReadOnlyList<JobExecutionReport>))]
[JsonSerializable(typeof(ProgramMenuChapter))]
[JsonSerializable(typeof(List<ProgramMenuChapter>))]
[JsonSerializable(typeof(IReadOnlyList<ProgramMenuChapter>))]
public sealed partial class ASCliperCoreJsonContext : JsonSerializerContext
{
    public static ASCliperCoreJsonContext Indented { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

/// <summary>
/// 同步成片节目单 JSON 源生成上下文（保持与既有 节目单.json 一致的 PascalCase 字段名）。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(IReadOnlyList<ProgramMenuChapter>))]
[JsonSerializable(typeof(List<ProgramMenuChapter>))]
public sealed partial class ProgramMenuJsonContext : JsonSerializerContext
{
    public static ProgramMenuJsonContext Pretty { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
