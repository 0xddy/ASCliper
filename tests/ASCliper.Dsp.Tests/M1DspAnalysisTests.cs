using ASCliper.Dsp.Analysis;
using ASCliper.Dsp.Audio;
using ASCliper.Dsp.Features;
using Xunit;

namespace ASCliper.Dsp.Tests;

public sealed class M1DspAnalysisTests
{
    [Fact]
    public void SpectralTransitionAnalyzer_DetectsAbruptMufflingAndIgnoresPureVolumeDrop()
    {
        const int sr = SpectralTransitionAnalyzer.SampleRate;
        var rng = new Random(123);

        // 1. 构造 16 秒音频：0-5s 高频丰富 (3.5kHz + 噪声) -> 5-9s 突然变闷 (250Hz 低频嗡声) -> 9-16s 恢复高频
        var muffledSignal = new float[sr * 16];
        for (var i = 0; i < muffledSignal.Length; i++)
        {
            var t = i / (double)sr;
            if (t >= 5.0 && t < 9.0)
            {
                muffledSignal[i] = (float)(0.04 * Math.Sin(2 * Math.PI * 250.0 * t));
            }
            else
            {
                muffledSignal[i] = (float)(0.05 * Math.Sin(2 * Math.PI * 3500.0 * t)
                                           + 0.03 * Math.Sin(2 * Math.PI * 4800.0 * t)
                                           + 0.02 * (rng.NextDouble() * 2.0 - 1.0));
            }
        }

        var trace = SpectralTransitionAnalyzer.ComputeTrace(muffledSignal);
        var found = SpectralTransitionAnalyzer.FindCandidates(trace);

        Assert.Single(found);
        Assert.InRange(found[0].Start, 4.75, 5.25);
        Assert.InRange(found[0].End, 8.75, 9.25);
        Assert.True(found[0].HighBandDropDb >= 7.0);

        // 2. 纯音量下降（频谱比例完全不变）绝不能被误判为音色突降
        var gainDropSignal = new float[sr * 16];
        for (var i = 0; i < gainDropSignal.Length; i++)
        {
            var t = i / (double)sr;
            var gain = (t >= 5.0 && t < 9.0) ? 0.2 : 1.0;
            gainDropSignal[i] = (float)(gain * (0.08 * Math.Sin(2 * Math.PI * 3500.0 * t) + 0.04 * Math.Sin(2 * Math.PI * 300.0 * t)));
        }

        var gainTrace = SpectralTransitionAnalyzer.ComputeTrace(gainDropSignal);
        Assert.Empty(SpectralTransitionAnalyzer.FindCandidates(gainTrace));
    }

    [Fact]
    public void MultiChannelQuietMeter_ProtectsAntiPhaseStereoAndFlagsOverLimitSilence()
    {
        const int sr = 48000;
        var meter = new MultiChannelQuietMeter(sr, channels: 2, silenceThresholdDb: -58.0);

        // 1 秒反相双耳信号（L = +sine, R = -sine）：若混音为单声道会完全抵消为 0，逐声道计量必须判为有声！
        var left = new float[sr];
        var right = new float[sr];
        for (var i = 0; i < sr; i++)
        {
            var s = 0.05f * MathF.Sin(2f * MathF.PI * 500f * i / sr);
            left[i] = s;
            right[i] = -s;
        }

        meter.AddPlanarBlock([left, right]);

        // 紧接着 2.2 秒静音（超过 1.5 秒上限）
        var quietBuf = new float[(int)(sr * 2.2)];
        meter.AddPlanarBlock([quietBuf, quietBuf]);

        // 再接 0.5 秒有声
        meter.AddPlanarBlock([left.AsMemory(0, sr / 2), right.AsMemory(0, sr / 2)]);

        var report = meter.Finish(maxPauseLimitSeconds: 1.5);
        Assert.False(report.WithinLimit);
        Assert.InRange(report.MaxDetectedSeconds, 2.15, 2.25);
        Assert.Single(report.OverLimitSpans);
    }

    [Theory]
    [InlineData(-0.01f)]
    [InlineData(0.01f)]
    public void PeakPolarityDoesNotChangeQuietDecision(float pulse)
    {
        var samples = new float[320];
        samples[30] = pulse;
        var level = Assert.Single(MultiChannelQuietMeter.ComputeMonoFrameLevels(samples));
        Assert.Equal(0.01f, level.MaxPeak);
        Assert.Empty(MultiChannelQuietMeter.DetectQuietIntervals([level], 0.02, -58));
        Assert.Equal(-40, AudioEnvelopeAndMetrics.MeasureChannelLevels(samples).PeakDbfs, precision: 4);
    }

    [Fact]
    public void AstOverlappingWindowsMatchIndependentExtraction()
    {
        var random = new Random(16000);
        var audio = Enumerable.Range(0, 400000).Select(_ => random.NextSingle() - .5f).ToArray();
        var extractor = new AstFeatureExtractor();
        var reader = new AstFeatureExtractor.WindowReader(extractor, audio);
        (int Start, int Length)[] windows = [(0, 96000), (32000, 96000), (64000, 96000),
            (64000, 8000), (64000, 96000), (64001, 96000), (160, 200000), (160160, 190000),
            (320160, 399), (320160, 400), (399999, 0)];
        foreach (var (start, length) in windows)
            Assert.True(reader.Read(start, length).SequenceEqual(extractor.Extract(audio.AsSpan(start, length))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(480)]
    [InlineData(144000)]
    [InlineData(144017)]
    [InlineData(288000)]
    [InlineData(479488)]
    [InlineData(480017)]
    public void ClapShortcutsMatchExplicitTenSecondInput(int length)
    {
        var extractor = new ClapFeatureExtractor();
        var random = new Random(48000);
        var audio = Enumerable.Range(0, length).Select(_ => random.NextSingle() - .5f).ToArray();
        var padded = new float[ClapFeatureExtractor.MaxSamples];
        if (length >= padded.Length) audio.AsSpan(0, padded.Length).CopyTo(padded);
        else if (length > 0)
            for (var offset = 0; offset + length <= padded.Length; offset += length) audio.CopyTo(padded, offset);
        Assert.Equal(extractor.ExtractFrom48k(padded), extractor.ExtractFrom48k(audio));
    }

    [Fact]
    public void WhisperMelFeatureExtractor_Produces128BinNormalizedSpectrogramForQwen3()
    {
        var extractor = new WhisperMelFeatureExtractor();
        var pcm = new float[16000]; // 1 秒 -> 100 帧 (hop=160)
        for (var i = 0; i < pcm.Length; i++)
        {
            pcm[i] = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * i / 16000f);
        }

        var (mel, frames) = extractor.Extract(pcm, padToMaxFrames: false);
        Assert.Equal(100, frames);
        Assert.Equal(WhisperMelFeatureExtractor.NumMelBins * 100, mel.Length);
        Assert.All(mel, v => Assert.True(float.IsFinite(v)));

        var (paddedMel, paddedFrames) = extractor.Extract(pcm, padToMaxFrames: true);
        Assert.Equal(WhisperMelFeatureExtractor.MaxFrames, paddedFrames);
        Assert.Equal(WhisperMelFeatureExtractor.NumMelBins * WhisperMelFeatureExtractor.MaxFrames, paddedMel.Length);
    }
}
