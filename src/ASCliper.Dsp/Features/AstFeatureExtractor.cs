using System.Numerics;
using ASCliper.Dsp.Fft;

namespace ASCliper.Dsp.Features;

/// <summary>
/// AST AudioSet 模型的纯 C# Mel-Spectrogram 特征提取器。
/// 对齐参考项目 acoustic_features.py：16kHz / 400 样本帧 / 160 步长 / 512 点 RFFT / 128 Mel Bins / 1024 帧。
/// </summary>
public sealed class AstFeatureExtractor
{
    public const int SampleRate = 16000;
    public const int FrameLength = 400;
    public const int HopLength = 160;
    public const int FftSize = 512;
    public const int NumMelBins = 128;
    public const int MaxLengthFrames = 1024;
    private const double PreEmphasis = 0.97;
    private const double LogFloor = 1.192092955078125e-7;
    private const float DatasetMean = -4.2677393f;
    private const float DatasetStd = 4.5689974f;

    private readonly double[] _window;
    private readonly double[,] _melFilters; // [NumMelBins, FftSize/2 + 1]

    private readonly (int Start, int End)[] _activeBins;

    public AstFeatureExtractor()
    {
        _window = BuildHanningWindow(FrameLength);
        _melFilters = BuildKaldiMelFilterBank(SampleRate, FftSize, NumMelBins, 20.0, SampleRate / 2.0);
        _activeBins = MelFilterBank.FindActiveBins(_melFilters);
    }

    /// <summary>
    /// 提取归一化后的 AST 输入张量，按行主序展平为 [MaxLengthFrames * NumMelBins] ([1024, 128])。
    /// </summary>
    public float[] Extract(ReadOnlySpan<float> pcm16k)
    {
        var output = new float[MaxLengthFrames * NumMelBins];
        ExtractFrames(pcm16k, output, 0, FrameCount(pcm16k.Length));
        return output;
    }

    private static int FrameCount(int length) => length < FrameLength ? 0
        : Math.Min(MaxLengthFrames, 1 + (length - FrameLength) / HopLength);

    /// <summary>从同一音轨读取重叠窗口。返回的特征在下一次读取前有效。</summary>
    public sealed class WindowReader(AstFeatureExtractor extractor, ReadOnlyMemory<float> audio)
    {
        private readonly float[] _features = new float[MaxLengthFrames * NumMelBins];
        private int _previousStart;
        private int _previousFrames;

        public ReadOnlySpan<float> Read(int start, int length)
        {
            var window = audio.Span.Slice(start, length);
            var frames = FrameCount(length);
            var advance = start - _previousStart;
            var reused = 0;
            if (advance >= 0 && advance % HopLength == 0)
            {
                var first = advance / HopLength;
                reused = Math.Clamp(_previousFrames - first, 0, frames);
                if (reused > 0)
                    _features.AsSpan(first * NumMelBins, reused * NumMelBins).CopyTo(_features);
            }
            extractor.ExtractFrames(window, _features, reused, frames);
            _previousStart = start;
            _previousFrames = frames;
            return _features;
        }
    }

    private void ExtractFrames(ReadOnlySpan<float> pcm16k, float[] output, int firstFrame, int totalFrames)
    {
        var numBins = FftSize / 2 + 1;
        var frameBuf = new double[FrameLength];
        var spectrum = new Complex[FftSize];
        var power = new double[numBins];

        for (var frameIdx = firstFrame; frameIdx < totalFrames; frameIdx++)
        {
            var offset = frameIdx * HopLength;
            var mean = 0d;
            for (var i = 0; i < FrameLength; i++)
            {
                var v = (double)pcm16k[offset + i];
                frameBuf[i] = v;
                mean += v;
            }

            mean /= FrameLength;
            for (var i = 0; i < FrameLength; i++)
            {
                frameBuf[i] -= mean;
            }

            // 反向施加 0.97 预加重，避免覆盖前驱样本
            for (var i = FrameLength - 1; i >= 1; i--)
            {
                frameBuf[i] -= PreEmphasis * frameBuf[i - 1];
            }

            frameBuf[0] *= 1.0 - PreEmphasis;

            for (var i = 0; i < FrameLength; i++)
            {
                frameBuf[i] *= _window[i];
            }

            Radix2Fft.RealForwardInPlace(frameBuf, spectrum);
            for (var k = 0; k < numBins; k++)
            {
                // 与原版 .astype(np.complex64) 舍入顺序保持一致
                var re = (double)(float)spectrum[k].Real;
                var im = (double)(float)spectrum[k].Imaginary;
                power[k] = re * re + im * im;
            }

            var rowOffset = frameIdx * NumMelBins;
            for (var m = 0; m < NumMelBins; m++)
            {
                var energy = 0d;
                var (start, end) = _activeBins[m];
                for (var k = start; k < end; k++)
                {
                    energy += _melFilters[m, k] * power[k];
                }

                var logVal = (float)Math.Log(Math.Max(LogFloor, energy));
                output[rowOffset + m] = (logVal - DatasetMean) / (DatasetStd * 2f);
            }
        }

        // 对补零帧同样应用 AST 归一化（(0 - mean) / (std * 2)）
        var zeroNorm = (0f - DatasetMean) / (DatasetStd * 2f);
        output.AsSpan(totalFrames * NumMelBins).Fill(zeroNorm);
    }

    private static double[] BuildHanningWindow(int size)
    {
        var w = new double[size];
        for (var i = 0; i < size; i++)
        {
            w[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (size - 1));
        }

        return w;
    }

    private static double HzToKaldiMel(double hz) => 1127.0 * Math.Log(1.0 + hz / 700.0);

    private static double[,] BuildKaldiMelFilterBank(int sampleRate, int fftSize, int numMels, double lowFreq, double highFreq)
    {
        var numBins = fftSize / 2 + 1;
        var filters = new double[numMels, numBins];
        var melLow = HzToKaldiMel(lowFreq);
        var melHigh = HzToKaldiMel(highFreq);
        var melDelta = (melHigh - melLow) / (numMels + 1);
        var fftBinWidth = (double)sampleRate / fftSize;

        for (var m = 0; m < numMels; m++)
        {
            var leftMel = melLow + m * melDelta;
            var centerMel = melLow + (m + 1) * melDelta;
            var rightMel = melLow + (m + 2) * melDelta;

            for (var k = 0; k < numBins; k++)
            {
                var freq = k * fftBinWidth;
                var mel = HzToKaldiMel(freq);
                var up = (mel - leftMel) / (centerMel - leftMel);
                var down = (rightMel - mel) / (rightMel - centerMel);
                filters[m, k] = Math.Max(0.0, Math.Min(up, down));
            }
        }

        return filters;
    }
}
