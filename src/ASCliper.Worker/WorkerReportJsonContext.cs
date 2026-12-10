using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ASCliper.Core.Models;
using ASCliper.Media;

namespace ASCliper.Worker;

public sealed record ExportValidationReportDocument(
    [property: JsonPropertyName("report")] JobExecutionReport Report,
    [property: JsonPropertyName("strictness")] string Strictness,
    [property: JsonPropertyName("context_anticipation")] bool ContextAnticipation,
    [property: JsonPropertyName("decode_validation")] DecodeValidationResult DecodeValidation,
    [property: JsonPropertyName("stream_verifications")] IReadOnlyList<PacketStreamVerification> StreamVerifications);

/// <summary>
/// Worker 导出校验报告 JSON 源生成上下文（Native AOT 零反射）。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(ExportValidationReportDocument))]
internal sealed partial class WorkerReportJsonContext : JsonSerializerContext
{
    public static WorkerReportJsonContext Pretty { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
