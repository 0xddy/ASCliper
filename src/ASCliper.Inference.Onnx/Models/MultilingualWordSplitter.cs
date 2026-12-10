using System.Text;
using NMeCab.Specialized;

namespace ASCliper.Inference.Onnx.Models;

/// <summary>
/// 供 Qwen3-ForcedAligner-0.6B 使用的纯 C# 多语种词切分器（替代原版 Python 的 nagisa / soynlp）。
/// 中文逐字、英文按词、韩文按空格音节段、日文支持 LibNMeCab 形态素切分（无词典时安全降级为假名/汉字块切分）。
/// </summary>
public sealed class MultilingualWordSplitter : IDisposable
{
    private MeCabIpaDicTagger? _japaneseTagger;
    private bool _taggerAttempted;
    private readonly string? _mecabDictionaryDirectory;

    public MultilingualWordSplitter(string? mecabDictionaryDirectory = null)
    {
        _mecabDictionaryDirectory = mecabDictionaryDirectory;
    }

    public IReadOnlyList<string> SplitWords(string text, string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        if (string.Equals(languageCode, "ja", StringComparison.OrdinalIgnoreCase)
            || string.Equals(languageCode, "Japanese", StringComparison.OrdinalIgnoreCase))
        {
            var mecabTokens = TrySplitJapaneseWithMeCab(text);
            if (mecabTokens is { Count: > 0 })
                return mecabTokens;
        }

        var tokens = new List<string>();
        var buffer = new StringBuilder();

        void FlushBuffer()
        {
            if (buffer.Length > 0)
            {
                tokens.Add(buffer.ToString());
                buffer.Clear();
            }
        }

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch))
            {
                FlushBuffer();
                continue;
            }

            if (IsCjkIdeograph(ch))
            {
                FlushBuffer();
                tokens.Add(ch.ToString());
                continue;
            }

            buffer.Append(ch);
        }

        FlushBuffer();
        return tokens;
    }

    private List<string>? TrySplitJapaneseWithMeCab(string text)
    {
        if (!_taggerAttempted)
        {
            _taggerAttempted = true;
            if (!string.IsNullOrWhiteSpace(_mecabDictionaryDirectory) && Directory.Exists(_mecabDictionaryDirectory))
            {
                try
                {
                    _japaneseTagger = MeCabIpaDicTagger.Create(_mecabDictionaryDirectory);
                }
                catch
                {
                    _japaneseTagger = null;
                }
            }
        }

        if (_japaneseTagger is null) return null;

        return _japaneseTagger.Parse(text)
            .Select(node => node.Surface.Trim())
            .Where(s => !string.IsNullOrEmpty(s) && s.Any(c => !char.IsPunctuation(c) && !char.IsSymbol(c)))
            .ToList();
    }

    private static bool IsCjkIdeograph(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF');

    public void Dispose()
    {
        _japaneseTagger?.Dispose();
        _japaneseTagger = null;
    }
}
