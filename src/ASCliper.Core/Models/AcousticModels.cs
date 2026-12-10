using ASCliper.Core.Domain;

namespace ASCliper.Core.Models;

/// <summary>
/// AST AudioSet 527 类分类分数汇总结果（对应 events-v6 缓存结构）。
/// </summary>
public sealed record AcousticWindowRecord(
    double Start,
    double End,
    bool Quiet,
    float Speech,
    float SpeechBase,
    float Expressive,
    float Whisper,
    float Voiced,
    float Lexical,
    float SoftLaugh,
    float LoudLaugh,
    float Laughter,
    float Impact,
    float Heartbeat,
    float Tapping,
    float Breath,
    float Airflow,
    float Mouth,
    float Texture,
    float Music,
    float Liquid,
    float Container,
    bool RetainedWhisper = false,
    float Spray = 0f,
    float Hiss = 0f,
    float Steam = 0f,
    float Sizzle = 0f,
    float Gargle = 0f,
    float BreathMoan = 0f,
    float AmbientNoise = 0f);

/// <summary>
/// CLAP 双塔声音语义相似度汇总（余弦相似度，非概率）。
/// </summary>
public sealed record SemanticWindowScores(
    float Mouth,
    float Surface,
    float Tapping,
    float Heartbeat,
    float Speech,
    float WhisperAsmr,
    float NormalSpeech,
    float Break,
    float Other,
    float Background,
    float BottleCap,
    float Drinking,
    float Swallow,
    float Handling,
    float Water);

public sealed record ClipSegmentMapping(
    double SourceStart,
    double SourceEnd,
    double AnalysisStart,
    double AnalysisEnd,
    double OutputStart,
    double OutputEnd);

public sealed record ClipPlan(
    string Mode,
    string Language,
    double FrameSeconds,
    double PlannedDurationSeconds,
    IReadOnlyList<TimeInterval> KeepIntervals,
    IReadOnlyList<TimeInterval> RemovedSpeechIntervals);

public sealed record ProgramMenuChapter(
    double StartSeconds,
    double EndSeconds,
    string CategoryKey,
    string DisplayLabel,
    bool HasReviewOverlap);

public enum ReviewOutcome
{
    Disabled,
    Passed,
    NeedsReview
}

public sealed record JobExecutionReport(
    string InputPath,
    string OutputPath,
    string OutputDirectory,
    double OutputDurationSeconds,
    double ElapsedSeconds,
    ReviewOutcome SpeechReviewStatus,
    int RemainingSpeechCount,
    bool AudioPayloadUnchanged,
    bool VideoPayloadUnchanged,
    IReadOnlyList<ClipSegmentMapping> Mappings,
    IReadOnlyList<ProgramMenuChapter> ProgramMenu);
