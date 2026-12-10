using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ASCliper.Core.Scenes;
using ASCliper.Core.Serialization;

namespace ASCliper.Core.Storage;

public sealed class CacheBusyException : IOException
{
    public CacheBusyException(string message) : base(message) { }
}

public sealed record CacheCleanupResult(
    long FreedBytes,
    int RemovedFiles,
    IReadOnlyList<string> Errors);

/// <summary>
/// 任务指纹缓存、互斥文件锁与安全清理管理器（对齐 task_cache.py 安全原则：严格白名单 + 拒绝符号链接/目录联接）。
/// </summary>
public static partial class TaskCacheManager
{
    public static readonly TimeSpan InactiveRetention = TimeSpan.FromDays(7);
    public const long MaxInactiveBytes = 8L * 1024 * 1024 * 1024;
    public const long MinFreeBytes = 2L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> RemovableScratchFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "analysis.wav", "analysis.part.wav", "analysis-16k-ch.wav", "analysis-16k-ch.part.wav", "analysis.json",
        "frames.bin", "frames.part.bin",
        "speech.json", "acoustic-cache.json", "semantic-cache.json",
        "spectral-transitions.bin", "transition-review.json",
        "drinking-review.json", "whisper-review.json", "source-audio.json",
        "post-review-latest.json"
    };

    [GeneratedRegex(@"^[0-9a-f]{24}$")]
    private static partial Regex FingerprintDirRegex();

    [GeneratedRegex(@"^(?:speech-[0-9a-f]{12}\.jsonl|source-audio(?:\.part)?\.(?:mp4|mov|mkv|webm|mka))$", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicScratchFileRegex();

    /// <summary>
    /// 基于文件大小、修改时间与首尾 64KB 采样计算 24 位十六进制指纹（避免对数 GB 视频做全文件哈希）。
    /// </summary>
    public static string ComputeMediaFingerprint(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("无法计算指纹：文件不存在。", filePath);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var meta = Encoding.UTF8.GetBytes($"{info.Length}:{info.LastWriteTimeUtc.Ticks}:v1");
        hasher.AppendData(meta);

        const int sampleSize = 64 * 1024;
        var buffer = new byte[sampleSize];
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var headRead = fs.Read(buffer, 0, buffer.Length);
        if (headRead > 0) hasher.AppendData(buffer.AsSpan(0, headRead));

        if (fs.Length > sampleSize)
        {
            fs.Seek(Math.Max(0, fs.Length - sampleSize), SeekOrigin.Begin);
            var tailRead = fs.Read(buffer, 0, buffer.Length);
            if (tailRead > 0) hasher.AppendData(buffer.AsSpan(0, tailRead));
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant()[..24];
    }

    public static bool IsPlainPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return true;

        var attrs = File.GetAttributes(path);
        return (attrs & FileAttributes.ReparsePoint) == 0;
    }

    public static IDisposable AcquireLock(string taskCacheDirectory)
    {
        Directory.CreateDirectory(taskCacheDirectory);
        if (!IsPlainPath(taskCacheDirectory))
            throw new InvalidOperationException("任务缓存目录不能为符号链接或目录联接。");

        var lockPath = Path.Combine(taskCacheDirectory, ".lock");
        if (!IsPlainPath(lockPath))
            throw new InvalidOperationException("缓存锁文件不能为链接。");

        try
        {
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return stream;
        }
        catch (IOException)
        {
            throw new CacheBusyException($"同一缓存目录已有活跃任务正在运行：{taskCacheDirectory}");
        }
    }

    public static async Task SaveSceneAnalysisAtomicAsync(
        string taskCacheDirectory,
        SceneAnalysisResult analysis,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(taskCacheDirectory);
        var target = Path.Combine(taskCacheDirectory, "scene-analysis.json");
        var temp = target + ".tmp";

        var json = JsonSerializer.Serialize(analysis, ASCliperCoreJsonContext.Indented.SceneAnalysisResult);
        await File.WriteAllTextAsync(temp, json, Encoding.UTF8, cancellationToken);
        File.Move(temp, target, overwrite: true);
    }

    public static async Task<SceneAnalysisResult?> TryLoadSceneAnalysisAsync(
        string taskCacheDirectory,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = await ReadSceneCacheAsync(taskCacheDirectory, null, cancellationToken);
            return snapshot is { } loaded ? loaded.Supplement.Apply(loaded.Original) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task<(SceneAnalysisResult Original, SceneSupplement Supplement)?> ReadSceneCacheAsync(
        string directory, string? fingerprint, CancellationToken ct = default)
    {
        var path = Path.Combine(directory, "scene-analysis.json");
        if (!File.Exists(path) || !IsPlainPath(directory) || !IsPlainPath(path)) return null;
        var json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        var original = JsonSerializer.Deserialize(json, ASCliperCoreJsonContext.Default.SceneAnalysisResult);
        if (original is null || (fingerprint is not null && original.MediaFingerprint != fingerprint) || original.Segments is null
            || !double.IsFinite(original.TotalDurationSeconds) || original.TotalDurationSeconds <= 0
            || original.Segments.Any(s => s is null || !s.Interval.IsValid || s.Start < 0
                || s.End > original.TotalDurationSeconds + .001 || string.IsNullOrWhiteSpace(s.Id)
                || !SceneCatalog.ByCategory.ContainsKey(s.Category))
            || original.Segments.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != original.Segments.Count)
            return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var empty = new SceneSupplement(hash, SceneSupplement.CurrentRevision, 0, false, []);
        var extra = Path.Combine(directory, "scene-supplement.json");
        if (original.CatalogRevision >= SceneSupplement.CurrentRevision || !File.Exists(extra) || !IsPlainPath(extra))
            return (original, empty);
        try
        {
            var patch = JsonSerializer.Deserialize(await File.ReadAllTextAsync(extra, ct), ASCliperCoreJsonContext.Default.SceneSupplement);
            if (patch is null || patch.BaseSha256 != hash || patch.Revision != SceneSupplement.CurrentRevision
                || patch.Updates is null || patch.Processed < 0) return (original, empty);
            var candidates = original.Segments.Where(SceneSupplement.IsCandidate).ToArray();
            if (patch.Processed > candidates.Length || (patch.Complete && patch.Processed != candidates.Length))
                return (original, empty);
            var valid = candidates.Take(patch.Processed).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            if (patch.Updates.Any(u => u is null || !valid.Remove(u.Id) || !SceneSupplement.Added.Contains(u.Category)
                || !float.IsFinite(u.Score) || u.Score is < 0 or > 1)) return (original, empty);
            return (original, patch);
        }
        catch (JsonException) { return (original, empty); }
    }

    public static async Task<SceneAnalysisResult?> RestoreForMediaAsync(string input, string root, CancellationToken ct = default)
    {
        if (!File.Exists(input)) return null;
        var fingerprint = ComputeMediaFingerprint(input);
        var cache = await ReadSceneCacheAsync(Path.Combine(root, fingerprint), fingerprint, ct);
        if (cache is not { } loaded) return null;
        return loaded.Supplement.Apply(loaded.Original) with { InputPath = input };
    }

    public static async Task WriteSupplementAsync(string directory, SceneSupplement patch, CancellationToken ct)
    {
        var path = Path.Combine(directory, "scene-supplement.json");
        var temp = path + ".tmp";
        if (!IsPlainPath(directory) || !IsPlainPath(path) || !IsPlainPath(temp))
            throw new InvalidOperationException("补充识别缓存不能写入链接。");
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(patch, ASCliperCoreJsonContext.Default.SceneSupplement), ct);
        ct.ThrowIfCancellationRequested();
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// 仅清理白名单中的重型中间分析文件（如 analysis.wav / source-audio），保留 scene-analysis.json 以便用户二次自由导出！
    /// </summary>
    public static CacheCleanupResult PurgeHeavyScratchFiles(string cacheRoot, string taskCacheDirectory, bool removeSceneAnalysis = false)
    {
        var errors = new List<string>();
        var fullRoot = Path.GetFullPath(cacheRoot);
        var fullCache = Path.GetFullPath(taskCacheDirectory);
        var dirName = Path.GetFileName(fullCache.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        if (!FingerprintDirRegex().IsMatch(dirName)
            || !string.Equals(Path.GetDirectoryName(fullCache), fullRoot, StringComparison.OrdinalIgnoreCase)
            || !IsPlainPath(fullRoot)
            || !IsPlainPath(fullCache))
        {
            return new CacheCleanupResult(0, 0, ["缓存路径未通过安全边界校验，已跳过清理。"]);
        }

        long freed = 0;
        var removed = 0;

        foreach (var file in Directory.EnumerateFiles(fullCache))
        {
            if (!IsPlainPath(file)) continue;
            var name = Path.GetFileName(file);
            var baseName = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

            var allowed = RemovableScratchFiles.Contains(baseName)
                          || DynamicScratchFileRegex().IsMatch(baseName)
                          || (removeSceneAnalysis && (string.Equals(baseName, "scene-analysis.json", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(baseName, "scene-supplement.json", StringComparison.OrdinalIgnoreCase)));

            if (!allowed) continue;

            try
            {
                var len = new FileInfo(file).Length;
                File.Delete(file);
                freed += len;
                removed++;
            }
            catch (Exception ex)
            {
                errors.Add($"{name}: {ex.Message}");
            }
        }

        return new CacheCleanupResult(freed, removed, errors);
    }
}
