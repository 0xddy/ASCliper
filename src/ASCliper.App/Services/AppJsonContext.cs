using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ASCliper.Core.Models;

namespace ASCliper.App.Services;

/// <summary>
/// 应用层偏好与历史记录 JSON 源生成上下文（Native AOT 零反射持久化）。
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AppPreferencesSnapshot))]
[JsonSerializable(typeof(SceneSelectionSnapshot))]
[JsonSerializable(typeof(List<JobExecutionReport>))]
[JsonSerializable(typeof(IReadOnlyList<JobExecutionReport>))]
internal sealed partial class AppJsonContext : JsonSerializerContext
{
    public static AppJsonContext Pretty { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
