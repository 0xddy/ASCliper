namespace ASCliper.Inference.Onnx.Models;

/// <summary>
/// Qwen3-ASR-1.7B 与 Qwen3-ForcedAligner-0.6B 官方特殊 Token 常量与 Prompt 编解码器。
/// </summary>
public static class Qwen3TokenIds
{
    public const int EndOfText = 151643;
    public const int ImStart = 151644;
    public const int ImEnd = 151645;
    public const int AudioStart = 151669;
    public const int AudioEnd = 151670;
    public const int AudioPad = 151676;
    public const int AsrText = 151704;
    public const int Timestamp = 151705;

    public static bool IsEos(int tokenId) => tokenId is EndOfText or ImEnd;
}

public static class Qwen3PromptBuilder
{
    private static readonly IReadOnlyDictionary<string, string> CodeToLanguageName =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["zh"] = "Chinese",
            ["ja"] = "Japanese",
            ["ko"] = "Korean",
            ["en"] = "English",
            ["yue"] = "Cantonese"
        };

    public static string? NormalizeLanguageName(string? languageCodeOrName)
    {
        if (string.IsNullOrWhiteSpace(languageCodeOrName)
            || string.Equals(languageCodeOrName, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return CodeToLanguageName.TryGetValue(languageCodeOrName, out var name) ? name : languageCodeOrName;
    }

    /// <summary>
    /// 按 Qwen3-ASR 官方 chat_template 构造输入 Token 序列：
    /// &lt;|im_start|&gt;system\n&lt;|im_end|&gt;\n&lt;|im_start|&gt;user\n&lt;|audio_start|&gt;&lt;|audio_pad|&gt;×audioTokenCount&lt;|audio_end|&gt;&lt;|im_end|&gt;\n&lt;|im_start|&gt;assistant\n[language X&lt;asr_text&gt;]
    /// </summary>
    public static long[] BuildAsrPromptTokenIds(
        int audioTokenCount,
        string? languageCodeOrName,
        Func<string, IReadOnlyList<int>> encodeText)
    {
        var ids = new List<long>(audioTokenCount + 32);

        void AppendText(string text)
        {
            foreach (var id in encodeText(text)) ids.Add(id);
        }

        // <|im_start|>system\n<|im_end|>\n
        ids.Add(Qwen3TokenIds.ImStart);
        AppendText("system\n");
        ids.Add(Qwen3TokenIds.ImEnd);
        AppendText("\n");

        // <|im_start|>user\n<|audio_start|><|audio_pad|>...<|audio_end|><|im_end|>\n
        ids.Add(Qwen3TokenIds.ImStart);
        AppendText("user\n");
        ids.Add(Qwen3TokenIds.AudioStart);
        for (var i = 0; i < audioTokenCount; i++) ids.Add(Qwen3TokenIds.AudioPad);
        ids.Add(Qwen3TokenIds.AudioEnd);
        ids.Add(Qwen3TokenIds.ImEnd);
        AppendText("\n");

        // <|im_start|>assistant\n
        ids.Add(Qwen3TokenIds.ImStart);
        AppendText("assistant\n");

        // 若手动指定语言，预填充 `language <Name><asr_text>` 引导解码直接输出转写
        var langName = NormalizeLanguageName(languageCodeOrName);
        if (!string.IsNullOrEmpty(langName))
        {
            AppendText($"language {langName}");
            ids.Add(Qwen3TokenIds.AsrText);
        }

        return ids.ToArray();
    }

    /// <summary>
    /// 解析 Qwen3-ASR 生成的原始文本（支持 `language Chinese&lt;asr_text&gt;文本` 或纯文本）。
    /// </summary>
    public static (string? Language, string Transcript) ParseAsrOutput(string rawOutput, string? forcedLanguageName = null)
    {
        var trimmed = rawOutput.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return (forcedLanguageName, string.Empty);

        const string marker = "<asr_text>";
        var idx = trimmed.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            var header = trimmed[..idx].Trim();
            var text = trimmed[(idx + marker.Length)..].Trim();
            string? lang = forcedLanguageName;
            if (header.StartsWith("language ", StringComparison.OrdinalIgnoreCase))
            {
                lang = header["language ".Length..].Trim();
            }

            return (lang, text);
        }

        return (forcedLanguageName, trimmed);
    }
}
