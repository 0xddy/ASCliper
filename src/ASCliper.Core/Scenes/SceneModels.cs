using System.Text.Json.Serialization;
using ASCliper.Core.Domain;

namespace ASCliper.Core.Scenes;

[JsonConverter(typeof(JsonStringEnumConverter<SceneGroup>))]
public enum SceneGroup
{
    /// <summary>ASMR 触发音场景。</summary>
    Asmr,
    /// <summary>非 ASMR 场景（聊天杂谈、休息、干扰声等）。</summary>
    NonAsmr,
    /// <summary>低置信度或待人工复听确认的场景。</summary>
    Uncertain
}

[JsonConverter(typeof(JsonStringEnumConverter<SceneCategory>))]
public enum SceneCategory
{
    // === ASMR 细分场景 ===
    EarCleaning,
    EarLicking,
    EarBlowing,
    EarMassage,
    MouthClicks,
    Kissing,
    Whispering,
    BreathMoan,
    Brushing,
    RubbingScratching,
    Tapping,
    Crinkling,
    WritingPageTurn,
    ScissorsHaircut,
    SprayingFizz,
    EatingCrunching,
    Heartbeat,
    WaterLiquid,
    SoftLaughter,
    MixedAsmr,

    // === 非 ASMR 与直播干扰场景 ===
    Chatting,
    SingingHumming,
    LoudLaughter,
    CoughSneeze,
    DrinkingBreak,
    VapingAirflow,
    AlertNotification,
    ChairMicHandling,
    KeyboardMouse,
    BackgroundMusic,
    SuddenImpact,
    FanAmbientNoise,
    SilenceOrNoise,

    // === 待确认 ===
    Uncertain,

    // 新类别追加到末尾，保留已有缓存的枚举值。
    MouthSuction,
    Swallowing,
    PropVibration,
    PropFriction
}

public sealed record SceneDefinition(
    SceneCategory Category,
    SceneGroup Group,
    string DisplayName,
    string ShortDescription,
    bool DefaultSelected,
    IReadOnlyList<string> ClapPrompts);

/// <summary>
/// 内置 ASMR / 非 ASMR 场景词典与 CLAP 语义 Prompt 库。
/// </summary>
public static class SceneCatalog
{
    public static IReadOnlyList<SceneDefinition> All { get; } =
    [
        // ASMR 场景
        new(SceneCategory.EarCleaning, SceneGroup.Asmr, "棉签掏耳 / 采耳",
            "棉签、挖耳勺或羽毛贴近耳麦掏耳与轻柔擦拭声", true,
            [
                "The sound of ASMR ear cleaning with a cotton swab gently rubbing inside an ear microphone.",
                "The sound of soft ear picking and cotton bud scraping close to a binaural microphone for ASMR.",
                "Close up ASMR ear massage and gentle fuzzy ear cleaning sounds."
            ]),
        new(SceneCategory.EarLicking, SceneGroup.Asmr, "舔耳 / 贴麦舌音",
            "舌尖接触耳麦表面的轻柔舔舐与扫动声", true,
            [
                "The sound of ASMR ear licking with wet tongue and mouth sounds close to a microphone.",
                "The sound of a tongue brushing across a silicone ear microphone for ASMR."
            ]),
        new(SceneCategory.MouthSuction, SceneGroup.Asmr, "口腔吸吮 / 湿润口音",
            "近距离反复吸吮、口腔气压释放和湿润唇音", true,
            [
                "Close microphone ASMR mouth suction sounds with soft wet pops and repeated releases of air.",
                "The sound of rhythmic sucking and slurping mouth sounds recorded close to the microphone."
            ]),
        new(SceneCategory.Swallowing, SceneGroup.Asmr, "吞咽 / 喉音",
            "贴麦吞咽与短促喉音，区别于开瓶喝水休息", true,
            [
                "The close sound of a person swallowing saliva, a short gulp deep in the throat.",
                "Soft repeated throat swallowing sounds recorded close to an ASMR microphone."
            ]),
        new(SceneCategory.PropVibration, SceneGroup.Asmr, "成人道具振动 / 电机嗡鸣",
            "小型电动道具贴麦振动、变速嗡鸣。仅按声音判断，无法确认道具用途", true,
            [
                "The sound of a small handheld vibrating massager switching speeds close to a microphone.",
                "A small vibrating device making a pulsing mechanical buzz against a soft surface."
            ]),
        new(SceneCategory.PropFriction, SceneGroup.Asmr, "成人道具摩擦 / 软质挤压",
            "软质道具反复挤压、摩擦和回弹。仅按声音判断，无法确认道具用途", true,
            [
                "Close up rhythmic squeaking and rubbing from a soft silicone prop being squeezed and released.",
                "The sound of a pliable rubber object making repeated damp friction and suction noises."
            ]),
        new(SceneCategory.EarBlowing, SceneGroup.Asmr, "吹耳 / 气声吹麦",
            "贴近耳麦轻柔吹气、耳边暖风呵气（区别于烟雾长吐气）", true,
            [
                "The sound of gentle warm air softly blowing into a binaural ear microphone for ASMR.",
                "Close up delicate ear blowing and soft rhythmic breeze near the ears for ASMR.",
                "Soft continuous breath blowing gently onto microphone foam for ASMR relaxation."
            ]),
        new(SceneCategory.EarMassage, SceneGroup.Asmr, "揉耳 / 捂耳按摩",
            "硅胶耳麦揉捏、捂耳低频包裹与精油耳部按摩声", true,
            [
                "The sound of ASMR ear massage, gently cupping and rubbing silicone binaural ears.",
                "Close up deep muffled ear cupping, ear kneading and oil ear massage for ASMR.",
                "Soft rhythmic squeezing and massaging of microphone ears with lotion or oil for ASMR."
            ]),
        new(SceneCategory.MouthClicks, SceneGroup.Asmr, "唇音 / 口腔轻响",
            "轻柔咂嘴、弹舌与干爽口腔节奏音", true,
            [
                "The sound of dry mouth clicking, lip popping and lip smacking for ASMR.",
                "The sound of gentle tongue clicks close to a microphone."
            ]),
        new(SceneCategory.Kissing, SceneGroup.Asmr, "亲吻 / 贴耳轻吻",
            "贴近麦克风的轻吻、亲亲音与柔和唇部吻声", true,
            [
                "The sound of soft gentle kissing sounds close to a binaural microphone for ASMR.",
                "Close up delicate lip kisses and affectionate kissing sounds near the ears for ASMR.",
                "Gentle repetitive smooch and soft kiss sounds for ASMR."
            ]),
        new(SceneCategory.Whispering, SceneGroup.Asmr, "低语 / 耳语",
            "贴近麦克风的气声低语、耳边轻声细语", true,
            [
                "The sound of soft breathy ASMR whispering very close to the ears.",
                "The sound of a gentle quiet whispered voice speaking close to a microphone for ASMR.",
                "The sound of intimate soft spoken ASMR, hushed whispering with audible breath."
            ]),
        new(SceneCategory.BreathMoan, SceneGroup.Asmr, "娇喘 / 喘息",
            "贴近耳麦的轻柔喘息、气声叹息与柔和娇喘（不含高声喊叫）", true,
            [
                "The sound of soft intimate breathy sighing and gentle panting close to a microphone for ASMR.",
                "The sound of a woman breathing heavily and softly moaning quietly near an ASMR microphone.",
                "Close up delicate rhythmic breathing, soft gasps and gentle exhales for ASMR."
            ]),
        new(SceneCategory.Brushing, SceneGroup.Asmr, "刷麦 / 轻刷",
            "化妆刷、毛刷或羽毛扫过麦克风防风罩", true,
            [
                "The sound of a soft brush brushing a microphone for ASMR.",
                "The sound of soft bristles sweeping gently over a surface."
            ]),
        new(SceneCategory.RubbingScratching, SceneGroup.Asmr, "摩擦 / 抓挠",
            "手指轻搓、抓挠麦面或织物纹理摩擦", true,
            [
                "The sound of rubbing and scratching a microphone with fingers for ASMR.",
                "Close up gentle friction, scratching and rubbing on a textured surface."
            ]),
        new(SceneCategory.Tapping, SceneGroup.Asmr, "道具敲击",
            "指甲或工具规律轻敲木质、玻璃、塑料等道具", true,
            [
                "The sound of gentle repetitive tapping on an object for ASMR.",
                "The sound of fingernails rhythmically tapping on wooden or plastic objects close to a microphone."
            ]),
        new(SceneCategory.Crinkling, SceneGroup.Asmr, "揉纸 / 搓袋沙沙声",
            "包装袋、纸张或泡沫纸揉搓的细腻沙沙声", true,
            [
                "The sound of paper crinkling and rustling softly near a microphone for ASMR.",
                "The sound of a plastic wrapper crackling and crumpling softly for ASMR."
            ]),
        new(SceneCategory.WritingPageTurn, SceneGroup.Asmr, "写字 / 翻书沙沙",
            "铅笔钢笔书写沙沙声与轻柔翻动书页声", true,
            [
                "The sound of a pencil or pen writing smoothly on paper close to a microphone for ASMR.",
                "The sound of softly turning book pages and gentle paper flipping for ASMR."
            ]),
        new(SceneCategory.ScissorsHaircut, SceneGroup.Asmr, "剪刀 / 剪发梳头",
            "耳畔剪刀开合咔嚓声、理发修剪与轻柔梳头声", true,
            [
                "The sound of metallic scissors snipping softly near a binaural microphone for ASMR haircut roleplay.",
                "Close up barber scissors clipping and gentle hair combing sounds for ASMR."
            ]),
        new(SceneCategory.SprayingFizz, SceneGroup.Asmr, "喷雾 / 泡沫气泡",
            "喷雾喷洒、绵密泡沫揉搓、气泡滋滋与跳跳糖爆裂声", true,
            [
                "The sound of a spray bottle spritzing mist and fizzy crackling foam bubbles for ASMR.",
                "Close up foamy soap squishing, effervescent fizzing and popping candy crackles for ASMR."
            ]),
        new(SceneCategory.EatingCrunching, SceneGroup.Asmr, "咀嚼 / 吃播脆响",
            "近麦咀嚼、咬食脆物、冰块或糖果的清晰脆响", true,
            [
                "The sound of crunchy ASMR eating, biting crispy snacks and chewing close to a microphone.",
                "Close up mukbang food crunching, crisp chewing and candy biting sounds for ASMR."
            ]),
        new(SceneCategory.Heartbeat, SceneGroup.Asmr, "心跳",
            "贴近胸口录制的平稳低频心跳声", true,
            [
                "The sound of a steady human heartbeat, a soft rhythmic lub dub heard close up.",
                "The sound of ASMR heartbeat sounds recorded with a microphone on the chest."
            ]),
        new(SceneCategory.WaterLiquid, SceneGroup.Asmr, "水声 / 液体 ASMR",
            "轻柔滴水、摇晃液体或水流声（非饮水吞咽）", true,
            [
                "The sound of gentle water droplets and soft liquid movements for ASMR.",
                "The sound of water pouring and bubbling softly near a microphone."
            ]),
        new(SceneCategory.SoftLaughter, SceneGroup.Asmr, "轻笑",
            "轻声浅笑、气声咯咯笑", true,
            [
                "The sound of a person softly giggling and chuckling quietly."
            ]),
        new(SceneCategory.MixedAsmr, SceneGroup.Asmr, "混合 ASMR",
            "多种 ASMR 触发音叠加或边界平滑过渡段", true,
            []),

        // 非 ASMR 与直播干扰场景
        new(SceneCategory.Chatting, SceneGroup.NonAsmr, "聊天杂谈",
            "普通音量说话、互动聊天、念弹幕或喊话", false,
            [
                "The sound of a woman talking in a normal conversational voice.",
                "The sound of a livestream host chatting aloud with viewers.",
                "The sound of emotional talking, shouting or calling out."
            ]),
        new(SceneCategory.SingingHumming, SceneGroup.NonAsmr, "唱歌 / 哼唱",
            "直播清唱、跟唱或随口哼歌片段（想保留歌回可手动勾选）", false,
            [
                "The sound of a person singing a song or humming a melody into a microphone.",
                "The sound of a livestream host singing casually aloud."
            ]),
        new(SceneCategory.LoudLaughter, SceneGroup.NonAsmr, "大笑 / 情绪爆发",
            "大声爆笑、尖叫或惊呼", false,
            [
                "The sound of someone laughing loudly and energetically."
            ]),
        new(SceneCategory.CoughSneeze, SceneGroup.NonAsmr, "咳嗽 / 清嗓喷嚏",
            "咳嗽、清嗓子、打喷嚏、吸鼻子等突发生理干扰声", false,
            [
                "The sound of a person coughing or clearing their throat near a microphone.",
                "The sound of someone sneezing loudly or sniffling into a microphone."
            ]),
        new(SceneCategory.DrinkingBreak, SceneGroup.NonAsmr, "喝水 / 瓶盖休息",
            "拧开瓶盖、喝水吞咽与放杯休息动作", false,
            [
                "The sound of a person drinking water from a bottle and swallowing.",
                "The sound of unscrewing a plastic cap from a water bottle and gulping water.",
                "A plastic water bottle being opened, a person taking a sip and setting the bottle down."
            ]),
        new(SceneCategory.VapingAirflow, SceneGroup.NonAsmr, "呼气 / 烟雾气流",
            "持续抽吸、滋滋声与长吐气气流", false,
            [
                "The sound of inhaling an electronic cigarette, a sizzling hiss, and exhaling vapor."
            ]),
        new(SceneCategory.AlertNotification, SceneGroup.NonAsmr, "礼物音效 / 提示音",
            "直播间礼物特效音、舰长/打赏提示、手机消息或系统叮咚声", false,
            [
                "The sound of a digital notification chime, livestream gift alert bell or message ding.",
                "The sound of a phone ringtone, electronic beep or alert chime interrupting audio."
            ]),
        new(SceneCategory.ChairMicHandling, SceneGroup.NonAsmr, "挪椅 / 调麦走动",
            "挪动椅子吱呀声、抓碰麦架闷响、起身走动与开关门声", false,
            [
                "The sound of a squeaky chair creaking, adjusting a microphone stand or handling mic cable.",
                "The sound of footsteps walking away, moving furniture or opening and closing a door."
            ]),
        new(SceneCategory.KeyboardMouse, SceneGroup.NonAsmr, "键盘 / 鼠标操作",
            "切屏控场、回弹幕时的键盘敲击与鼠标连点声（键盘 ASMR 可手动勾选保留）", false,
            [
                "The sound of typing rapidly on a computer keyboard and clicking a computer mouse.",
                "The sound of mechanical keyboard keys clacking and mouse clicks while using a computer."
            ]),
        new(SceneCategory.BackgroundMusic, SceneGroup.NonAsmr, "背景音乐",
            "BGM 或明显乐器伴奏", false,
            [
                "The sound of music playing in the background."
            ]),
        new(SceneCategory.SuddenImpact, SceneGroup.NonAsmr, "物品掉落 / 撞击",
            "磕碰麦架、物品摔落等突兀巨响", false,
            [
                "The sound of an object falling and crashing on the floor."
            ]),
        new(SceneCategory.FanAmbientNoise, SceneGroup.NonAsmr, "风扇 / 空调噪声",
            "电脑主机风扇、空调运行、换气扇或持续低频嗡鸣等稳态环境噪声（仅在无触发音空档段剪除）", false,
            [
                "The sound of a computer cooling fan humming steadily in the background of a room.",
                "The sound of an air conditioner running, steady mechanical fan drone and ventilation hum.",
                "Continuous monotonous room background noise from a PC fan, air conditioner or electrical hum."
            ]),
        new(SceneCategory.SilenceOrNoise, SceneGroup.NonAsmr, "长静音 / 空白背景",
            "长时间无声停顿、底噪或音色中断残留", false,
            [
                "The sound of quiet room noise, hum and silence.",
                "The sound of an electronic buzzing or static noise."
            ]),

        // 待确认
        new(SceneCategory.Uncertain, SceneGroup.Uncertain, "未知 / 待确认",
            "声音语义证据不足或时间定位存疑，建议试听后自行决定", false,
            [])
    ];

    public static IReadOnlyDictionary<SceneCategory, SceneDefinition> ByCategory { get; } =
        All.ToDictionary(d => d.Category);

    public static SceneDefinition Get(SceneCategory category) => ByCategory[category];

    public static HashSet<SceneCategory> DefaultSelectedCategories() =>
        All.Where(d => d.DefaultSelected).Select(d => d.Category).ToHashSet();
}

/// <summary>
/// 阶段 A（场景分析）输出的单条场景片段。
/// </summary>
public sealed record SceneSegment(
    string Id,
    double Start,
    double End,
    SceneCategory Category,
    SceneGroup Group,
    float Confidence,
    string? TranscriptSnippet = null,
    string? EvidenceSummary = null)
{
    public double Duration => Math.Max(0d, End - Start);
    public double? StereoBalance { get; init; }

    public TimeInterval Interval => new(Start, End);
}

/// <summary>
/// 按场景类别聚合的统计项（供 UI 展示多选清单与各场景时长占比）。
/// </summary>
public sealed record SceneCategorySummary(
    SceneCategory Category,
    SceneGroup Group,
    string DisplayName,
    int SegmentCount,
    double TotalDurationSeconds,
    bool DefaultSelected);

/// <summary>
/// 阶段 A 的完整场景分析结果（按媒体指纹持久化缓存，供用户反复自由多选与导出）。
/// </summary>
public sealed record SceneAnalysisResult(
    string MediaFingerprint,
    string InputPath,
    double TotalDurationSeconds,
    string DetectedLanguage,
    IReadOnlyList<SceneSegment> Segments)
{
    // 缺少此字段的旧缓存仍可读取，不能以是否命中某个类别推断扫描版本。
    public int CatalogRevision { get; init; }

    public IReadOnlyList<SceneCategorySummary> SummarizeByCategory()
    {
        return Segments
            .GroupBy(s => s.Category)
            .Select(g =>
            {
                var def = SceneCatalog.Get(g.Key);
                return new SceneCategorySummary(
                    Category: g.Key,
                    Group: def.Group,
                    DisplayName: def.DisplayName,
                    SegmentCount: g.Count(),
                    TotalDurationSeconds: g.Sum(x => x.Duration),
                    DefaultSelected: def.DefaultSelected);
            })
            .OrderBy(x => x.Group)
            .ThenByDescending(x => x.TotalDurationSeconds)
            .ToList();
    }

    public SceneExportSelection CreateDefaultSelection() => new(
        SelectedCategories: SceneCatalog.DefaultSelectedCategories(),
        IncludeSegmentIds: new HashSet<string>(StringComparer.Ordinal),
        ExcludeSegmentIds: new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// 阶段 B 的用户自由选择方案：支持按场景类别多选，同时支持按单条片段 ID 精细覆写（强制包含/强制剔除）。
/// </summary>
public sealed record SceneExportSelection(
    IReadOnlySet<SceneCategory> SelectedCategories,
    IReadOnlySet<string> IncludeSegmentIds,
    IReadOnlySet<string> ExcludeSegmentIds)
{
    public bool IsSegmentSelected(SceneSegment segment)
    {
        if (ExcludeSegmentIds.Contains(segment.Id))
            return false;
        if (IncludeSegmentIds.Contains(segment.Id))
            return true;
        return SelectedCategories.Contains(segment.Category);
    }

    public List<SceneSegment> ResolveSelectedSegments(SceneAnalysisResult analysis) =>
        analysis.Segments.Where(IsSegmentSelected).OrderBy(s => s.Start).ToList();

    public List<TimeInterval> BuildKeepIntervals(SceneAnalysisResult analysis, double mergeAdjacentGapSeconds = 0) =>
        IntervalMath.Merge(ResolveSelectedSegments(analysis).Select(s => s.Interval), mergeAdjacentGapSeconds);

    public double EstimateDurationSeconds(SceneAnalysisResult analysis) =>
        BuildKeepIntervals(analysis).Sum(i => i.Duration);
}
