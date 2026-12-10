using System.Text.Json.Serialization;
using ASCliper.Core.Scenes;

namespace ASCliper.Core.Configuration;

[JsonConverter(typeof(JsonStringEnumConverter<RecognitionStrictness>))]
public enum RecognitionStrictness
{
    /// <summary>宽松（类似老版 V3）：优先保留完整 ASMR 动作与短段，不做固定前后大范围外扩，仅贴近动作自然切点。</summary>
    Relaxed,
    /// <summary>均衡（默认）：启用上下文语气预判，在说话/干扰前后动态搜寻准备吸气、语气转折与拖尾并收紧至低能量谷值。</summary>
    Balanced,
    /// <summary>严格（类似老版 V2 + 强证据）：提高 ASMR 场景确认门槛、强化前后语气预判与密集杂谈合并，宁缺毋滥。</summary>
    Strict
}

[JsonConverter(typeof(JsonStringEnumConverter<BoundaryRefinementMode>))]
public enum BoundaryRefinementMode
{
    /// <summary>平滑自然切点：向低能量/自然停顿处微调边界，避免把动作截断在半途。</summary>
    NaturalSmooth,
    /// <summary>严格边界：结合上下语气预判对未勾选的聊天/干扰边界进一步保守内收，减少突兀跳切。</summary>
    StrictClean,
    /// <summary>精确时间轴：尽量按场景分析的原始起止边界保留。</summary>
    Exact
}

[JsonConverter(typeof(JsonStringEnumConverter<SpeechModelId>))]
public enum SpeechModelId
{
    WhisperLargeV3,
    WhisperLargeV3Turbo,
    Qwen3Asr17B
}

[JsonConverter(typeof(JsonStringEnumConverter<ExecutionBackendPreference>))]
public enum ExecutionBackendPreference
{
    /// <summary>自动优选：NVIDIA CUDA 12 -> DirectML / Vulkan -> CPU。</summary>
    Auto,
    /// <summary>强制 NVIDIA CUDA 加速。</summary>
    Cuda,
    /// <summary>跨厂商 GPU 加速（ONNX 走 DirectML，Whisper 走 Vulkan）。</summary>
    DirectMlVulkan,
    /// <summary>纯 CPU 推理。</summary>
    Cpu
}

[JsonConverter(typeof(JsonStringEnumConverter<OutputKind>))]
public enum OutputKind
{
    Auto,
    AudioOnly,
    Video
}

[JsonConverter(typeof(JsonStringEnumConverter<VideoCutMode>))]
public enum VideoCutMode
{
    /// <summary>画面原编码复制，切点向内收紧到完整 GOP 关键帧。</summary>
    Copy,
    /// <summary>单帧精确切割，使用 NVENC/硬件编码或 libx264/libx265 高质量重编码画面。</summary>
    Precise
}

[JsonConverter(typeof(JsonStringEnumConverter<AudioOutputCodec>))]
public enum AudioOutputCodec
{
    Source,
    Flac,
    PcmFloat32Wav,
    Aac
}

/// <summary>
/// 依据 RecognitionStrictness 与上下文语气预判参数解析出的有效阈值配置。
/// </summary>
public sealed record StrictnessProfile(
    RecognitionStrictness Strictness,
    float AsmrMinScore,
    float AsmrMarginOverRival,
    bool RequireMultiWindowAsmr,
    double PreAnticipationSeconds,
    double PostAnticipationSeconds,
    bool MergeDenseChat,
    double DenseChatMergeGapSeconds,
    double MinRetainedSectionSeconds);

/// <summary>
/// 场景分析与导出统一配置模型。
/// </summary>
public sealed record ClipSettings
{
    // === 阶段 A：分析模型、识别严格程度与上下文语气预判 ===
    public string Language { get; set; } = "auto";
    public bool ConfirmDetectedLanguage { get; set; } = true;
    public ExecutionBackendPreference Device { get; set; } = ExecutionBackendPreference.Auto;
    public SpeechModelId SpeechModel { get; set; } = SpeechModelId.WhisperLargeV3;
    public SpeechModelId ReviewModel { get; set; } = SpeechModelId.WhisperLargeV3;

    /// <summary>识别严格程度（宽松 / 均衡 / 严格）。</summary>
    public RecognitionStrictness Strictness { get; set; } = RecognitionStrictness.Balanced;

    /// <summary>启用上下语气预判（在说话/干扰前后检测准备吸气、语气转折与拖尾并收紧至低能量谷值）。</summary>
    public bool EnableContextAnticipation { get; set; } = true;

    /// <summary>上文语气预判最大回溯时长（秒，严格模式下默认扩至 5 秒）。</summary>
    public double ContextPreSeconds { get; set; } = 2.5;

    /// <summary>下文语气拖尾最大延伸时长（秒，严格模式下默认扩至 7 秒）。</summary>
    public double ContextPostSeconds { get; set; } = 3.5;

    /// <summary>严格模式下合并密集聊天的最大间隔（秒，同时受话语密度保护）。</summary>
    public double DenseChatMergeGapSeconds { get; set; } = 20.0;

    /// <summary>严格模式下保留的连续场景最短时长（秒，0 表示不按固定最短段一刀切）。</summary>
    public double MinRetainedSectionSeconds { get; set; } = 0.0;

    // 场景分析粒度参数
    public double SceneWindowSeconds { get; set; } = 6.0;
    public double SceneStepSeconds { get; set; } = 2.0;
    public double MinSceneDurationSeconds { get; set; } = 1.5;

    // === 阶段 B：边界衔接、淡化与导出设置 ===
    public BoundaryRefinementMode BoundaryMode { get; set; } = BoundaryRefinementMode.NaturalSmooth;
    public double SilenceDb { get; set; } = -58.0;
    public double MaxPauseSeconds { get; set; } = 1.5;
    public bool EdgeFadeEnabled { get; set; } = true;
    public double EdgeFadeSeconds { get; set; } = 0.5;
    public bool JoinFadeEnabled { get; set; } = true;
    public double JoinFadeSeconds { get; set; } = 0.3;
    /// <summary>成片切口之间的最短时长，0 关闭。与识别严格度及其长段策略相互独立。</summary>
    public double MinExportClipSeconds { get; set; } = 3.0;

    // 成片复核与节目单
    public bool ReviewEnabled { get; set; } = true;
    public int ReviewMaxPasses { get; set; } = 3;
    public bool GenerateProgramMenu { get; set; } = true;

    // 输出编码
    public OutputKind OutputKind { get; set; } = OutputKind.Auto;
    public VideoCutMode VideoCutMode { get; set; } = VideoCutMode.Copy;
    public AudioOutputCodec AudioOutputCodec { get; set; } = AudioOutputCodec.Source;

    // 网络与本地目录
    public bool ProxyEnabled { get; set; } = false;
    public string ProxyUrl { get; set; } = string.Empty;
    public string ModelsDirectory { get; set; } = "models";
    public string CacheDirectory { get; set; } = "data/cache";
    public string? FfmpegPath { get; set; }

    /// <summary>场景分析业务模式下，CLAP 始终作为细分 ASMR 场景分类核心模型。</summary>
    public bool RequiresClap => true;

    /// <summary>仅当用户未勾选「聊天杂谈」且开启复核时执行成片说话复核。</summary>
    public bool ShouldRunSpeechReview(SceneExportSelection selection) =>
        ReviewEnabled && !selection.SelectedCategories.Contains(SceneCategory.Chatting);

    /// <summary>判定当前配置是否依赖 Qwen3-ForcedAligner-0.6B。</summary>
    public bool RequiresQwenForcedAligner =>
        SpeechModel == SpeechModelId.Qwen3Asr17B
        || (ReviewEnabled && ReviewModel == SpeechModelId.Qwen3Asr17B);

    public StrictnessProfile ResolveStrictnessProfile()
    {
        var pre = EnableContextAnticipation ? ContextPreSeconds : 0.0;
        var post = EnableContextAnticipation ? ContextPostSeconds : 0.0;

        return Strictness switch
        {
            RecognitionStrictness.Relaxed => new StrictnessProfile(
                Strictness: RecognitionStrictness.Relaxed,
                AsmrMinScore: 0.17f,
                AsmrMarginOverRival: 0.005f,
                RequireMultiWindowAsmr: false,
                PreAnticipationSeconds: EnableContextAnticipation ? Math.Min(pre, 1.0) : 0.0,
                PostAnticipationSeconds: EnableContextAnticipation ? Math.Min(post, 1.2) : 0.0,
                MergeDenseChat: false,
                DenseChatMergeGapSeconds: 0.0,
                MinRetainedSectionSeconds: 0.0),

            RecognitionStrictness.Strict => new StrictnessProfile(
                Strictness: RecognitionStrictness.Strict,
                AsmrMinScore: 0.24f,
                AsmrMarginOverRival: 0.035f,
                RequireMultiWindowAsmr: true,
                PreAnticipationSeconds: EnableContextAnticipation ? Math.Max(pre, 5.0) : 0.0,
                PostAnticipationSeconds: EnableContextAnticipation ? Math.Max(post, 7.0) : 0.0,
                MergeDenseChat: true,
                DenseChatMergeGapSeconds: DenseChatMergeGapSeconds,
                MinRetainedSectionSeconds: MinRetainedSectionSeconds > 0 ? MinRetainedSectionSeconds : 15.0),

            _ => new StrictnessProfile(
                Strictness: RecognitionStrictness.Balanced,
                AsmrMinScore: 0.20f,
                AsmrMarginOverRival: 0.015f,
                RequireMultiWindowAsmr: false,
                PreAnticipationSeconds: pre,
                PostAnticipationSeconds: post,
                MergeDenseChat: false,
                DenseChatMergeGapSeconds: 0.0,
                MinRetainedSectionSeconds: MinRetainedSectionSeconds)
        };
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (MaxPauseSeconds is < 0.3 or > 10.0)
            errors.Add("最长空窗期必须在 0.3 到 10.0 秒之间。");
        if (EdgeFadeSeconds is < 0.05 or > 3.0)
            errors.Add("首尾淡化时长必须在 0.05 到 3.0 秒之间。");
        if (JoinFadeSeconds is < 0.05 or > 2.0)
            errors.Add("接缝淡化时长必须在 0.05 到 2.0 秒之间。");
        if (!double.IsFinite(MinExportClipSeconds) || MinExportClipSeconds is < 0 or > 30)
            errors.Add("导出最短片段必须在 0 到 30 秒之间。");
        if (ReviewMaxPasses is < 1 or > 5)
            errors.Add("最大复核轮次必须在 1 到 5 之间。");
        if (SilenceDb is < -90.0 or > -20.0)
            errors.Add("静音电平阈值必须在 -90 到 -20 dB 之间。");
        if (ContextPreSeconds is < 0 or > 15.0 || ContextPostSeconds is < 0 or > 15.0)
            errors.Add("上下文语气预判前后时长必须在 0 到 15 秒之间。");
        if (DenseChatMergeGapSeconds is < 0 or > 120.0)
            errors.Add("密集聊天合并间隔必须在 0 到 120 秒之间。");
        if (SceneWindowSeconds < 2.0 || SceneStepSeconds <= 0 || SceneStepSeconds > SceneWindowSeconds)
            errors.Add("场景分析窗口与步长参数无效。");
        return errors;
    }
}
