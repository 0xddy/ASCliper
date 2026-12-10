using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;

namespace ASCliper.Inference.Onnx.Models;

public static class ModelTokenizers
{
    // Qwen2 tokenizer's PRETOKENIZE_REGEX, also used by Qwen3-ASR and ForcedAligner.
    private static readonly RegexPreTokenizer QwenPreTokenizer = new(new Regex(
        @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+",
        RegexOptions.CultureInvariant), null);

    public static BpeTokenizer CreateClap(string vocab, string merges)
    {
        var options = CreateAotSafeBpeOptions(vocab, merges);
        options.ByteLevel = true;
        options.PreTokenizer = RobertaPreTokenizer.Instance;
        return BpeTokenizer.Create(options);
    }

    public static BpeTokenizer CreateQwen(string vocab, string merges)
    {
        var options = CreateAotSafeBpeOptions(vocab, merges);
        options.ByteLevel = true;
        options.PreTokenizer = QwenPreTokenizer;
        options.Normalizer = new NfcNormalizer();
        return BpeTokenizer.Create(options);
    }

    /// <summary>
    /// 使用 JsonDocument 零反射解析 vocab.json 与 merges.txt，规避 Microsoft.ML.Tokenizers 文件重载在 Native AOT 下的反射 JSON 限制。
    /// </summary>
    private static BpeOptions CreateAotSafeBpeOptions(string vocabPath, string mergesPath)
    {
        var vocabPairs = new List<KeyValuePair<string, int>>();
        using (var fs = File.OpenRead(vocabPath))
        using (var doc = JsonDocument.Parse(fs))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"无效的 BPE 词表 JSON：{vocabPath}");

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                vocabPairs.Add(new KeyValuePair<string, int>(prop.Name, prop.Value.GetInt32()));
            }
        }

        var mergeLines = new List<string>();
        using (var reader = new StreamReader(mergesPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            string? line;
            var isFirst = true;
            while ((line = reader.ReadLine()) is not null)
            {
                if (isFirst)
                {
                    isFirst = false;
                    if (line.StartsWith("#version", StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (line.Length == 0)
                    continue;

                mergeLines.Add(line);
            }
        }

        return new BpeOptions(vocabPairs)
        {
            Merges = mergeLines
        };
    }

    private sealed class NfcNormalizer : Normalizer
    {
        public override string Normalize(string text) => text.Normalize();
        public override string Normalize(ReadOnlySpan<char> text) => text.ToString().Normalize();
    }
}
