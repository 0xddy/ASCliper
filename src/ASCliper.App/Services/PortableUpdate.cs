using System.Diagnostics;
using System.IO.Compression;

namespace ASCliper.App.Services;

internal static class PortableUpdate
{
    private const string Prefix = ".ascl-update-";
    internal const string VersionFile = "release-version.txt";
    private static readonly string[] Required = ["ASCliper.App.exe", "ASCliper.Worker.exe", "ASCliper.Cli.exe",
        VersionFile, "runtimes/ffmpeg/ffmpeg.exe", "runtimes/onnx-directml/onnxruntime.dll"];
    private static readonly HashSet<string> RootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "ASCliper.App.exe", "ASCliper.Worker.exe", "ASCliper.Cli.exe", "av_libglesv2.dll", "libHarfBuzzSharp.dll",
        "libSkiaSharp.dll", "MANIFEST.sha256", "PORTABLE.txt", "README.md", VersionFile
    };

    internal static string InstalledTag(string root) => File.Exists(Path.Combine(root, VersionFile))
        ? File.ReadAllText(Path.Combine(root, VersionFile)).Trim() : "full-0.0";

    internal static string CreateStage(string root)
    {
        var path = Path.Combine(root, Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "owner"), Path.GetFileName(path));
        return path;
    }

    private static bool Owned(string path) => Path.GetFileName(path).StartsWith(Prefix, StringComparison.Ordinal)
        && Guid.TryParseExact(Path.GetFileName(path)[Prefix.Length..], "N", out _)
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
        && File.Exists(Path.Combine(path, "owner"))
        && File.ReadAllText(Path.Combine(path, "owner")) == Path.GetFileName(path);

    // Only replace program files. Empty portable data/model/output folders in the ZIP need no installation.
    private static string Target(string root, string relative)
    {
        var parts = relative.Split('/');
        if (!(RootFiles.Contains(relative) || (parts.Length >= 2 && parts[0] == "runtimes"))
            || parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Contains('\\') || p.Contains(':') || p is "." or ".."))
            throw new InvalidDataException($"更新包包含无效路径 {relative}");
        var path = root;
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"无法更新链接路径 {relative}");
        }
        return path;
    }

    internal static void Extract(string stage, string expectedTag)
    {
        var payload = Directory.CreateDirectory(Path.Combine(stage, "payload")).FullName;
        using var archive = ZipFile.OpenRead(Path.Combine(stage, "download.zip"));
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries.Where(e => e.Name.Length > 0))
        {
            var name = entry.FullName.Replace('\\', '/');
            var dest = Target(payload, name);
            total = checked(total + entry.Length);
            if (!files.Add(name) || total > 4L * 1024 * 1024 * 1024) throw new InvalidDataException("更新包目录异常。");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest);
        }
        if (!Required.All(files.Contains) || InstalledTag(payload) != expectedTag)
            throw new InvalidDataException("更新包版本或文件不完整。");
    }

    private static FileStream Lock(string root) =>
        new(Path.Combine(root, ".ascl-update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static void Apply(string root, string stage)
    {
        var payload = Path.Combine(stage, "payload");
        var backup = Directory.CreateDirectory(Path.Combine(stage, "backup")).FullName;
        var files = Directory.GetFiles(payload, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(payload, p).Replace('\\', '/'))
            .Where(p => p != "PORTABLE.txt" || File.Exists(Path.Combine(root, p))).ToArray();
        if (ReleaseUpdateClient.ParseTag(InstalledTag(payload)) <= ReleaseUpdateClient.ParseTag(InstalledTag(root)))
            throw new InvalidOperationException("当前已安装相同或更高版本。");
        var journal = Path.Combine(stage, "journal");
        File.WriteAllLines(journal + ".tmp", files.Select(f => (File.Exists(Target(root, f)) ? "1" : "0") + f));
        File.Move(journal + ".tmp", journal);
        try
        {
            foreach (var file in files)
            {
                var dest = Target(root, file);
                var source = Target(payload, file);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (File.Exists(dest))
                {
                    var saved = Target(backup, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    File.Replace(source, dest, saved);
                }
                else File.Move(source, dest);
            }
            File.Move(journal, Path.Combine(stage, "done"));
        }
        catch { Rollback(root, stage); throw; }
    }

    internal static void Rollback(string root, string stage)
    {
        var journal = Path.Combine(stage, "journal");
        foreach (var line in File.ReadAllLines(journal).Reverse())
        {
            var relative = line[1..];
            var dest = Target(root, relative);
            if (line[0] == '1')
            {
                var saved = Target(Path.Combine(stage, "backup"), relative);
                if (File.Exists(saved)) File.Move(saved, dest, true);
            }
            else if (line[0] == '0' && !File.Exists(Target(Path.Combine(stage, "payload"), relative))) File.Delete(dest);
        }
        File.Move(journal, Path.Combine(stage, "done"));
    }

    internal static void StartHelper(string stage)
    {
        var helper = Path.Combine(stage, "ASCliper.Update.exe");
        if (!File.Exists(helper)) File.Copy(Environment.ProcessPath!, helper);
        var info = new ProcessStartInfo(helper) { UseShellExecute = false, WorkingDirectory = stage };
        info.ArgumentList.Add("--apply-portable-update");
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        using var helperProcess = Process.Start(info) ?? throw new IOException("无法启动升级程序。");
    }

    internal static void RunHelper(int parent)
    {
        var stage = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!Owned(stage)) return;
        var root = Directory.GetParent(stage)!.FullName;
        try
        {
            using var process = Process.GetProcessById(parent);
            if (!process.WaitForExit(60000)) return;
        }
        catch (ArgumentException) { /* Parent has already exited. */ }
        FileStream gate;
        try { gate = Lock(root); } catch (IOException) { return; }
        using (gate)
        try
        {
            if (File.Exists(Path.Combine(stage, "journal"))) Rollback(root, stage);
            else Apply(root, stage);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(root, ".ascl-update-error.txt"), ex.Message);
            if (File.Exists(Path.Combine(stage, "journal"))) return; // Keep recovery data for next launch.
            File.WriteAllText(Path.Combine(stage, "done"), "");
        }
        var restart = new ProcessStartInfo(Path.Combine(root, "ASCliper.App.exe")) { WorkingDirectory = root, UseShellExecute = false };
        try { using var app = Process.Start(restart); }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(root, ".ascl-update-error.txt"), "程序重启失败：" + ex.Message);
            var done = Path.Combine(stage, "done");
            if (File.Exists(done) && new FileInfo(done).Length > 0 && Directory.Exists(Path.Combine(stage, "backup")))
            {
                using (Lock(root))
                {
                    File.Move(done, Path.Combine(stage, "journal"));
                    Rollback(root, stage);
                }
                using var previous = Process.Start(restart);
            }
        }
    }

    internal static bool RecoverOnStartup(string root)
    {
        foreach (var stage in Directory.EnumerateDirectories(root, Prefix + "*"))
        {
            if (!Owned(stage)) continue;
            if (File.Exists(Path.Combine(stage, "journal")))
            {
                try { using var gate = Lock(root); StartHelper(stage); }
                catch (IOException) { /* An active installer will restart the app. */ }
                return true;
            }
            if (File.Exists(Path.Combine(stage, "done"))) TryClean(stage);
        }
        return false;
    }

    internal static void TryClean(string stage)
    {
        try
        {
            if (!Owned(stage) || File.Exists(Path.Combine(stage, "journal"))) return;
            // Remove the helper first. A running helper may still hold its executable open.
            File.Delete(Path.Combine(stage, "ASCliper.Update.exe"));
            Directory.Delete(stage, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
