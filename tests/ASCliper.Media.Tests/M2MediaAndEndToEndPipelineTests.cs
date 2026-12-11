using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ASCliper.Core.Ipc;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Planning;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using ASCliper.Dsp.Audio;
using ASCliper.Inference.Abstractions;
using ASCliper.Media;
using ASCliper.Worker;
using Xunit;

namespace ASCliper.Media.Tests;

public sealed class M2MediaAndEndToEndPipelineTests
{
    private static string? TryFindLocalFfmpeg()
    {
        string[] candidates =
        [
            Environment.GetEnvironmentVariable("ASCLIPER_TEST_FFMPEG_PATH") ?? string.Empty,
            Environment.GetEnvironmentVariable("ASCLIPER_FFMPEG_PATH") ?? string.Empty,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "../../../../../dist/ASCliper-universal-win-x64-native/runtimes/ffmpeg/ffmpeg.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "../../../../../dist/ASCliper-native-run/runtimes/ffmpeg/ffmpeg.exe"))
        ];

        var configured = candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (configured is not null) return configured;
        try { return new FfmpegCliMediaEngine().ResolveExecutablePath(); }
        catch (FileNotFoundException) { return null; }
    }

    private sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute(bool shared = false)
        {
            var exe = TryFindLocalFfmpeg();
            if (exe is null) Skip = "Requires FFmpeg on PATH or ASCLIPER_TEST_FFMPEG_PATH.";
            else if (shared && !FfmpegRuntimeLoader.TryInitialize(out var reason, Path.GetDirectoryName(exe)))
                Skip = reason;
        }
    }

    [Fact]
    public void ShortBandFilterSeparatesBassAndTrebleFromMidrange_EvenInOppositeChannels()
    {
        var dir = CreateTempDir();
        try
        {
            const int rate = 16000;
            var samples = new float[12 * rate * 2];
            for (var i = 0; i < samples.Length / 2; i++)
            {
                var frequency = i < rate * 4 ? 80 : i < rate * 8 ? 1000 : 5600;
                samples[2 * i] = (float)(.2 * Math.Sin(2 * Math.PI * frequency * i / rate));
                samples[2 * i + 1] = -samples[2 * i];
            }
            var path = Path.Combine(dir, "bands.wav");
            WavAudioIo.WritePcm16Wav(path, samples, rate, 2);
            var frames = WavAudioIo.ReadAnalysis(path, 320, includeMono: false, measureBands: true).Levels;
            var policy = new ExportCutPolicy(new(), frames.Select(f => f.MaxChannelRms).ToArray(), .02,
                frames.Select(f => f.ExtremeBand).ToArray());
            Assert.True(policy.ShouldDrop(new(0, 4)));
            Assert.False(policy.ShouldDrop(new(4, 8)));
            Assert.True(policy.ShouldDrop(new(8, 12)));
            Assert.False(policy.ShouldDrop(new(0, 12)));
            Assert.False(policy.ShouldDrop(new(3.5, 7.5)));
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact]
    public async Task AdaptiveJoinSoftensTheLouderSideWithoutMovingAudioSamples()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            const int rate = 16000;
            var path = Path.Combine(dir, "level-step.wav");
            var samples = new float[14 * rate];
            for (var i = 0; i < samples.Length; i++)
            {
                var level = i >= rate * 5 && i < rate * 9 ? .32 : .02;
                samples[i] = (float)(level * Math.Cos(2 * Math.PI * 1000 * i / rate));
            }
            WavAudioIo.WritePcm16Wav(path, samples, rate);
            var levels = WavAudioIo.ReadAnalysis(path, 320).Levels;
            var settings = new ClipSettings { EdgeFadeEnabled = false, AudioOutputCodec = AudioOutputCodec.PcmFloat32Wav };
            var engine = new FfmpegCliMediaEngine(ffmpeg);
            var media = engine.Inspect(path, OutputKind.AudioOnly) with
            {
                CutPolicy = new ExportCutPolicy(settings, levels.Select(f => f.MaxChannelRms).ToArray(), .02)
            };
            async Task<float[]> Render(bool fade)
            {
                var output = Path.Combine(dir, $"fade-{fade}.wav");
                await engine.ExportCandidateAsync(media, [new(0, 4), new(5, 9), new(10, 14)], output,
                    settings with { JoinFadeEnabled = fade }, default);
                return WavAudioIo.ReadMonoOrInterleaved(output).Samples;
            }
            var hard = await Render(false);
            var smooth = await Render(true);
            Assert.Equal(12 * rate, smooth.Length);
            Assert.Equal(hard.Length, smooth.Length);
            static double Rms(float[] pcm, int start) =>
                Math.Sqrt(pcm.Skip(start).Take(640).Average(x => (double)x * x));
            foreach (var pos in new[] { 4 * rate, 8 * rate - 640 })
            {
                var changeDb = 20 * Math.Log10(Rms(smooth, pos) / Rms(hard, pos));
                Console.WriteLine($"40ms loud-side RMS: {Rms(hard, pos):F5} -> {Rms(smooth, pos):F5} ({changeDb:F1} dB)");
                Assert.True(changeDb < -20);
            }
            foreach (var pos in new[] { 4 * rate - 640, 4 * rate + 4800, 8 * rate + 640 })
                Assert.Equal(hard[pos], smooth[pos], 5);
            Assert.True(Math.Abs(smooth[4 * rate] - smooth[4 * rate - 1]) < .001);
        }
        finally { CleanupTempDir(dir); }
    }

    [Fact]
    public void WavAudioIo_Pcm16RoundTrip_PreservesWaveform()
    {
        var tempDir = CreateTempDir();
        try
        {
            var wavPath = Path.Combine(tempDir, "tone.wav");
            var samples = new float[16000];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);

            WavAudioIo.WritePcm16Wav(wavPath, samples, sampleRate: 16000, channels: 1);
            var read = WavAudioIo.ReadMonoOrInterleaved(wavPath);

            Assert.Equal(16000, read.SampleRate);
            Assert.Equal(1, read.Channels);
            Assert.Equal(samples.Length, read.Samples.Length);
            Assert.InRange(Math.Abs(read.Samples[100] - samples[100]), 0f, 0.001f);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(6, true)]
    public void AnalysisReadsExtensibleAntiPhasePcmAcrossBlocks(int channels, bool rf64)
    {
        var dir = Directory.CreateTempSubdirectory("ascliper-riff-");
        try
        {
            const int frames = 16 * 320 + 1;
            var path = Path.Combine(dir.FullName, "channels.wav");
            var bytes = frames * channels * 2;
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(rf64 ? "RF64"u8 : "RIFF"u8);
                w.Write(rf64 ? uint.MaxValue : (uint)(60 + bytes));
                w.Write("WAVE"u8);
                if (rf64)
                {
                    w.Write("ds64"u8);
                    w.Write(28);
                    w.Write((long)(96 + bytes));
                    w.Write((long)bytes);
                    w.Write((long)frames);
                    w.Write(0);
                }
                w.Write("fmt "u8);
                w.Write(40);
                w.Write((ushort)0xfffe);
                w.Write((ushort)channels);
                w.Write(16000);
                w.Write(16000 * channels * 2);
                w.Write((ushort)(channels * 2));
                w.Write((ushort)16);
                w.Write((ushort)22);
                w.Write((ushort)16);
                w.Write(channels == 2 ? 3 : 63);
                w.Write(new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray());
                w.Write("data"u8);
                w.Write(rf64 ? uint.MaxValue : (uint)bytes);
                for (var i = 0; i < frames; i++)
                    for (var ch = 0; ch < channels; ch++)
                        w.Write((short)(ch == 0 ? 16384 : ch == 1 && i < frames - 1 ? -16384 : 0));
            }

            var (mono, levels) = WavAudioIo.ReadAnalysis(path, 320);
            Assert.Equal(frames, mono.Length);
            Assert.Equal(0, mono[0]);
            Assert.Equal(0.5f / channels, mono[^1]);
            Assert.Equal(16, levels.Length);
            Assert.All(levels, f => { Assert.Equal(0.5f, f.MaxChannelRms); Assert.Equal(0.5f, f.MaxPeak); });
            Assert.Equal(mono, WavAudioIo.ReadAnalysis(path, 320, includeLevels: false).Mono);
            Assert.Equal(levels, WavAudioIo.ReadAnalysis(path, 320, includeMono: false).Levels);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void WebmContainerFollowsActualExportRoute()
    {
        var media = new MediaInspection("sample.webm", true, 1, 0, 1, "opus", 48000, 2, "vp9", 320, 240, 5, ".webm");
        var service = new HybridMediaService();
        var copy = new ClipSettings { EdgeFadeEnabled = false, JoinFadeEnabled = false,
            VideoCutMode = VideoCutMode.Copy, AudioOutputCodec = AudioOutputCodec.Source };
        if (FfmpegRuntimeLoader.TryInitialize(out _))
        {
            Assert.Equal(".webm", service.ResolveOutputExtension(media, copy));
            Assert.Equal(".mkv", service.ResolveOutputExtension(media, copy with { EdgeFadeEnabled = true }));
        }
        else
            Assert.Contains("--precise", Assert.Throws<InvalidOperationException>(() => service.ResolveOutputExtension(media, copy)).Message);
        Assert.Equal(".mkv", service.ResolveOutputExtension(media, copy with { VideoCutMode = VideoCutMode.Precise }));
    }

    [Fact]
    public void NativeGopAligner_AlignsInwardAndRejectsOpenGopLeadingFrames()
    {
        var gops = new List<VideoGopEntry>
        {
            new(0.0, 2.0, 0, 50, MinPts: 0.0, MaxEnd: 2.0),
            new(2.0, 4.0, 50, 100, MinPts: 1.92, MaxEnd: 4.0), // Open-GOP 前导帧越界！必须拒绝
            new(4.0, 6.0, 100, 150, MinPts: 4.0, MaxEnd: 6.0),
            new(6.0, 8.0, 150, 200, MinPts: 6.0, MaxEnd: 8.0)
        };

        var aligned = FfmpegNativePacketEngine.AlignIntervalsToCompleteGops(
            [new TimeInterval(1.5, 7.5)],
            gops);

        // 仅 [4.0, 6.0] 完整位于 [1.5, 7.5] 内部且无 Open-GOP 前导帧
        Assert.Single(aligned);
        Assert.Equal(new TimeInterval(4.0, 6.0), aligned[0].Interval);
        Assert.Equal(100, aligned[0].FirstPacket);
        Assert.Equal(150, aligned[0].StopPacket);
    }

    [FfmpegFact]
    public async Task EndToEnd_TwoStageSceneAnalysisAndMultipleCustomExports_WithRealAudioAndVideo()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;

        var tempDir = CreateTempDir();
        var savedCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            var inputWav = Path.Combine(tempDir, "asmr_source.wav");
            var cacheRoot = Path.Combine(tempDir, "cache");
            var outRoot = Path.Combine(tempDir, "out");

            // 生成 18 秒 48kHz 立体声测试音频（0-6s 聊天 / 6-12s 棉签掏耳 / 12-18s 娇喘喘息）
            const int sr = 48000;
            var stereo = new float[sr * 18 * 2];
            for (var i = 0; i < sr * 18; i++)
            {
                var t = i / (double)sr;
                var val = t < 6.0
                    ? 0.20f * MathF.Sin(2f * MathF.PI * 300f * (float)t)
                    : t < 12.0
                        ? 0.15f * MathF.Sin(2f * MathF.PI * 2400f * (float)t)
                        : 0.12f * MathF.Sin(2f * MathF.PI * 800f * (float)t);
                stereo[i * 2] = t < 12 ? val : 0;
                stereo[i * 2 + 1] = t < 12 ? 0 : val;
            }

            WavAudioIo.WritePcm16Wav(inputWav, stereo, sr, channels: 2);

            var media = new HybridMediaService(ffmpeg);
            var stubFactory = new DeterministicSceneInferenceFactory();
            var coordinator = new ClipPipelineCoordinator(media, media, media, media, stubFactory);
            var sink = new RecordingSink();

            var settings = new ClipSettings
            {
                Strictness = RecognitionStrictness.Balanced,
                EnableContextAnticipation = true,
                ContextPreSeconds = 0.8,
                ContextPostSeconds = 0.8,
                ConfirmDetectedLanguage = false,
                ReviewEnabled = true,
                EdgeFadeEnabled = true,
                EdgeFadeSeconds = 0.3,
                JoinFadeEnabled = true,
                JoinFadeSeconds = 0.2,
                AudioOutputCodec = AudioOutputCodec.Flac,
                GenerateProgramMenu = true,
                CacheDirectory = cacheRoot,
                FfmpegPath = ffmpeg
            };

            // 1. 阶段 A：一次全片场景分析并落盘 scene-analysis.json
            var analysis = await coordinator.AnalyzeAsync(new SceneAnalysisRequest(inputWav, settings), sink, CancellationToken.None);
            Assert.Equal(3, analysis.Segments.Count);
            Assert.Equal(SceneCategory.Chatting, analysis.Segments[0].Category);
            Assert.Equal(SceneCategory.EarCleaning, analysis.Segments[1].Category);
            Assert.Equal(SceneCategory.BreathMoan, analysis.Segments[2].Category);
            Assert.True(analysis.Segments[1].StereoBalance <= -StereoEnergy.Dominant);
            Assert.True(analysis.Segments[2].StereoBalance >= StereoEnergy.Dominant);

            var cachedFile = Path.Combine(cacheRoot, analysis.MediaFingerprint, "scene-analysis.json");
            Assert.True(File.Exists(cachedFile));

            // 2. 阶段 B 第一次导出：多选「棉签掏耳 + 娇喘」，剔除「聊天杂谈」，输出 FLAC + 节目单 + 完整解码校验
            var sel1 = new SceneExportSelection(
                SelectedCategories: new HashSet<SceneCategory> { SceneCategory.EarCleaning, SceneCategory.BreathMoan },
                IncludeSegmentIds: new HashSet<string>(),
                ExcludeSegmentIds: new HashSet<string>());

            var report1 = await coordinator.ExportAsync(new SceneExportRequest(analysis, sel1, outRoot, settings), sink, CancellationToken.None);
            Assert.Equal(PipelinePhase.BuildExportPlan, sink.Progress.First(p => p.Title == "导出选中场景成片").Phase);
            Assert.DoesNotContain(sink.Progress, p => p.Phase == PipelinePhase.FinalizeAndValidateExport && p.Percent < 82);
            Assert.True(File.Exists(report1.OutputPath));
            Assert.EndsWith(".flac", report1.OutputPath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ReviewOutcome.Passed, report1.SpeechReviewStatus);
            Assert.Equal(2, report1.ProgramMenu.Count);
            Assert.True(File.Exists(Path.Combine(report1.OutputDirectory, "节目单.txt")));
            Assert.True(File.Exists(Path.Combine(report1.OutputDirectory, "节目单.csv")));
            Assert.True(File.Exists(Path.Combine(report1.OutputDirectory, "节目单.json")));
            Assert.True(File.Exists(Path.Combine(report1.OutputDirectory, "校验报告.json")));
            Assert.True(File.Exists(cachedFile), "导出清理中间缓存后应保留 scene-analysis.json 以支持零推理二次导出");

            // 3. 阶段 B 第二次导出：直接复用缓存，仅选「娇喘」导出 32-bit Float WAV（零重复分析）
            var reloaded = await TaskCacheManager.TryLoadSceneAnalysisAsync(Path.Combine(cacheRoot, analysis.MediaFingerprint));
            Assert.NotNull(reloaded);
            Assert.Equal(analysis.Segments[2].StereoBalance, reloaded.Segments[2].StereoBalance);
            var sel2 = new SceneExportSelection(
                SelectedCategories: new HashSet<SceneCategory> { SceneCategory.BreathMoan },
                IncludeSegmentIds: new HashSet<string>(),
                ExcludeSegmentIds: new HashSet<string>());
            var wavSettings = settings with { AudioOutputCodec = AudioOutputCodec.PcmFloat32Wav };
            var report2 = await coordinator.ExportAsync(new SceneExportRequest(reloaded!, sel2, outRoot, wavSettings), sink, CancellationToken.None);
            Assert.True(File.Exists(report2.OutputPath));
            Assert.EndsWith(".wav", report2.OutputPath, StringComparison.OrdinalIgnoreCase);
            Assert.Single(report2.ProgramMenu);
            Assert.Equal("喘息与轻声呻吟", report2.ProgramMenu[0].DisplayLabel);

            Assert.Equal(2, stubFactory.ReviewDurations.Count);
            Assert.InRange(stubFactory.ReviewDurations[0], report1.OutputDurationSeconds - 0.01, report1.OutputDurationSeconds + 0.01);
            Assert.InRange(stubFactory.ReviewDurations[1], report2.OutputDurationSeconds - 0.01, report2.OutputDurationSeconds + 0.01);
            Assert.True(stubFactory.ReviewDurations[0] > stubFactory.ReviewDurations[1]);
            Assert.False(Directory.Exists(Path.Combine(report2.OutputDirectory, "review-pass")));
            Assert.StartsWith("0.25,1.25,", File.ReadAllLines(Path.Combine(report2.OutputDirectory, "人声复核.csv"))[1]);
            Assert.Equal(6, File.ReadAllLines(Path.Combine(report2.OutputDirectory, "剪辑对照.csv"))[1].Split(',').Length);

            var rpcSelection = sel2 with
            {
                IncludeSegmentIds = new HashSet<string> { analysis.Segments[1].Id },
                ExcludeSegmentIds = new HashSet<string> { analysis.Segments[2].Id }
            };
            var rpcReport = await ExportThroughWorkerAsync(new WorkerExportPayload(analysis, WorkerExportSelection.From(rpcSelection),
                outRoot, settings with { ReviewEnabled = false, BoundaryMode = BoundaryRefinementMode.Exact }));
            var retained = Assert.Single(rpcReport.Mappings);
            var includedSegment = analysis.Segments[1];
            Assert.Equal((includedSegment.Start, includedSegment.End), (retained.SourceStart, retained.SourceEnd));
            Assert.True(File.Exists(rpcReport.OutputPath));
            Assert.Equal(includedSegment.Duration, rpcReport.OutputDurationSeconds, precision: 3);

            var oppositeEars = sel1 with { SelectedCategories = new HashSet<SceneCategory> { SceneCategory.Chatting, SceneCategory.BreathMoan } };
            var joined = await coordinator.ExportAsync(new(reloaded, oppositeEars, outRoot, wavSettings with
                { BoundaryMode = BoundaryRefinementMode.Exact, EdgeFadeEnabled = false, ReviewEnabled = false }), sink, default);
            Assert.Equal(2, joined.Mappings.Count);
            var rendered = WavAudioIo.ReadMonoOrInterleaved(joined.OutputPath);
            Assert.Equal(2, rendered.Channels);
            Assert.Equal((int)Math.Round(joined.OutputDurationSeconds * sr) * 2, rendered.Samples.Length);
            var cutSample = (int)Math.Round(joined.Mappings[0].OutputEnd * sr);
            double Energy(int ms, int channel)
            {
                var start = cutSample + ms * sr / 1000;
                return Enumerable.Range(start, sr / 100).Average(i => Math.Pow(rendered.Samples[i * 2 + channel], 2));
            }
            Assert.True(Energy(-40, 0) < .5 * Energy(-200, 0));
            Assert.True(Energy(30, 1) < .5 * Energy(200, 1));
            Assert.Equal(0, Energy(-40, 1));
            Assert.Equal(0, Energy(30, 0));

            File.SetLastWriteTimeUtc(inputWav, File.GetLastWriteTimeUtc(inputWav).AddMinutes(1));
            var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ExportAsync(
                new SceneExportRequest(analysis, sel1, outRoot, settings), sink, CancellationToken.None));
            Assert.Contains("源素材已变更", changed.Message);

            // 4. 顺带验证真实 H.264 MP4 视频精确切割与完整解码校验
            var sampleMp4 = Path.Combine(tempDir, "sample.mp4");
            await GenerateSyntheticMp4Async(ffmpeg, sampleMp4);
            var videoInfo = media.Inspect(sampleMp4, OutputKind.Video);
            Assert.True(videoInfo.HasVideo);
            Assert.Equal(320, videoInfo.Width);
            Assert.Equal(240, videoInfo.Height);

            var outMp4 = Path.Combine(tempDir, "clipped.mp4");
            var videoSettings = settings with { OutputKind = OutputKind.Video, VideoCutMode = VideoCutMode.Precise, AudioOutputCodec = AudioOutputCodec.Aac };
            var verifs = await media.ExportCandidateAsync(videoInfo, [new TimeInterval(1.0, 3.0), new TimeInterval(4.0, 5.5)], outMp4, videoSettings, CancellationToken.None);
            Assert.Equal(2, verifs.StreamVerifications.Count);
            Assert.All(verifs.StreamVerifications, v =>
            {
                Assert.False(v.IsPacketLevelVerified);
                Assert.Empty(v.PayloadSha256);
                Assert.Equal(0, v.PacketCount);
            });
            Assert.Contains(verifs.StreamVerifications, v => v.StreamType == "audio" && v.Codec == "aac");
            Assert.False(verifs.AudioPayloadUnchanged);
            Assert.False(verifs.VideoPayloadUnchanged);

            var audioCli = new FfmpegCliMediaEngine(ffmpeg);
            var audioCopy = await audioCli.ExportCandidateAsync(audioCli.Inspect(inputWav, OutputKind.AudioOnly),
                [new(1.25, 2.5)], Path.Combine(tempDir, "copy.mka"), settings with
                { EdgeFadeEnabled = false, JoinFadeEnabled = false, AudioOutputCodec = AudioOutputCodec.Source }, default);
            Assert.True(audioCopy.AudioPayloadUnchanged);
            Assert.False(Assert.Single(audioCopy.StreamVerifications).IsPacketLevelVerified);

            var decodeCheck = await media.ValidateFullDecodeAsync(outMp4, CancellationToken.None);
            Assert.True(decodeCheck.Passed, decodeCheck.Message);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = savedCulture;
            CleanupTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnalyzeConfirmsFineProbesBeforeReleasingEachModel(bool positive)
    {
        var dir = Directory.CreateTempSubdirectory("ascliper-probes-");
        try
        {
            var path = Path.Combine(dir.FullName, "fixture.wav");
            var samples = new float[28 * 16000];
            for (var i = 0; i < samples.Length; i++)
            {
                var hz = i >= 8 * 16000 && i < 11 * 16000 ? 250 : 3500;
                samples[i] = (float)(0.2 * Math.Sin(2 * Math.PI * hz * (i % 16000) / 16000));
            }
            WavAudioIo.WritePcm16Wav(path, samples, 16000);
            var media = new FixtureWavMedia();
            var unusedExport = new HybridMediaService();
            var factory = new FineProbeFactory(positive);
            var coordinator = new ClipPipelineCoordinator(media, media, unusedExport, unusedExport, factory);
            var analysis = await coordinator.AnalyzeAsync(new SceneAnalysisRequest(path,
                new ClipSettings { CacheDirectory = dir.FullName, Language = "zh" }), new RecordingSink(), default);

            Assert.Equal(["open AST", "AST", "AST", "close AST", "open CLAP", "CLAP", "close CLAP"], factory.Events);
            Assert.Contains(new TimeInterval(19, 22), factory.Windows);
            Assert.Contains(factory.Windows, w => w.Duration == 2 && w.End == 8);
            Assert.Contains(factory.Windows, w => w.Duration == 2 && w.Start == 11);
            Assert.Contains(new TimeInterval(8, 11), factory.Windows);
            SceneCategory At(double t) => analysis.Segments.Single(s => s.Start <= t && t < s.End).Category;
            Assert.Equal(positive, At(9.5) == SceneCategory.SilenceOrNoise);
            Assert.Equal(positive, At(22.5) == SceneCategory.Whispering);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ExportReportAndSidecarsUseOnlyCompleteGops()
    {
        var dir = Directory.CreateTempSubdirectory("ascliper-report-");
        try
        {
            var path = Path.Combine(dir.FullName, "source.wav");
            WavAudioIo.WritePcm16Wav(path, Enumerable.Repeat(0.3f, 16000 * 6).ToArray(), 16000);
            var analysis = new SceneAnalysisResult(TaskCacheManager.ComputeMediaFingerprint(path), path, 6, "zh",
                [new("a", 0.5, 3.25, SceneCategory.Tapping, SceneGroup.Asmr, 1),
                 new("b", 3.25, 5.5, SceneCategory.EarCleaning, SceneGroup.Asmr, 1)]);
            var media = new FixtureWavMedia();
            var export = new GopFixture();
            var pipeline = new ClipPipelineCoordinator(media, media, export, export, new DeterministicSceneInferenceFactory());
            var settings = new ClipSettings { CacheDirectory = dir.FullName, BoundaryMode = BoundaryRefinementMode.Exact,
                ReviewEnabled = false };
            var report = await pipeline.ExportAsync(new(analysis, analysis.CreateDefaultSelection(), dir.FullName, settings),
                new RecordingSink(), default);

            Assert.Equal(2, report.OutputDurationSeconds);
            var map = Assert.Single(report.Mappings);
            Assert.Equal((2d, 4d, 0d, 2d), (map.SourceStart, map.SourceEnd, map.OutputStart, map.OutputEnd));
            Assert.Equal([(0d, 1.25d), (1.25d, 2d)], report.ProgramMenu.Select(c => (c.StartSeconds, c.EndSeconds)));
            Assert.True(report.AudioPayloadUnchanged && report.VideoPayloadUnchanged);
            Assert.Equal("1,2.000,4.000,0.000,2.000,2.000", File.ReadAllLines(Path.Combine(report.OutputDirectory, "剪辑对照.csv"))[1]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task CachedExportChecksOnlyNearbyClipsAndKeepsSourceMappingAfterMusicVeto()
    {
        var dir = Directory.CreateTempSubdirectory("ascliper-nearby-");
        try
        {
            var path = Path.Combine(dir.FullName, "source.wav");
            var samples = new float[16000 * 14 * 2];
            for (var i = 0; i < samples.Length / 2; i++)
            {
                var amplitude = i < 2 * 16000 ? .09 : i < 6 * 16000 ? .24 : .44;
                samples[i * 2] = (float)(amplitude * Math.Cos(2 * Math.PI * 900 * i / 16000));
                samples[i * 2 + 1] = 0;
            }
            WavAudioIo.WritePcm16Wav(path, samples, 16000, 2);
            var analysis = new SceneAnalysisResult(TaskCacheManager.ComputeMediaFingerprint(path), path, 14, "zh",
                [new("a", 0, 2, SceneCategory.BackgroundMusic, SceneGroup.NonAsmr, 1),
                 new("b", 2, 6, SceneCategory.Kissing, SceneGroup.Asmr, .7f),
                 new("c", 6, 8, SceneCategory.BackgroundMusic, SceneGroup.NonAsmr, 1),
                 new("d", 8, 14, SceneCategory.PropFriction, SceneGroup.Asmr, .8f)]);
            var media = new FixtureWavMedia();
            var export = new GopFixture();
            var pipeline = new ClipPipelineCoordinator(media, media, export, export, new ShortMusicProbe());
            var settings = new ClipSettings { CacheDirectory = dir.FullName, ReviewEnabled = false };
            var report = await pipeline.ExportAsync(new(analysis, analysis.CreateDefaultSelection(), dir.FullName, settings),
                new RecordingSink(), default);
            Assert.Equal(8, Assert.Single(report.Mappings).SourceStart);
            Assert.Equal(nameof(SceneCategory.PropFriction), Assert.Single(report.ProgramMenu).CategoryKey);
            Assert.Equal(4, analysis.Segments.Count);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task SupplementResumesFromLastCompleteBatchAndNeverRestartsAllModels()
    {
        var root = Directory.CreateTempSubdirectory("ascliper-supplement-");
        try
        {
            var path = Path.Combine(root.FullName, "sample.wav");
            WavAudioIo.WritePcm16Wav(path, new float[38 * 16000], 16000);
            var fp = TaskCacheManager.ComputeMediaFingerprint(path);
            var dir = Path.Combine(root.FullName, fp);
            var segments = Enumerable.Range(0, 34).Select(i => new SceneSegment($"s{i}", i, i + 1,
                SceneCategory.MixedAsmr, SceneGroup.Asmr, .6f)).ToList();
            segments.Add(new("chat", 34, 36, SceneCategory.Chatting, SceneGroup.NonAsmr, .9f, "保持原文"));
            segments.Add(new("drink", 36, 38, SceneCategory.DrinkingBreak, SceneGroup.NonAsmr, .87f));
            var original = new SceneAnalysisResult(fp, path, 38, "zh", segments);
            var settings = new ClipSettings { CacheDirectory = root.FullName };
            var media = new FixtureWavMedia();
            var unused = new GopFixture();
            var matcher = new SupplementProbe();
            var coordinator = new ClipPipelineCoordinator(media, media, unused, unused, matcher);
            var request = new SceneAnalysisRequest(path, settings, SupplementOnly: true);
            var sink = new RecordingSink();
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.AnalyzeAsync(request, sink, default));
            await TaskCacheManager.SaveSceneAnalysisAtomicAsync(dir, original);
            var originalBytes = await File.ReadAllBytesAsync(Path.Combine(dir, "scene-analysis.json"));
            await Assert.ThrowsAsync<OperationCanceledException>(() => coordinator.AnalyzeAsync(request, sink, default));
            Assert.Equal(32, (await TaskCacheManager.ReadSceneCacheAsync(dir, fp))!.Value.Supplement.Processed);
            Assert.Equal(segments, (await TaskCacheManager.TryLoadSceneAnalysisAsync(dir))!.Segments);
            var result = await coordinator.AnalyzeAsync(request, sink, default);
            Assert.Equal([32, 2, 2], matcher.BatchSizes);
            Assert.Equal(segments.Select(s => (s.Id, s.Start, s.End)), result.Segments.Select(s => (s.Id, s.Start, s.End)));
            Assert.All(result.Segments.Take(34), s => Assert.Equal(SceneCategory.MouthSuction, s.Category));
            Assert.Equal(segments.Skip(34), result.Segments.Skip(34));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(Path.Combine(dir, "scene-analysis.json")));
            Assert.DoesNotContain(sink.Progress, p => p.Phase is PipelinePhase.SpeechRecognition or PipelinePhase.AcousticEventScanning);
            Assert.Equal(result.Segments, (await coordinator.AnalyzeAsync(request, sink, default)).Segments);
            Assert.Equal(3, matcher.BatchSizes.Count);
            Assert.Equal(result.Segments, (await TaskCacheManager.RestoreForMediaAsync(path, root.FullName))!.Segments);
            await TaskCacheManager.SaveSceneAnalysisAtomicAsync(dir, original with { DetectedLanguage = "en" });
            Assert.Equal(segments, (await TaskCacheManager.RestoreForMediaAsync(path, root.FullName))!.Segments);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
            Assert.Null(await TaskCacheManager.RestoreForMediaAsync(path, root.FullName));
        }
        finally { root.Delete(true); }
    }

    private sealed class SupplementProbe : IInferenceEngineFactory, ISemanticMatcher
    {
        public List<int> BatchSizes { get; } = [];
        public ISemanticMatcher CreateSemanticMatcher(ClipSettings settings) => this;
        public IAcousticClassifier CreateAcousticClassifier(ClipSettings settings) => throw new NotSupportedException();
        public ISpeechRecognizer CreateSpeechRecognizer(SpeechModelId modelId, ClipSettings settings) => throw new NotSupportedException();
        public IVadDetector CreateVadDetector(ClipSettings settings) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<IReadOnlyList<float[]>> ScorePromptsAsync(ReadOnlyMemory<float> pcm,
            IReadOnlyList<TimeInterval> windows, IReadOnlyList<string> prompts,
            IProgress<(int Done, int Total)>? progress, CancellationToken ct)
        {
            Assert.Equal(SceneSupplement.Added.SelectMany(c => SceneCatalog.Get(c).ClapPrompts), prompts);
            BatchSizes.Add(windows.Count);
            if (BatchSizes.Count == 2) throw new OperationCanceledException();
            return Task.FromResult<IReadOnlyList<float[]>>(windows.Select(w =>
            {
                var row = new float[prompts.Count];
                row[0] = .65f;
                return row;
            }).ToList());
        }
    }

    private sealed class ShortMusicProbe : DeterministicSceneInferenceFactory, IAcousticClassifier
    {
        public override IAcousticClassifier CreateAcousticClassifier(ClipSettings settings) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<IReadOnlyList<AcousticWindowRecord>> ClassifyWindowsAsync(ReadOnlyMemory<float> pcm,
            IReadOnlyList<TimeInterval> windows, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
        {
            Assert.Equal([new TimeInterval(0, 4), new TimeInterval(4, 10)], windows);
            Assert.Equal(160000, pcm.Length);
            Assert.Equal(.12f, pcm.Span[0], 3);
            Assert.Equal(.22f, pcm.Span[64000], 3);
            var row = new AcousticWindowRecord(0, 4, false, .1f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .01f, .42f, 0, 0);
            return Task.FromResult<IReadOnlyList<AcousticWindowRecord>>([row, row with { Start = 4, End = 10, Music = .01f }]);
        }
    }

    private sealed class GopFixture : IMediaExporter, IMediaDecodeValidator
    {
        public string ResolveOutputExtension(MediaInspection media, ClipSettings settings) => ".mkv";

        public Task<MediaExportResult> ExportCandidateAsync(MediaInspection media, IReadOnlyList<TimeInterval> intervals,
            string path, ClipSettings settings, CancellationToken ct, Action<string, double>? onProgress = null)
        {
            var gops = Enumerable.Range(0, 7).Select(i => new VideoGopEntry(i * 2, i * 2 + 2, i * 50,
                (i + 1) * 50, i * 2, i * 2 + 2)).ToArray();
            var actual = FfmpegNativePacketEngine.AlignIntervalsToCompleteGops(intervals, gops);
            File.WriteAllBytes(path, [1]);
            return Task.FromResult(new MediaExportResult(actual.Select(g => g.Interval).ToList(), [], true, true));
        }

        public Task<DecodeValidationResult> ValidateFullDecodeAsync(string path, CancellationToken ct, Action<double>? onMediaSeconds = null) =>
            Task.FromResult(new DecodeValidationResult(File.Exists(path), "", 1, ""));
    }

    private sealed class FixtureWavMedia : IMediaInspector, IAudioAnalysisExtractor
    {
        public MediaInspection Inspect(string inputPath, OutputKind kind) =>
            new(inputPath, false, 0, null, 1, "pcm_s16le", 16000, 1, null, null, null, 28, ".wav");
        public Task<string> ExtractAnalysisWavAsync(MediaInspection media, string cacheDir, CancellationToken ct) =>
            Task.FromResult(media.InputPath);
    }

    private sealed class FineProbeFactory(bool positive) : DeterministicSceneInferenceFactory, IAcousticClassifier, ISemanticMatcher
    {
        public List<string> Events { get; } = [];
        public HashSet<TimeInterval> Windows { get; } = [];
        private string? _stage;

        public override IAcousticClassifier CreateAcousticClassifier(ClipSettings settings)
        {
            Assert.Null(_stage);
            _stage = "AST";
            Events.Add("open AST");
            return this;
        }

        public override ISemanticMatcher CreateSemanticMatcher(ClipSettings settings)
        {
            Assert.Null(_stage);
            _stage = "CLAP";
            Events.Add("open CLAP");
            return this;
        }

        public Task<IReadOnlyList<AcousticWindowRecord>> ClassifyWindowsAsync(ReadOnlyMemory<float> pcm,
            IReadOnlyList<TimeInterval> windows, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
        {
            Events.Add("AST");
            var rows = new List<AcousticWindowRecord>();
            foreach (var w in windows)
            {
                Assert.True(Windows.Add(w));
                rows.Add(new(w.Start, w.End, false, 0, 0, 0, w.Start >= 18 ? 0.6f : 0, 0, 0,
                    0, 0, 0, 0, 0, 0, 0, 0, 0, w.Start >= 8 && w.End <= 11 ? 0 : 0.2f, 0, 0, 0));
            }
            return Task.FromResult<IReadOnlyList<AcousticWindowRecord>>(rows);
        }

        public Task<IReadOnlyList<float[]>> ScorePromptsAsync(ReadOnlyMemory<float> pcm, IReadOnlyList<TimeInterval> windows,
            IReadOnlyList<string> prompts, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
        {
            Events.Add("CLAP");
            Assert.Equal(Windows.Count, windows.Count);
            Assert.True(Windows.SetEquals(windows));
            var rows = windows.Select(w =>
            {
                var target = SceneCategory.EarCleaning;
                if (w.Start >= 18 && (positive || w.Duration > 3))
                    target = SceneCategory.Whispering;
                if ((w.Start >= 8 && w.End <= 11) || (!positive && w.Start == 11 && w.Duration == 2))
                    target = SceneCategory.SilenceOrNoise;
                var labels = SceneCatalog.Get(target).ClapPrompts;
                return prompts.Select(p => labels.Contains(p) ? 0.65f : 0.01f).ToArray();
            }).ToList();
            return Task.FromResult<IReadOnlyList<float[]>>(rows);
        }

        public ValueTask DisposeAsync()
        {
            Events.Add($"close {_stage}");
            _stage = null;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<JobExecutionReport> ExportThroughWorkerAsync(WorkerExportPayload payload)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(typeof(ClipPipelineCoordinator).Assembly.Location);
        using var worker = Process.Start(psi)!;
        var output = worker.StandardOutput.ReadToEndAsync();
        var request = new WorkerEnvelope("contract", WorkerRpcMethods.ExportSelection, JsonSerializer.Serialize(payload, options));
        await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, options));
        worker.StandardInput.Close();
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, worker.ExitCode);
        var lastLine = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1];
        var reply = JsonSerializer.Deserialize<WorkerEnvelope>(lastLine, options)!;
        Assert.True(reply.Method == "response", reply.PayloadJson);
        Assert.Equal(request.MessageId, reply.MessageId);
        return JsonSerializer.Deserialize<JobExecutionReport>(reply.PayloadJson, options)!;
    }

    [Fact]
    public async Task AnalyzeAsync_WithDefaultFactory_FailsFastBeforeExtractingAudioWhenModelsMissing()
    {
        var tempDir = CreateTempDir();
        try
        {
            var emptyModelsDir = Path.Combine(tempDir, "empty-models");
            Directory.CreateDirectory(emptyModelsDir);
            var dummyVideo = Path.Combine(tempDir, "big_stream.mp4");
            File.WriteAllBytes(dummyVideo, [1, 2, 3, 4]);

            var media = new ThrowingIfCalledMediaService();
            var coordinator = new ClipPipelineCoordinator(media, media, media, media, new DefaultInferenceEngineFactory());
            var settings = new ClipSettings { ModelsDirectory = emptyModelsDir, CacheDirectory = Path.Combine(tempDir, "cache") };

            var ex = await Assert.ThrowsAsync<FileNotFoundException>(() =>
                coordinator.AnalyzeAsync(new SceneAnalysisRequest(dummyVideo, settings), new RecordingSink(), CancellationToken.None));

            Assert.False(media.InspectCalled, "缺失模型时不应先执行耗时的媒体探测/音轨提取");
            Assert.False(media.ExtractCalled, "缺失模型时不应先执行耗时的音轨提取");
            Assert.Contains("尚未安装", ex.Message);
            Assert.DoesNotContain(emptyModelsDir, ex.Message);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    private sealed class ThrowingIfCalledMediaService : IMediaInspector, IAudioAnalysisExtractor, IMediaExporter, IMediaDecodeValidator
    {
        public bool InspectCalled { get; private set; }
        public bool ExtractCalled { get; private set; }

        public MediaInspection Inspect(string inputPath, OutputKind requestedOutputKind)
        {
            InspectCalled = true;
            throw new InvalidOperationException("不应在模型前置检查前调用媒体探测。");
        }

        public Task<string> ExtractAnalysisWavAsync(MediaInspection inspection, string cacheDirectory, CancellationToken cancellationToken)
        {
            ExtractCalled = true;
            throw new InvalidOperationException("不应在模型前置检查前调用音轨提取。");
        }

        public string ResolveOutputExtension(MediaInspection media, ClipSettings settings) => ".mp4";

        public Task<MediaExportResult> ExportCandidateAsync(
            MediaInspection inspection,
            IReadOnlyList<TimeInterval> keepIntervals,
            string destinationPath,
            ClipSettings settings,
            CancellationToken cancellationToken, Action<string, double>? onProgress = null) =>
            throw new NotSupportedException();

        public Task<DecodeValidationResult> ValidateFullDecodeAsync(string mediaPath, CancellationToken cancellationToken, Action<double>? onMediaSeconds = null) =>
            throw new NotSupportedException();
    }

    [FfmpegFact(shared: true)]
    public async Task NativeCopy_UsesAudioClockAndVerifiesDemuxedOutputPayload()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var media = new HybridMediaService(ffmpeg);
            var settings = new ClipSettings { EdgeFadeEnabled = false, JoinFadeEnabled = false };
            var source = Path.Combine(dir, "offset.mka");
            await RunFfmpegTestAsync(ffmpeg, ["-f", "lavfi", "-i", "aevalsrc='if(lt(t,4),0.25,-0.25)':s=48000:d=10",
                "-c:a", "pcm_s16le", "-output_ts_offset", "5", source]);
            var cut = Path.Combine(dir, "cut.mka");
            var copied = await media.ExportCandidateAsync(media.Inspect(source, OutputKind.Auto), [new(4, 7)], cut, settings, default);
            var actual = Assert.Single(copied.ActualKeepIntervals);
            var wav = await media.ExtractAnalysisWavAsync(media.Inspect(cut, OutputKind.Auto), dir, default);
            var pcm = WavAudioIo.ReadAnalysis(wav, 320).Mono;
            Assert.InRange(actual.Duration, 2.94, 3.001);
            Assert.InRange(Math.Abs(actual.Duration - pcm.Length / 16000d), 0, 0.002);
            Assert.InRange(pcm[pcm.Length / 2], -0.26f, -0.24f);
            Assert.True(copied.AudioPayloadUnchanged);
            Assert.True(Assert.Single(copied.StreamVerifications).IsPacketLevelVerified);

            var aac = Path.Combine(dir, "adts.aac");
            var m4a = Path.Combine(dir, "export.m4a");
            await RunFfmpegTestAsync(ffmpeg, ["-f", "lavfi", "-i", "sine=duration=3", "-c:a", "aac", "-f", "adts", aac]);
            var remuxed = await media.ExportCandidateAsync(media.Inspect(aac, OutputKind.Auto), [new(0, 2)], m4a, settings, default);
            var check = Assert.Single(remuxed.StreamVerifications);
            var hash = await RunFfmpegTestAsync(ffmpeg, ["-i", m4a, "-map", "0:a:0", "-c", "copy", "-f", "streamhash", "-hash", "sha256", "-"]);
            Assert.EndsWith(check.PayloadSha256, hash.Trim());
            Assert.False(check.IsPacketLevelVerified);
            Assert.False(remuxed.AudioPayloadUnchanged);
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact(shared: true)]
    public async Task VideoFastCut_WithAacAndFades_CopiesVideoAndProcessesAlignedAudio()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var source = Path.Combine(dir, "source.mp4");
            await RunFfmpegTestAsync(ffmpeg, ["-f", "lavfi", "-i", "testsrc2=size=128x96:rate=25:duration=6",
                "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=6", "-c:v", "libx264", "-g", "25",
                "-sc_threshold", "0", "-bf", "2", "-c:a", "aac", source]);
            var service = new HybridMediaService(ffmpeg);
            var output = Path.Combine(dir, "cut.mp4");
            var progress = new List<(string Title, double Fraction)>();
            var result = await service.ExportCandidateAsync(service.Inspect(source, OutputKind.Video),
                [new(.1, 2.5), new(3.1, 5.9)], output,
                new ClipSettings { VideoCutMode = VideoCutMode.Copy, AudioOutputCodec = AudioOutputCodec.Aac,
                    EdgeFadeEnabled = true, EdgeFadeSeconds = .2, JoinFadeEnabled = true, JoinFadeSeconds = .2 },
                default, (title, fraction) => progress.Add((title, fraction)));
            Assert.Equal([new TimeInterval(1, 2), new TimeInterval(4, 5)], result.ActualKeepIntervals);
            Assert.True(result.VideoPayloadUnchanged);
            Assert.False(result.AudioPayloadUnchanged);
            var video = Assert.Single(result.StreamVerifications, v => v.StreamType == "video");
            Assert.Equal(50, video.PacketCount);
            var hash = await RunFfmpegTestAsync(ffmpeg, ["-i", output, "-map", "0:v:0", "-c", "copy", "-f", "streamhash", "-hash", "sha256", "-"]);
            Assert.EndsWith(video.PayloadSha256, hash.Trim());
            var validation = await service.ValidateFullDecodeAsync(output, default);
            Assert.True(validation.Passed, validation.Message);
            var wav = await service.ExtractAnalysisWavAsync(service.Inspect(output, OutputKind.Auto), dir, default);
            var pcm = WavAudioIo.ReadAnalysis(wav, 320).Mono;
            var middle = pcm[8000..8320].Max(Math.Abs);
            Assert.True(middle > .05);
            Assert.True(pcm[..160].Max(Math.Abs) < middle * .2);
            Assert.True(pcm[15920..16080].Max(Math.Abs) < middle * .2);
            Assert.Contains(progress, p => p.Title.Contains("关键帧"));
            Assert.Contains(progress, p => p.Title.Contains("封装") && p.Fraction > .5);
            Assert.True(progress.Select(p => p.Fraction).SequenceEqual(progress.Select(p => p.Fraction).Order()));
            Assert.Empty(Directory.GetFiles(dir, ".ascliper-video-*"));

            // 第一段由 2.4 秒收紧至 1 秒，第二段仍然足够长。音画和包校验使用同一组切口。
            var policySettings = new ClipSettings { MinExportClipSeconds = 2, VideoCutMode = VideoCutMode.Copy };
            var inspected = service.Inspect(source, OutputKind.Video) with
            {
                CutPolicy = new ExportCutPolicy(policySettings, Enumerable.Repeat(.05f, 300).ToArray(), .02)
            };
            var filteredPath = Path.Combine(dir, "filtered.mp4");
            var filtered = await service.ExportCandidateAsync(inspected, [new(.1, 2.5), new(2.9, 5.9)],
                filteredPath, policySettings, default);
            Assert.Equal(new TimeInterval(3, 5), Assert.Single(filtered.ActualKeepIntervals));
            Assert.True(filtered.VideoPayloadUnchanged);
            Assert.True((await service.ValidateFullDecodeAsync(filteredPath, default)).Passed);
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact]
    public async Task PreciseExport_KeepsBothTracksOnOneClockAndDetectsDrift()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var engine = new FfmpegCliMediaEngine(ffmpeg);
            var source = Path.Combine(dir, "video.mp4");
            await GenerateSyntheticMp4Async(ffmpeg, source);
            var inspection = engine.Inspect(source, OutputKind.Auto);
            var settings = new ClipSettings { Device = ExecutionBackendPreference.Cpu, VideoCutMode = VideoCutMode.Precise };
            foreach (var offset in new[] { 0.0, 0.02 })
            {
                var cuts = Enumerable.Range(0, 40).Select(i => new TimeInterval(i * .12 + offset, i * .12 + offset + .06)).ToList();
                var dest = Path.Combine(dir, "joined.mp4");
                await engine.ExportCandidateAsync(inspection, cuts, dest, settings, default);
                var check = await engine.ValidateFullDecodeAsync(dest, default);
                Assert.True(check.Passed, check.Message);
                Assert.InRange(engine.Inspect(dest, OutputKind.Auto).DurationSeconds, 2.35, 2.46);
            }
            var bad = Path.Combine(dir, "drift.mp4");
            await RunFfmpegTestAsync(ffmpeg, ["-i", source, "-t", "4", "-i", source, "-map", "1:v:0", "-map", "0:a:0", "-c", "copy", bad]);
            Assert.False((await engine.ValidateFullDecodeAsync(bad, default)).Passed);
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact(shared: true)]
    public async Task ManyGopCutsCopyVideoAndKeepFilteredAudioInSync()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var source = Path.Combine(dir, "source.mp4");
            await RunFfmpegTestAsync(ffmpeg, ["-f", "lavfi", "-i", "testsrc2=size=96x64:rate=25:duration=8",
                "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=8", "-c:v", "libx264", "-g", "5",
                "-sc_threshold", "0", "-bf", "0", "-c:a", "aac", source]);
            var service = new HybridMediaService(ffmpeg);
            var dest = Path.Combine(dir, "joined.mp4");
            var cuts = Enumerable.Range(0, 20).Select(i => new TimeInterval(i * .4, i * .4 + .2)).ToArray();
            var result = await service.ExportCandidateAsync(service.Inspect(source, OutputKind.Video), cuts, dest,
                new ClipSettings { VideoCutMode = VideoCutMode.Copy, AudioOutputCodec = AudioOutputCodec.Aac }, default);
            Assert.Equal(20, result.ActualKeepIntervals.Count);
            Assert.True(result.VideoPayloadUnchanged);
            Assert.Equal(100, Assert.Single(result.StreamVerifications, s => s.StreamType == "video").PacketCount);
            var validation = await service.ValidateFullDecodeAsync(dest, default);
            Assert.True(validation.Passed, validation.Message);
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact]
    public async Task DelayedAudio_SelectsMatchingSourceSoundAndPicture()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var source = Path.Combine(dir, "offset.mkv");
            await RunFfmpegTestAsync(ffmpeg, [
                "-f", "lavfi", "-i", "color=red:size=96x64:rate=25:duration=8",
                "-itsoffset", "2", "-f", "lavfi", "-i",
                @"aevalsrc=if(lt(t\,2)\,0.3*sin(2*PI*440*t)\,0.3*sin(2*PI*880*t)):s=16000:d=6",
                "-vf", "drawbox=color=blue:t=fill:enable='gte(t,4)'", "-c:v", "libx264", "-c:a", "pcm_s16le", source]);
            var engine = new FfmpegCliMediaEngine(ffmpeg);
            var settings = new ClipSettings { Device = ExecutionBackendPreference.Cpu, VideoCutMode = VideoCutMode.Precise,
                AudioOutputCodec = AudioOutputCodec.PcmFloat32Wav, EdgeFadeEnabled = false, JoinFadeEnabled = false };
            foreach (var name in new[] { "precise.mkv", "audio.wav", "copy.mka" })
            {
                var video = name == "precise.mkv";
                var media = engine.Inspect(source, video ? OutputKind.Video : OutputKind.AudioOnly);
                var dest = Path.Combine(dir, name);
                await engine.ExportCandidateAsync(media, [new(2, 4)], dest,
                    name == "copy.mka" ? settings with { AudioOutputCodec = AudioOutputCodec.Source } : settings, default);
                var wave = await engine.ExtractAnalysisWavAsync(engine.Inspect(dest, OutputKind.AudioOnly),
                    Path.Combine(dir, name + "-analysis"), default);
                var pcm = WavAudioIo.ReadMonoOrInterleaved(wave).Samples;
                var positiveCrossings = Enumerable.Range(1, pcm.Length - 1).Count(i => pcm[i - 1] <= 0 && pcm[i] > 0);
                Assert.InRange(positiveCrossings * 16000d / pcm.Length, 878, 882);
                if (video)
                {
                    var pixel = Path.Combine(dir, "color.rgb");
                    await RunFfmpegTestAsync(ffmpeg, ["-i", dest, "-map", "0:v:0", "-frames:v", "1",
                        "-vf", "scale=1:1,format=rgb24", "-f", "rawvideo", pixel]);
                    var rgb = File.ReadAllBytes(pixel);
                    Assert.True(rgb[2] > 200 && rgb[0] < 50);
                }
            }
        }
        finally { CleanupTempDir(dir); }
    }

    [Fact]
    public void StereoJoinUsesBothEdgesAndPreservesSameSideAndQuietCuts()
    {
        var left = MultiChannelQuietMeter.MeasureInterleavedFrame([.5f, 0, -.5f, 0], 2);
        var right = MultiChannelQuietMeter.MeasureInterleavedFrame([0, .5f, 0, -.5f], 2);
        Assert.Equal(-1d, StereoEnergy.Balance([left.Stereo], .001));
        Assert.Equal(1d, StereoEnergy.Balance([right.Stereo], .001));
        Assert.Null(StereoEnergy.Balance([default(StereoEnergy)], .001));
        Assert.Equal(0d, StereoEnergy.Balance([left.Stereo, right.Stereo], .001));
        var levels = Enumerable.Repeat(left, 50).Concat(Enumerable.Repeat(right, 50)).ToArray();
        var cuts = new ExportCutPolicy(new(), levels.Select(f => f.MaxChannelRms).ToArray(), .02,
            stereo: levels.Select(f => f.Stereo).ToArray());
        Assert.Equal((.12, .12), cuts.Join(new(0, .8), new(1.2, 2), .3));
        Assert.Equal((.018, .018), cuts.Join(new(0, .4), new(.6, 1), .3));
        Assert.Equal((.03, .03), cuts.Join(new(1.2, 2), new(0, .8), .03));
    }

    [FfmpegFact]
    public async Task FullDecode_AcceptsCloselySpacedVideoFramesAndRejectsDamagedVideo()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var engine = new FfmpegCliMediaEngine(ffmpeg);
            var vfr = Path.Combine(dir, "closely-spaced.mp4");
            // At nominal 25 fps, frames 250 and 251 occur at 10.000 and 10.003 seconds.
            await RunFfmpegTestAsync(ffmpeg, [
                "-f", "lavfi", "-i", "color=size=96x64:rate=25:duration=12",
                "-f", "lavfi", "-i", "sine=sample_rate=48000:duration=12",
                "-vf", "settb=1/1000,setpts='PTS-if(eq(N,251),37,0)'",
                "-fps_mode:v", "passthrough", "-enc_time_base:v", "filter",
                "-c:v", "libx264", "-preset", "ultrafast", "-bf", "0", "-c:a", "aac", vfr]);
            var valid = await engine.ValidateFullDecodeAsync(vfr, default);
            Assert.True(valid.Passed, valid.Message);

            var damaged = Path.Combine(dir, "damaged.mp4");
            await RunFfmpegTestAsync(ffmpeg, ["-i", vfr, "-map", "0", "-c", "copy",
                "-bsf:v", "noise=amount='if(eq(n,75),1,0)'", damaged]);
            var invalid = await engine.ValidateFullDecodeAsync(damaged, default);
            Assert.False(invalid.Passed);
            Assert.Contains("h264", invalid.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact]
    public async Task ManyCutsMatchIndependentTrimsWithDelayedStereoAacAndFades()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            const int rate = 48000;
            var source = Path.Combine(dir, "offset.mkv");
            await RunFfmpegTestAsync(ffmpeg, ["-f", "lavfi", "-i", "color=size=48x48:duration=12",
                "-itsoffset", "0.75", "-f", "lavfi", "-i",
                @"aevalsrc=0.2*sin(2711*t)*lt(t\,5)|0.2*cos(3329*t)*gte(t\,5):s=48000:d=11",
                "-c:v", "libx264", "-c:a", "aac", source]);
            var engine = new FfmpegCliMediaEngine(ffmpeg);
            var media = engine.Inspect(source, OutputKind.AudioOnly);
            var settings = new ClipSettings { AudioOutputCodec = AudioOutputCodec.PcmFloat32Wav };
            var stereo = Enumerable.Range(0, 550).Select(i => i < 250 ? new StereoEnergy(.02f, 0) : new StereoEnergy(0, .02f)).ToArray();
            media = media with { CutPolicy = new ExportCutPolicy(settings, Enumerable.Repeat(.1f, 550).ToArray(), .02, stereo: stereo) };

            const int count = 34;
            var cuts = new List<TimeInterval>();
            var ends = new List<int> { 0 };
            var sample = 397;
            for (var i = 0; i < count; i++)
            {
                var length = 12000 + i;
                cuts.Add(new(sample / (double)rate, (sample + length) / (double)rate));
                ends.Add(ends[^1] + length);
                sample += length + (i % 3 == 0 ? 0 : 2743);
            }

            async Task<float[]> Render(IReadOnlyList<TimeInterval> intervals)
            {
                var path = Path.Combine(dir, "joined.wav");
                await engine.ExportCandidateAsync(media, intervals, path, settings, default);
                return WavAudioIo.ReadMonoOrInterleaved(path).Samples;
            }
            var actual = await Render(cuts);
            Assert.Equal(ends[^1] * 2, actual.Length);
            // Keep one neighbour on each edge so the reference uses the same adaptive fades.
            for (var i = 0; i < count; i += 8)
            {
                var stop = Math.Min(i + 8, count);
                var first = Math.Max(i - 1, 0);
                var last = Math.Min(stop + 1, count);
                var reference = await Render(cuts.GetRange(first, last - first));
                var length = (ends[stop] - ends[i]) * 2;
                Assert.True(actual.AsSpan(ends[i] * 2, length).SequenceEqual(
                    reference.AsSpan((ends[i] - ends[first]) * 2, length)));
            }
        }
        finally { CleanupTempDir(dir); }
    }

    [FfmpegFact]
    public async Task AudioExport_HandlesFilterGraphLargerThanWindowsCommandLine()
    {
        var ffmpeg = TryFindLocalFfmpeg()!;
        var dir = CreateTempDir();
        try
        {
            var engine = new FfmpegCliMediaEngine(ffmpeg);
            var source = Path.Combine(dir, "source.wav");
            await RunFfmpegTestAsync(ffmpeg, ["-f", "lavfi", "-i", "sine=sample_rate=16000:duration=16", source]);
            var cuts = Enumerable.Range(0, 650).Select(i => new TimeInterval(i * .02, i * .02 + .01)).ToList();
            var dest = Path.Combine(dir, "many.wav");
            await engine.ExportCandidateAsync(engine.Inspect(source, OutputKind.Auto), cuts, dest,
                new ClipSettings { AudioOutputCodec = AudioOutputCodec.PcmFloat32Wav }, default);
            Assert.Equal(104000, WavAudioIo.ReadAnalysis(dest, 320).Mono.Length);
        }
        finally { CleanupTempDir(dir); }
    }

    private static async Task<string> RunFfmpegTestAsync(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-hide_banner", "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        var output = proc.StandardOutput.ReadToEndAsync();
        var errors = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, errors);
        return await output;
    }

    private static async Task GenerateSyntheticMp4Async(string ffmpegExe, string outputPath)
    {
        await RunFfmpegTestAsync(ffmpegExe,
        [
            "-f", "lavfi", "-i", "testsrc=duration=6:size=320x240:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=660:duration=6:sample_rate=48000",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "128k",
            outputPath
        ]);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ascliper-m2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class RecordingSink : IJobEventSink
    {
        public List<string> Logs { get; } = [];
        public List<PipelineProgressEvent> Progress { get; } = [];
        public void OnLog(string message) => Logs.Add(message);
        public void OnProgress(PipelineProgressEvent progress) => Progress.Add(progress);
        public void OnAnalysisReady(SceneAnalysisResult analysis) { }
        public void OnMediaReady(JobExecutionReport report) { }
        public Task<LanguageConfirmationResponse> RequestLanguageConfirmationAsync(LanguageConfirmationRequest request, CancellationToken ct) =>
            Task.FromResult(new LanguageConfirmationResponse(true, request.DetectedLanguage));
    }

    /// <summary>
    /// 确定性端到端推理桩：0–6s 聊天杂谈 / 6–12s 棉签掏耳 / 12–18s 娇喘喘息。记录各次成片复核时长，第二次返回一条待复听话语。
    /// </summary>
    private class DeterministicSceneInferenceFactory : IInferenceEngineFactory
    {
        private int _asrCallCount;

        public IVadDetector CreateVadDetector(ClipSettings settings) => new StubVad();
        public ISpeechRecognizer CreateSpeechRecognizer(SpeechModelId modelId, ClipSettings settings) =>
            new StubAsr(Interlocked.Increment(ref _asrCallCount) == 1, ReviewDurations);
        public List<double> ReviewDurations { get; } = [];
        public virtual IAcousticClassifier CreateAcousticClassifier(ClipSettings settings) => new StubAst();
        public virtual ISemanticMatcher CreateSemanticMatcher(ClipSettings settings) => new StubClap();

        private sealed class StubVad : IVadDetector
        {
            public Task<IReadOnlyList<TimeInterval>> DetectSpeechAsync(ReadOnlyMemory<float> pcm16k, VadOptions options, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<TimeInterval>>([new TimeInterval(0, 6)]);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class StubAsr(bool isInitialScan, List<double> reviewDurations) : ISpeechRecognizer
        {
            public string BackendName => "stub-asr";
            public Task<LanguageDetectionResult> DetectLanguageAsync(ReadOnlyMemory<float> pcm16k, CancellationToken ct) =>
                Task.FromResult(new LanguageDetectionResult("zh", 0.99f, "（模拟）"));

            public Task<IReadOnlyList<SpeechSegment>> TranscribeClipsAsync(
                ReadOnlyMemory<float> pcm16k, IReadOnlyList<TimeInterval> clips, string? languageCode, double timelineOffsetSeconds,
                IProgress<(int Done, int Total)>? progress, CancellationToken ct)
            {
                if (!isInitialScan)
                {
                    reviewDurations.Add(pcm16k.Length / 16000d);
                    return Task.FromResult<IReadOnlyList<SpeechSegment>>(reviewDurations.Count == 1 ? [] :
                        [new SpeechSegment("耳机音量", 0.25, 1.25, BackendName, "zh",
                            [new("耳机音量", 0.25, 1.25, 0.95f)], AvgLogProb: -0.25)]);
                }
                var seg = new SpeechSegment(
                    "大家好欢迎来到今天的助眠直播", 0, 6, BackendName, "zh",
                    [new WordTimestamp("大家好欢迎来到今天的助眠直播", 0, 6, 0.92f)],
                    AvgLogProb: -0.25, CompressionRatio: 1.1);
                return Task.FromResult<IReadOnlyList<SpeechSegment>>([seg]);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class StubAst : IAcousticClassifier
        {
            public Task<IReadOnlyList<AcousticWindowRecord>> ClassifyWindowsAsync(
                ReadOnlyMemory<float> pcm16k, IReadOnlyList<TimeInterval> windows, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
            {
                var list = windows.Select(w =>
                {
                    var mid = (w.Start + w.End) / 2.0;
                    if (mid < 6.0)
                        return new AcousticWindowRecord(w.Start, w.End, false, 0.85f, 0.85f, 0.05f, 0, 0.80f, 0.80f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.01f, 0, 0, 0);
                    if (mid < 12.0)
                        return new AcousticWindowRecord(w.Start, w.End, false, 0.02f, 0.02f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.05f, 0.35f, 0, 0, 0);
                    return new AcousticWindowRecord(w.Start, w.End, false, 0.05f, 0.05f, 0.02f, 0.05f, 0.05f, 0.05f, 0, 0, 0, 0, 0, 0, 0.25f, 0, 0, 0.15f, 0, 0, 0, BreathMoan: 0.45f);
                }).ToList();
                return Task.FromResult<IReadOnlyList<AcousticWindowRecord>>(list);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class StubClap : ISemanticMatcher
        {
            public Task<IReadOnlyList<float[]>> ScorePromptsAsync(
                ReadOnlyMemory<float> pcm16k, IReadOnlyList<TimeInterval> windows, IReadOnlyList<string> prompts,
                IProgress<(int Done, int Total)>? progress, CancellationToken ct)
            {
                var promptGroups = SceneCatalog.All.Where(d => d.ClapPrompts.Count > 0).ToList();
                var rows = new List<float[]>(windows.Count);
                foreach (var w in windows)
                {
                    var mid = (w.Start + w.End) / 2.0;
                    var target = mid < 6.0 ? SceneCategory.Chatting : mid < 12.0 ? SceneCategory.EarCleaning : SceneCategory.BreathMoan;
                    var scores = new float[prompts.Count];
                    var cursor = 0;
                    foreach (var g in promptGroups)
                    {
                        var val = g.Category == target ? 0.55f : 0.08f;
                        for (var k = 0; k < g.ClapPrompts.Count && cursor + k < scores.Length; k++)
                            scores[cursor + k] = val;
                        cursor += g.ClapPrompts.Count;
                    }

                    rows.Add(scores);
                }

                return Task.FromResult<IReadOnlyList<float[]>>(rows);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
