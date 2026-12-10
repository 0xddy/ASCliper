using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Inference.Onnx.Models;
using ASCliper.Inference.Onnx.Runtime;
using Xunit;

namespace ASCliper.Inference.Tests;

public sealed class ClapModelTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static readonly string Runtime = Path.Combine(Root, "dist", "ASCliper-universal-win-x64-native");
    private static readonly string Models = new[] { Path.Combine(Root, "dist", "ASCliper-native-run"), Runtime, Root }
        .Select(dir => Path.Combine(dir, "models", "clap"))
        .FirstOrDefault(dir => File.Exists(Path.Combine(dir, "onnx", "text_model.onnx"))) ?? Path.Combine(Root, "models", "clap");

    private sealed class InstalledClapFactAttribute : FactAttribute
    {
        public InstalledClapFactAttribute()
        {
            if (!File.Exists(Path.Combine(Models, "onnx", "text_model.onnx")) ||
                !File.Exists(Path.Combine(Runtime, "runtimes", "onnx-directml", "onnxruntime.dll")))
                Skip = "Requires the local CLAP model and Windows ONNX runtime.";
        }
    }

    [InstalledClapFact]
    public async Task InstalledTextTowerAcceptsItsDeclaredInputsForDifferentPromptLengths()
    {
        OnnxRuntimeBootstrapper.Initialize(ExecutionBackendPreference.Cpu, Runtime);
        await using var model = new OnnxClapSemanticMatcher(Models, ExecutionBackendPreference.Cpu);
        var pcm = new float[16000];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = 0.2f * MathF.Sin(i * 0.1f);
        var row = Assert.Single(await model.ScorePromptsAsync(pcm, [new TimeInterval(0, 1)],
            ["water", "a short series of tapping sounds"], null, default));
        Assert.Equal(2, row.Length);
        Assert.All(row, score => Assert.True(float.IsFinite(score)));
        var single = Assert.Single(await model.ScorePromptsAsync(pcm, [new TimeInterval(0, 1)], ["water"], null, default));
        Assert.InRange(Math.Abs(single[0] - row[0]), 0f, 0.0001f);
    }
}
