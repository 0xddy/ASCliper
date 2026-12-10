using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Dsp.Features;
using ASCliper.Inference.Abstractions;
using ASCliper.Inference.Onnx.Runtime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace ASCliper.Inference.Onnx.Models;

/// <summary>
/// Qwen3-ForcedAligner-0.6B 纯 C# ONNX 非自回归强制对齐器：
/// 提取 128-bin Whisper-style Log-Mel 特征，在多语种切分词后插入 timestamp_token_id (151705)，
/// 单次前向推理输出 5000 分类头并按 80ms 时间槽还原精确词级时间戳。
/// </summary>
public sealed class OnnxQwen3ForcedAligner : IForcedAligner
{
    public const int TimestampTokenId = Qwen3TokenIds.Timestamp;
    public const double TimestampSlotSeconds = 0.080; // 80 ms per class index (classify_num = 5000)

    private readonly string _modelDirectory;
    private readonly ExecutionBackendPreference _devicePreference;
    private readonly MultilingualWordSplitter _wordSplitter;
    private readonly WhisperMelFeatureExtractor _melExtractor = new();

    private InferenceSession? _session;
    private Tokenizer? _tokenizer;

    public OnnxQwen3ForcedAligner(
        string modelDirectory,
        ExecutionBackendPreference devicePreference,
        string? mecabDictDir = null)
    {
        _modelDirectory = modelDirectory;
        _devicePreference = devicePreference;
        _wordSplitter = new MultilingualWordSplitter(mecabDictDir);
    }

    private void EnsureLoaded()
    {
        if (_session is not null && _tokenizer is not null)
            return;

        var onnxPath = Path.Combine(_modelDirectory, "model.onnx");
        var vocabPath = Path.Combine(_modelDirectory, "vocab.json");
        var mergesPath = Path.Combine(_modelDirectory, "merges.txt");

        if (!File.Exists(onnxPath) || !File.Exists(vocabPath) || !File.Exists(mergesPath))
            throw new FileNotFoundException($"Qwen3-ForcedAligner-0.6B ONNX 模型文件不完整：{_modelDirectory}");

        using var opts = OnnxRuntimeBootstrapper.CreateSessionOptions(_devicePreference);
        _session = new InferenceSession(onnxPath, opts);
        _tokenizer = ModelTokenizers.CreateQwen(vocabPath, mergesPath);
    }

    /// <summary>
    /// 构造带音频占位与时间戳占位符的对齐输入 Token 序列，并返回每个词的起止槽位索引。
    /// </summary>
    public (long[] TokenIds, IReadOnlyList<(string Word, int StartSlotPos, int EndSlotPos)> Slots) BuildAlignmentPrompt(
        string transcript,
        string? languageCode,
        Func<string, IReadOnlyList<int>> encodeWord,
        int audioTokenCount = 0)
    {
        var words = _wordSplitter.SplitWords(transcript, languageCode);
        var ids = new List<long>(audioTokenCount + words.Count * 4 + 4);
        var slots = new List<(string Word, int StartSlotPos, int EndSlotPos)>(words.Count);

        if (audioTokenCount > 0)
        {
            ids.Add(Qwen3TokenIds.AudioStart);
            for (var i = 0; i < audioTokenCount; i++) ids.Add(Qwen3TokenIds.AudioPad);
            ids.Add(Qwen3TokenIds.AudioEnd);
        }

        foreach (var word in words)
        {
            var wordIds = encodeWord(word);
            foreach (var id in wordIds) ids.Add(id);

            var startPos = ids.Count;
            ids.Add(TimestampTokenId);
            var endPos = ids.Count;
            ids.Add(TimestampTokenId);
            slots.Add((word, startPos, endPos));
        }

        return (ids.ToArray(), slots);
    }

    /// <summary>
    /// 将分类头槽位索引按 80ms 精度解码为绝对时间轴词级时间戳。
    /// </summary>
    public static List<WordTimestamp> DecodeSlotIndices(
        IReadOnlyList<(string Word, int StartSlotIndex, int EndSlotIndex)> rawSlots,
        double clipStartOffsetSeconds,
        double clipDurationSeconds)
    {
        var list = new List<WordTimestamp>(rawSlots.Count);
        foreach (var (word, startIdx, endIdx) in rawSlots)
        {
            var relStart = Math.Clamp(startIdx * TimestampSlotSeconds, 0d, clipDurationSeconds);
            var relEnd = Math.Clamp(endIdx * TimestampSlotSeconds, relStart, clipDurationSeconds);
            if (relEnd > relStart)
            {
                list.Add(new WordTimestamp(word, clipStartOffsetSeconds + relStart, clipStartOffsetSeconds + relEnd, 1.0f));
            }
        }

        return list;
    }

    public static WordAlignment DecodeAlignment(
        IReadOnlyList<(string Word, int StartSlotIndex, int EndSlotIndex)> decodedSlots,
        int totalWords, double clipStartOffsetSeconds, double clipDurationSeconds) =>
        new(DecodeSlotIndices(decodedSlots, clipStartOffsetSeconds, clipDurationSeconds), totalWords);

    public static int AudioTokenCount(int frameCount) => frameCount / 100 * 13 + (frameCount % 100 + 7) / 8;

    public Task<WordAlignment> AlignAsync(
        ReadOnlyMemory<float> pcm16k,
        string transcript,
        string? languageCode,
        double clipStartOffsetSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLoaded();

        var (melData, frameCount) = _melExtractor.Extract(pcm16k.Span, padToMaxFrames: false);
        var (tokenIds, slots) = BuildAlignmentPrompt(
            transcript,
            languageCode,
            w => _tokenizer!.EncodeToIds(w),
            audioTokenCount: AudioTokenCount(frameCount));

        if (slots.Count == 0)
            return Task.FromResult(new WordAlignment([], 0));

        var inputs = new List<NamedOnnxValue>();
        var inputNames = _session!.InputNames;
        var inputMetadata = _session.InputMetadata;

        var idInputName = inputNames.FirstOrDefault(n => n.Contains("input_ids", StringComparison.OrdinalIgnoreCase)) ?? "input_ids";
        inputs.Add(NamedOnnxValue.CreateFromTensor(idInputName, new DenseTensor<long>(tokenIds, [1, tokenIds.Length])));

        var audioInputName = inputNames.FirstOrDefault(n =>
            !n.Contains("mask", StringComparison.OrdinalIgnoreCase)
            && (n.Contains("feature", StringComparison.OrdinalIgnoreCase)
                || n.Contains("mel", StringComparison.OrdinalIgnoreCase)
                || n.Contains("audio", StringComparison.OrdinalIgnoreCase)));

        if (!string.IsNullOrEmpty(audioInputName))
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor(
                audioInputName,
                new DenseTensor<float>(melData, [1, WhisperMelFeatureExtractor.NumMelBins, frameCount])));
        }

        var maskInputName = inputNames.FirstOrDefault(n =>
            n.Equals("attention_mask", StringComparison.OrdinalIgnoreCase)
            || (!n.Contains("feature", StringComparison.OrdinalIgnoreCase)
                && n.Contains("attention_mask", StringComparison.OrdinalIgnoreCase)));
        if (!string.IsNullOrEmpty(maskInputName))
        {
            inputs.Add(CreateOnesMaskInput(maskInputName, tokenIds.Length, inputMetadata));
        }

        var featureMaskInputName = inputNames.FirstOrDefault(n =>
            n.Contains("feature", StringComparison.OrdinalIgnoreCase)
            && n.Contains("mask", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(featureMaskInputName))
        {
            inputs.Add(CreateOnesMaskInput(featureMaskInputName, frameCount, inputMetadata));
        }

        using var outputs = _session.Run(inputs);
        var logits = outputs[0].AsTensor<float>(); // [1, seq_len, 5000]
        var seqLen = logits.Dimensions[1];
        var numClasses = logits.Dimensions[^1];

        var decodedSlots = new List<(string Word, int StartSlotIndex, int EndSlotIndex)>(slots.Count);
        foreach (var (word, startPos, endPos) in slots)
        {
            if (startPos >= seqLen || endPos >= seqLen) continue;
            decodedSlots.Add((word, ArgMaxClass(logits, startPos, numClasses), ArgMaxClass(logits, endPos, numClasses)));
        }

        var clipDuration = pcm16k.Length / (double)WhisperMelFeatureExtractor.SampleRate;
        return Task.FromResult(DecodeAlignment(decodedSlots, slots.Count, clipStartOffsetSeconds, clipDuration));
    }

    private static NamedOnnxValue CreateOnesMaskInput(
        string inputName,
        int length,
        IReadOnlyDictionary<string, NodeMetadata> metadata)
    {
        if (metadata.TryGetValue(inputName, out var meta) && meta.ElementType == typeof(int))
        {
            var mask32 = new int[length];
            Array.Fill(mask32, 1);
            return NamedOnnxValue.CreateFromTensor(inputName, new DenseTensor<int>(mask32, [1, length]));
        }

        var mask64 = new long[length];
        Array.Fill(mask64, 1L);
        return NamedOnnxValue.CreateFromTensor(inputName, new DenseTensor<long>(mask64, [1, length]));
    }

    private static int ArgMaxClass(Tensor<float> logits, int seqPosition, int numClasses)
    {
        var bestIdx = 0;
        var bestVal = float.NegativeInfinity;
        for (var c = 0; c < numClasses; c++)
        {
            var v = logits[0, seqPosition, c];
            if (v > bestVal)
            {
                bestVal = v;
                bestIdx = c;
            }
        }

        return bestIdx;
    }

    public ValueTask DisposeAsync()
    {
        _session?.Dispose();
        _session = null;
        _wordSplitter.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Qwen3-ASR-1.7B 纯 C# ONNX 语音识别器（含 28 层 GQA KV-Cache 自回归解码与 ForcedAligner 联合词级对齐）。
/// 管线：WhisperMelFeatureExtractor (128-bin) -> conv_frontend.onnx -> encoder.onnx -> decoder.onnx (KV-Cache 循环) -> OnnxQwen3ForcedAligner。
/// </summary>
public sealed class OnnxQwen3AsrRecognizer : ISpeechRecognizer
{
    public const int MaxNewTokens = 256;
    public const int NumDecoderLayers = 28;
    public const int NumKvHeads = 8;
    public const int HeadDim = 128;

    private static readonly IReadOnlyDictionary<string, string> LanguageNameToCode =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Chinese"] = "zh",
            ["Japanese"] = "ja",
            ["Korean"] = "ko",
            ["English"] = "en",
            ["Cantonese"] = "yue"
        };

    private readonly string _asrModelDirectory;
    private readonly ExecutionBackendPreference _devicePreference;
    private readonly IForcedAligner _forcedAligner;
    private readonly WhisperMelFeatureExtractor _melExtractor = new();

    private InferenceSession? _convFrontendSession;
    private InferenceSession? _encoderSession;
    private InferenceSession? _embedTokensSession;
    private InferenceSession? _decoderSession;
    private Tokenizer? _tokenizer;

    public OnnxQwen3AsrRecognizer(
        string asrModelDirectory,
        IForcedAligner forcedAligner,
        ExecutionBackendPreference devicePreference)
    {
        _asrModelDirectory = asrModelDirectory;
        _forcedAligner = forcedAligner;
        _devicePreference = devicePreference;
    }

    public string BackendName => "qwen3-asr";

    private void EnsureLoaded()
    {
        if (_encoderSession is not null && _decoderSession is not null && _tokenizer is not null)
            return;

        var unifiedEncPath = FindFirstExisting(_asrModelDirectory, "audio_encoder_fp16.onnx", "audio_encoder.onnx");
        var convPath = Path.Combine(_asrModelDirectory, "conv_frontend.onnx");
        var legacyEncPath = Path.Combine(_asrModelDirectory, "encoder.onnx");
        var decPath = FindFirstExisting(_asrModelDirectory, "decoder_model_merged_q4.onnx", "decoder.onnx");
        var embedPath = FindFirstExisting(_asrModelDirectory, "embed_tokens_q4.onnx", "embed_tokens.onnx");
        var vocabPath = Path.Combine(_asrModelDirectory, "vocab.json");
        var mergesPath = Path.Combine(_asrModelDirectory, "merges.txt");

        var hasUnifiedEncoder = unifiedEncPath is not null;
        var hasLegacyEncoder = File.Exists(convPath) && File.Exists(legacyEncPath);

        if ((!hasUnifiedEncoder && !hasLegacyEncoder) || decPath is null || !File.Exists(vocabPath) || !File.Exists(mergesPath))
            throw new FileNotFoundException($"Qwen3-ASR-1.7B ONNX 模型文件不完整：{_asrModelDirectory}");

        using var opts = OnnxRuntimeBootstrapper.CreateSessionOptions(_devicePreference);
        if (hasUnifiedEncoder)
        {
            _convFrontendSession = null;
            _encoderSession = new InferenceSession(unifiedEncPath!, opts);
        }
        else
        {
            _convFrontendSession = new InferenceSession(convPath, opts);
            _encoderSession = new InferenceSession(legacyEncPath, opts);
        }

        _decoderSession = new InferenceSession(decPath, opts);
        if (embedPath is not null)
        {
            _embedTokensSession = new InferenceSession(embedPath, opts);
        }

        _tokenizer = ModelTokenizers.CreateQwen(vocabPath, mergesPath);
    }

    private static string? FindFirstExisting(string directory, params string[] candidates)
    {
        foreach (var file in candidates)
        {
            var full = Path.Combine(directory, file);
            if (File.Exists(full))
                return full;
        }

        return null;
    }

    public async Task<LanguageDetectionResult> DetectLanguageAsync(
        ReadOnlyMemory<float> pcm16k,
        CancellationToken cancellationToken)
    {
        var sampleEnd = Math.Min(pcm16k.Length / (double)WhisperMelFeatureExtractor.SampleRate, 28.0);
        var rows = await TranscribeClipsAsync(
            pcm16k,
            [new TimeInterval(0, sampleEnd)],
            languageCode: null,
            timelineOffsetSeconds: 0,
            progress: null,
            cancellationToken);

        var detected = rows.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Text) && !string.IsNullOrWhiteSpace(r.Language))?.Language;
        var mappedCode = detected is not null && LanguageNameToCode.TryGetValue(detected, out var c) ? c : "auto";
        return new LanguageDetectionResult(mappedCode, mappedCode == "auto" ? 0f : 1f, "（Qwen3-ASR；未知时继续逐窗识别）");
    }

    public async Task<IReadOnlyList<SpeechSegment>> TranscribeClipsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> clips,
        string? languageCode,
        double timelineOffsetSeconds,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        if (clips.Count == 0) return [];
        EnsureLoaded();

        var results = new List<SpeechSegment>(clips.Count);
        for (var i = 0; i < clips.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = clips[i];
            var s0 = Math.Clamp((int)Math.Round(clip.Start * WhisperMelFeatureExtractor.SampleRate), 0, pcm16k.Length);
            var s1 = Math.Clamp((int)Math.Round(clip.End * WhisperMelFeatureExtractor.SampleRate), s0, pcm16k.Length);

            if (s1 - s0 < 1600)
            {
                progress?.Report((i + 1, clips.Count));
                continue;
            }

            var slice = pcm16k.Slice(s0, s1 - s0);
            var (text, detectedLang) = DecodeClipWithKvCache(slice, languageCode, cancellationToken);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var absStart = timelineOffsetSeconds + clip.Start;
                var absEnd = timelineOffsetSeconds + clip.End;
                var (words, totalWords) = await _forcedAligner.AlignAsync(slice, text, languageCode ?? detectedLang, absStart, cancellationToken);

                var segStart = words.Count > 0 ? words.Min(w => w.Start) : absStart;
                var segEnd = words.Count > 0 ? words.Max(w => w.End) : absEnd;
                var draft = new SpeechSegment(
                    Text: text,
                    Start: segStart,
                    End: segEnd,
                    Backend: BackendName,
                    Language: detectedLang,
                    Words: words,
                    AlignmentTotalWords: totalWords);

                var issue = SpeechQualityRules.CheckQwenAlignmentIssue(draft);
                results.Add(draft with
                {
                    ReviewOnly = !string.IsNullOrEmpty(issue),
                    AlignmentIssue = string.IsNullOrEmpty(issue) ? null : issue
                });
            }

            progress?.Report((i + 1, clips.Count));
        }

        return results;
    }

    /// <summary>
    /// 完整的纯 C# Qwen3-ASR 音频编码 + 28 层 GQA KV-Cache 贪心自回归解码循环。
    /// 兼容统一 decoder (input_ids + audio_features) 与分离嵌入 (embed_tokens + inputs_embeds) 两种 ONNX 导出图。
    /// </summary>
    private (string Text, string? DetectedLanguage) DecodeClipWithKvCache(
        ReadOnlyMemory<float> pcm16k,
        string? languageCode,
        CancellationToken cancellationToken)
    {
        // 1. 提取 128-bin Whisper-style Log-Mel 频谱
        var (melData, frameCount) = _melExtractor.Extract(pcm16k.Span, padToMaxFrames: false);
        var melTensor = new DenseTensor<float>(melData, [1, WhisperMelFeatureExtractor.NumMelBins, frameCount]);

        // 2. 运行一体化 audio_encoder（或双段 conv_frontend -> encoder）并规整为 [1, audioTokens, hiddenDim]
        DenseTensor<float> audioFeatures;
        if (_convFrontendSession is not null)
        {
            var convInputName = _convFrontendSession.InputNames[0];
            using var convOut = _convFrontendSession.Run([NamedOnnxValue.CreateFromTensor(convInputName, melTensor)]);
            var convTensor = convOut[0].AsTensor<float>().Clone();

            var encInputName = _encoderSession!.InputNames[0];
            using var encOut = _encoderSession.Run([NamedOnnxValue.CreateFromTensor(encInputName, convTensor)]);
            audioFeatures = NormalizeAudioFeatures3D(encOut[0].AsTensor<float>());
        }
        else
        {
            var encInputName = _encoderSession!.InputNames[0];
            using var encOut = _encoderSession.Run([NamedOnnxValue.CreateFromTensor(encInputName, melTensor)]);
            audioFeatures = NormalizeAudioFeatures3D(encOut[0].AsTensor<float>());
        }

        var audioTokenCount = audioFeatures.Dimensions[1];

        // 3. 构造官方 chat_template Prompt Token 序列
        var promptIds = Qwen3PromptBuilder.BuildAsrPromptTokenIds(
            audioTokenCount,
            languageCode,
            t => _tokenizer!.EncodeToIds(t));

        var decoderInputNames = _decoderSession!.InputNames;
        var pastInputNames = decoderInputNames
            .Where(n => n.StartsWith("past_key_values", StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith("past_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var useInputsEmbeds = decoderInputNames.Any(n => n.Equals("inputs_embeds", StringComparison.OrdinalIgnoreCase))
                              && _embedTokensSession is not null;

        // 初始化空 KV-Cache: [1, NumKvHeads, 0, HeadDim]
        var kvCache = new Dictionary<string, DenseTensor<float>>(StringComparer.Ordinal);
        foreach (var pastName in pastInputNames)
        {
            kvCache[pastName] = new DenseTensor<float>(Array.Empty<float>(), [1, NumKvHeads, 0, HeadDim]);
        }

        var generated = new List<int>(64);
        var totalSeqLen = 0;
        long[] currentIds = promptIds;

        for (var step = 0; step < MaxNewTokens; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stepInputs = new List<NamedOnnxValue>(pastInputNames.Count + 4);
            var stepLen = currentIds.Length;
            totalSeqLen += stepLen;

            if (useInputsEmbeds)
            {
                var embeds = BuildFusedEmbeddings(currentIds, step == 0 ? audioFeatures : null);
                stepInputs.Add(NamedOnnxValue.CreateFromTensor("inputs_embeds", embeds));
            }
            else
            {
                var idName = decoderInputNames.FirstOrDefault(n => n.Contains("input_ids", StringComparison.OrdinalIgnoreCase)) ?? "input_ids";
                stepInputs.Add(NamedOnnxValue.CreateFromTensor(idName, new DenseTensor<long>(currentIds, [1, stepLen])));

                var audioName = decoderInputNames.FirstOrDefault(n => n.Contains("audio", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(audioName))
                {
                    var feedAudio = step == 0
                        ? audioFeatures
                        : new DenseTensor<float>(Array.Empty<float>(), [1, 0, audioFeatures.Dimensions[^1]]);
                    stepInputs.Add(NamedOnnxValue.CreateFromTensor(audioName, feedAudio));
                }
            }

            if (decoderInputNames.Contains("attention_mask"))
            {
                var mask = new long[totalSeqLen];
                Array.Fill(mask, 1L);
                stepInputs.Add(NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, [1, totalSeqLen])));
            }

            if (decoderInputNames.Contains("position_ids"))
            {
                var pos = new long[stepLen];
                var startPos = totalSeqLen - stepLen;
                for (var p = 0; p < stepLen; p++) pos[p] = startPos + p;
                stepInputs.Add(NamedOnnxValue.CreateFromTensor("position_ids", new DenseTensor<long>(pos, [1, stepLen])));
            }

            if (decoderInputNames.Contains("num_logits_to_keep"))
            {
                var isScalar = _decoderSession.InputMetadata.TryGetValue("num_logits_to_keep", out var keepMeta)
                               && keepMeta.Dimensions.Length == 0;
                var keepTensor = isScalar
                    ? new DenseTensor<long>(new[] { 1L }, ReadOnlySpan<int>.Empty)
                    : new DenseTensor<long>(new[] { 1L }, [1]);
                stepInputs.Add(NamedOnnxValue.CreateFromTensor("num_logits_to_keep", keepTensor));
            }

            foreach (var pastName in pastInputNames)
            {
                stepInputs.Add(NamedOnnxValue.CreateFromTensor(pastName, kvCache[pastName]));
            }

            using var stepOut = _decoderSession.Run(stepInputs);
            var logits = stepOut[0].AsTensor<float>(); // [1, numLogits, vocabSize]
            var lastPos = logits.Dimensions[1] - 1;
            var vocabSize = logits.Dimensions[^1];
            var nextToken = ArgMaxVocab(logits, lastPos, vocabSize);

            if (Qwen3TokenIds.IsEos(nextToken))
            {
                break;
            }

            generated.Add(nextToken);

            // 更新 KV-Cache（优先按名称匹配 present.* -> past_key_values.*，并回退按序号对齐）
            var outByName = stepOut.ToDictionary(o => o.Name, o => o, StringComparer.OrdinalIgnoreCase);
            for (var k = 0; k < pastInputNames.Count; k++)
            {
                var pastName = pastInputNames[k];
                var presentName = pastName.StartsWith("past_key_values.", StringComparison.OrdinalIgnoreCase)
                    ? "present." + pastName["past_key_values.".Length..]
                    : (pastName.StartsWith("past_", StringComparison.OrdinalIgnoreCase)
                        ? "present_" + pastName["past_".Length..]
                        : pastName);

                if (outByName.TryGetValue(presentName, out var namedOut))
                {
                    kvCache[pastName] = CloneToDenseTensor(namedOut.AsTensor<float>());
                }
                else if (k + 1 < stepOut.Count)
                {
                    kvCache[pastName] = CloneToDenseTensor(stepOut[k + 1].AsTensor<float>());
                }
            }

            currentIds = [nextToken];
        }

        // 将生成 Token 序列解码为文本（保留 <asr_text> 标记用于语言解析）
        var rawText = DecodeGeneratedTokens(generated);
        var forcedLang = Qwen3PromptBuilder.NormalizeLanguageName(languageCode);
        var (lang, transcript) = Qwen3PromptBuilder.ParseAsrOutput(rawText, forcedLang);
        return (transcript, lang);
    }

    private DenseTensor<float> BuildFusedEmbeddings(long[] tokenIds, Tensor<float>? audioFeatures)
    {
        var embedInName = _embedTokensSession!.InputNames[0];
        using var embedOut = _embedTokensSession.Run([
            NamedOnnxValue.CreateFromTensor(embedInName, new DenseTensor<long>(tokenIds, [1, tokenIds.Length]))
        ]);

        var fused = CloneToDenseTensor(embedOut[0].AsTensor<float>()); // [1, seqLen, hidden]
        if (audioFeatures is null) return fused;

        var hidden = fused.Dimensions[^1];
        var audioLen = audioFeatures.Dimensions[1];
        var audioIdx = 0;

        for (var t = 0; t < tokenIds.Length && audioIdx < audioLen; t++)
        {
            if (tokenIds[t] != Qwen3TokenIds.AudioPad) continue;
            for (var h = 0; h < hidden; h++)
            {
                fused[0, t, h] = audioFeatures[0, audioIdx, h];
            }

            audioIdx++;
        }

        return fused;
    }

    private string DecodeGeneratedTokens(List<int> tokenIds)
    {
        if (tokenIds.Count == 0) return string.Empty;

        var parts = new List<string>();
        var chunk = new List<int>();

        void FlushChunk()
        {
            if (chunk.Count > 0)
            {
                var decoded = _tokenizer!.Decode(chunk);
                if (!string.IsNullOrEmpty(decoded)) parts.Add(decoded);
                chunk.Clear();
            }
        }

        foreach (var id in tokenIds)
        {
            if (id == Qwen3TokenIds.AsrText)
            {
                FlushChunk();
                parts.Add("<asr_text>");
            }
            else if (id < 151643)
            {
                chunk.Add(id);
            }
        }

        FlushChunk();
        return string.Concat(parts);
    }

    private static int ArgMaxVocab(Tensor<float> logits, int seqPosition, int vocabSize)
    {
        var bestId = Qwen3TokenIds.ImEnd;
        var bestVal = float.NegativeInfinity;
        for (var v = 0; v < vocabSize; v++)
        {
            var val = logits[0, seqPosition, v];
            if (val > bestVal)
            {
                bestVal = val;
                bestId = v;
            }
        }

        return bestId;
    }

    private static DenseTensor<float> NormalizeAudioFeatures3D(Tensor<float> source)
    {
        var dense = CloneToDenseTensor(source);
        if (dense.Dimensions.Length == 2)
        {
            return new DenseTensor<float>(dense.Buffer, [1, dense.Dimensions[0], dense.Dimensions[1]]);
        }

        return dense;
    }

    private static DenseTensor<float> CloneToDenseTensor(Tensor<float> source)
    {
        var dims = source.Dimensions.ToArray();
        var buf = new float[source.Length];
        if (source is DenseTensor<float> dense)
        {
            dense.Buffer.Span.CopyTo(buf);
        }
        else
        {
            var idx = 0;
            foreach (var v in source) buf[idx++] = v;
        }

        return new DenseTensor<float>(buf, dims);
    }

    public async ValueTask DisposeAsync()
    {
        _convFrontendSession?.Dispose();
        _encoderSession?.Dispose();
        _embedTokensSession?.Dispose();
        _decoderSession?.Dispose();
        _convFrontendSession = null;
        _encoderSession = null;
        _embedTokensSession = null;
        _decoderSession = null;
        await _forcedAligner.DisposeAsync();
    }
}
