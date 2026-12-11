using System.Numerics;
using ASCliper.Dsp.Fft;

namespace ASCliper.Dsp.Features;

/// <summary>
/// LAION CLAP (clap-htsat-unfused) 的纯 C# 音频特征提取器。
/// 输入 48kHz 单声道 PCM，repeatpad 至 480,000 样本 (10s)，输出 [1, 1, 1001, 64] Slaney Log-Mel 频谱。
/// </summary>
public sealed class ClapFeatureExtractor
{
    public const int TargetSampleRate = 48000;
    public const int MaxSamples = 480000;
    public const int FftSize = 1024;
    public const int HopLength = 480;
    public const int NumMelBins = 64;
    public const int TimeFrames = 1001; // 480000 / 480 + 1 (center-padded)
    private const double MinFreq = 50.0;
    private const double MaxFreq = 14000.0;

    private readonly double[] _hannWindow;
    private readonly double[,] _slaneyMelFilters;

    private readonly (int Start, int End)[] _activeBins;

    public ClapFeatureExtractor()
    {
        _hannWindow = BuildPeriodicHannWindow(FftSize);
        _slaneyMelFilters = BuildSlaneyMelFilterBank(TargetSampleRate, FftSize, NumMelBins, MinFreq, MaxFreq);
        _activeBins = MelFilterBank.FindActiveBins(_slaneyMelFilters);
    }

    /// <summary>
    /// 轻量线性插值 16kHz -> 48kHz (3x) 上采样（生产高保真路径优先走 libswresample，此处用于纯托管/单测场景）。
    /// </summary>
    public static float[] Upsample16kTo48kLinear(ReadOnlySpan<float> pcm16k)
    {
        if (pcm16k.IsEmpty) return [];
        var dst = new float[pcm16k.Length * 3];
        for (var i = 0; i < pcm16k.Length; i++)
        {
            var cur = pcm16k[i];
            var next = i + 1 < pcm16k.Length ? pcm16k[i + 1] : cur;
            var baseIdx = i * 3;
            dst[baseIdx] = cur;
            dst[baseIdx + 1] = cur + (next - cur) / 3f;
            dst[baseIdx + 2] = cur + (next - cur) * (2f / 3f);
        }

        return dst;
    }

    /// <summary>
    /// 提取展平后的 [1001 * 64] 浮点特征张量，用于输入 CLAP ONNX `audio_model.onnx`。
    /// </summary>
    public float[] ExtractFrom48k(ReadOnlySpan<float> pcm48k)
    {
        var output = new float[TimeFrames * NumMelBins];
        ExtractFrom48k(pcm48k, output);
        return output;
    }

    public void ExtractFrom48k(ReadOnlySpan<float> pcm48k, Span<float> output)
    {
        if (output.Length != TimeFrames * NumMelBins) throw new ArgumentException("CLAP 特征张量大小不符。", nameof(output));
        const float silentMel = -100f; // 10 * log10(1e-10)
        if (pcm48k.IsEmpty)
        {
            output.Fill(silentMel);
            return;
        }

        var length = Math.Min(pcm48k.Length, MaxSamples);
        var used = MaxSamples / length * length;
        ReadOnlySpan<float> padded = length == MaxSamples ? pcm48k[..length] : RepeatPad(pcm48k);
        var periodFrames = length < used && length % HopLength == 0 ? length / HopLength : 0;
        const int centerPad = FftSize / 2;
        var numBins = FftSize / 2 + 1;

        var frameBuf = new double[FftSize];
        var spectrum = new Complex[FftSize];
        var power = new double[numBins];

        for (var t = 0; t < TimeFrames; t++)
        {
            var center = t * HopLength;
            // 只有整个 FFT 窗口都处于零填充或同相位的重复区间时才能复用。边缘仍按原规则反射。
            if (center - centerPad >= used && center + centerPad <= MaxSamples)
            {
                output.Slice(t * NumMelBins, NumMelBins).Fill(silentMel);
                continue;
            }
            if (periodFrames > 0 && center - centerPad >= length && center + centerPad <= used)
            {
                output.Slice((t - periodFrames) * NumMelBins, NumMelBins).CopyTo(output[(t * NumMelBins)..]);
                continue;
            }
            for (var i = 0; i < FftSize; i++)
            {
                var idx = center - centerPad + i;
                // Reflect padding at boundaries
                if (idx < 0) idx = -idx;
                if (idx >= MaxSamples) idx = 2 * MaxSamples - 2 - idx;
                idx = Math.Clamp(idx, 0, MaxSamples - 1);
                frameBuf[i] = padded[idx] * _hannWindow[i];
            }

            Radix2Fft.RealForwardInPlace(frameBuf, spectrum);
            for (var k = 0; k < numBins; k++)
            {
                var re = spectrum[k].Real;
                var im = spectrum[k].Imaginary;
                power[k] = re * re + im * im;
            }

            var rowOffset = t * NumMelBins;
            for (var m = 0; m < NumMelBins; m++)
            {
                var melEnergy = 0d;
                var (start, end) = _activeBins[m];
                for (var k = start; k < end; k++)
                {
                    melEnergy += _slaneyMelFilters[m, k] * power[k];
                }

                output[rowOffset + m] = (float)(10.0 * Math.Log10(Math.Max(1e-10, melEnergy)));
            }
        }
    }

    private static float[] RepeatPad(ReadOnlySpan<float> source)
    {
        var result = new float[MaxSamples];
        for (var cursor = 0; cursor <= MaxSamples - source.Length; cursor += source.Length)
        {
            source.CopyTo(result.AsSpan(cursor));
        }

        return result;
    }

    private static double[] BuildPeriodicHannWindow(int size)
    {
        var w = new double[size];
        for (var i = 0; i < size; i++)
        {
            w[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / size);
        }

        return w;
    }

    private static double HzToSlaneyMel(double freq)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = minLogHz / fSp;
        var logStep = Math.Log(6.4) / 27.0;
        return freq >= minLogHz ? minLogMel + Math.Log(freq / minLogHz) / logStep : freq / fSp;
    }

    private static double SlaneyMelToHz(double mel)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = minLogHz / fSp;
        var logStep = Math.Log(6.4) / 27.0;
        return mel >= minLogMel ? minLogHz * Math.Exp(logStep * (mel - minLogMel)) : mel * fSp;
    }

    private static double[,] BuildSlaneyMelFilterBank(int sampleRate, int fftSize, int numMels, double lowFreq, double highFreq)
    {
        var numBins = fftSize / 2 + 1;
        var filters = new double[numMels, numBins];
        var melLow = HzToSlaneyMel(lowFreq);
        var melHigh = HzToSlaneyMel(highFreq);

        var melPoints = new double[numMels + 2];
        for (var i = 0; i < melPoints.Length; i++)
        {
            melPoints[i] = SlaneyMelToHz(melLow + (melHigh - melLow) * i / (numMels + 1));
        }

        var fftFreqs = new double[numBins];
        for (var k = 0; k < numBins; k++)
        {
            fftFreqs[k] = (double)k * sampleRate / fftSize;
        }

        for (var m = 0; m < numMels; m++)
        {
            var left = melPoints[m];
            var center = melPoints[m + 1];
            var right = melPoints[m + 2];
            var enorm = 2.0 / Math.Max(1e-12, right - left);

            for (var k = 0; k < numBins; k++)
            {
                var f = fftFreqs[k];
                var lower = (f - left) / Math.Max(1e-12, center - left);
                var upper = (right - f) / Math.Max(1e-12, right - center);
                filters[m, k] = Math.Max(0.0, Math.Min(lower, upper)) * enorm;
            }
        }

        return filters;
    }
}
