using System.Numerics.Tensors;

namespace ASCliper.Dsp.Features;

/// <summary>
/// Whisper / Qwen3-ASR-1.7B / Qwen3-ForcedAligner-0.6B 共用的纯 C# 128-bin Log-Mel 特征提取器。
/// 严格对齐 preprocessor_config.json：16kHz / n_fft=400 / hop_length=160 / 128 Slaney Mel Bins / Whisper log10 归一化。
/// 使用预计算 400 点实数 DFT 矩阵 + TensorPrimitives.Dot 硬件 SIMD 加速，精确匹配非 2 次幂 FFT 长度。
/// </summary>
public sealed class WhisperMelFeatureExtractor
{
    public const int SampleRate = 16000;
    public const int NFft = 400;
    public const int HopLength = 160;
    public const int NumMelBins = 128;
    public const int MaxFrames = 3000;
    public const int NumFreqBins = NFft / 2 + 1; // 201

    private readonly float[] _hannWindow;
    private readonly float[][] _cosBasis; // [201][400]
    private readonly float[][] _sinBasis; // [201][400]
    private readonly float[][] _melFilters; // [128][201]

    public WhisperMelFeatureExtractor()
    {
        _hannWindow = BuildPeriodicHannWindow(NFft);
        (_cosBasis, _sinBasis) = BuildDftBasis(NFft);
        _melFilters = BuildSlaneyMelFilterBank(SampleRate, NFft, NumMelBins, 0.0, SampleRate / 2.0);
    }

    /// <summary>
    /// 提取 [NumMelBins, frameCount] 展平特征张量（C-order: mel * frameCount + t），与 WhisperFeatureExtractor 一致。
    /// </summary>
    public (float[] Features, int FrameCount) Extract(ReadOnlySpan<float> pcm16k, bool padToMaxFrames = false)
    {
        if (pcm16k.IsEmpty)
        {
            var emptyFrames = padToMaxFrames ? MaxFrames : 1;
            return (new float[NumMelBins * emptyFrames], emptyFrames);
        }

        // WhisperFeatureExtractor 丢弃最后一个中心帧（stft[:, :-1]），帧数 = min(MaxFrames, samples / hop)
        var rawFrames = Math.Max(1, pcm16k.Length / HopLength);
        var frameCount = Math.Min(MaxFrames, rawFrames);
        var outFrames = padToMaxFrames ? MaxFrames : frameCount;
        var pad = NFft / 2;

        var logSpec = new float[NumMelBins * outFrames];
        var globalMax = float.NegativeInfinity;

        var frame = new float[NFft];
        var power = new float[NumFreqBins];

        for (var t = 0; t < frameCount; t++)
        {
            var center = t * HopLength;
            for (var i = 0; i < NFft; i++)
            {
                var idx = center - pad + i;
                // Reflect padding at signal edges
                if (idx < 0) idx = -idx;
                if (idx >= pcm16k.Length) idx = 2 * pcm16k.Length - 2 - idx;
                idx = Math.Clamp(idx, 0, pcm16k.Length - 1);
                frame[i] = pcm16k[idx] * _hannWindow[i];
            }

            for (var k = 0; k < NumFreqBins; k++)
            {
                var re = TensorPrimitives.Dot(frame, _cosBasis[k]);
                var im = TensorPrimitives.Dot(frame, _sinBasis[k]);
                power[k] = re * re + im * im;
            }

            for (var m = 0; m < NumMelBins; m++)
            {
                var melEnergy = TensorPrimitives.Dot(power, _melFilters[m]);
                var val = MathF.Log10(MathF.Max(1e-10f, melEnergy));
                logSpec[m * outFrames + t] = val;
                if (val > globalMax) globalMax = val;
            }
        }

        // Whisper 动态范围截断 (globalMax - 8.0) 与 (x + 4.0) / 4.0 归一化
        var floor = globalMax - 8.0f;
        var padVal = (floor + 4.0f) / 4.0f;
        for (var m = 0; m < NumMelBins; m++)
        {
            var row = m * outFrames;
            for (var t = 0; t < frameCount; t++)
            {
                var clamped = MathF.Max(logSpec[row + t], floor);
                logSpec[row + t] = (clamped + 4.0f) / 4.0f;
            }

            for (var t = frameCount; t < outFrames; t++)
            {
                logSpec[row + t] = padVal;
            }
        }

        return (logSpec, outFrames);
    }

    private static float[] BuildPeriodicHannWindow(int size)
    {
        var w = new float[size];
        for (var i = 0; i < size; i++)
        {
            w[i] = (float)(0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / size));
        }

        return w;
    }

    private static (float[][] Cos, float[][] Sin) BuildDftBasis(int nFft)
    {
        var bins = nFft / 2 + 1;
        var cos = new float[bins][];
        var sin = new float[bins][];
        var factor = -2.0 * Math.PI / nFft;

        for (var k = 0; k < bins; k++)
        {
            cos[k] = new float[nFft];
            sin[k] = new float[nFft];
            for (var n = 0; n < nFft; n++)
            {
                var angle = factor * k * n;
                cos[k][n] = (float)Math.Cos(angle);
                sin[k][n] = (float)Math.Sin(angle);
            }
        }

        return (cos, sin);
    }

    private static double HzToSlaneyMel(double freq)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = 15.0;
        var logStep = Math.Log(6.4) / 27.0;
        return freq >= minLogHz ? minLogMel + Math.Log(freq / minLogHz) / logStep : freq / fSp;
    }

    private static double SlaneyMelToHz(double mel)
    {
        const double fSp = 200.0 / 3.0;
        const double minLogHz = 1000.0;
        const double minLogMel = 15.0;
        var logStep = Math.Log(6.4) / 27.0;
        return mel >= minLogMel ? minLogHz * Math.Exp(logStep * (mel - minLogMel)) : mel * fSp;
    }

    private static float[][] BuildSlaneyMelFilterBank(int sampleRate, int nFft, int numMels, double lowFreq, double highFreq)
    {
        var numBins = nFft / 2 + 1;
        var filters = new float[numMels][];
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
            fftFreqs[k] = (double)k * sampleRate / nFft;
        }

        for (var m = 0; m < numMels; m++)
        {
            filters[m] = new float[numBins];
            var left = melPoints[m];
            var center = melPoints[m + 1];
            var right = melPoints[m + 2];
            var enorm = 2.0 / Math.Max(1e-12, right - left);

            for (var k = 0; k < numBins; k++)
            {
                var f = fftFreqs[k];
                var lower = (f - left) / Math.Max(1e-12, center - left);
                var upper = (right - f) / Math.Max(1e-12, right - center);
                filters[m][k] = (float)(Math.Max(0.0, Math.Min(lower, upper)) * enorm);
            }
        }

        return filters;
    }
}
