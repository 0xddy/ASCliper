using System.Text.Json;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;

namespace ASCliper.App.Services;

internal sealed record SavedSegmentChoice(double Start, double End, bool Selected);

// 未手动调整的片段跟随类别，无需复制整条时间轴。
internal sealed record SceneSelectionSnapshot(
    string MediaFingerprint,
    Dictionary<SceneCategory, bool> Categories,
    Dictionary<string, SavedSegmentChoice> Overrides);

internal static class SceneSelectionStore
{
    internal static bool IsFingerprint(string fingerprint) =>
        fingerprint is { Length: 24 } && fingerprint.All(char.IsAsciiHexDigitLower);

    private static string GetPath(string root, string fingerprint)
    {
        if (!IsFingerprint(fingerprint)) throw new InvalidDataException("素材指纹无效。");
        var directory = Path.Combine(root, fingerprint);
        var path = Path.Combine(directory, "scene-selection.json");
        if (!TaskCacheManager.IsPlainPath(root) || !TaskCacheManager.IsPlainPath(directory)
            || !TaskCacheManager.IsPlainPath(path))
            throw new IOException("勾选记录路径不能为链接。");
        return path;
    }

    public static SceneSelectionSnapshot? Load(string root, string fingerprint)
    {
        var path = GetPath(root, fingerprint);
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var saved = JsonSerializer.Deserialize(stream, AppJsonContext.Default.SceneSelectionSnapshot);
        if (saved is null || saved.MediaFingerprint != fingerprint || saved.Categories is null || saved.Overrides is null
            || saved.Categories.Keys.Any(c => !SceneCatalog.ByCategory.ContainsKey(c))
            || saved.Overrides.Values.Any(v => v is null || v.Start < 0 || v.End <= v.Start))
            throw new InvalidDataException("勾选记录无效或不属于当前素材。");
        return saved;
    }

    public static void Save(string root, SceneSelectionSnapshot snapshot)
    {
        var path = GetPath(root, snapshot.MediaFingerprint);
        // 分析成功后已有指纹目录。即使其他窗口也在保存，也不会互相覆盖临时文件。
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, snapshot, AppJsonContext.Default.SceneSelectionSnapshot);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
