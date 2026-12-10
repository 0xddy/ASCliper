using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ASCliper.Core.Configuration;
using ASCliper.Core.Models;
using ASCliper.Inference.Catalog;

namespace ASCliper.App.Services;

public sealed record AppPreferencesSnapshot(
    ClipSettings Settings,
    string OutputDirectory,
    ModelDownloadMirror DownloadMirror = ModelDownloadMirror.OfficialHuggingFace,
    bool IsDarkTheme = true);

public interface IAppStateStore
{
    AppPreferencesSnapshot? LoadPreferences();
    void SavePreferences(AppPreferencesSnapshot snapshot);
    IReadOnlyList<JobExecutionReport> LoadHistory();
    void SaveHistory(IReadOnlyList<JobExecutionReport> history);
}

/// <summary>
/// 偏好设置与导出历史 JSON 原子持久化存储（便携模式下自动落地至 data/config，否则写入 LocalAppData/ASCliper）。
/// </summary>
public sealed class JsonAppStateStore : IAppStateStore
{
    private const int MaxHistoryEntries = 100;

    private readonly string _configDirectory;
    private readonly string _preferencesPath;
    private readonly string _historyPath;

    public JsonAppStateStore(string? configDirectory = null)
    {
        _configDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? ResolveDefaultConfigDirectory()
            : Path.GetFullPath(configDirectory);
        _preferencesPath = Path.Combine(_configDirectory, "preferences.json");
        _historyPath = Path.Combine(_configDirectory, "history.json");
    }

    public string ConfigDirectory => _configDirectory;

    public AppPreferencesSnapshot? LoadPreferences()
    {
        if (!File.Exists(_preferencesPath))
            return null;

        try
        {
            var json = File.ReadAllText(_preferencesPath, Encoding.UTF8);
            using var document = JsonDocument.Parse(json);
            var snapshot = document.Deserialize(AppJsonContext.Pretty.AppPreferencesSnapshot);
            // 旧版默认只淡化首尾。已关闭两种淡化的原包复制配置继续保持关闭。
            if (snapshot?.Settings is { EdgeFadeEnabled: true, JoinFadeEnabled: false } legacy
                && document.RootElement.TryGetProperty("settings", out var settings)
                && !settings.TryGetProperty("minExportClipSeconds", out _))
                legacy.JoinFadeEnabled = true;
            return snapshot;
        }
        catch
        {
            return null;
        }
    }

    public void SavePreferences(AppPreferencesSnapshot snapshot)
    {
        WriteAtomicJson(_preferencesPath, snapshot, AppJsonContext.Pretty.AppPreferencesSnapshot);
    }

    public IReadOnlyList<JobExecutionReport> LoadHistory()
    {
        if (!File.Exists(_historyPath))
            return [];

        try
        {
            var json = File.ReadAllText(_historyPath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, AppJsonContext.Pretty.ListJobExecutionReport) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SaveHistory(IReadOnlyList<JobExecutionReport> history)
    {
        var bounded = history.Take(MaxHistoryEntries).ToList();
        WriteAtomicJson(_historyPath, bounded, AppJsonContext.Pretty.ListJobExecutionReport);
    }

    private void WriteAtomicJson<T>(string targetPath, T value, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            Directory.CreateDirectory(_configDirectory);
            var tmpPath = targetPath + ".tmp";
            var json = JsonSerializer.Serialize(value, typeInfo);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            // 非致命状态存储异常不阻断主剪辑流程
        }
    }

    private static string ResolveDefaultConfigDirectory()
    {
        var portableFlag = Path.Combine(AppContext.BaseDirectory, "PORTABLE.txt");
        if (File.Exists(portableFlag))
        {
            var dataConfig = Path.Combine(AppContext.BaseDirectory, "data", "config");
            var legacyRuntimeConfig = Path.Combine(AppContext.BaseDirectory, "runtime", "config");
            if (!Directory.Exists(dataConfig) && Directory.Exists(legacyRuntimeConfig))
                return legacyRuntimeConfig;
            return dataConfig;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "data", "config")
            : Path.Combine(localAppData, "ASCliper");
    }
}

/// <summary>
/// 无磁盘副作用的内存态存储（供无头测试与隔离单测使用）。
/// </summary>
public sealed class InMemoryAppStateStore : IAppStateStore
{
    public AppPreferencesSnapshot? Preferences { get; set; }
    public List<JobExecutionReport> History { get; set; } = [];

    public AppPreferencesSnapshot? LoadPreferences() => Preferences;
    public void SavePreferences(AppPreferencesSnapshot snapshot) => Preferences = snapshot;
    public IReadOnlyList<JobExecutionReport> LoadHistory() => History.ToList();
    public void SaveHistory(IReadOnlyList<JobExecutionReport> history) => History = history.ToList();
}
