using System.IO.Compression;
using ASCliper.App.Services;
using Xunit;

namespace ASCliper.App.Tests;

public sealed class PortableUpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ascliper-upgrade-").FullName;

    private string Package(params string[] extra)
    {
        var stage = PortableUpdate.CreateStage(_root);
        using var archive = ZipFile.Open(Path.Combine(stage, "download.zip"), ZipArchiveMode.Create);
        foreach (var name in new[] { "ASCliper.App.exe", "ASCliper.Worker.exe", "ASCliper.Cli.exe", "PORTABLE.txt",
                     "runtimes/ffmpeg/ffmpeg.exe", "runtimes/onnx-directml/onnxruntime.dll", "release-version.txt" }.Concat(extra))
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(name == "release-version.txt" ? "full-12.1" : "new");
        }
        return stage;
    }

    [Fact]
    public void UpgradePreservesPerVideoDataAndModelsAndRefusesDowngrade()
    {
        foreach (var name in new[] { "models/weights", "data/cache/video/scene-selection.json", "output/clip" })
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "keep");
        }
        var stage = Package();
        File.WriteAllText(Path.Combine(_root, PortableUpdate.VersionFile), "full-9.2");
        PortableUpdate.Extract(stage, "full-12.1");
        PortableUpdate.Apply(_root, stage);
        Assert.Equal("full-12.1", PortableUpdate.InstalledTag(_root));
        Assert.False(File.Exists(Path.Combine(_root, "PORTABLE.txt")));
        foreach (var name in new[] { "models/weights", "data/cache/video/scene-selection.json", "output/clip" })
            Assert.Equal("keep", File.ReadAllText(Path.Combine(_root, name)));
        stage = Package();
        PortableUpdate.Extract(stage, "full-12.1");
        Assert.Throws<InvalidOperationException>(() => PortableUpdate.Apply(_root, stage));
    }

    [Theory]
    [InlineData("data/config/preferences.json")]
    [InlineData("models/clap/model.onnx")]
    [InlineData("runtimes/../output/clip.mp4")]
    public void RejectsPackagesThatWouldTouchUserFiles(string name) =>
        Assert.Throws<InvalidDataException>(() => PortableUpdate.Extract(Package(name), "full-12.1"));

    [Fact]
    public void ReplacementFailureRestoresPreviouslyInstalledFiles()
    {
        var stage = Package();
        PortableUpdate.Extract(stage, "full-12.1");
        var names = Directory.GetFiles(Path.Combine(stage, "payload"), "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(Path.Combine(stage, "payload"), p)).Where(p => p != "PORTABLE.txt").ToArray();
        var first = Path.Combine(_root, names.First());
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        File.WriteAllText(first, names.First() == "release-version.txt" ? "full-1.0" : "old");
        var old = File.ReadAllText(first);
        Directory.CreateDirectory(Path.Combine(_root, names.Last()));
        Assert.ThrowsAny<IOException>(() => PortableUpdate.Apply(_root, stage));
        Assert.Equal(old, File.ReadAllText(first));
        Assert.False(File.Exists(Path.Combine(stage, "journal")));
        Assert.All(names.Skip(1), p => Assert.False(File.Exists(Path.Combine(_root, p))));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
