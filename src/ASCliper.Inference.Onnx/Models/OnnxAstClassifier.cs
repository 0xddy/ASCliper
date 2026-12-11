using System.Text.Json;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Models;
using ASCliper.Dsp.Features;
using ASCliper.Inference.Abstractions;
using ASCliper.Inference.Onnx.Runtime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ASCliper.Inference.Onnx.Models;

/// <summary>
/// AST AudioSet 527 类声学事件分类器（直接复用 models/ast/onnx/model.onnx，支持 CUDA / DirectML / CPU）。
/// </summary>
public sealed class OnnxAstClassifier : IAcousticClassifier
{
    private const int BatchSize = 8;
    private static readonly float QuietRmsThreshold = MathF.Pow(10f, -62f / 20f);

    private static readonly HashSet<string> SpeechLabels = ["Speech", "Male speech, man speaking", "Female speech, woman speaking", "Child speech, kid speaking", "Conversation", "Narration, monologue", "Babbling", "Whispering"];
    private static readonly HashSet<string> ExpressiveLabels = ["Shout", "Bellow", "Whoop", "Yell", "Battle cry", "Children shouting", "Screaming", "Crying, sobbing"];
    private static readonly HashSet<string> BreathMoanLabels = ["Wail, moan", "Whimper", "Groan", "Pant", "Sigh", "Gasp"];
    private static readonly HashSet<string> SoftLaughLabels = ["Giggle", "Snicker", "Chuckle, chortle"];
    private static readonly HashSet<string> ImpactLabels = ["Slam", "Coin (dropping)", "Thump, thud", "Bang", "Smash, crash", "Breaking", "Clatter"];
    private static readonly HashSet<string> RespiratoryLabels = ["Breathing", "Gasp", "Sigh", "Pant", "Snort", "Wheeze", "Sneeze", "Cough", "Throat clearing"];
    private static readonly HashSet<string> AirflowLabels = ["Spray", "Steam", "Hiss", "Sizzle"];
    private static readonly HashSet<string> MouthLabels = ["Chewing, mastication", "Biting", "Crunch", "Squish", "Squelch"];
    private static readonly HashSet<string> HeartbeatLabels = ["Heart sounds, heartbeat"];
    private static readonly HashSet<string> TappingLabels = ["Tap", "Knock"];
    private static readonly HashSet<string> LiquidLabels = ["Water", "Liquid", "Pour", "Fill (with liquid)", "Gurgling"];
    private static readonly HashSet<string> ContainerLabels = ["Glass", "Chink, clink"];
    // 严格限定稳态机械风噪/空调/电嗡鸣类标签，不包含 Wind noise (microphone)/Hiss 以免误伤近麦吹耳与刷麦
    private static readonly HashSet<string> AmbientNoiseLabels = [
        "Mechanical fan", "Air conditioning", "Whir", "Hum", "Mains hum",
        "Environmental noise", "White noise", "Pink noise", "Static"
    ];
    private static readonly HashSet<string> TextureLabels = [
        .. MouthLabels, .. HeartbeatLabels, .. TappingLabels,
        "Crackle", "Crushing", "Stir", "Rub", "Scratch", "Scrape", "Rustle",
        "Crumpling, crinkling", "Whoosh, swoosh, swish", "Water", "Liquid", "Stirring"
    ];

    private readonly string _modelDirectory;
    private readonly ExecutionBackendPreference _devicePreference;
    private readonly AstFeatureExtractor _featureExtractor = new();
    private InferenceSession? _session;
    private Dictionary<int, string>? _id2Label;

    public OnnxAstClassifier(string modelDirectory, ExecutionBackendPreference devicePreference)
    {
        _modelDirectory = modelDirectory;
        _devicePreference = devicePreference;
    }

    private (InferenceSession Session, Dictionary<int, string> Labels) EnsureLoaded()
    {
        if (_session is not null && _id2Label is not null)
            return (_session, _id2Label);

        var onnxPath = Path.Combine(_modelDirectory, "onnx", "model.onnx");
        var cfgPath = Path.Combine(_modelDirectory, "config.json");
        if (!File.Exists(onnxPath) || !File.Exists(cfgPath))
            throw new FileNotFoundException($"AST 模型文件不完整：{_modelDirectory}");

        using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
        _id2Label = doc.RootElement.GetProperty("id2label").EnumerateObject()
            .ToDictionary(p => int.Parse(p.Name), p => p.Value.GetString() ?? string.Empty);

        using var opts = OnnxRuntimeBootstrapper.CreateSessionOptions(_devicePreference);
        _session = new InferenceSession(onnxPath, opts);
        return (_session, _id2Label);
    }

    public Task<IReadOnlyList<AcousticWindowRecord>> ClassifyWindowsAsync(
        ReadOnlyMemory<float> pcm16k,
        IReadOnlyList<TimeInterval> windows,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken cancellationToken)
    {
        var results = new AcousticWindowRecord[windows.Count];
        var span = pcm16k.Span;
        AstFeatureExtractor.WindowReader? reader = null;

        for (var offset = 0; offset < windows.Count; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchEnd = Math.Min(offset + BatchSize, windows.Count);
            var live = new List<(int Index, int Start, int Length)>(BatchSize);

            for (var i = offset; i < batchEnd; i++)
            {
                var w = windows[i];
                var s0 = Math.Clamp((int)Math.Round(w.Start * AstFeatureExtractor.SampleRate), 0, span.Length);
                var s1 = Math.Clamp((int)Math.Round(w.End * AstFeatureExtractor.SampleRate), s0, span.Length);
                var slice = span[s0..s1];

                if (slice.Length < AstFeatureExtractor.FrameLength || ComputeRms(slice) < QuietRmsThreshold)
                {
                    results[i] = CreateQuietRecord(w);
                    continue;
                }

                live.Add((i, s0, slice.Length));
            }

            if (live.Count > 0)
            {
                var (session, labels) = EnsureLoaded();
                reader ??= new(_featureExtractor, pcm16k);
                var batchCount = live.Count;
                const int frameElements = AstFeatureExtractor.MaxLengthFrames * AstFeatureExtractor.NumMelBins;
                var flat = new float[batchCount * frameElements];
                for (var b = 0; b < batchCount; b++)
                {
                    reader.Read(live[b].Start, live[b].Length).CopyTo(flat.AsSpan(b * frameElements, frameElements));
                }

                var inputTensor = new DenseTensor<float>(flat, [batchCount, AstFeatureExtractor.MaxLengthFrames, AstFeatureExtractor.NumMelBins]);
                using var outputs = session.Run([NamedOnnxValue.CreateFromTensor("input_values", inputTensor)]);
                var logits = outputs[0].AsTensor<float>();
                var numClasses = logits.Dimensions[1];

                for (var b = 0; b < batchCount; b++)
                {
                    var scores = new Dictionary<string, float>(numClasses);
                    for (var c = 0; c < numClasses; c++)
                    {
                        var prob = 1f / (1f + MathF.Exp(-logits[b, c]));
                        if (labels.TryGetValue(c, out var label))
                        {
                            scores[label] = prob;
                        }
                    }

                    var winIndex = live[b].Index;
                    results[winIndex] = SummarizeScores(windows[winIndex], scores);
                }
            }

            progress?.Report((batchEnd, windows.Count));
        }

        return Task.FromResult<IReadOnlyList<AcousticWindowRecord>>(results);
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        var sum = System.Numerics.Tensors.TensorPrimitives.SumOfSquares(samples);
        return MathF.Sqrt(MathF.Max(0f, sum / samples.Length));
    }

    private static AcousticWindowRecord CreateQuietRecord(TimeInterval w) =>
        new(w.Start, w.End, Quiet: true, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static AcousticWindowRecord SummarizeScores(TimeInterval w, Dictionary<string, float> s)
    {
        float Peak(IEnumerable<string> keys) => keys.Select(k => s.GetValueOrDefault(k)).DefaultIfEmpty(0f).Max();

        var voiced = Peak(SpeechLabels.Except(["Speech", "Babbling", "Whispering"]));
        var lexical = Peak(SpeechLabels.Except(["Speech", "Babbling"]));

        return new AcousticWindowRecord(
            Start: w.Start,
            End: w.End,
            Quiet: false,
            Speech: Peak(SpeechLabels),
            SpeechBase: s.GetValueOrDefault("Speech"),
            Expressive: Peak(ExpressiveLabels),
            Whisper: s.GetValueOrDefault("Whispering"),
            Voiced: voiced,
            Lexical: lexical,
            SoftLaugh: Peak(SoftLaughLabels),
            LoudLaugh: s.GetValueOrDefault("Belly laugh"),
            Laughter: s.GetValueOrDefault("Laughter"),
            Impact: Peak(ImpactLabels),
            Heartbeat: Peak(HeartbeatLabels),
            Tapping: Peak(TappingLabels),
            Breath: Peak(RespiratoryLabels),
            Airflow: Peak(AirflowLabels),
            Mouth: Peak(MouthLabels),
            Texture: Peak(TextureLabels),
            Music: s.GetValueOrDefault("Music"),
            Liquid: Peak(LiquidLabels),
            Container: Peak(ContainerLabels),
            Spray: s.GetValueOrDefault("Spray"),
            Hiss: s.GetValueOrDefault("Hiss"),
            Steam: s.GetValueOrDefault("Steam"),
            Sizzle: s.GetValueOrDefault("Sizzle"),
            Gargle: s.GetValueOrDefault("Gargling"),
            BreathMoan: Peak(BreathMoanLabels),
            AmbientNoise: Peak(AmbientNoiseLabels));
    }

    public ValueTask DisposeAsync()
    {
        _session?.Dispose();
        _session = null;
        return ValueTask.CompletedTask;
    }
}
