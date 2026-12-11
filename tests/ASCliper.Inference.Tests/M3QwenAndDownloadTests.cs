using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using ASCliper.Core.Configuration;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Download;
using ASCliper.Inference.Onnx.Models;
using Xunit;

namespace ASCliper.Inference.Tests;

public sealed class M3QwenAndDownloadTests
{
    [Fact]
    public void Qwen3PromptBuilder_BuildsOfficialChatTemplateAndParsesOutput()
    {
        var ids = Qwen3PromptBuilder.BuildAsrPromptTokenIds(
            audioTokenCount: 5,
            languageCodeOrName: "zh",
            encodeText: text => text.Select(c => (int)c).ToList());

        Assert.Equal(Qwen3TokenIds.ImStart, ids[0]);
        Assert.Equal(5, ids.Count(id => id == Qwen3TokenIds.AudioPad));
        Assert.Contains(Qwen3TokenIds.AudioStart, ids);
        Assert.Contains(Qwen3TokenIds.AudioEnd, ids);
        Assert.Equal(Qwen3TokenIds.AsrText, ids[^1]);

        var (lang, text) = Qwen3PromptBuilder.ParseAsrOutput("language Japanese<asr_text>こんばんは、耳かきを始めます");
        Assert.Equal("Japanese", lang);
        Assert.Equal("こんばんは、耳かきを始めます", text);
    }

    [Fact]
    public async Task ModelDownloadManager_SupportsRangeResumeSkipAndCorruptHashGuard()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ascliper-dl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var payload = Encoding.UTF8.GetBytes(new string('A', 4096) + new string('B', 4096));
            var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var handler = new FakeRangeHttpHandler(payload);

            using var manager = new ModelDownloadManager(handler);
            var item = new ModelDownloadItem("ast", "ast/model.onnx", "https://example.invalid/model.onnx", payload.Length, expectedSha);

            // 预写前 4096 字节到 .part 模拟中断续传
            var partPath = Path.Combine(tempRoot, "ast", "model.onnx.part");
            Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
            await File.WriteAllBytesAsync(partPath, payload[..4096]);

            var downloaded = await manager.DownloadAssetAsync(item, tempRoot);
            Assert.True(downloaded);
            Assert.True(handler.ReceivedRangeHeader);
            Assert.Equal(1, handler.RequestCount);

            // 二次调用已有合法文件应跳过网络
            var downloadedAgain = await manager.DownloadAssetAsync(item, tempRoot);
            Assert.False(downloadedAgain);
            Assert.Equal(1, handler.RequestCount);

            // 哈希不匹配必须报错且不得写入损坏文件
            var badItem = new ModelDownloadItem("bad", "bad/corrupt.bin", "https://example.invalid/bad.bin", payload.Length, new string('0', 64));
            await Assert.ThrowsAsync<IOException>(() => manager.DownloadAssetAsync(badItem, tempRoot, maxRetries: 1));
            Assert.False(File.Exists(Path.Combine(tempRoot, "bad", "corrupt.bin")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ByteLevelMatchesReferenceTokenizer(bool clap)
    {
        // Minimal subsets of the published vocabularies and merge lists for the reference vectors below.
        var dir = Directory.CreateTempSubdirectory("ascliper-bpe-");
        try
        {
            var vocab = Path.Combine(dir.FullName, "vocab.json");
            var merges = Path.Combine(dir.FullName, "merges.txt");
            File.WriteAllText(vocab, clap
                ? """{"1":134,"12":1092,"2":176,"a":102,"b":428,"e":242,"em":991,"m":119,"s":29,"st":620,"stem":40859,"sy":8628,"system":19675,"t":90,"y":219,"¥":8210,"½":10809,"Ì":44025,"ä":48753,"ä½":47856,"å":42393,"å¥":48975,"Ċ":50118,"Ġ":1437,"Ġb":741,"ģ":10172,"ł":21402}"""
                : """{"1":16,"2":17,"a":64,"b":65,"e":68,"em":336,"m":76,"s":82,"st":267,"system":8948,"t":83,"y":88,"yst":597,"ystem":612,"¥":98,"©":102,"½":121,"Ã":127,"Ã©":963,"ä":160,"ä½":8519,"ä½ł":56568,"ä½łå¥½":108386,"å":161,"å¥":27095,"å¥½":52801,"Ċ":198,"Ġ":220,"Ġb":293,"ł":254}""");
            File.WriteAllText(merges, "#version: 0.2\n" + (clap
                ? "Ġ b\ns t\ne m\nst em\n1 2\ns y\nsy stem\nä ½\nå ¥\n"
                : "s t\nĠ b\ne m\ny st\nyst em\nÃ ©\nä ½\ns ystem\nå ¥\nå¥ ½\nä½ ł\nä½ł å¥½\n"));
            var tokenizer = clap ? ModelTokenizers.CreateClap(vocab, merges) : ModelTokenizers.CreateQwen(vocab, merges);
            const string text = "a b\n你好12";
            Assert.Equal(clap ? new[] { 102, 741, 50118, 47856, 21402, 48975, 10809, 1092 } : [64, 293, 198, 108386, 16, 17], tokenizer.EncodeToIds(text));
            Assert.Equal(text, tokenizer.Decode(tokenizer.EncodeToIds(text)));
            Assert.Equal(clap ? new[] { 19675, 50118 } : [8948, 198], tokenizer.EncodeToIds("system\n"));
            var accent = tokenizer.EncodeToIds("e\u0301");
            Assert.Equal(clap ? new[] { 242, 44025, 10172 } : [963], accent);
            Assert.Equal(clap ? "e\u0301" : "é", tokenizer.Decode(accent));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AlignmentKeepsTranscriptCountWhenSlotsCollapseOrAreMissing()
    {
        var result = OnnxQwen3ForcedAligner.DecodeAlignment([("你", 0, 5), ("好", 5, 5)], 3, 0, 2);
        Assert.Single(result.Words);
        Assert.Equal(3, result.TotalWords);
        var segment = new ASCliper.Core.Models.SpeechSegment("你好吗", 0, 2, "qwen3-asr", "zh",
            result.Words, AlignmentTotalWords: result.TotalWords);
        Assert.Equal("多数词的时间定位塌缩", ASCliper.Core.Models.SpeechQualityRules.CheckQwenAlignmentIssue(segment));
    }

    [Fact]
    public async Task InterruptedHttpResponseRetriesFromLastWrittenByte()
    {
        var directory = Directory.CreateTempSubdirectory("ascliper-resume-");
        try
        {
            var payload = new byte[4096];
            new Random(42).NextBytes(payload);
            var handler = new FakeRangeHttpHandler(payload, interruptFirstResponse: true);
            using var manager = new ModelDownloadManager(handler);
            var item = new ModelDownloadItem("test", "model", "https://example.invalid/model",
                payload.Length, Convert.ToHexString(SHA256.HashData(payload)));
            Assert.True(await manager.DownloadAssetAsync(item, directory.FullName, maxRetries: 2));
            Assert.Equal(512, handler.LastRangeStart);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "model")));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task UnknownModelSizeRejectsEmptyFileAndShortHttpBody()
    {
        var dir = Directory.CreateTempSubdirectory("ascliper-dl-");
        try
        {
            var path = Path.Combine(dir.FullName, "model");
            File.WriteAllBytes(path, []);
            Assert.False(await ModelDownloadManager.IsFileValidAsync(path, null, null));
            using var manager = new ModelDownloadManager(new FakeRangeHttpHandler([1, 2], 10));
            await Assert.ThrowsAsync<IOException>(() => manager.DownloadAssetAsync(
                new ModelDownloadItem("fixture", "model", "https://example.invalid/model", null, null), dir.FullName, maxRetries: 1));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".part"));
            Assert.Equal(0, new FileInfo(path).Length);
            byte[] complete = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
            var handler = new FakeRangeHttpHandler(complete);
            using var resumed = new ModelDownloadManager(handler);
            Assert.True(await resumed.DownloadAssetAsync(new("fixture", "model", "https://example.invalid/model"), dir.FullName));
            Assert.True(handler.ReceivedRangeHeader);
            Assert.Equal(complete, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ModelDownloadManager_ExtractZipSafely_BlocksZipSlipTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ascliper-zip-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var evilZip = Path.Combine(tempRoot, "evil.zip");
            using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../../escaped.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("blocked");
            }

            var extractDir = Path.Combine(tempRoot, "dest");
            Assert.Throws<InvalidDataException>(() => ModelDownloadManager.ExtractZipSafely(evilZip, extractDir));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ModelCatalog_ResolvesMirrorUrlsAndImportsExistingAstFiles()
    {
        var official = ModelCatalog.ResolveDownloadItems(ModelComponentIds.AstAudioSet, ModelDownloadMirror.OfficialHuggingFace);
        var mirror = ModelCatalog.ResolveDownloadItems(ModelComponentIds.AstAudioSet, ModelDownloadMirror.HfMirrorCn);

        Assert.Equal(3, official.Count);
        Assert.All(official, item => Assert.StartsWith("https://huggingface.co/", item.Url, StringComparison.OrdinalIgnoreCase));
        Assert.All(mirror, item => Assert.StartsWith("https://hf-mirror.com/", item.Url, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(official, item => item.RelativePath == "ast/onnx/model.onnx" && !string.IsNullOrWhiteSpace(item.ExpectedSha256));

        var tempRoot = Path.Combine(Path.GetTempPath(), "ascliper-import-" + Guid.NewGuid().ToString("N")[..8]);
        var legacyAst = Path.Combine(tempRoot, "legacy-ast");
        var targetModels = Path.Combine(tempRoot, "models");
        Directory.CreateDirectory(Path.Combine(legacyAst, "onnx"));

        try
        {
            File.WriteAllText(Path.Combine(legacyAst, "config.json"), "{}");
            File.WriteAllBytes(Path.Combine(legacyAst, "onnx", "model.onnx"), [1, 2, 3, 4]);

            var copied = ModelCatalog.TryImportExistingModelFiles(legacyAst, targetModels, ModelComponentIds.AstAudioSet);
            Assert.Equal(2, copied);

            var checks = ModelCatalog.InspectModels(new ClipSettings(), targetModels);
            var astCheck = checks.Single(c => c.Id == ModelComponentIds.AstAudioSet);
            Assert.False(astCheck.IsReady);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void TruncatedInstalledWhisperRemainsEligibleForRepair()
    {
        var root = Directory.CreateTempSubdirectory("ascliper-whisper-");
        try
        {
            var asset = Assert.Single(ModelCatalog.ResolveDownloadItems(ModelComponentIds.WhisperLargeV3));
            var weight = Path.Combine(root.FullName, asset.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(weight)!);
            File.WriteAllBytes(weight, [1]);
            var check = ModelCatalog.InspectModels(new(), root.FullName).Single(c => c.Id == asset.ComponentId);
            Assert.False(check.IsReady);
            Assert.True(asset.ExpectedSizeBytes > int.MaxValue);
            Assert.Equal(64, asset.ExpectedSha256!.Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ModelCatalog_Qwen3AsrAndForcedAligner_SupportFullAutoDownloadWithMirrorsAndSha256()
    {
        foreach (var id in new[] { ModelComponentIds.Qwen3Asr17B, ModelComponentIds.Qwen3ForcedAligner06B })
        {
            var desc = ModelCatalog.All[id];
            Assert.True(desc.SupportsDirectDownload);
            Assert.Null(desc.ManualInstallHint);

            var official = ModelCatalog.ResolveDownloadItems(id, ModelDownloadMirror.OfficialHuggingFace);
            var mirror = ModelCatalog.ResolveDownloadItems(id, ModelDownloadMirror.HfMirrorCn);

            Assert.Equal(desc.RequiredFiles.Count, official.Count);
            Assert.All(official, item =>
            {
                Assert.StartsWith("https://huggingface.co/", item.Url, StringComparison.OrdinalIgnoreCase);
                Assert.True(item.ExpectedSizeBytes is > 0);
                Assert.False(string.IsNullOrWhiteSpace(item.ExpectedSha256));
            });
            Assert.All(mirror, item => Assert.StartsWith("https://hf-mirror.com/", item.Url, StringComparison.OrdinalIgnoreCase));
        }

        // 兼容旧版手工导出的 conv_frontend + encoder + decoder 布局
        var tempModels = Directory.CreateTempSubdirectory("ascliper-qwen-legacy-");
        try
        {
            var legacyAsrDir = Path.Combine(tempModels.FullName, "qwen3-asr");
            Directory.CreateDirectory(legacyAsrDir);
            foreach (var f in new[] { "vocab.json", "merges.txt", "conv_frontend.onnx", "encoder.onnx", "decoder.onnx" })
            {
                File.WriteAllBytes(Path.Combine(legacyAsrDir, f), [1, 2, 3]);
            }

            var checks = ModelCatalog.InspectModels(new ClipSettings { SpeechModel = SpeechModelId.Qwen3Asr17B }, tempModels.FullName);
            Assert.True(checks.Single(c => c.Id == ModelComponentIds.Qwen3Asr17B).IsReady);
        }
        finally
        {
            tempModels.Delete(true);
        }
    }

    [Fact]
    public async Task FfmpegRuntimeDownloader_ResolvesAllPlatformsAndInstallsViaDownloader()
    {
        // 1. 验证 Windows / Linux / macOS 全平台架构解析均指向有效 ZIP 包与对应可执行文件名
        var winX64 = FfmpegRuntimeDownloader.ResolvePlatformPackage(true, false, false, System.Runtime.InteropServices.Architecture.X64);
        var winArm64 = FfmpegRuntimeDownloader.ResolvePlatformPackage(true, false, false, System.Runtime.InteropServices.Architecture.Arm64);
        var linuxX64 = FfmpegRuntimeDownloader.ResolvePlatformPackage(false, false, true, System.Runtime.InteropServices.Architecture.X64);
        var linuxArm64 = FfmpegRuntimeDownloader.ResolvePlatformPackage(false, false, true, System.Runtime.InteropServices.Architecture.Arm64);
        var macArm64 = FfmpegRuntimeDownloader.ResolvePlatformPackage(false, true, false, System.Runtime.InteropServices.Architecture.Arm64);
        var macX64 = FfmpegRuntimeDownloader.ResolvePlatformPackage(false, true, false, System.Runtime.InteropServices.Architecture.X64);

        foreach (var pkg in new[] { winX64, winArm64, linuxX64, linuxArm64, macArm64, macX64 })
        {
            Assert.StartsWith("https://", pkg.DownloadUrl, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".zip", pkg.ArchiveFileName, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("ffmpeg.exe", winX64.ExecutableFileName);
        Assert.Equal("ffmpeg", linuxX64.ExecutableFileName);
        Assert.Equal("ffmpeg", linuxArm64.ExecutableFileName);
        Assert.Equal("ffmpeg", macArm64.ExecutableFileName);
        Assert.Equal("ffmpeg", macX64.ExecutableFileName);

        // 2. 构造内存测试 ZIP（含 bin/ffmpeg.exe、avcodec-61.dll 与非二进制说明文件），验证自动下载与原子解压安装
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var s = zip.CreateEntry("ffmpeg-7.1.1-full_build-shared/bin/ffmpeg.exe").Open())
                    s.Write("FAKE-FFMPEG-EXE"u8);
                using (var s = zip.CreateEntry("ffmpeg-7.1.1-full_build-shared/bin/avcodec-61.dll").Open())
                    s.Write("FAKE-AVCODEC-DLL"u8);
                using (var s = zip.CreateEntry("ffmpeg-7.1.1-full_build-shared/README.txt").Open())
                    s.Write("ignore me"u8);
            }
            zipBytes = ms.ToArray();
        }

        var tempDir = Directory.CreateTempSubdirectory("ascliper-ffmpeg-dl-");
        try
        {
            var installDir = Path.Combine(tempDir.FullName, "runtimes", "ffmpeg");
            var handler = new FakeRangeHttpHandler(zipBytes);
            using var downloader = new ModelDownloadManager(handler);
            var testPkg = new FfmpegPlatformPackage(
                "win-x64", "FFmpeg 7.1.1 Test", "ffmpeg-test.zip",
                "https://example.test/ffmpeg.zip", "~1 KB", zipBytes.Length, "ffmpeg.exe", true);

            var status = await FfmpegRuntimeDownloader.DownloadAndInstallAsync(
                downloader, installDir, progress: null, CancellationToken.None, platformPackage: testPkg);

            Assert.True(status.IsReady);
            Assert.True(status.HasSharedDlls);
            Assert.True(File.Exists(Path.Combine(installDir, "ffmpeg.exe")));
            Assert.True(File.Exists(Path.Combine(installDir, "avcodec-61.dll")));
            Assert.False(File.Exists(Path.Combine(installDir, "README.txt")));
            Assert.False(File.Exists(Path.Combine(installDir, ".download", "ffmpeg-test.zip")));
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    private sealed class InterruptedStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position > 0 ? ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, "Connection closed"))
                : base.ReadAsync(buffer[..Math.Min(buffer.Length, 512)], ct);
    }

    private sealed class FakeRangeHttpHandler(byte[] fullPayload, int? reportedLength = null, bool interruptFirstResponse = false) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public bool ReceivedRangeHeader { get; private set; }
        public long? LastRangeStart { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range?.From is long from && from > 0 && from < fullPayload.Length)
            {
                ReceivedRangeHeader = true;
                LastRangeStart = from;
                var slice = fullPayload[(int)from..];
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, fullPayload.Length - 1, fullPayload.Length);
                resp.Content.Headers.ContentLength = slice.Length;
                return Task.FromResult(resp);
            }

            var fullResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = interruptFirstResponse && RequestCount == 1
                    ? new StreamContent(new InterruptedStream(fullPayload)) : new ByteArrayContent(fullPayload)
            };
            fullResp.Content.Headers.ContentLength = reportedLength ?? fullPayload.Length;
            return Task.FromResult(fullResp);
        }
    }
}
