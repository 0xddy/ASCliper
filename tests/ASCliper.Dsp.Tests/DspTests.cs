using System.Numerics;
using ASCliper.Dsp.Audio;
using ASCliper.Dsp.Features;
using ASCliper.Dsp.Fft;
using Xunit;

namespace ASCliper.Dsp.Tests;

public sealed class DspTests
{
    [Fact]
    public void Radix2Fft_PureSineWave_PeaksAtExpectedBin()
    {
        const int n = 512;
        const int targetBin = 16;
        var input = new double[n];
        for (var i = 0; i < n; i++)
        {
            input[i] = Math.Sin(2.0 * Math.PI * targetBin * i / n);
        }

        var output = new Complex[n / 2 + 1];
        Radix2Fft.RealForward(input, n, output);

        var maxBin = 0;
        var maxMag = 0d;
        for (var k = 0; k < output.Length; k++)
        {
            var mag = output[k].Magnitude;
            if (mag > maxMag)
            {
                maxMag = mag;
                maxBin = k;
            }
        }

        Assert.Equal(targetBin, maxBin);
        Assert.InRange(maxMag, n * 0.49, n * 0.51);
    }

    [Fact]
    public void AstFeatureExtractor_ProducesExpectedTensorShapeAndFiniteValues()
    {
        var extractor = new AstFeatureExtractor();
        var pcm = new float[16000]; // 1 second 440Hz tone
        for (var i = 0; i < pcm.Length; i++)
        {
            pcm[i] = 0.2f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
        }

        var features = extractor.Extract(pcm);
        Assert.Equal(AstFeatureExtractor.MaxLengthFrames * AstFeatureExtractor.NumMelBins, features.Length);
        Assert.All(features, v => Assert.True(float.IsFinite(v)));
    }

    [Fact]
    public void ClapFeatureExtractor_Produces1001x64SlaneyLogMelTensor()
    {
        var extractor = new ClapFeatureExtractor();
        var pcm16k = new float[16000];
        for (var i = 0; i < pcm16k.Length; i++)
        {
            pcm16k[i] = 0.1f * MathF.Sin(2f * MathF.PI * 1000f * i / 16000f);
        }

        var pcm48k = ClapFeatureExtractor.Upsample16kTo48kLinear(pcm16k);
        Assert.Equal(48000, pcm48k.Length);

        var features = extractor.ExtractFrom48k(pcm48k);
        Assert.Equal(ClapFeatureExtractor.TimeFrames * ClapFeatureExtractor.NumMelBins, features.Length);
        Assert.All(features, v => Assert.True(float.IsFinite(v)));
    }

    [Fact]
    public void AudioEnvelopeAndMetrics_MeasuresSineAndZeroesFadeEdges()
    {
        const int sr = 48000;
        var sine = new float[sr];
        for (var i = 0; i < sr; i++)
        {
            sine[i] = MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        }

        var (rmsDb, peakDb) = AudioEnvelopeAndMetrics.MeasureChannelLevels(sine);
        Assert.InRange(rmsDb, -3.15, -2.90);
        Assert.InRange(peakDb, -0.05, 0.05);

        var ramps = AudioEnvelopeAndMetrics.BuildEdgeRamps([(0.0, 2.0)], sr, requestedEdgeSeconds: 0.5, totalDurationSeconds: 2.0);
        var buf = new float[sr * 2];
        Array.Fill(buf, 1.0f);
        AudioEnvelopeAndMetrics.ApplyRampsInPlace(buf, 0, ramps);

        Assert.Equal(0f, buf[0], precision: 5);
        Assert.Equal(1f, buf[sr], precision: 5);
        Assert.Equal(0f, buf[^1], precision: 5);
    }
}
