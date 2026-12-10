using System.Buffers.Binary;
using System.Text;
using ASCliper.Core.Domain;
using ASCliper.Dsp.Audio;

namespace ASCliper.Media;

public sealed record WavAudioData(
    int SampleRate,
    int Channels,
    float[] Samples);

/// <summary>
/// 纯托管零依赖 WAV (PCM16 / Float32) 读写器，供 16kHz 分析轨加载与无损测试音频生成使用。
/// </summary>
public static class WavAudioIo
{
    /// <summary>只读取复查需要的短窗，避免将长视频的完整分析轨再次载入内存。</summary>
    public static (float[] Pcm, List<TimeInterval> Windows) ReadMonoWindows16k(
        string path, IReadOnlyList<TimeInterval> ranges, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        var (rate, channels, bytes, length) = ReadHeader(reader);
        if (rate != 16000) throw new InvalidDataException("复查需要 16 kHz 分析轨。");
        var origin = file.Position;
        var frameBytes = channels * bytes;
        long At(double seconds) => Math.Clamp((long)Math.Round(seconds * rate), 0, length / frameBytes);
        var pcm = new float[checked((int)ranges.Sum(r => At(r.End) - At(r.Start)))];
        var windows = new List<TimeInterval>(ranges.Count);
        var buffer = new byte[4096 * frameBytes];
        var samples = new float[4096 * channels];
        var offset = 0;
        foreach (var r in ranges)
        {
            ct.ThrowIfCancellationRequested();
            var start = offset;
            var first = At(r.Start);
            file.Position = origin + first * frameBytes;
            var remaining = At(r.End) - first;
            while (remaining > 0)
            {
                var frames = (int)Math.Min(4096, remaining);
                ReadSamples(file, bytes, buffer, samples.AsSpan(0, frames * channels));
                for (var i = 0; i < frames; i++)
                {
                    float sum = 0;
                    for (var ch = 0; ch < channels; ch++) sum += samples[i * channels + ch];
                    pcm[offset++] = sum / channels;
                }
                remaining -= frames;
            }
            windows.Add(new(start / (double)rate, offset / (double)rate));
        }
        return (pcm, windows);
    }

    public static WavAudioData ReadMonoOrInterleaved(string wavPath)
    {
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(fs);

        var (rate, channels, bytesPerSample, length) = ReadHeader(reader);
        var samples = new float[checked((int)(length / bytesPerSample))];
        var buffer = new byte[16384 * bytesPerSample];
        for (var offset = 0; offset < samples.Length;)
        {
            var count = Math.Min(16384, samples.Length - offset);
            ReadSamples(fs, bytesPerSample, buffer, samples.AsSpan(offset, count));
            offset += count;
        }
        return new WavAudioData(rate, channels, samples);
    }

    public static (float[] Mono, FrameLevel[] Levels) ReadAnalysis(string wavPath, int frameSamples,
        bool includeMono = true, bool includeLevels = true, CancellationToken cancellationToken = default,
        bool measureBands = false)
    {
        using var fs = File.OpenRead(wavPath);
        using var reader = new BinaryReader(fs);
        var (rate, channels, bytesPerSample, length) = ReadHeader(reader);
        var sampleFrames = length / (channels * bytesPerSample);
        float[] mono = includeMono ? new float[checked((int)sampleFrames)] : [];
        FrameLevel[] levels = includeLevels ? new FrameLevel[checked((int)(sampleFrames / frameSamples))] : [];
        var blockFrames = frameSamples * 16;
        var interleaved = new float[blockFrames * channels];
        var buffer = new byte[interleaved.Length * bytesPerSample];

        for (long offset = 0; offset < sampleFrames; offset += blockFrames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = (int)Math.Min(blockFrames, sampleFrames - offset);
            ReadSamples(fs, bytesPerSample, buffer, interleaved.AsSpan(0, frames * channels));
            if (includeLevels)
            {
                for (var i = 0; i + frameSamples <= frames; i += frameSamples)
                    levels[(offset + i) / frameSamples] = MultiChannelQuietMeter.MeasureInterleavedFrame(
                        interleaved.AsSpan(i * channels, frameSamples * channels), channels, measureBands ? rate : 0);
            }
            if (includeMono)
            {
                for (var i = 0; i < frames; i++)
                {
                    float sum = 0;
                    for (var ch = 0; ch < channels; ch++) sum += interleaved[i * channels + ch];
                    mono[offset + i] = sum / channels;
                }
            }
        }
        return (mono, levels);
    }

    private static void ReadSamples(Stream input, int bytesPerSample, byte[] buffer, Span<float> samples)
    {
        input.ReadExactly(buffer.AsSpan(0, samples.Length * bytesPerSample));
        for (var i = 0; i < samples.Length; i++)
            samples[i] = bytesPerSample == 2
                ? BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i * 2)) / 32768f
                : BinaryPrimitives.ReadSingleLittleEndian(buffer.AsSpan(i * 4));
    }

    private static (int Rate, int Channels, int BytesPerSample, long Length) ReadHeader(BinaryReader reader)
    {
        var fs = reader.BaseStream;
        var riff = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (riff != "RIFF" && riff != "RF64")
            throw new InvalidDataException($"不支持的 WAV 头标识：{riff}");

        _ = reader.ReadUInt32(); // file size
        var wave = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (wave != "WAVE")
            throw new InvalidDataException($"无效的 WAVE 标识：{wave}");

        ushort audioFormat = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        long? rf64DataSize = null;

        while (fs.Position + 8 <= fs.Length)
        {
            var chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var chunkSize = reader.ReadUInt32();
            var nextPos = fs.Position + chunkSize + (chunkSize % 2);

            if (chunkId == "ds64" && riff == "RF64")
            {
                _ = reader.ReadInt64(); // RIFF size
                rf64DataSize = reader.ReadInt64();
            }
            else if (chunkId == "fmt ")
            {
                audioFormat = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                sampleRate = reader.ReadInt32();
                _ = reader.ReadInt32(); // byte rate
                _ = reader.ReadUInt16(); // block align
                bitsPerSample = reader.ReadUInt16();
                if (audioFormat == 0xfffe && chunkSize >= 40)
                {
                    fs.Seek(8, SeekOrigin.Current); // cbSize, valid bits and channel mask
                    var subFormat = new Guid(reader.ReadBytes(16));
                    if (subFormat == new Guid("00000001-0000-0010-8000-00aa00389b71")) audioFormat = 1;
                    if (subFormat == new Guid("00000003-0000-0010-8000-00aa00389b71")) audioFormat = 3;
                }
            }
            else if (chunkId == "data")
            {
                if (channels == 0 || sampleRate == 0) break;
                if (!((audioFormat == 1 && bitsPerSample == 16) || (audioFormat == 3 && bitsPerSample == 32)))
                    throw new NotSupportedException($"暂不支持的 WAV 编码格式：format={audioFormat}, bits={bitsPerSample}");
                var size = chunkSize == uint.MaxValue ? rf64DataSize ?? fs.Length - fs.Position : chunkSize;
                return (sampleRate, channels, bitsPerSample / 8, Math.Min(size, fs.Length - fs.Position));
            }
            if (nextPos > fs.Length) break;
            fs.Position = nextPos;
        }
        throw new InvalidDataException("WAV 文件缺少 fmt 或 data 块。");
    }

    public static void WritePcm16Wav(string wavPath, ReadOnlySpan<float> samples, int sampleRate, int channels = 1)
    {
        var dir = Path.GetDirectoryName(wavPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var dataBytes = samples.Length * 2;
        using var fs = new FileStream(wavPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(fs);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((ushort)1); // PCM
        writer.Write((ushort)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * 2);
        writer.Write((ushort)(channels * 2));
        writer.Write((ushort)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);

        var raw = new byte[dataBytes];
        for (var i = 0; i < samples.Length; i++)
        {
            var clamped = Math.Clamp(samples[i], -1f, 1f);
            var s16 = (short)Math.Clamp((int)MathF.Round(clamped * 32767f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(i * 2, 2), s16);
        }

        writer.Write(raw);
    }
}
