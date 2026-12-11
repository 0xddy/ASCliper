using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedReleaseDownloadResumesAndVerifiesTheFinalZip(bool honorsRange)
    {
        byte[] bytes = [11, 22, 33, 44, 55, 66];
        var release = new ProgramRelease("full-1.1", new Version(1, 1), 123, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        var handler = new InterruptedDownload(bytes, honorsRange);
        using var client = new HttpClient(handler);
        var zip = Path.Combine(_root, "download.zip");
        await ReleaseUpdateClient.DownloadAsync(release, zip, new Progress<int>(), CancellationToken.None, client);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(zip));
        Assert.Equal(new long?[] { null, 3 }, handler.Offsets);
    }

    private sealed class InterruptedDownload(byte[] bytes, bool honorsRange) : HttpMessageHandler
    {
        public List<long?> Offsets { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Offsets.Add(request.Headers.Range?.Ranges.Single().From);
            var partial = Offsets.Count > 1 && honorsRange;
            var content = Offsets.Count == 1 ? bytes[..3] : partial ? bytes[3..] : bytes;
            var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content)
            };
            if (partial)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, bytes.Length - 1, bytes.Length);
            return Task.FromResult(response);
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
