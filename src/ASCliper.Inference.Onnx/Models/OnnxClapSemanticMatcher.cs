using System.Numerics.Tensors;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Dsp.Features;
using ASCliper.Inference.Abstractions;
using ASCliper.Inference.Onnx.Runtime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace ASCliper.Inference.Onnx.Models;

/// <summary>
/// LAION CLAP 双塔 ONNX 声音语义匹配器：
/// Text Tower (text_model.onnx) 对静态提示词集仅编码一次并缓存；Audio Tower (audio_model.onnx) 批量推理后用 SIMD 点积计算余弦相似度。
/// </summary>
public sealed class OnnxClapSemanticMatcher : ISemanticMatcher
{
    private const int BatchSize = 8;
    private const int EmbeddingDim = 512;

    private readonly string _modelDirectory;
    private readonly ExecutionBackendPreference _devicePreference;
    private readonly ClapFeatureExtractor _featureExtractor = new();
    private readonly Dictionary<string, float[][]> _textEmbeddingCache = new(StringComparer.Ordinal);

    private InferenceSession? _audioSession;
    private InferenceSession? _textSession;
    private Tokenizer? _tokenizer;

    public OnnxClapSemanticMatcher(string modelDirectory, ExecutionBackendPreference devicePreference)
    {
        _modelDirectory = modelDirectory;
        _devicePreference = devicePreference;
    }

    private void EnsureLoaded()
    {
        if (_audioSession is not null && _textSession is not null && _tokenizer is not null)
            return;

        var audioPath = Path.Combine(_modelDirectory, "onnx", "audio_model.onnx");
        var textPath = Path.Combine(_modelDirectory, "onnx", "text_model.onnx");
        var vocabPath = Path.Combine(_modelDirectory, "vocab.json");
        var mergesPath = Path.Combine(_modelDirectory, "merges.txt");

        if (!File.Exists(audioPath) || !File.Exists(textPath) || !File.Exists(vocabPath) || !File.Exists(mergesPath))
            throw new FileNotFoundException($"CLAP ONNX 双塔模型文件不完整：{_modelDirectory}");

        using var audioOpts = OnnxRuntimeBootstrapper.CreateSessionOptions(_devicePreference);
        using var textOpts = OnnxRuntimeBootstrapper.CreateSessionOptions(_devicePreference, forceCpu: true, intraOpThreads: 4);

        _audioSession = new InferenceSession(audioPath, audioOpts);
        _textSession = new InferenceSession(textPath, textOpts);
        _tokenizer = ModelTokenizers.CreateClap(vocabPath, mergesPath);
    }

    public Task<IReadOnlyList<float[]>> ScorePromptsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> windows,
        IReadOnlyList<string> prompts,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        if (windows.Count == 0 || prompts.Count == 0)
            return Task.FromResult<IReadOnlyList<float[]>>([]);

        EnsureLoaded();
        var textEmbeds = GetOrComputeTextEmbeddings(prompts);
        var results = new float[windows.Count][];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount), CancellationToken = cancellationToken };

        for (var offset = 0; offset < windows.Count; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchEnd = Math.Min(offset + BatchSize, windows.Count);
            var batchCount = batchEnd - offset;
            const int specSize = ClapFeatureExtractor.TimeFrames * ClapFeatureExtractor.NumMelBins;
            var batchInput = new float[batchCount * specSize];

            // 每个窗口使用独立 FFT 缓冲区，按原序写入不同的张量切片。
            Parallel.For(0, batchCount, parallel, b =>
            {
                var span = pcm16k.Span;
                var w = windows[offset + b];
                var s0 = Math.Clamp((int)Math.Round(w.Start * 16000), 0, span.Length);
                var s1 = Math.Clamp((int)Math.Round(w.End * 16000), s0, span.Length);
                var audio48k = ClapFeatureExtractor.Upsample16kTo48kLinear(span[s0..s1]);
                var mel = _featureExtractor.ExtractFrom48k(audio48k);
                mel.CopyTo(batchInput.AsSpan(b * specSize, specSize));
            });

            var tensor = new DenseTensor<float>(batchInput, [batchCount, 1, ClapFeatureExtractor.TimeFrames, ClapFeatureExtractor.NumMelBins]);
            using var outputs = _audioSession!.Run([NamedOnnxValue.CreateFromTensor("input_features", tensor)]);
            var audioEmbeds = outputs[0].AsTensor<float>();
            var dim = audioEmbeds.Dimensions[1];

            var audioVec = new float[dim];
            for (var b = 0; b < batchCount; b++)
            {
                for (var d = 0; d < dim; d++) audioVec[d] = audioEmbeds[b, d];
                NormalizeL2InPlace(audioVec);

                var rowScores = new float[textEmbeds.Length];
                for (var p = 0; p < textEmbeds.Length; p++)
                {
                    rowScores[p] = TensorPrimitives.Dot(audioVec, textEmbeds[p]);
                }

                results[offset + b] = rowScores;
            }

            progress?.Report((batchEnd, windows.Count));
        }

        return Task.FromResult<IReadOnlyList<float[]>>(results);
    }

    private float[][] GetOrComputeTextEmbeddings(IReadOnlyList<string> prompts)
    {
        var cacheKey = string.Join('\u001f', prompts);
        if (_textEmbeddingCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var session = _textSession!;
        var useMask = session.InputMetadata.ContainsKey("attention_mask");
        var encoded = prompts.Select((p, index) =>
        {
            var ids = _tokenizer!.EncodeToIds(p);
            var seq = new long[ids.Count + 2];
            seq[0] = 0; // RoBERTa <s>
            for (var i = 0; i < ids.Count; i++) seq[i + 1] = ids[i];
            seq[^1] = 2; // RoBERTa </s>
            return (Index: index, Tokens: seq);
        });

        // A graph without a mask attends to padding. Group equal lengths so a
        // prompt's embedding is independent of the other prompts in the batch.
        var matrix = new float[prompts.Count][];
        foreach (var group in encoded.GroupBy(row => useMask ? 0 : row.Tokens.Length))
            EncodeTextBatch(session, group.ToArray(), useMask, matrix);

        _textEmbeddingCache[cacheKey] = matrix;
        return matrix;
    }

    private static void EncodeTextBatch(InferenceSession session, (int Index, long[] Tokens)[] rows,
        bool useMask, float[][] matrix)
    {
        var maxLen = rows.Max(row => row.Tokens.Length);
        var batch = rows.Length;
        var inputIds = new long[batch * maxLen];
        var attentionMask = useMask ? new long[inputIds.Length] : null;
        if (useMask) Array.Fill(inputIds, 1L); // RoBERTa <pad> = 1

        for (var b = 0; b < batch; b++)
        {
            var row = rows[b].Tokens;
            row.CopyTo(inputIds, b * maxLen);
            attentionMask?.AsSpan(b * maxLen, row.Length).Fill(1L);
        }

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, [batch, maxLen]))
        };
        if (attentionMask is not null)
            inputs.Add(NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, [batch, maxLen])));

        using var outputs = session.Run(inputs);

        var embedsTensor = outputs[0].AsTensor<float>();
        var dim = embedsTensor.Dimensions.Length >= 2 ? embedsTensor.Dimensions[1] : EmbeddingDim;

        for (var b = 0; b < batch; b++)
        {
            var vec = new float[dim];
            for (var d = 0; d < dim; d++) vec[d] = embedsTensor[b, d];
            NormalizeL2InPlace(vec);
            matrix[rows[b].Index] = vec;
        }
    }

    private static void NormalizeL2InPlace(Span<float> vector)
    {
        var norm = MathF.Sqrt(TensorPrimitives.SumOfSquares(vector));
        if (norm > 1e-12f)
        {
            TensorPrimitives.Divide(vector, norm, vector);
        }
    }

    public ValueTask DisposeAsync()
    {
        _audioSession?.Dispose();
        _textSession?.Dispose();
        _audioSession = null;
        _textSession = null;
        _textEmbeddingCache.Clear();
        return ValueTask.CompletedTask;
    }
}
