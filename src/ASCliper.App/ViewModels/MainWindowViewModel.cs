using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using ASCliper.App.Controls;
using ASCliper.App.Converters;
using ASCliper.App.Services;
using ASCliper.Core.Configuration;
using ASCliper.Core.Domain;
using ASCliper.Core.Ipc;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Planning;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Download;
using ASCliper.Inference.Hardware;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASCliper.App.ViewModels;

public enum AppPage
{
    Workspace,
    History,
    Environment,
    Settings,
    Logs
}

public enum SegmentFilterMode
{
    All,
    Selected,
    Excluded,
    Uncertain
}

public sealed record SceneCapabilityChip(string Name, IBrush DotBrush, string Description);

public sealed partial class SceneCategorySelectionItem : ObservableObject
{
    private readonly Action<SceneCategorySelectionItem> _onToggled;

    public SceneCategory Category { get; }
    public SceneGroup Group { get; }
    public string DisplayName { get; }
    public int SegmentCount { get; }
    public double TotalDurationSeconds { get; }
    public IBrush CategoryAccentBrush { get; }

    public string GroupLabel => Group switch
    {
        SceneGroup.Asmr => "ASMR 触发音",
        SceneGroup.NonAsmr => "非 ASMR 片段",
        _ => "待复听"
    };

    public string StatsText => $"{SegmentCount} 段 · {FormatDuration(TotalDurationSeconds)}";
    public string CompactStatsText => $"{SegmentCount}段 · {FormatDuration(TotalDurationSeconds)}";

    [ObservableProperty] private bool _isSelected;

    public SceneCategorySelectionItem(SceneCategorySummary summary, bool initialSelected, Action<SceneCategorySelectionItem> onToggled)
    {
        Category = summary.Category;
        Group = summary.Group;
        DisplayName = summary.DisplayName;
        SegmentCount = summary.SegmentCount;
        TotalDurationSeconds = summary.TotalDurationSeconds;
        CategoryAccentBrush = new SolidColorBrush(SceneTimelineBar.GetCategoryColor(summary.Category));
        _isSelected = initialSelected;
        _onToggled = onToggled;
    }

    partial void OnIsSelectedChanged(bool value) => _onToggled(this);

    internal static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }
}

public sealed partial class SceneSegmentSelectionItem : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public SceneSegment Segment { get; }
    public string CategoryName => SceneCatalog.Get(Segment.Category).DisplayName;
    public IBrush CategoryAccentBrush { get; }
    public IBrush CategorySoftBrush { get; }
    public string TimeRangeText => $"{SceneCategorySelectionItem.FormatDuration(Segment.Start)}–{SceneCategorySelectionItem.FormatDuration(Segment.End)}";
    public string DurationBadgeText => $"{Segment.Duration:0.0}s";
    public string ConfidenceText => $"{Segment.Confidence:P0}";
    public string DetailText
    {
        get
        {
            var detail = string.IsNullOrWhiteSpace(Segment.TranscriptSnippet)
                ? Segment.EvidenceSummary ?? "声学特征识别" : $"“{Segment.TranscriptSnippet}”";
            return Segment.StereoBalance switch
            {
                <= -StereoEnergy.Dominant => $"偏左耳 · {detail}",
                >= StereoEnergy.Dominant => $"偏右耳 · {detail}",
                _ => detail
            };
        }
    }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isPreviewing;
    [ObservableProperty] private bool _isManualOverride;
    private bool _suppressNotify;

    public string PreviewButtonText => IsPreviewing ? "停止" : "试听";
    public string KeepBadgeText => IsSelected ? "保留" : "剪除";

    public SceneSegmentSelectionItem(SceneSegment segment, bool initialSelected, Action onSelectionChanged)
    {
        Segment = segment;
        var c = SceneTimelineBar.GetCategoryColor(segment.Category);
        CategoryAccentBrush = new SolidColorBrush(c);
        CategorySoftBrush = new SolidColorBrush(Color.FromArgb(20, c.R, c.G, c.B));
        _isSelected = initialSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    partial void OnIsPreviewingChanged(bool value) => OnPropertyChanged(nameof(PreviewButtonText));

    public void SetFromCategoryToggle(bool selected)
    {
        _suppressNotify = true;
        try
        {
            IsManualOverride = false;
            IsSelected = selected;
        }
        finally
        {
            _suppressNotify = false;
        }
    }

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(KeepBadgeText));
        if (_suppressNotify) return;
        IsManualOverride = true;
        _onSelectionChanged();
    }
}

public sealed partial class ModelAssetRowViewModel : ObservableObject
{
    public string ComponentId { get; }
    public string DisplayName { get; }
    public string FormatNote { get; }
    public string ApproxSizeText { get; }
    public bool SupportsDirectDownload { get; }
    public string? ManualInstallHint { get; }

    [ObservableProperty] private string? _installPathToolTip;
    [ObservableProperty] private bool _isRequired;
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isQueued;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadProgress;
    [ObservableProperty] private string _statusText = string.Empty;

    public string RequirementBadge => IsRequired ? "必需" : "可选";
    public string ReadyStateBadge => IsReady ? "已就绪" : (IsRequired ? "待下载" : "未安装");
    public bool CanDownload => !IsDownloading && !IsQueued && !IsReady;
    public string ActionButtonText => IsDownloading
        ? "下载中…"
        : (IsQueued
            ? "排队中…"
            : (SupportsDirectDownload ? "下载" : "下载词表"));

    public ModelAssetRowViewModel(
        ModelAssetDescriptor descriptor,
        bool isRequired,
        bool isReady,
        string statusText,
        string? installPathToolTip = null)
    {
        ComponentId = descriptor.ComponentId;
        DisplayName = descriptor.DisplayName;
        FormatNote = descriptor.FormatNote;
        ApproxSizeText = descriptor.ApproxSizeText;
        SupportsDirectDownload = descriptor.SupportsDirectDownload;
        ManualInstallHint = descriptor.ManualInstallHint;
        _installPathToolTip = installPathToolTip;
        _isRequired = isRequired;
        _isReady = isReady;
        _statusText = statusText;
    }

    partial void OnIsRequiredChanged(bool value)
    {
        OnPropertyChanged(nameof(RequirementBadge));
        OnPropertyChanged(nameof(ReadyStateBadge));
    }

    partial void OnIsReadyChanged(bool value)
    {
        OnPropertyChanged(nameof(ReadyStateBadge));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(ActionButtonText));
    }

    partial void OnIsQueuedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(ActionButtonText));
    }

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(ActionButtonText));
    }
}

public sealed record HardwareMetricCard(
    string Title,
    string Subtitle,
    bool IsAvailable,
    string StatusBadge);

public sealed partial class TaskProgressStepItem : ObservableObject
{
    public PipelinePhase Phase { get; }
    public string Label { get; }

    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isActive;

    public bool IsPending => !IsCompleted && !IsActive;

    public TaskProgressStepItem(PipelinePhase phase, string label)
    {
        Phase = phase;
        Label = label;
    }

    partial void OnIsCompletedChanged(bool value) => OnPropertyChanged(nameof(IsPending));
    partial void OnIsActiveChanged(bool value) => OnPropertyChanged(nameof(IsPending));
}

/// <summary>
/// 支持批量原子替换的 ObservableCollection，避免长音频千段筛选/刷新时触发上千次逐项 UI 重排。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private const int MaxLogLines = 2000;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".flv", ".wmv", ".m4v"
    };

    private readonly IWorkerClient _workerClient;
    private readonly IPlatformDialogService _dialogService;
    private readonly IAppStateStore _stateStore;
    private readonly IAudioPreviewService _audioPreview;
    private readonly Func<bool, string?, ModelDownloadManager> _downloadManagerFactory;
    private readonly string _ffmpegInstallDirectory;
    private readonly string? _ffmpegBaseDirectory;
    private readonly bool _probeSystemPathForFfmpeg;
    private readonly SemaphoreSlim _persistenceLock = new(1, 1);

    private long _inputVersion;
    private long _previewVersion;
    private long _envRefreshVersion;
    private Task _latestEnvironmentRefresh = Task.CompletedTask;
    private bool _applyingBulkSelection;
    private bool _suppressEnvironmentRefresh;
    private bool _disposed;
    private HardwareProbeResult? _cachedHardwareProbe;
    private IReadOnlyList<ComponentCheckItem>? _cachedModelChecks;
    private string? _cachedModelsDirectory;
    private CancellationTokenSource? _activeJobCts;
    private CancellationTokenSource? _activeDownloadCts;
    private Timer? _elapsedTimer;

    [ObservableProperty] private AppPage _selectedPage = AppPage.Workspace;
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private bool _isDragOver;
    [ObservableProperty] private string _inputMediaPath = string.Empty;
    [ObservableProperty] private string _inputFileSizeText = string.Empty;
    [ObservableProperty] private string _outputDirectory = Path.Combine(AppContext.BaseDirectory, "output");
    [ObservableProperty] private string _modelsDirectory = "models";

    // 分析与导出核心设置
    [ObservableProperty] private RecognitionStrictness _selectedStrictness = RecognitionStrictness.Balanced;
    [ObservableProperty] private bool _enableContextAnticipation = true;
    [ObservableProperty] private decimal? _contextPreSeconds = 2.5m;
    [ObservableProperty] private decimal? _contextPostSeconds = 3.5m;
    [ObservableProperty] private decimal? _denseChatMergeGapSeconds = 20.0m;
    [ObservableProperty] private BoundaryRefinementMode _selectedBoundaryMode = BoundaryRefinementMode.NaturalSmooth;
    [ObservableProperty] private SpeechModelId _selectedSpeechModel = SpeechModelId.WhisperLargeV3;
    [ObservableProperty] private SpeechModelId _selectedReviewModel = SpeechModelId.WhisperLargeV3;
    [ObservableProperty] private ExecutionBackendPreference _selectedDevice = ExecutionBackendPreference.Auto;
    [ObservableProperty] private OutputKind _selectedOutputKind = OutputKind.Auto;
    [ObservableProperty] private VideoCutMode _selectedVideoCutMode = VideoCutMode.Copy;
    [ObservableProperty] private AudioOutputCodec _selectedAudioCodec = AudioOutputCodec.Source;
    [ObservableProperty] private string _selectedLanguage = "auto";

    // 空窗、淡化与复核
    [ObservableProperty] private decimal? _maxPauseSeconds = 1.5m;
    [ObservableProperty] private bool _edgeFadeEnabled = true;
    [ObservableProperty] private double _edgeFadeSeconds = 0.5;
    [ObservableProperty] private bool _joinFadeEnabled = true;
    [ObservableProperty] private double _joinFadeSeconds = 0.3;
    [ObservableProperty] private decimal? _minExportClipSeconds = 3m;
    [ObservableProperty] private bool _reviewEnabled = true;
    [ObservableProperty] private int _reviewMaxPasses = 3;
    [ObservableProperty] private bool _generateProgramMenu = true;

    // 阶段 A 分析结果、时间轴可视化与分段试听状态
    [ObservableProperty] private SceneAnalysisResult? _currentAnalysis;
    [ObservableProperty] private bool _checkingSceneCache;
    private readonly string _cacheDirectory;
    [ObservableProperty] private double _timelineTotalDuration = 1.0;
    [ObservableProperty] private double _timelineZoom = 1.0;
    [ObservableProperty] private int _timelineRedrawVersion;
    [ObservableProperty] private string? _activePreviewSegmentId;
    [ObservableProperty] private string? _focusedSegmentId;
    [ObservableProperty] private string _transportTimecodeText = "00:00 / 00:00";
    [ObservableProperty] private bool _isPreviewPlaying;
    [ObservableProperty] private SegmentFilterMode _segmentFilterMode = SegmentFilterMode.All;
    [ObservableProperty] private string _segmentSearchText = string.Empty;
    [ObservableProperty] private string _selectionSummaryText = "导入素材并分析后可自由勾选保留场景";
    [ObservableProperty] private string _estimateDurationText = "—";
    [ObservableProperty] private string _estimateCountText = "等待分析";
    [ObservableProperty] private string _estimateOriginalText = string.Empty;
    [ObservableProperty] private string _estimateSavedText = string.Empty;
    [ObservableProperty] private double _estimatePercent;
    [ObservableProperty] private string _asmrSelectedDurationText = string.Empty;
    [ObservableProperty] private string _nonAsmrSelectedDurationText = "全部剪除";
    [ObservableProperty] private string _allSegmentsCountText = "全部 0";
    [ObservableProperty] private string _selectedSegmentsCountText = "保留 0";
    [ObservableProperty] private string _excludedSegmentsCountText = "剪除 0";
    [ObservableProperty] private string _uncertainSegmentsCountText = "待复听 0";
    [ObservableProperty] private string _activePreviewTitle = "左键点击波形试听，右键切换保留或剪除";
    [ObservableProperty] private bool _canExport;
    [ObservableProperty] private bool _isAnalyzeDrawerOpen;
    [ObservableProperty] private bool _isExportPopoverOpen;

    // 网络下载、镜像源与代理设置
    [ObservableProperty] private ModelDownloadMirror _selectedDownloadMirror = ModelDownloadMirror.OfficialHuggingFace;
    [ObservableProperty] private bool _proxyEnabled;
    [ObservableProperty] private string _proxyUrl = "http://127.0.0.1:7890";
    [ObservableProperty] private string _proxyTestStatus = string.Empty;
    [ObservableProperty] private bool _isDownloadingModels;

    // 跨平台 FFmpeg 运行时状态与统一风格缺失弹窗
    [ObservableProperty] private bool _isFfmpegReady;
    [ObservableProperty] private string _ffmpegStatusText = "正在检测本地 FFmpeg 组件…";
    [ObservableProperty] private string? _ffmpegPathToolTip;
    [ObservableProperty] private string _ffmpegPlatformLabel = string.Empty;
    [ObservableProperty] private string _ffmpegApproxSizeText = string.Empty;
    [ObservableProperty] private string? _ffmpegExecutablePath;
    [ObservableProperty] private bool _isDownloadingFfmpeg;
    [ObservableProperty] private double _ffmpegDownloadProgress;
    [ObservableProperty] private string _ffmpegDownloadDetailText = string.Empty;
    [ObservableProperty] private bool _isFfmpegPromptOpen;
    [ObservableProperty] private string _ffmpegPromptMessage = string.Empty;
    [ObservableProperty] private string _ffmpegPromptError = string.Empty;

    // 状态栏与环境摘要
    [ObservableProperty] private string _hardwareSummary = "正在检测显卡与本地模型…";
    [ObservableProperty] private string _sidebarGpuBadge = "显卡检测中";
    [ObservableProperty] private string _sidebarModelBadge = "模型检查中";
    [ObservableProperty] private bool _areRequiredModelsReady;
    [ObservableProperty] private string _validationMessage = string.Empty;

    // 居中任务进度弹窗状态（完整展示模型加载、当前执行步骤、阶段列表与实时动态日志）
    [ObservableProperty] private bool _isTaskModalMinimized;
    [ObservableProperty] private string _taskModalTitle = "正在处理任务";
    [ObservableProperty] private string _taskModalSubtitle = string.Empty;
    [ObservableProperty] private string _taskCurrentActionText = "正在初始化…";
    [ObservableProperty] private string _taskCurrentDetailText = string.Empty;
    public BulkObservableCollection<TaskProgressStepItem> TaskSteps { get; } = [];
    public ObservableCollection<string> TaskRecentLogs { get; } = [];
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _elapsedText = "00:00";
    [ObservableProperty] private string _statusText = "就绪";

    // 全局持久错误提示弹窗（与 FFmpeg 弹窗统一居中模态风格，附带排查建议与快捷跳转）
    [ObservableProperty] private string _errorAlertTitle = string.Empty;
    [ObservableProperty] private string _errorAlertSubtitle = string.Empty;
    [ObservableProperty] private string _errorAlertMessage = string.Empty;
    [ObservableProperty] private string _errorAlertHint = string.Empty;
    [ObservableProperty] private bool _errorAlertSuggestModelsPage;

    public BulkObservableCollection<SceneCategorySelectionItem> AsmrSceneCategories { get; } = [];
    public BulkObservableCollection<SceneCategorySelectionItem> NonAsmrSceneCategories { get; } = [];
    public BulkObservableCollection<SceneSegmentSelectionItem> TimelineSegments { get; } = [];
    public BulkObservableCollection<SceneSegmentSelectionItem> FilteredTimelineSegments { get; } = [];
    public ObservableCollection<JobExecutionReport> HistoryItems { get; } = [];
    public BulkObservableCollection<HardwareMetricCard> HardwareCards { get; } = [];
    public BulkObservableCollection<ComponentCheckItem> EnvironmentChecks { get; } = [];
    public BulkObservableCollection<ModelAssetRowViewModel> ModelAssets { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    public IReadOnlyList<RecognitionStrictness> AvailableStrictnessLevels { get; } = Enum.GetValues<RecognitionStrictness>();
    public IReadOnlyList<BoundaryRefinementMode> AvailableBoundaryModes { get; } = Enum.GetValues<BoundaryRefinementMode>();
    public IReadOnlyList<SpeechModelId> AvailableSpeechModels { get; } = Enum.GetValues<SpeechModelId>();
    public IReadOnlyList<ExecutionBackendPreference> AvailableDevices { get; } = Enum.GetValues<ExecutionBackendPreference>();
    public IReadOnlyList<OutputKind> AvailableOutputKinds { get; } = Enum.GetValues<OutputKind>();
    public IReadOnlyList<VideoCutMode> AvailableVideoCutModes { get; } = Enum.GetValues<VideoCutMode>();
    public IReadOnlyList<AudioOutputCodec> AvailableAudioCodecs { get; } = Enum.GetValues<AudioOutputCodec>();
    public IReadOnlyList<ModelDownloadMirror> AvailableDownloadMirrors { get; } = Enum.GetValues<ModelDownloadMirror>();
    public IReadOnlyList<string> AvailableLanguages { get; } = ["auto", "zh", "ja", "ko", "en"];

    public IReadOnlyList<string> PreviewSceneCapabilities { get; } = new[]
    {
        SceneCategory.EarCleaning, SceneCategory.EarLicking, SceneCategory.BreathMoan, SceneCategory.Whispering,
        SceneCategory.Heartbeat, SceneCategory.MouthClicks, SceneCategory.Brushing, SceneCategory.Crinkling, SceneCategory.Chatting
    }.Select(c => SceneCatalog.Get(c).DisplayName).ToArray();

    public IReadOnlyList<SceneCapabilityChip> AsmrCapabilities { get; } = SceneCatalog.All
        .Where(d => d.Group == SceneGroup.Asmr)
        .Select(d => new SceneCapabilityChip(d.DisplayName, new SolidColorBrush(SceneTimelineBar.GetCategoryColor(d.Category)), d.ShortDescription))
        .ToList();

    public IReadOnlyList<SceneCapabilityChip> NonAsmrCapabilities { get; } = SceneCatalog.All
        .Where(d => d.Group != SceneGroup.Asmr)
        .Select(d => new SceneCapabilityChip(d.DisplayName, new SolidColorBrush(SceneTimelineBar.GetCategoryColor(d.Category)), d.ShortDescription))
        .ToList();

    public string TotalSceneCountBadge => $"{SceneCatalog.All.Count} 类场景";
    public string EmptyStep1Text => $"智能识别 {SceneCatalog.All.Count} 类场景";
    public string AsmrCapabilitiesHeader => $"ASMR 触发音（{AsmrCapabilities.Count} 类 · 默认保留）";
    public string NonAsmrCapabilitiesHeader => $"非 ASMR 与待复听（{NonAsmrCapabilities.Count} 类 · 默认剪除）";

    // 页面与面包屑
    public bool IsWorkspacePage => SelectedPage == AppPage.Workspace;
    public bool IsHistoryPage => SelectedPage == AppPage.History;
    public bool IsEnvironmentPage => SelectedPage == AppPage.Environment;
    public bool IsSettingsPage => SelectedPage == AppPage.Settings;
    public bool IsLogsPage => SelectedPage == AppPage.Logs;
    public string CurrentPageTitle => SelectedPage switch
    {
        AppPage.Workspace => "智能剪辑",
        AppPage.History => "导出记录",
        AppPage.Environment => "模型与加速",
        AppPage.Settings => "设置",
        AppPage.Logs => "日志",
        _ => "智能剪辑"
    };

    // FFRE 分段控件选中状态
    public bool IsStrictnessRelaxed => SelectedStrictness == RecognitionStrictness.Relaxed;
    public bool IsStrictnessBalanced => SelectedStrictness == RecognitionStrictness.Balanced;
    public bool IsStrictnessStrict => SelectedStrictness == RecognitionStrictness.Strict;
    public string StrictnessHintText => SelectedStrictness switch
    {
        RecognitionStrictness.Relaxed => "宽松：保留更多轻柔触发音与短段，不做激进前导收切",
        RecognitionStrictness.Strict => "严格：提高触发音门槛并合并密集杂谈，优先保障纯净度",
        _ => "均衡：结合上下文语气预判在低音量谷值平滑收切（推荐）"
    };

    public bool IsBoundarySmooth => SelectedBoundaryMode == BoundaryRefinementMode.NaturalSmooth;
    public bool IsBoundaryClean => SelectedBoundaryMode == BoundaryRefinementMode.StrictClean;
    public bool IsBoundaryExact => SelectedBoundaryMode == BoundaryRefinementMode.Exact;

    public bool IsOutputAuto => SelectedOutputKind == OutputKind.Auto;
    public bool IsOutputAudio => SelectedOutputKind == OutputKind.AudioOnly;
    public bool IsOutputVideo => SelectedOutputKind == OutputKind.Video;

    public bool IsVideoCopy => SelectedVideoCutMode == VideoCutMode.Copy;
    public bool IsVideoPrecise => SelectedVideoCutMode == VideoCutMode.Precise;

    public bool IsMirrorOfficial => SelectedDownloadMirror == ModelDownloadMirror.OfficialHuggingFace;
    public bool IsMirrorCn => SelectedDownloadMirror == ModelDownloadMirror.HfMirrorCn;

    public bool IsFilterAllSegments => SegmentFilterMode == SegmentFilterMode.All;
    public bool IsFilterSelectedOnly => SegmentFilterMode == SegmentFilterMode.Selected;
    public bool IsFilterExcludedOnly => SegmentFilterMode == SegmentFilterMode.Excluded;
    public bool IsFilterUncertainOnly => SegmentFilterMode == SegmentFilterMode.Uncertain;

    public bool IsZoom1x => Math.Abs(TimelineZoom - 1.0) < 0.01;
    public bool IsZoom2x => Math.Abs(TimelineZoom - 2.0) < 0.01;
    public bool IsZoom4x => Math.Abs(TimelineZoom - 4.0) < 0.01;

    public bool VideoCutEnabled => SelectedOutputKind != OutputKind.AudioOnly;
    public bool HasValidationMessage => !string.IsNullOrWhiteSpace(ValidationMessage);
    public string PlayTransportButtonText => IsPreviewPlaying ? "停止试听" : "试听当前段";

    public string AnalyzeSummaryPillText
    {
        get
        {
            var strictShort = SelectedStrictness switch
            {
                RecognitionStrictness.Relaxed => "宽松",
                RecognitionStrictness.Strict => "严格",
                _ => "均衡"
            };
            var speechLabel = EnumDisplayConverter.Instance.Convert(SelectedSpeechModel, typeof(string), null, System.Globalization.CultureInfo.CurrentUICulture)?.ToString()
                              ?? SelectedSpeechModel.ToString();
            return $"{strictShort} · {speechLabel} · {(EnableContextAnticipation ? "语气预判开" : "语气预判关")}";
        }
    }

    public string ExportPopoverSummaryText
    {
        get
        {
            var boundaryShort = SelectedBoundaryMode switch
            {
                BoundaryRefinementMode.StrictClean => "严苛净切",
                BoundaryRefinementMode.Exact => "精准原界",
                _ => "自然平滑"
            };
            var parts = new List<string> { boundaryShort };
            if (ReviewEnabled) parts.Add("复核");
            if (GenerateProgramMenu) parts.Add("节目单");
            return string.Join(" · ", parts);
        }
    }

    public string DetectedLanguageBadgeText
    {
        get
        {
            var raw = CurrentAnalysis?.DetectedLanguage ?? SelectedLanguage;
            var langDisplay = EnumDisplayConverter.Instance.Convert(raw, typeof(string), null, System.Globalization.CultureInfo.CurrentUICulture)?.ToString() ?? raw;
            return $"已缓存 · {langDisplay}";
        }
    }

    // 媒体、状态与主操作状态
    public bool HasAnalysis => CurrentAnalysis is not null;
    public bool HasHistory => HistoryItems.Count > 0;
    public bool HasInputMedia => !string.IsNullOrWhiteSpace(InputMediaPath);
    public bool IsEmptyWorkspaceState => !HasInputMedia && !HasAnalysis;
    public bool IsLoadedPreAnalysisState => HasInputMedia && !HasAnalysis;
    public bool ShowBreadcrumbMedia => IsWorkspacePage && HasInputMedia;
    public string InputFileName => HasInputMedia ? Path.GetFileName(InputMediaPath) : string.Empty;
    public string InputFileDirectory => HasInputMedia ? (Path.GetDirectoryName(InputMediaPath) ?? string.Empty) : string.Empty;
    public string InputMediaBadge => HasInputMedia && VideoExtensions.Contains(Path.GetExtension(InputMediaPath)) ? "视频" : "音频";
    public string InputMediaMetaLine
    {
        get
        {
            var hasSize = !string.IsNullOrEmpty(InputFileSizeText);
            var hasDir = !string.IsNullOrEmpty(InputFileDirectory);
            if (hasSize && hasDir) return $"{InputFileSizeText} · {InputFileDirectory}";
            return hasSize ? InputFileSizeText : InputFileDirectory;
        }
    }

    public string LogCountBadge => $"{LogLines.Count}";
    public string AsmrCategoryCountText => $"{AsmrSceneCategories.Count}";
    public string NonAsmrCategoryCountText => $"{NonAsmrSceneCategories.Count}";

    private bool PreparingAnalysisDependencies => IsDownloadingModels && (!IsFfmpegReady || !AreRequiredModelsReady);
    private bool AnalysisIdle => !IsBusy && HasInputMedia && !CheckingSceneCache;
    public bool CanStartAnalysis => AnalysisIdle && !PreparingAnalysisDependencies;
    public bool CanStartSupplement => AnalysisIdle && (!IsDownloadingModels || (IsFfmpegReady &&
        ModelAssets.Any(row => row.ComponentId == ModelComponentIds.ClapHtsat && row.IsReady)));
    public bool CanSupplementScenes => CurrentAnalysis is { CatalogRevision: < SceneSupplement.CurrentRevision };
    public string AnalysisStartLabel => CheckingSceneCache ? "正在检查分析缓存…"
        : PreparingAnalysisDependencies ? "正在准备分析组件…" : "开始场景分析";
    public bool CanExportNow => !IsBusy && CanExport;
    public bool IsTaskProgressModalVisible => IsBusy && !IsTaskModalMinimized;
    public bool IsTaskMinimizedBannerVisible => IsBusy && IsTaskModalMinimized;
    public bool HasTaskCurrentDetail => !string.IsNullOrWhiteSpace(TaskCurrentDetailText);
    public bool HasTaskRecentLogs => TaskRecentLogs.Count > 0;
    public bool HasErrorAlert => !string.IsNullOrWhiteSpace(ErrorAlertMessage);
    public bool HasErrorAlertHint => !string.IsNullOrWhiteSpace(ErrorAlertHint);
    public bool HasFfmpegPromptError => !string.IsNullOrWhiteSpace(FfmpegPromptError);
    public string FfmpegReadyBadge => IsFfmpegReady ? "已就绪" : "待下载";
    public string FfmpegActionButtonText => IsDownloadingFfmpeg ? "下载中…" : (IsFfmpegReady ? "已就绪" : "下载 FFmpeg");
    public string FfmpegPromptPrimaryButtonText => IsDownloadingFfmpeg ? "下载中…" : "立即下载";
    public bool CanDownloadFfmpeg => !IsDownloadingFfmpeg && !IsDownloadingModels && !IsFfmpegReady;
    public string FfmpegProxyStatusText => ProxyEnabled
        ? $"代理下载 · {ProxyUrl}"
        : "直连下载 · 如网络受限可先开启代理";
    public bool ShowModelsMissingDot => !AreRequiredModelsReady || !IsFfmpegReady;

    public MainWindowViewModel(
        IWorkerClient? workerClient = null,
        IPlatformDialogService? dialogService = null,
        IAppStateStore? stateStore = null,
        IAudioPreviewService? audioPreview = null,
        Func<bool, string?, ModelDownloadManager>? downloadManagerFactory = null,
        string? ffmpegInstallDirectory = null,
        bool probeSystemPathForFfmpeg = true,
        string? cacheDirectory = null)
    {
        _cacheDirectory = Path.GetFullPath(cacheDirectory ?? "data/cache", AppContext.BaseDirectory);
        _selectionTimer.Tick += (_, _) => FlushSelection();
        _workerClient = workerClient ?? new WorkerProcessClient();
        _dialogService = dialogService ?? new HeadlessPlatformDialogService();
        _stateStore = stateStore ?? new InMemoryAppStateStore();
        _audioPreview = audioPreview ?? new NoOpAudioPreviewService();
        _downloadManagerFactory = downloadManagerFactory ?? ((enabled, url) => new ModelDownloadManager(enabled, url));
        _ffmpegInstallDirectory = string.IsNullOrWhiteSpace(ffmpegInstallDirectory)
            ? FfmpegRuntimeDownloader.GetManagedInstallDirectory()
            : Path.GetFullPath(ffmpegInstallDirectory);
        _ffmpegBaseDirectory = string.IsNullOrWhiteSpace(ffmpegInstallDirectory)
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetDirectoryName(_ffmpegInstallDirectory));
        _probeSystemPathForFfmpeg = probeSystemPathForFfmpeg;

        var pkg = FfmpegRuntimeDownloader.ResolveCurrentPlatformPackage();
        FfmpegPlatformLabel = pkg.DisplayLabel;
        FfmpegApproxSizeText = pkg.ApproxSizeText;

        TaskRecentLogs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasTaskRecentLogs));
        _audioPreview.PlaybackStateChanged += OnPreviewPlaybackStateChanged;

        _suppressEnvironmentRefresh = true;
        try
        {
            LoadPersistedState();
        }
        finally
        {
            _suppressEnvironmentRefresh = false;
        }

        // 先以纯内存元数据渲染初始卡片（0ms 零阻塞），再在后台线程异步探测 GPU 驱动与本地模型目录
        SeedInitialEnvironmentPlaceholders();
        _ = RefreshEnvironmentCoreAsync(forceHardwareReprobe: true);
        AppendLog("ASCliper 初始化完成，正在后台检测显卡与本地模型状态…");
    }

    private void LoadPersistedState()
    {
        var saved = _stateStore.LoadPreferences();
        if (saved is not null)
        {
            var s = saved.Settings;
            SelectedLanguage = s.Language;
            SelectedDevice = s.Device;
            SelectedSpeechModel = s.SpeechModel;
            SelectedReviewModel = s.ReviewModel;
            SelectedStrictness = s.Strictness;
            EnableContextAnticipation = s.EnableContextAnticipation;
            ContextPreSeconds = (decimal)s.ContextPreSeconds;
            ContextPostSeconds = (decimal)s.ContextPostSeconds;
            DenseChatMergeGapSeconds = (decimal)s.DenseChatMergeGapSeconds;
            ReviewEnabled = s.ReviewEnabled;
            ReviewMaxPasses = s.ReviewMaxPasses;
            GenerateProgramMenu = s.GenerateProgramMenu;
            SelectedBoundaryMode = s.BoundaryMode;
            MaxPauseSeconds = (decimal)s.MaxPauseSeconds;
            EdgeFadeEnabled = s.EdgeFadeEnabled;
            EdgeFadeSeconds = s.EdgeFadeSeconds;
            JoinFadeEnabled = s.JoinFadeEnabled;
            JoinFadeSeconds = s.JoinFadeSeconds;
            MinExportClipSeconds = (decimal)s.MinExportClipSeconds;
            SelectedOutputKind = s.OutputKind;
            SelectedVideoCutMode = s.VideoCutMode;
            SelectedAudioCodec = s.AudioOutputCodec;
            ProxyEnabled = s.ProxyEnabled;
            ProxyUrl = string.IsNullOrWhiteSpace(s.ProxyUrl) ? "http://127.0.0.1:7890" : s.ProxyUrl;
            ModelsDirectory = string.IsNullOrWhiteSpace(s.ModelsDirectory) ? "models" : s.ModelsDirectory;
            if (!string.IsNullOrWhiteSpace(saved.OutputDirectory))
                OutputDirectory = saved.OutputDirectory;
            SelectedDownloadMirror = saved.DownloadMirror;
            IsDarkTheme = saved.IsDarkTheme;
        }

        foreach (var item in _stateStore.LoadHistory())
        {
            HistoryItems.Add(item);
        }

        OnPropertyChanged(nameof(HasHistory));
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        SavePreferencesSilent();
    }

    private void SavePreferencesSilent() => _ = SavePreferencesAsync();

    private Task SavePreferencesAsync()
    {
        // Keep relative settings portable while resolving them against the executable for all I/O.
        var settings = BuildCurrentSettings() with { ModelsDirectory = ModelsDirectory };
        var snapshot = new AppPreferencesSnapshot(settings, OutputDirectory, SelectedDownloadMirror, IsDarkTheme);
        return EnqueuePersistenceAsync(() => _stateStore.SavePreferences(snapshot));
    }

    private Task SaveHistoryAsync()
    {
        var snapshot = HistoryItems.ToList();
        return EnqueuePersistenceAsync(() => _stateStore.SaveHistory(snapshot));
    }

    private Task EnqueuePersistenceAsync(Action work) =>
        Task.Run(async () =>
        {
            if (_disposed) return;
            await _persistenceLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_disposed) work();
            }
            catch
            {
                // 非致命状态持久化异常不阻断主流程
            }
            finally
            {
                _persistenceLock.Release();
            }
        });

    [RelayCommand]
    public void SavePreferences()
    {
        SavePreferencesSilent();
        StatusText = "设置已保存";
    }

    // 分段控件与弹层命令
    [RelayCommand] private void SetStrictness(RecognitionStrictness value) => SelectedStrictness = value;
    [RelayCommand] private void SetBoundaryMode(BoundaryRefinementMode value) => SelectedBoundaryMode = value;
    [RelayCommand] private void SetOutputKind(OutputKind value) => SelectedOutputKind = value;
    [RelayCommand] private void SetVideoCutMode(VideoCutMode value) => SelectedVideoCutMode = value;
    [RelayCommand] private void SetDownloadMirror(ModelDownloadMirror value) => SelectedDownloadMirror = value;
    [RelayCommand] private void SetFilterAllSegments() => SegmentFilterMode = SegmentFilterMode.All;
    [RelayCommand] private void SetFilterSelectedOnly() => SegmentFilterMode = SegmentFilterMode.Selected;
    [RelayCommand] private void SetFilterExcludedOnly() => SegmentFilterMode = SegmentFilterMode.Excluded;
    [RelayCommand] private void SetFilterUncertainOnly() => SegmentFilterMode = SegmentFilterMode.Uncertain;
    [RelayCommand] private void ToggleAnalyzeDrawer()
    {
        IsExportPopoverOpen = false;
        IsAnalyzeDrawerOpen = !IsAnalyzeDrawerOpen;
    }

    [RelayCommand] private void ToggleExportPopover()
    {
        IsAnalyzeDrawerOpen = false;
        IsExportPopoverOpen = !IsExportPopoverOpen;
    }

    [RelayCommand] private void SetTimelineZoom(double zoom) => TimelineZoom = Math.Clamp(zoom, 1.0, 4.0);

    public void CloseOverlays()
    {
        IsAnalyzeDrawerOpen = false;
        IsExportPopoverOpen = false;
    }

    partial void OnTimelineZoomChanged(double value)
    {
        OnPropertyChanged(nameof(IsZoom1x));
        OnPropertyChanged(nameof(IsZoom2x));
        OnPropertyChanged(nameof(IsZoom4x));
        TimelineRedrawVersion++;
    }

    partial void OnFocusedSegmentIdChanged(string? value) => TimelineRedrawVersion++;

    partial void OnIsBusyChanged(bool value)
    {
        if (!value)
        {
            IsTaskModalMinimized = false;
        }
        NotifyAnalysisAvailability();
        OnPropertyChanged(nameof(CanExportNow));
        OnPropertyChanged(nameof(IsTaskProgressModalVisible));
        OnPropertyChanged(nameof(IsTaskMinimizedBannerVisible));
    }

    partial void OnIsTaskModalMinimizedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTaskProgressModalVisible));
        OnPropertyChanged(nameof(IsTaskMinimizedBannerVisible));
    }

    partial void OnTaskCurrentDetailTextChanged(string value) => OnPropertyChanged(nameof(HasTaskCurrentDetail));

    partial void OnErrorAlertMessageChanged(string value) => OnPropertyChanged(nameof(HasErrorAlert));
    partial void OnErrorAlertHintChanged(string value) => OnPropertyChanged(nameof(HasErrorAlertHint));
    partial void OnFfmpegPromptErrorChanged(string value) => OnPropertyChanged(nameof(HasFfmpegPromptError));
    partial void OnProxyEnabledChanged(bool value) => OnPropertyChanged(nameof(FfmpegProxyStatusText));
    partial void OnProxyUrlChanged(string value) => OnPropertyChanged(nameof(FfmpegProxyStatusText));
    partial void OnAreRequiredModelsReadyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowModelsMissingDot));
        NotifyAnalysisAvailability();
    }

    private void NotifyAnalysisAvailability()
    {
        OnPropertyChanged(nameof(CanStartAnalysis));
        OnPropertyChanged(nameof(CanStartSupplement));
        OnPropertyChanged(nameof(AnalysisStartLabel));
    }

    partial void OnIsFfmpegReadyChanged(bool value)
    {
        NotifyAnalysisAvailability();
        OnPropertyChanged(nameof(FfmpegReadyBadge));
        OnPropertyChanged(nameof(FfmpegActionButtonText));
        OnPropertyChanged(nameof(CanDownloadFfmpeg));
        OnPropertyChanged(nameof(ShowModelsMissingDot));
    }

    partial void OnIsDownloadingFfmpegChanged(bool value)
    {
        OnPropertyChanged(nameof(FfmpegActionButtonText));
        OnPropertyChanged(nameof(FfmpegPromptPrimaryButtonText));
        OnPropertyChanged(nameof(CanDownloadFfmpeg));
    }

    partial void OnIsDownloadingModelsChanged(bool value)
    {
        NotifyAnalysisAvailability();
        OnPropertyChanged(nameof(CanDownloadFfmpeg));
    }

    public void OpenFfmpegMissingPrompt()
    {
        DismissErrorAlert();
        FfmpegPromptError = string.Empty;
        FfmpegPromptMessage = "音视频分析、试听与导出需要 FFmpeg，点击立即下载即可自动配置。";
        IsFfmpegPromptOpen = true;
    }

    [RelayCommand]
    public void CloseFfmpegPrompt()
    {
        if (IsDownloadingFfmpeg)
        {
            CancelModelDownload();
        }

        FfmpegPromptError = string.Empty;
        IsFfmpegPromptOpen = false;
    }

    [RelayCommand]
    private void OpenProxySettingsFromFfmpegPrompt()
    {
        IsFfmpegPromptOpen = false;
        SelectedPage = AppPage.Settings;
    }

    [RelayCommand]
    private void OpenLogsFromFfmpegPrompt()
    {
        IsFfmpegPromptOpen = false;
        SelectedPage = AppPage.Logs;
    }

    public void ShowErrorAlert(string title, string message)
    {
        var cleanMsg = string.IsNullOrWhiteSpace(message) ? "发生未知错误，请查看日志了解详情。" : message.Trim();
        var lower = cleanMsg.ToLowerInvariant();

        var isFfmpegIssue = lower.Contains("ffmpeg") || lower.Contains("avcodec");
        if (isFfmpegIssue && (!IsFfmpegReady || lower.Contains("未找到") || lower.Contains("not found")))
        {
            OpenFfmpegMissingPrompt();
            return;
        }

        var isModelIssue = lower.Contains("模型")
                           || lower.Contains(".onnx")
                           || lower.Contains("ggml")
                           || lower.Contains("ast audioset")
                           || lower.Contains("model")
                           || lower.Contains("silero")
                           || lower.Contains("clap")
                           || lower.Contains("whisper")
                           || lower.Contains("qwen");
        var isMissingModel = isModelIssue && (lower.Contains("未安装") || lower.Contains("模型文件不完整")
            || lower.Contains("缺少模型") || lower.Contains("模型文件不存在"));
        var isWorkerIssue = lower.Contains("worker");

        ErrorAlertTitle = title;
        ErrorAlertSubtitle = isMissingModel
            ? "缺少本地离线识别模型"
            : isModelIssue ? "模型操作失败"
            : isWorkerIssue
                ? "后台分析进程异常"
                : isFfmpegIssue
                    ? "音视频组件调用异常"
                    : "操作未完成，可查看详情或日志";
        ErrorAlertMessage = isMissingModel ? StripPathSuffixFromModelError(cleanMsg) : cleanMsg;
        ErrorAlertSuggestModelsPage = isMissingModel;
        ErrorAlertHint = isFfmpegIssue
            ? "建议前往「模型」页重新检测或下载 FFmpeg 组件"
            : isMissingModel
                ? "前往「模型」页可一键补齐缺失的本地离线模型"
                : isWorkerIssue
                    ? "请确认 ASCliper.Worker 与主程序位于同一目录"
                    : "可点击左下角「查看日志」获取完整执行记录";
    }

    private static string StripPathSuffixFromModelError(string message)
    {
        var sepIndex = message.IndexOf('：');
        if (sepIndex < 0) sepIndex = message.IndexOf(':');
        if (sepIndex <= 0 || sepIndex >= message.Length - 1)
            return message;

        var prefix = message[..sepIndex].Trim();
        var suffix = message[(sepIndex + 1)..].Trim();
        var looksLikePath = suffix.Contains('\\')
                            || suffix.Contains('/')
                            || (suffix.Length >= 2 && char.IsLetter(suffix[0]) && suffix[1] == ':');
        if (!looksLikePath)
            return message;

        return prefix;
    }

    [RelayCommand]
    public void DismissErrorAlert()
    {
        ErrorAlertTitle = string.Empty;
        ErrorAlertSubtitle = string.Empty;
        ErrorAlertMessage = string.Empty;
        ErrorAlertHint = string.Empty;
        ErrorAlertSuggestModelsPage = false;
    }

    [RelayCommand]
    private void OpenLogsFromAlert()
    {
        DismissErrorAlert();
        SelectedPage = AppPage.Logs;
    }

    [RelayCommand]
    private void OpenModelsFromAlert()
    {
        DismissErrorAlert();
        SelectedPage = AppPage.Environment;
    }

    [RelayCommand]
    private async Task CopyErrorAlertAsync()
    {
        if (!HasErrorAlert) return;
        var text = string.IsNullOrWhiteSpace(ErrorAlertTitle)
            ? ErrorAlertMessage
            : $"{ErrorAlertTitle}\n{ErrorAlertMessage}";
        await _dialogService.CopyTextToClipboardAsync(text);
    }

    partial void OnSelectedStrictnessChanged(RecognitionStrictness value)
    {
        OnPropertyChanged(nameof(IsStrictnessRelaxed));
        OnPropertyChanged(nameof(IsStrictnessBalanced));
        OnPropertyChanged(nameof(IsStrictnessStrict));
        OnPropertyChanged(nameof(StrictnessHintText));
        OnPropertyChanged(nameof(AnalyzeSummaryPillText));
    }

    partial void OnEnableContextAnticipationChanged(bool value) => OnPropertyChanged(nameof(AnalyzeSummaryPillText));

    partial void OnSelectedBoundaryModeChanged(BoundaryRefinementMode value)
    {
        OnPropertyChanged(nameof(IsBoundarySmooth));
        OnPropertyChanged(nameof(IsBoundaryClean));
        OnPropertyChanged(nameof(IsBoundaryExact));
        OnPropertyChanged(nameof(ExportPopoverSummaryText));
        if (HasAnalysis) RecalculateSelectionSummary();
    }

    partial void OnMinExportClipSecondsChanged(decimal? value)
    {
        if (HasAnalysis) RecalculateSelectionSummary();
    }

    partial void OnReviewEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ExportPopoverSummaryText));
        if (!_suppressEnvironmentRefresh) ReprojectEnvironmentFromCache();
    }
    partial void OnGenerateProgramMenuChanged(bool value) => OnPropertyChanged(nameof(ExportPopoverSummaryText));

    partial void OnSelectedOutputKindChanged(OutputKind value)
    {
        OnPropertyChanged(nameof(IsOutputAuto));
        OnPropertyChanged(nameof(IsOutputAudio));
        OnPropertyChanged(nameof(IsOutputVideo));
        OnPropertyChanged(nameof(VideoCutEnabled));
    }

    partial void OnSelectedVideoCutModeChanged(VideoCutMode value)
    {
        OnPropertyChanged(nameof(IsVideoCopy));
        OnPropertyChanged(nameof(IsVideoPrecise));
    }

    partial void OnSelectedDownloadMirrorChanged(ModelDownloadMirror value)
    {
        OnPropertyChanged(nameof(IsMirrorOfficial));
        OnPropertyChanged(nameof(IsMirrorCn));
    }

    partial void OnInputFileSizeTextChanged(string value) => OnPropertyChanged(nameof(InputMediaMetaLine));

    partial void OnInputMediaPathChanged(string value)
    {
        FlushSelection();
        _hasSavedOrEditedSelection = false;
        SelectionStatus = SelectionHint;
        var version = ++_inputVersion;
        DismissErrorAlert();
        StopAudioPreview();
        CurrentAnalysis = null;
        InputFileSizeText = string.Empty;
        TimelineTotalDuration = 1;
        TimelineSegments.Clear();
        FilteredTimelineSegments.Clear();
        AsmrSceneCategories.Clear();
        NonAsmrSceneCategories.Clear();
        RecalculateSelectionSummary();
        OnPropertyChanged(nameof(AsmrCategoryCountText));
        OnPropertyChanged(nameof(NonAsmrCategoryCountText));
        OnPropertyChanged(nameof(HasInputMedia));
        OnPropertyChanged(nameof(IsEmptyWorkspaceState));
        OnPropertyChanged(nameof(IsLoadedPreAnalysisState));
        OnPropertyChanged(nameof(ShowBreadcrumbMedia));
        OnPropertyChanged(nameof(InputFileName));
        OnPropertyChanged(nameof(InputFileDirectory));
        OnPropertyChanged(nameof(InputMediaBadge));
        OnPropertyChanged(nameof(InputMediaMetaLine));
        NotifyAnalysisAvailability();

        CheckingSceneCache = !string.IsNullOrWhiteSpace(value);
        if (CheckingSceneCache)
        {
            _ = RestoreAnalysisAsync(value, version);
            // 异步探测文件大小，防止慢速机械盘或网盘同步目录阻塞 UI 线程
            _ = Task.Run(() => FormatFileSizeSafe(value)).ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || string.IsNullOrEmpty(t.Result)) return;
                var sizeText = t.Result;
                DispatchUi(() =>
                {
                    if (!_disposed && version == _inputVersion && string.Equals(InputMediaPath, value, StringComparison.Ordinal))
                    {
                        InputFileSizeText = sizeText;
                    }
                });
            }, TaskScheduler.Default);
        }
    }

    partial void OnCheckingSceneCacheChanged(bool value) => NotifyAnalysisAvailability();

    private async Task RestoreAnalysisAsync(string input, long version)
    {
        SceneAnalysisResult? cached = null;
        SceneSelectionSnapshot? saved = null;
        string? failure = null;
        try
        {
            // 快速切回上一份素材时，等刚排队的最后一次勾选写完再读取。
            await _selectionWrite;
            cached = await Task.Run(() => TaskCacheManager.RestoreForMediaAsync(input, _cacheDirectory));
            if (cached is not null)
                saved = await Task.Run(() => SceneSelectionStore.Load(_cacheDirectory, cached.MediaFingerprint));
        }
        catch (Exception ex) { failure = ex.Message; }
        DispatchUi(() =>
        {
            if (_disposed || version != _inputVersion) return;
            CheckingSceneCache = false;
            if (failure is not null)
                AppendLog(cached is null ? $"未能读取场景缓存：{failure}" : $"未能读取勾选记录，已使用默认选择：{failure}");
            if (cached is null || HasAnalysis || IsBusy) return;
            ApplyAnalysisResult(cached, false, saved);
            if (failure is not null) SelectionStatus = "勾选读取失败，已用默认值";
            StatusText = $"已恢复 {cached.Segments.Count:N0} 个场景片段" + (CanSupplementScenes ? " · 可仅补跑 4 个新增类别" : "");
            AppendLog(StatusText);
        });
    }

    partial void OnCanExportChanged(bool value) => OnPropertyChanged(nameof(CanExportNow));
    partial void OnValidationMessageChanged(string value) => OnPropertyChanged(nameof(HasValidationMessage));

    public bool ShowOnlySelectedSegments
    {
        get => SegmentFilterMode == SegmentFilterMode.Selected;
        set
        {
            if (value != ShowOnlySelectedSegments)
                SegmentFilterMode = value ? SegmentFilterMode.Selected : SegmentFilterMode.All;
        }
    }

    partial void OnSegmentFilterModeChanged(SegmentFilterMode value)
    {
        OnPropertyChanged(nameof(ShowOnlySelectedSegments));
        OnPropertyChanged(nameof(IsFilterAllSegments));
        OnPropertyChanged(nameof(IsFilterSelectedOnly));
        OnPropertyChanged(nameof(IsFilterExcludedOnly));
        OnPropertyChanged(nameof(IsFilterUncertainOnly));
        RebuildFilteredSegments();
    }

    partial void OnSegmentSearchTextChanged(string value) => RebuildFilteredSegments();

    partial void OnSelectedPageChanged(AppPage value)
    {
        CloseOverlays();
        OnPropertyChanged(nameof(IsWorkspacePage));
        OnPropertyChanged(nameof(IsHistoryPage));
        OnPropertyChanged(nameof(IsEnvironmentPage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsLogsPage));
        OnPropertyChanged(nameof(CurrentPageTitle));
        OnPropertyChanged(nameof(ShowBreadcrumbMedia));
    }

    partial void OnCurrentAnalysisChanged(SceneAnalysisResult? value)
    {
        OnPropertyChanged(nameof(CanSupplementScenes));
        OnPropertyChanged(nameof(HasAnalysis));
        OnPropertyChanged(nameof(IsEmptyWorkspaceState));
        OnPropertyChanged(nameof(IsLoadedPreAnalysisState));
        OnPropertyChanged(nameof(DetectedLanguageBadgeText));
        if (value is null)
        {
            CanExport = false;
            EstimateDurationText = "—";
            EstimateCountText = "等待分析";
            EstimateOriginalText = string.Empty;
            EstimateSavedText = string.Empty;
            EstimatePercent = 0;
            FocusedSegmentId = null;
            TransportTimecodeText = "00:00 / 00:00";
            ActivePreviewTitle = "左键点击波形试听，右键切换保留或剪除";
        }
    }

    partial void OnSelectedSpeechModelChanged(SpeechModelId value)
    {
        OnPropertyChanged(nameof(AnalyzeSummaryPillText));
        if (!_suppressEnvironmentRefresh) ReprojectEnvironmentFromCache();
    }

    partial void OnSelectedReviewModelChanged(SpeechModelId value)
    {
        if (!_suppressEnvironmentRefresh) ReprojectEnvironmentFromCache();
    }

    partial void OnSelectedDeviceChanged(ExecutionBackendPreference value)
    {
        if (!_suppressEnvironmentRefresh) ReprojectEnvironmentFromCache();
    }

    partial void OnModelsDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(ResolvedModelsDirectory));
        if (!_suppressEnvironmentRefresh) _ = RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
    }

    public string ResolvedModelsDirectory => Path.GetFullPath(
        string.IsNullOrWhiteSpace(ModelsDirectory) ? "models" : ModelsDirectory.Trim(), AppContext.BaseDirectory);

    public void AcceptDroppedMediaFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _ = Task.Run(() => File.Exists(filePath)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || !t.Result) return;
            DispatchUi(() =>
            {
                if (_disposed) return;
                InputMediaPath = filePath;
                SelectedPage = AppPage.Workspace;
                StatusText = $"已载入素材：{Path.GetFileName(filePath)}";
                AppendLog($"导入素材：{filePath}");
            });
        }, TaskScheduler.Default);
    }

    [RelayCommand]
    private void ClearInputMedia()
    {
        InputMediaPath = string.Empty;
        StatusText = "已清空当前素材";
    }

    [RelayCommand]
    public async Task PickInputMediaAsync()
    {
        var picked = await _dialogService.PickInputMediaFileAsync();
        if (!string.IsNullOrWhiteSpace(picked))
        {
            InputMediaPath = picked;
            StatusText = $"已载入素材：{Path.GetFileName(picked)}";
            AppendLog($"导入素材：{picked}");
        }
    }

    [RelayCommand]
    public async Task PickOutputDirectoryAsync()
    {
        var picked = await _dialogService.PickFolderAsync("选择输出文件夹", OutputDirectory);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            OutputDirectory = picked;
            await SavePreferencesAsync();
        }
    }

    [RelayCommand]
    private Task OpenOutputDirectoryAsync() => OpenInExplorerAsync(OutputDirectory);

    [RelayCommand]
    public async Task PickModelsDirectoryAsync()
    {
        try
        {
            var picked = await _dialogService.PickFolderAsync("选择本地模型文件夹", ResolvedModelsDirectory);
            if (string.IsNullOrWhiteSpace(picked)) return;
            ModelsDirectory = picked;
            await SavePreferencesAsync();
        }
        catch (Exception ex)
        {
            ShowErrorAlert("选择模型目录失败", ex.Message);
        }
    }

    [RelayCommand]
    private Task OpenModelsDirectoryAsync() => OpenInExplorerAsync(ResolvedModelsDirectory);

    [RelayCommand]
    private Task OpenHistoryFolderAsync(JobExecutionReport? report) => OpenInExplorerAsync(report?.OutputDirectory);

    [RelayCommand]
    private Task SelectHistoryFileAsync(JobExecutionReport? report) => OpenInExplorerAsync(report?.OutputPath, selectFile: true);

    private async Task OpenInExplorerAsync(string? path, bool selectFile = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { await _dialogService.OpenInExplorerAsync(path, selectFile); }
        catch (Exception ex) { ShowErrorAlert("打开所在目录失败", ex.Message); }
    }

    [RelayCommand]
    private void ClearHistory()
    {
        HistoryItems.Clear();
        _ = SaveHistoryAsync();
        OnPropertyChanged(nameof(HasHistory));
    }

    public void LoadAnalysisResult(SceneAnalysisResult analysis, bool preserveSelection = false) =>
        ApplyAnalysisResult(analysis, preserveSelection, null);

    private void ApplyAnalysisResult(SceneAnalysisResult analysis, bool preserveSelection, SceneSelectionSnapshot? saved)
    {
        preserveSelection &= CurrentAnalysis?.MediaFingerprint == analysis.MediaFingerprint;
        if (!preserveSelection)
        {
            FlushSelection();
            _selectionVersion++;
            _hasSavedOrEditedSelection = saved is not null;
            SelectionStatus = saved is null ? SelectionHint : "已恢复上次勾选";
        }
        var previous = preserveSelection ? TimelineSegments.ToDictionary(i => i.Segment.Id) : null;
        var categories = preserveSelection ? AsmrSceneCategories.Concat(NonAsmrSceneCategories)
            .ToDictionary(c => c.Category, c => c.IsSelected) : saved?.Categories;
        StopAudioPreview();
        CurrentAnalysis = analysis;
        TimelineTotalDuration = Math.Max(1.0, analysis.TotalDurationSeconds);

        var asmrCategories = new List<SceneCategorySelectionItem>();
        var nonAsmrCategories = new List<SceneCategorySelectionItem>();
        foreach (var summary in analysis.SummarizeByCategory())
        {
            var selected = categories?.GetValueOrDefault(summary.Category, summary.DefaultSelected) ?? summary.DefaultSelected;
            var item = new SceneCategorySelectionItem(summary, selected, OnCategorySelectionChanged);
            if (summary.Group == SceneGroup.Asmr)
                asmrCategories.Add(item);
            else
                nonAsmrCategories.Add(item);
        }

        var timelineItems = new List<SceneSegmentSelectionItem>(analysis.Segments.Count);
        foreach (var seg in analysis.Segments.OrderBy(s => s.Start))
        {
            var defaultSelected = SceneCatalog.Get(seg.Category).DefaultSelected;
            var old = previous?.GetValueOrDefault(seg.Id);
            var choice = saved?.Overrides.GetValueOrDefault(seg.Id);
            // 完整重分析可能重用编号，边界不同就不能套用原片段的选择。
            if (old is not null && (old.Segment.Start != seg.Start || old.Segment.End != seg.End)) old = null;
            if (choice is not null && (choice.Start != seg.Start || choice.End != seg.End)) choice = null;
            var categorySelected = categories?.GetValueOrDefault(seg.Category, defaultSelected) ?? defaultSelected;
            // 未手动干预的待确认片段改判后跟随新类别，保留逐段操作和用户修改过的类别选择。
            var keepChoice = old is not null && (old.IsManualOverride
                || old.IsSelected != SceneCatalog.Get(old.Segment.Category).DefaultSelected);
            var selected = choice?.Selected ?? (keepChoice ? old!.IsSelected : categorySelected);
            timelineItems.Add(new SceneSegmentSelectionItem(seg, selected, OnSegmentSelectionChanged)
            {
                IsManualOverride = choice is not null || old?.IsManualOverride == true || selected != categorySelected
            });
        }

        AsmrSceneCategories.ReplaceAll(asmrCategories);
        NonAsmrSceneCategories.ReplaceAll(nonAsmrCategories);
        TimelineSegments.ReplaceAll(timelineItems);
        if (preserveSelection && _hasSavedOrEditedSelection) ScheduleSelectionSave();

        OnPropertyChanged(nameof(AsmrCategoryCountText));
        OnPropertyChanged(nameof(NonAsmrCategoryCountText));
        FocusedSegmentId = TimelineSegments.FirstOrDefault()?.Segment.Id;
        var firstStart = TimelineSegments.FirstOrDefault()?.Segment.Start ?? 0;
        TransportTimecodeText = $"{SceneCategorySelectionItem.FormatDuration(firstStart)} / {SceneCategorySelectionItem.FormatDuration(TimelineTotalDuration)}";
        RebuildFilteredSegments();
        RecalculateSelectionSummary();
        TimelineRedrawVersion++;
        AppendLog($"场景识别完成：共划分 {analysis.Segments.Count} 个片段（{AsmrSceneCategories.Count} 类 ASMR 触发音，{NonAsmrSceneCategories.Count} 类非 ASMR 片段）。");
    }

    public SceneExportSelection BuildCurrentSelection()
    {
        var selectedCategories = AsmrSceneCategories
            .Concat(NonAsmrSceneCategories)
            .Where(c => c.IsSelected)
            .Select(c => c.Category)
            .ToHashSet();

        var includeIds = new HashSet<string>(StringComparer.Ordinal);
        var excludeIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in TimelineSegments)
        {
            var categorySelected = selectedCategories.Contains(item.Segment.Category);
            if (item.IsSelected && !categorySelected)
                includeIds.Add(item.Segment.Id);
            else if (!item.IsSelected && categorySelected)
                excludeIds.Add(item.Segment.Id);
        }

        return new SceneExportSelection(selectedCategories, includeIds, excludeIds);
    }

    private void OnCategorySelectionChanged(SceneCategorySelectionItem categoryItem)
    {
        if (_applyingBulkSelection) return;
        foreach (var segItem in TimelineSegments.Where(s => s.Segment.Category == categoryItem.Category))
        {
            segItem.SetFromCategoryToggle(categoryItem.IsSelected);
        }
        OnSegmentSelectionChanged();
    }

    private void OnSegmentSelectionChanged()
    {
        ScheduleSelectionSave();
        if (SegmentFilterMode is SegmentFilterMode.Selected or SegmentFilterMode.Excluded)
            RebuildFilteredSegments();
        RecalculateSelectionSummary();
        TimelineRedrawVersion++;
    }

    private void RebuildFilteredSegments()
    {
        var query = SegmentSearchText?.Trim();
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var next = new List<SceneSegmentSelectionItem>(TimelineSegments.Count);

        foreach (var item in TimelineSegments)
        {
            if (SegmentFilterMode == SegmentFilterMode.Selected && !item.IsSelected)
                continue;
            if (SegmentFilterMode == SegmentFilterMode.Excluded && item.IsSelected)
                continue;
            if (SegmentFilterMode == SegmentFilterMode.Uncertain && item.Segment.Category != SceneCategory.Uncertain)
                continue;

            if (hasQuery)
            {
                var matches = item.CategoryName.Contains(query!, StringComparison.OrdinalIgnoreCase)
                              || item.DetailText.Contains(query!, StringComparison.OrdinalIgnoreCase)
                              || item.TimeRangeText.Contains(query!, StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;
            }

            next.Add(item);
        }

        if (!FilteredTimelineSegments.SequenceEqual(next))
            FilteredTimelineSegments.ReplaceAll(next);
    }

    private void RecalculateSelectionSummary()
    {
        if (CurrentAnalysis is null)
        {
            CanExport = false;
            EstimateDurationText = "—";
            EstimateCountText = "等待分析";
            EstimateOriginalText = string.Empty;
            EstimateSavedText = string.Empty;
            EstimatePercent = 0;
            AsmrSelectedDurationText = string.Empty;
            NonAsmrSelectedDurationText = "全部剪除";
            AllSegmentsCountText = "全部 0";
            SelectedSegmentsCountText = "保留 0";
            ExcludedSegmentsCountText = "剪除 0";
            UncertainSegmentsCountText = "待复听 0";
            SelectionSummaryText = "导入素材并分析后可自由勾选保留场景";
            return;
        }

        var keptCount = 0;
        var uncertainCount = 0;
        double asmrDur = 0, nonAsmrDur = 0, estSeconds = 0;
        var minimum = IsBoundaryExact ? 0 : (double)(MinExportClipSeconds ?? 3m);
        var runs = new ContinuousClipBuilder();
        // 复用已经排好序的列表估算连续段，不在每次勾选时重新排序或读取音频。
        foreach (var item in TimelineSegments)
        {
            var segment = item.Segment;
            if (segment.Category == SceneCategory.Uncertain) uncertainCount++;
            if (!item.IsSelected) continue;
            keptCount++;
            if (segment.Group == SceneGroup.Asmr) asmrDur += segment.Duration;
            else nonAsmrDur += segment.Duration;
            estSeconds += runs.Append(segment.Interval, segment.Duration + 1e-6 < minimum).Duration;
        }
        estSeconds += runs.Current.Duration;
        var totalSeconds = Math.Max(1.0, CurrentAnalysis.TotalDurationSeconds);
        var savedSeconds = Math.Max(0.0, totalSeconds - estSeconds);
        var pct = Math.Clamp(estSeconds * 100.0 / totalSeconds, 0, 100);
        var estStr = SceneCategorySelectionItem.FormatDuration(estSeconds);
        var origStr = SceneCategorySelectionItem.FormatDuration(totalSeconds);
        var savedStr = SceneCategorySelectionItem.FormatDuration(savedSeconds);

        var totalCount = TimelineSegments.Count;
        var cutCount = totalCount - keptCount;

        CanExport = estSeconds > 0;
        EstimateDurationText = keptCount == 0 ? "00:00" : estStr;
        EstimateOriginalText = $"/ {origStr}";
        EstimateCountText = keptCount > 0 && estSeconds == 0 ? "请调低最短片段" : $"已选 {keptCount} / {totalCount} 段 ({pct:0.0}%)";
        EstimateSavedText = $"精简 {savedStr}";
        EstimatePercent = pct;
        AsmrSelectedDurationText = $"已保留 {SceneCategorySelectionItem.FormatDuration(asmrDur)}";
        NonAsmrSelectedDurationText = nonAsmrDur > 0.05
            ? $"已保留 {SceneCategorySelectionItem.FormatDuration(nonAsmrDur)}"
            : "全部剪除";
        AllSegmentsCountText = $"全部 {totalCount}";
        SelectedSegmentsCountText = $"保留 {keptCount}";
        ExcludedSegmentsCountText = $"剪除 {cutCount}";
        UncertainSegmentsCountText = $"待复听 {uncertainCount}";
        SelectionSummaryText = keptCount == 0
            ? "未选中任何片段，请至少保留一个场景后再导出"
            : $"已选 {keptCount} / {totalCount} 段 · 预计成片 {estStr} / 原片 {origStr}";
    }

    [RelayCommand]
    public void FocusSegment(SceneSegmentSelectionItem? item)
    {
        if (item is null) return;
        FocusedSegmentId = item.Segment.Id;
        if (!IsPreviewPlaying)
        {
            TransportTimecodeText = $"{SceneCategorySelectionItem.FormatDuration(item.Segment.Start)} / {SceneCategorySelectionItem.FormatDuration(TimelineTotalDuration)}";
        }
    }

    [RelayCommand]
    public async Task ToggleCurrentSegmentPreviewAsync()
    {
        if (IsPreviewPlaying)
        {
            StopPreview();
            return;
        }

        var target = TimelineSegments.FirstOrDefault(s => s.Segment.Id == FocusedSegmentId)
                     ?? TimelineSegments.FirstOrDefault(s => s.IsSelected)
                     ?? TimelineSegments.FirstOrDefault();
        if (target is not null)
        {
            await ToggleSegmentPreviewAsync(target);
        }
    }

    [RelayCommand]
    public async Task PreviousSegmentAsync() => await StepSegmentPreviewAsync(-1);

    [RelayCommand]
    public async Task NextSegmentAsync() => await StepSegmentPreviewAsync(1);

    private async Task StepSegmentPreviewAsync(int delta)
    {
        if (TimelineSegments.Count == 0) return;
        var currentId = ActivePreviewSegmentId ?? FocusedSegmentId;
        var idx = -1;
        for (int i = 0; i < TimelineSegments.Count; i++)
        {
            if (string.Equals(TimelineSegments[i].Segment.Id, currentId, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }

        var nextIdx = idx < 0 ? 0 : (idx + delta + TimelineSegments.Count) % TimelineSegments.Count;
        await ToggleSegmentPreviewAsync(TimelineSegments[nextIdx]);
    }

    [RelayCommand]
    public void ToggleSegmentSelection(SceneSegmentSelectionItem? item)
    {
        if (item is null) return;
        item.IsSelected = !item.IsSelected;
        StatusText = item.IsSelected
            ? $"已保留：{item.CategoryName} ({item.TimeRangeText})"
            : $"已排除：{item.CategoryName} ({item.TimeRangeText})";
    }

    [RelayCommand]
    public async Task ToggleSegmentPreviewAsync(SceneSegmentSelectionItem? item)
    {
        if (item is null) return;
        var version = ++_previewVersion;
        FocusedSegmentId = item.Segment.Id;
        TransportTimecodeText = $"{SceneCategorySelectionItem.FormatDuration(item.Segment.Start)} / {SceneCategorySelectionItem.FormatDuration(TimelineTotalDuration)}";

        var sourcePath = !string.IsNullOrWhiteSpace(CurrentAnalysis?.InputPath)
            ? CurrentAnalysis.InputPath
            : InputMediaPath;

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            StatusText = "当前没有可试听的素材文件";
            return;
        }

        try
        {
            await _audioPreview.PlaySegmentAsync(sourcePath, item.Segment.Id, item.Segment.Start, item.Segment.End, ffmpegPath: FfmpegExecutablePath);
            if (version != _previewVersion) return;
            ActivePreviewTitle = _audioPreview.IsPlaying
                ? $"正在试听：{item.CategoryName} ({item.TimeRangeText})"
                : "左键点击波形试听，右键切换保留或剪除";
            StatusText = _audioPreview.IsPlaying
                ? $"正在试听：{item.CategoryName} · {item.TimeRangeText}"
                : "已停止试听";
        }
        catch (Exception ex)
        {
            if (version != _previewVersion) return;
            StatusText = $"无法试听该片段：{ex.Message}";
            AppendLog($"[试听提示] {ex.Message}");
            ShowErrorAlert("分段试听失败", ex.Message);
        }
    }

    private void StopAudioPreview()
    {
        _previewVersion++;
        _audioPreview.Stop();
    }

    [RelayCommand]
    public void StopPreview()
    {
        StopAudioPreview();
        ActivePreviewTitle = "左键点击波形试听，右键切换保留或剪除";
        StatusText = "已停止试听";
    }

    private void OnPreviewPlaybackStateChanged(string? segmentId, bool playing)
    {
        DispatchUi(() =>
        {
            if (_audioPreview.IsPlaying != playing || (playing && _audioPreview.ActiveSegmentId != segmentId)) return;
            ActivePreviewSegmentId = playing ? segmentId : null;
            IsPreviewPlaying = playing;
            OnPropertyChanged(nameof(PlayTransportButtonText));
            if (!playing) ActivePreviewTitle = "左键点击波形试听，右键切换保留或剪除";
            foreach (var seg in TimelineSegments)
            {
                seg.IsPreviewing = playing && string.Equals(seg.Segment.Id, segmentId, StringComparison.Ordinal);
            }
        });
    }

    public ClipSettings BuildCurrentSettings() => new()
    {
        Language = SelectedLanguage,
        Device = SelectedDevice,
        SpeechModel = SelectedSpeechModel,
        ReviewModel = SelectedReviewModel,
        Strictness = SelectedStrictness,
        EnableContextAnticipation = EnableContextAnticipation,
        ContextPreSeconds = (double)(ContextPreSeconds ?? 2.5m),
        ContextPostSeconds = (double)(ContextPostSeconds ?? 3.5m),
        DenseChatMergeGapSeconds = (double)(DenseChatMergeGapSeconds ?? 20.0m),
        ReviewEnabled = ReviewEnabled,
        ReviewMaxPasses = ReviewMaxPasses,
        GenerateProgramMenu = GenerateProgramMenu,
        BoundaryMode = SelectedBoundaryMode,
        MaxPauseSeconds = (double)(MaxPauseSeconds ?? 1.5m),
        EdgeFadeEnabled = EdgeFadeEnabled,
        EdgeFadeSeconds = EdgeFadeSeconds,
        JoinFadeEnabled = JoinFadeEnabled,
        JoinFadeSeconds = JoinFadeSeconds,
        MinExportClipSeconds = (double)(MinExportClipSeconds ?? 3m),
        OutputKind = SelectedOutputKind,
        VideoCutMode = SelectedVideoCutMode,
        AudioOutputCodec = SelectedAudioCodec,
        ProxyEnabled = ProxyEnabled,
        ProxyUrl = ProxyUrl,
        ModelsDirectory = ResolvedModelsDirectory,
        CacheDirectory = _cacheDirectory,
        FfmpegPath = FfmpegExecutablePath
    };

    [RelayCommand]
    public Task StartSceneAnalysisAsync() => RunSceneAnalysisAsync(supplementOnly: false);

    [RelayCommand]
    public Task SupplementScenesAsync() => CanSupplementScenes ? RunSceneAnalysisAsync(supplementOnly: true) : Task.CompletedTask;

    private async Task RunSceneAnalysisAsync(bool supplementOnly)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(InputMediaPath)) return;

        var inputVersion = _inputVersion;
        if (_workerClient is WorkerProcessClient)
        {
            if (!supplementOnly && PreparingAnalysisDependencies) return;
            await RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
            if (inputVersion != _inputVersion || IsBusy || _disposed) return;
        }
        var settings = BuildCurrentSettings();
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            ValidationMessage = string.Join("；", errors);
            StatusText = "请检查参数设置：" + ValidationMessage;
            ShowErrorAlert("参数设置无效", ValidationMessage);
            return;
        }

        // 前置快速核验：先检查 FFmpeg 与必需离线模型，缺失时立即提示，不再先耗时提取整段音轨
        if (_workerClient is WorkerProcessClient)
        {
            if (!IsFfmpegReady)
            {
                if (!IsDownloadingModels)
                    OpenFfmpegMissingPrompt();
                return;
            }

            var resolvedModelsDir = settings.ModelsDirectory;
            var requiredIds = ModelCatalog.GetRequiredComponents(settings);
            var missingNames = EnvironmentChecks
                .Where(c => (supplementOnly ? c.Id == ModelComponentIds.ClapHtsat : requiredIds.Contains(c.Id)) && !c.IsReady)
                .Select(c => c.Name)
                .ToList();

            if (missingNames.Count > 0)
            {
                if (IsDownloadingModels) return;
                var summary = missingNames.Count == 1
                    ? $"{missingNames[0]} 尚未安装"
                    : $"以下必需模型尚未安装：{string.Join("、", missingNames)}";
                AppendLog($"[前置检查] {summary}（当前模型目录：{resolvedModelsDir}）");
                StatusText = "缺少必需模型，请先前往「模型」页补齐";
                ShowErrorAlert("场景分析未能开始", summary);
                return;
            }
        }

        if (inputVersion != _inputVersion || IsBusy) return;
        DismissErrorAlert();
        CloseOverlays();
        StopAudioPreview();

        _activeJobCts?.Dispose();
        _activeJobCts = new CancellationTokenSource();
        var ct = _activeJobCts.Token;
        var mediaName = Path.GetFileName(InputMediaPath);
        BeginTaskProgress(isExport: false, mediaName, supplementOnly: supplementOnly);
        IsBusy = true;
        ProgressPercent = 0;
        StatusText = supplementOnly ? "正在核对补跑缓存…" : "正在初始化识别引擎并读取音轨…";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        StartElapsedClock(sw);

        try
        {
            await SavePreferencesAsync();
            var result = await _workerClient.AnalyzeScenesAsync(
                InputMediaPath,
                settings,
                onLog: msg => DispatchUi(() => AppendTaskActivityLog(msg)),
                onProgress: p => DispatchUi(() =>
                {
                    if (inputVersion != _inputVersion) return;
                    ElapsedText = SceneCategorySelectionItem.FormatDuration(sw.Elapsed.TotalSeconds);
                    UpdateTaskProgress(p, isExport: false, mediaName);
                }),
                onLanguageConfirm: req => inputVersion == _inputVersion ? _dialogService.ConfirmLanguageAsync(req)
                    : Task.FromResult(new LanguageConfirmationResponse(false, req.DetectedLanguage)),
                ct, supplementOnly);

            if (inputVersion != _inputVersion) return;
            LoadAnalysisResult(result, preserveSelection: true);
            ProgressPercent = 100;
            ElapsedText = SceneCategorySelectionItem.FormatDuration(sw.Elapsed.TotalSeconds);
            StatusText = $"分析完成（用时 {ElapsedText}）· 可勾选场景并试听后导出";
        }
        catch (OperationCanceledException)
        {
            if (inputVersion != _inputVersion) return;
            StatusText = "已停止场景分析";
            AppendLog("用户已停止本次场景分析。");
        }
        catch (Exception ex)
        {
            if (inputVersion != _inputVersion) return;
            StatusText = $"分析未能完成：{ex.Message}";
            AppendLog($"[错误] 场景分析异常：{ex.Message}");
            ShowErrorAlert("场景分析未能完成", ex.Message);
        }
        finally
        {
            StopElapsedClock();
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ExportSelectedScenesAsync()
    {
        if (IsBusy || CurrentAnalysis is null || !CanExport) return;

        DismissErrorAlert();
        CloseOverlays();
        var settings = BuildCurrentSettings();
        StopAudioPreview();

        var selection = BuildCurrentSelection();
        _activeJobCts?.Dispose();
        _activeJobCts = new CancellationTokenSource();
        var ct = _activeJobCts.Token;
        var mediaName = Path.GetFileName(CurrentAnalysis.InputPath);
        BeginTaskProgress(isExport: true, mediaName, settings.ShouldRunSpeechReview(selection));
        IsBusy = true;
        ProgressPercent = 0;
        StatusText = "正在导出成片…";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        StartElapsedClock(sw);

        try
        {
            await SavePreferencesAsync();
            var report = await _workerClient.ExportSelectionAsync(
                CurrentAnalysis,
                selection,
                OutputDirectory,
                settings,
                onLog: msg => DispatchUi(() => AppendTaskActivityLog(msg)),
                onProgress: p => DispatchUi(() =>
                {
                    ElapsedText = SceneCategorySelectionItem.FormatDuration(sw.Elapsed.TotalSeconds);
                    UpdateTaskProgress(p, isExport: true, mediaName);
                }),
                ct);

            HistoryItems.Insert(0, report);
            await SaveHistoryAsync();
            OnPropertyChanged(nameof(HasHistory));
            ProgressPercent = 100;
            ElapsedText = SceneCategorySelectionItem.FormatDuration(sw.Elapsed.TotalSeconds);
            StatusText = $"已导出：{Path.GetFileName(report.OutputPath)}（{SceneCategorySelectionItem.FormatDuration(report.OutputDurationSeconds)}）";
            AppendLog($"成片导出成功：{report.OutputPath}");
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消导出";
            AppendLog("用户已取消本次导出。");
        }
        catch (Exception ex)
        {
            StatusText = $"导出未能完成：{ex.Message}";
            AppendLog($"[错误] 导出异常：{ex.Message}");
            ShowErrorAlert("成片导出未能完成", ex.Message);
        }
        finally
        {
            StopElapsedClock();
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void MinimizeTaskProgressModal() => IsTaskModalMinimized = true;

    [RelayCommand]
    public void RestoreTaskProgressModal() => IsTaskModalMinimized = false;

    [RelayCommand]
    private void OpenLogsFromTaskModal()
    {
        IsTaskModalMinimized = true;
        SelectedPage = AppPage.Logs;
    }

    internal void BeginTaskProgress(bool isExport, string mediaName, bool includeReview = false, bool supplementOnly = false)
    {
        IsTaskModalMinimized = false;
        TaskRecentLogs.Clear();
        OnPropertyChanged(nameof(HasTaskRecentLogs));

        if (supplementOnly)
        {
            TaskModalTitle = "正在补跑 4 个新增类别";
            TaskCurrentActionText = "正在核对原始场景缓存";
            TaskSteps.ReplaceAll([
                new(PipelinePhase.InspectAndExtractAudio, "读取缓存") { IsActive = true },
                new(PipelinePhase.SceneSemanticClassification, "匹配新增类别"),
                new(PipelinePhase.SceneTimelineSynthesis, "保存结果")
            ]);
        }
        else if (!isExport)
        {
            TaskModalTitle = "正在分析场景";
            TaskCurrentActionText = "正在初始化识别引擎并读取音轨";
            TaskSteps.ReplaceAll([
                new(PipelinePhase.InspectAndExtractAudio, "提取音轨") { IsActive = true },
                new(PipelinePhase.SpeechRecognition, "语音识别"),
                new(PipelinePhase.AcousticEventScanning, "声学分类"),
                new(PipelinePhase.SceneSemanticClassification, "场景匹配"),
                new(PipelinePhase.SceneTimelineSynthesis, "生成时间轴")
            ]);
        }
        else
        {
            TaskModalTitle = "正在导出剪辑成片";
            TaskCurrentActionText = "正在规划边界并准备导出";
            var steps = new List<TaskProgressStepItem>
            {
                new(PipelinePhase.BuildExportPlan, "剪辑成片") { IsActive = true }
            };
            if (includeReview) steps.Add(new(PipelinePhase.CandidateReviewLoop, "人声复核"));
            steps.Add(new(PipelinePhase.FinalizeAndValidateExport, "解码校验"));
            steps.Add(new(PipelinePhase.GenerateProgramMenu, "发布结果"));
            TaskSteps.ReplaceAll(steps);
        }
        TaskModalSubtitle = $"{mediaName} · 阶段 1 / {TaskSteps.Count}";
        TaskCurrentDetailText = string.Empty;
    }

    internal void UpdateTaskProgress(PipelineProgressEvent p, bool isExport, string mediaName)
    {
        ProgressPercent = p.Percent;
        var stepIdx = 1;
        foreach (var step in TaskSteps)
        {
            step.IsCompleted = step.Phase < p.Phase;
            step.IsActive = step.Phase == p.Phase;
            if (step.IsCompleted) stepIdx++;
        }
        var totalSteps = TaskSteps.Count;

        TaskModalSubtitle = $"{mediaName} · 阶段 {stepIdx} / {totalSteps}";
        TaskCurrentActionText = string.IsNullOrWhiteSpace(p.Title) ? "正在处理…" : p.Title;
        TaskCurrentDetailText = p.Detail == mediaName || p.Detail == p.Title ? string.Empty : p.Detail;

        StatusText = isExport
            ? (string.IsNullOrWhiteSpace(p.Detail) ? $"正在导出 · {p.Title}" : $"正在导出 · {p.Title} · {p.Detail}")
            : (string.IsNullOrWhiteSpace(p.Detail) ? $"正在分析 ({stepIdx}/{totalSteps}) · {p.Title}" : $"正在分析 ({stepIdx}/{totalSteps}) · {p.Title} · {p.Detail}");
    }

    private void AppendTaskActivityLog(string message)
    {
        AppendLog(message);
        if (string.IsNullOrWhiteSpace(message)) return;
        const int maxRecent = 5;
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message.Trim()}";
        if (TaskRecentLogs.Count >= maxRecent)
        {
            TaskRecentLogs.RemoveAt(0);
        }
        TaskRecentLogs.Add(entry);
        OnPropertyChanged(nameof(HasTaskRecentLogs));
    }

    private void StartElapsedClock(System.Diagnostics.Stopwatch sw)
    {
        StopElapsedClock();
        ElapsedText = "00:00";
        _elapsedTimer = new Timer(_ =>
        {
            if (_disposed) return;
            var text = SceneCategorySelectionItem.FormatDuration(sw.Elapsed.TotalSeconds);
            DispatchUi(() =>
            {
                if (!_disposed && IsBusy)
                    ElapsedText = text;
            });
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void StopElapsedClock()
    {
        var timer = Interlocked.Exchange(ref _elapsedTimer, null);
        timer?.Dispose();
    }

    [RelayCommand]
    private void CancelCurrentJob()
    {
        if (!IsBusy) return;
        _activeJobCts?.Cancel();
        StatusText = "正在停止当前任务…";
    }

    [RelayCommand]
    public async Task DownloadModelAsync(ModelAssetRowViewModel? row)
    {
        if (row is null || IsDownloadingModels) return;

        _activeDownloadCts?.Dispose();
        _activeDownloadCts = new CancellationTokenSource();
        var ct = _activeDownloadCts.Token;
        IsDownloadingModels = true;
        try
        {
            var liveRow = ModelAssets.FirstOrDefault(m => string.Equals(m.ComponentId, row.ComponentId, StringComparison.OrdinalIgnoreCase)) ?? row;
            await DownloadSingleModelCoreAsync(liveRow, ResolvedModelsDirectory, ct, batchPrefix: null);
        }
        finally
        {
            IsDownloadingModels = false;
        }
    }

    private async Task<bool> DownloadSingleModelCoreAsync(
        ModelAssetRowViewModel row,
        string modelsRoot,
        CancellationToken ct,
        string? batchPrefix)
    {
        var items = ModelCatalog.ResolveDownloadItems(row.ComponentId, SelectedDownloadMirror);
        if (items.Count == 0)
        {
            row.IsQueued = false;
            row.StatusText = "该模型需手工放入本地模型目录";
            return false;
        }

        row.IsQueued = false;
        row.IsDownloading = true;
        row.DownloadProgress = 0;
        row.StatusText = $"准备下载 (0/{items.Count})…";
        ProgressPercent = 0;
        StatusText = string.IsNullOrEmpty(batchPrefix)
            ? $"正在下载 {row.DisplayName}…"
            : $"正在补齐模型 {batchPrefix} · {row.DisplayName}…";

        try
        {
            using var downloader = _downloadManagerFactory(ProxyEnabled, ProxyUrl);
            var hasExactTotal = items.All(x => x.ExpectedSizeBytes is > 0);
            var totalExpectedBytes = hasExactTotal ? items.Sum(x => x.ExpectedSizeBytes!.Value) : 0L;
            long completedExpectedBytes = 0;

            for (int i = 0; i < items.Count; i++)
            {
                var asset = items[i];
                var fileIdx = i;
                var prevBytes = completedExpectedBytes;
                var progress = new Progress<DownloadProgressInfo>(info =>
                {
                    DispatchUi(() =>
                    {
                        if (!row.IsDownloading || ct.IsCancellationRequested) return;
                        var filePct = info.TotalBytes is > 0
                            ? Math.Clamp(info.BytesReceived * 100.0 / info.TotalBytes.Value, 0, 100)
                            : 0;
                        var overallPct = hasExactTotal && totalExpectedBytes > 0
                            ? Math.Clamp((prevBytes + Math.Min(info.BytesReceived, asset.ExpectedSizeBytes!.Value)) * 100.0 / totalExpectedBytes, 0, 100)
                            : (fileIdx * 100.0 + filePct) / items.Count;
                        // 临时文件校验并就位后，才向界面报告 100%。
                        overallPct = Math.Min(overallPct, 99);
                        row.DownloadProgress = overallPct;
                        ProgressPercent = overallPct;
                        var mbDone = info.BytesReceived / (1024.0 * 1024.0);
                        var mbTotal = info.TotalBytes.HasValue
                            ? string.Create(CultureInfo.InvariantCulture, $" / {info.TotalBytes.Value / (1024.0 * 1024.0):0.0} MB")
                            : string.Empty;
                        row.StatusText = string.Create(CultureInfo.InvariantCulture, $"{info.Status} ({fileIdx + 1}/{items.Count}) · {info.FileName} ({mbDone:0.0} MB{mbTotal})");
                        StatusText = info.Status == "校验中" ? $"正在校验 {row.DisplayName}…"
                            : string.IsNullOrEmpty(batchPrefix)
                            ? $"正在下载 {row.DisplayName} · {overallPct:0}%"
                            : $"正在补齐模型 {batchPrefix} · {row.DisplayName} · {overallPct:0}%";
                    });
                });

                await Task.Run(() => downloader.DownloadAssetAsync(asset, modelsRoot, progress, maxRetries: 3, ct), ct);
                if (hasExactTotal) completedExpectedBytes += asset.ExpectedSizeBytes!.Value;
            }

            StatusText = $"正在检查 {row.DisplayName} 的安装状态…";
        }
        catch (OperationCanceledException)
        {
            row.StatusText = "已暂停下载（已保留断点，可随时续传）";
            StatusText = "模型下载已暂停";
            return false;
        }
        catch (Exception ex)
        {
            row.StatusText = $"下载中断：{ex.Message}";
            StatusText = $"模型下载失败：{ex.Message}";
            AppendLog($"[下载异常] {row.DisplayName}: {ex.Message}");
            ShowErrorAlert($"模型下载失败 · {row.DisplayName}", ex.Message);
            return false;
        }
        finally
        {
            row.IsDownloading = false;
            row.IsQueued = false;
            await RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
        }

        if (!string.Equals(modelsRoot, ResolvedModelsDirectory, StringComparison.OrdinalIgnoreCase))
        {
            StatusText = $"{row.DisplayName} 已下载至 {modelsRoot}，当前模型目录已更改";
            return false;
        }
        if (!row.IsReady)
        {
            StatusText = $"{row.DisplayName} 安装校验未通过，请查看模型页";
            AppendLog(StatusText);
            return false;
        }

        row.DownloadProgress = 100;
        ProgressPercent = 100;
        AppendLog($"模型已就绪：{row.DisplayName}");
        StatusText = $"{row.DisplayName} 下载完成";
        return true;
    }

    [RelayCommand]
    public async Task DownloadFfmpegAsync()
    {
        if (IsDownloadingFfmpeg || IsDownloadingModels) return;

        _activeDownloadCts?.Dispose();
        _activeDownloadCts = new CancellationTokenSource();
        var ct = _activeDownloadCts.Token;

        IsDownloadingModels = true;
        try
        {
            await DownloadFfmpegCoreAsync(ct);
            await RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
        }
        finally
        {
            IsDownloadingModels = false;
        }
    }

    private async Task<bool> DownloadFfmpegCoreAsync(CancellationToken ct)
    {
        IsDownloadingFfmpeg = true;
        FfmpegDownloadProgress = 0;
        FfmpegPromptError = string.Empty;
        FfmpegDownloadDetailText = ProxyEnabled
            ? $"正在通过代理 {ProxyUrl} 下载 {FfmpegPlatformLabel}…"
            : $"正在下载 {FfmpegPlatformLabel}…";
        StatusText = FfmpegDownloadDetailText;
        AppendLog($"开始下载 FFmpeg：{FfmpegPlatformLabel}（{(ProxyEnabled ? $"代理 {ProxyUrl}" : "直连")}）");

        try
        {
            using var downloader = _downloadManagerFactory(ProxyEnabled, ProxyUrl);
            var progress = new Progress<DownloadProgressInfo>(info =>
            {
                DispatchUi(() =>
                {
                    var pct = info.TotalBytes is > 0
                        ? Math.Clamp(info.BytesReceived * 100.0 / info.TotalBytes.Value, 0, 100)
                        : 0;
                    FfmpegDownloadProgress = pct;
                    ProgressPercent = pct;
                    var mbDone = info.BytesReceived / (1024.0 * 1024.0);
                    var sizeProgress = info.TotalBytes.HasValue
                        ? string.Create(CultureInfo.InvariantCulture, $"{mbDone:0.0} / {info.TotalBytes.Value / (1024.0 * 1024.0):0.0} MB")
                        : string.Create(CultureInfo.InvariantCulture, $"{mbDone:0.0} MB");
                    FfmpegDownloadDetailText = $"{info.Status} · {sizeProgress}";
                    StatusText = $"正在下载 FFmpeg · {pct:0}%";
                });
            });

            var installDir = _ffmpegInstallDirectory;
            var status = await Task.Run(
                () => FfmpegRuntimeDownloader.DownloadAndInstallAsync(downloader, installDir, progress, ct),
                ct);

            WindowsSegmentAudioPreviewService.InvalidateCachedFfmpegPath();
            ApplyFfmpegStatus(status);
            FfmpegDownloadProgress = 100;
            FfmpegDownloadDetailText = "FFmpeg 下载并安装完成";
            IsFfmpegPromptOpen = false;
            StatusText = "FFmpeg 已安装并就绪";
            AppendLog($"FFmpeg 安装完成：{status.Summary}");
            return true;
        }
        catch (OperationCanceledException)
        {
            FfmpegDownloadDetailText = "已暂停下载（已保留断点，可随时续传）";
            StatusText = "FFmpeg 下载已暂停";
            AppendLog("用户已暂停 FFmpeg 下载。");
            return false;
        }
        catch (Exception ex)
        {
            FfmpegDownloadDetailText = $"下载中断：{ex.Message}";
            StatusText = $"FFmpeg 下载失败：{ex.Message}";
            AppendLog($"[FFmpeg 下载异常] {ex.Message}");
            if (IsFfmpegPromptOpen)
            {
                FfmpegPromptError = ProxyEnabled
                    ? $"下载失败：{ex.Message}（请检查代理 {ProxyUrl} 是否可用）"
                    : $"下载失败：{ex.Message}（如网络受限，可在「设置」中开启代理后重试）";
            }
            else
            {
                ShowErrorAlert("FFmpeg 下载失败", ex.Message);
            }
            return false;
        }
        finally
        {
            IsDownloadingFfmpeg = false;
        }
    }

    [RelayCommand]
    public async Task DownloadRequiredModelsAsync()
    {
        if (IsDownloadingModels || IsDownloadingFfmpeg) return;

        _activeDownloadCts?.Dispose();
        _activeDownloadCts = new CancellationTokenSource();
        var ct = _activeDownloadCts.Token;
        IsDownloadingModels = true;

        try
        {
            await RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
            if (ct.IsCancellationRequested || _disposed) return;
            var modelsRoot = ResolvedModelsDirectory;
            var targetIds = ModelAssets.Where(m => m.IsRequired && !m.IsReady).Select(m => m.ComponentId).ToList();
            if (IsFfmpegReady && targetIds.Count == 0)
            {
                StatusText = "当前配置所需的 FFmpeg 与离线模型均已就绪";
                return;
            }

            foreach (var id in targetIds)
            {
                var queuedRow = ModelAssets.FirstOrDefault(m => string.Equals(m.ComponentId, id, StringComparison.OrdinalIgnoreCase));
                if (queuedRow is not null && !queuedRow.IsReady)
                {
                    queuedRow.IsQueued = true;
                    queuedRow.DownloadProgress = 0;
                    queuedRow.StatusText = "排队等待下载…";
                }
            }

            if (!IsFfmpegReady)
            {
                var ffmpegOk = await DownloadFfmpegCoreAsync(ct);
                await RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
                if (!ffmpegOk || ct.IsCancellationRequested)
                    return;
            }

            for (int i = 0; i < targetIds.Count; i++)
            {
                if (ct.IsCancellationRequested)
                    return;
                if (!string.Equals(modelsRoot, ResolvedModelsDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    StatusText = "模型目录已更改，已停止本次批量下载";
                    return;
                }

                var liveRow = ModelAssets.FirstOrDefault(m => string.Equals(m.ComponentId, targetIds[i], StringComparison.OrdinalIgnoreCase));
                if (liveRow is null || liveRow.IsReady)
                {
                    if (liveRow is not null) liveRow.IsQueued = false;
                    continue;
                }

                if (!await DownloadSingleModelCoreAsync(liveRow, modelsRoot, ct, batchPrefix: $"({i + 1}/{targetIds.Count})"))
                    return;
            }

            if (!ct.IsCancellationRequested)
            {
                StatusText = AreRequiredModelsReady && IsFfmpegReady
                    ? "当前配置所需的 FFmpeg 与离线模型均已就绪"
                    : "当前配置仍有缺失组件，请查看模型页";
            }
        }
        finally
        {
            foreach (var m in ModelAssets)
            {
                m.IsQueued = false;
            }

            IsDownloadingModels = false;
        }
    }

    [RelayCommand]
    private void CancelModelDownload()
    {
        if (!IsDownloadingModels) return;
        _activeDownloadCts?.Cancel();
    }

    [RelayCommand]
    public async Task ImportAstModelAsync()
    {
        if (IsDownloadingModels) return;
        var sourceDir = await _dialogService.PickFolderAsync("选择本地已有 AST 模型文件夹（含 config.json 与 onnx/model.onnx）");
        if (string.IsNullOrWhiteSpace(sourceDir)) return;

        IsDownloadingModels = true;
        DismissErrorAlert();
        StatusText = "正在导入本地 AST 声学模型文件…";
        try
        {
            var modelsRoot = ResolvedModelsDirectory;
            // AST model.onnx 约 331 MB，放后台线程复制避免界面卡死
            var copied = await Task.Run(() => ModelCatalog.TryImportExistingModelFiles(sourceDir, modelsRoot, ModelComponentIds.AstAudioSet));
            await RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
            StatusText = copied > 0
                ? $"已导入本地 AST 声学模型（{copied} 个文件），免去重复下载"
                : "所选文件夹未检测到 AST 模型文件（需包含 config.json 与 onnx/model.onnx）";
            AppendLog(StatusText);
            if (copied == 0)
            {
                ShowErrorAlert("未检测到 AST 模型文件", StatusText);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"导入本地 AST 模型失败：{ex.Message}";
            AppendLog($"[导入异常] {ex.Message}");
            ShowErrorAlert("导入本地 AST 模型失败", ex.Message);
        }
        finally
        {
            IsDownloadingModels = false;
        }
    }

    [RelayCommand]
    private async Task TestProxyAsync()
    {
        ProxyTestStatus = "正在检测线路连通性…";
        try
        {
            using var downloader = _downloadManagerFactory(ProxyEnabled, ProxyUrl);
            var url = ModelCatalog.GetMirrorBaseUrl(SelectedDownloadMirror);
            var result = await downloader.TestConnectivityAsync(url);
            ProxyTestStatus = result.Reachable ? $"线路畅通 · {result.Message}" : result.Message;
        }
        catch (Exception ex)
        {
            ProxyTestStatus = $"代理地址格式无效：{ex.Message}";
        }
    }

    private static void DispatchUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    [RelayCommand]
    private void Navigate(AppPage page) => SelectedPage = page;

    [RelayCommand]
    private void SelectOnlyAsmrScenes() => ApplyBulkSelection(c => c.Group == SceneGroup.Asmr);

    [RelayCommand]
    private void SelectSleepPreset() => SelectPresetCategories(SceneCategory.EarCleaning, SceneCategory.EarLicking, SceneCategory.BreathMoan);

    [RelayCommand]
    private void SelectWhisperHeartbeatPreset() => SelectPresetCategories(SceneCategory.Whispering, SceneCategory.Heartbeat, SceneCategory.Brushing);

    [RelayCommand]
    private void SelectChatOnlyPreset() => SelectPresetCategories(SceneCategory.Chatting);

    private void SelectPresetCategories(params SceneCategory[] keepCategories)
    {
        var keep = keepCategories.ToHashSet();
        ApplyBulkSelection(c => keep.Contains(c.Category));
    }

    [RelayCommand]
    private void SelectAllScenes() => ApplyBulkSelection(_ => true);

    [RelayCommand]
    private void InvertSceneSelection() => ApplyBulkSelection(c => !c.IsSelected, invertSegments: true);

    [RelayCommand]
    private void ClearAllScenes() => ApplyBulkSelection(_ => false);

    private void ApplyBulkSelection(Func<SceneCategorySelectionItem, bool> select, bool invertSegments = false)
    {
        _applyingBulkSelection = true;
        try
        {
            foreach (var c in AsmrSceneCategories.Concat(NonAsmrSceneCategories)) c.IsSelected = select(c);
        }
        finally
        {
            _applyingBulkSelection = false;
        }

        var selected = AsmrSceneCategories.Concat(NonAsmrSceneCategories).Where(c => c.IsSelected).Select(c => c.Category).ToHashSet();
        foreach (var item in TimelineSegments)
        {
            var categorySelected = selected.Contains(item.Segment.Category);
            item.SetFromCategoryToggle(invertSegments ? !item.IsSelected : categorySelected);
            item.IsManualOverride = item.IsSelected != categorySelected;
        }
        OnSegmentSelectionChanged();
    }

    private void SeedInitialEnvironmentPlaceholders()
    {
        var settings = BuildCurrentSettings();
        var required = ModelCatalog.GetRequiredComponents(settings);
        HardwareCards.ReplaceAll([
            new HardwareMetricCard("NVIDIA CUDA", "正在检测 NVIDIA 驱动与 CUDA 12 运行库…", false, "检测中"),
            new HardwareMetricCard("DirectML DX12", "正在检测 DirectX 12 硬件推理支持…", false, "检测中"),
            new HardwareMetricCard("Vulkan 语音加速", "正在检测 Vulkan 显卡运行时…", false, "检测中")
        ]);

        var initialRows = new List<ModelAssetRowViewModel>(ModelCatalog.All.Count);
        foreach (var desc in ModelCatalog.All.Values)
        {
            initialRows.Add(new ModelAssetRowViewModel(
                desc,
                isRequired: required.Contains(desc.ComponentId),
                isReady: false,
                statusText: $"{desc.FormatNote} · 正在检查本地文件…"));
        }

        ModelAssets.ReplaceAll(initialRows);
    }

    private void ReprojectEnvironmentFromCache()
    {
        var settings = BuildCurrentSettings();
        var errors = settings.Validate();
        ValidationMessage = errors.Count == 0 ? string.Empty : string.Join("；", errors);

        if (_cachedHardwareProbe is not null
            && _cachedModelChecks is not null
            && string.Equals(_cachedModelsDirectory, settings.ModelsDirectory, StringComparison.OrdinalIgnoreCase))
        {
            ApplyEnvironmentSnapshot(settings, _cachedHardwareProbe, _cachedModelChecks);
            return;
        }

        _ = RefreshEnvironmentCoreAsync(forceHardwareReprobe: _cachedHardwareProbe is null);
    }

    [RelayCommand]
    public Task RefreshEnvironmentAsync() => RefreshEnvironmentCoreAsync(forceHardwareReprobe: true);

    internal async Task RefreshEnvironmentCoreAsync(bool forceHardwareReprobe)
    {
        if (_disposed) return;

        // 被更新的检测取代时，调用方仍须等最新结果写入界面再读取就绪状态。
        _latestEnvironmentRefresh = InspectEnvironmentAsync(forceHardwareReprobe);
        Task pending;
        do
        {
            pending = _latestEnvironmentRefresh;
            await pending;
        } while (pending != _latestEnvironmentRefresh);
    }

    private async Task InspectEnvironmentAsync(bool forceHardwareReprobe)
    {
        var version = Interlocked.Increment(ref _envRefreshVersion);
        var settings = BuildCurrentSettings();
        var modelsDir = settings.ModelsDirectory;
        var cachedProbe = forceHardwareReprobe ? null : _cachedHardwareProbe;

        var (probe, modelChecks, ffmpegStatus) = await Task.Run(() =>
        {
            var hw = cachedProbe ?? HardwareAcceleratorDetector.Probe();
            var checks = ModelCatalog.InspectModels(settings, modelsDir);
            var ffExe = Path.Combine(_ffmpegInstallDirectory, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            var ff = FfmpegRuntimeDownloader.InspectStatus(
                configuredExecutablePath: File.Exists(ffExe) ? ffExe : null,
                baseDirectory: _ffmpegBaseDirectory,
                includeSystemPath: _probeSystemPathForFfmpeg);
            return (hw, checks, ff);
        }).ConfigureAwait(false);

        if (_disposed || version != Volatile.Read(ref _envRefreshVersion))
            return;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatchUi(() =>
        {
            try
            {
                if (_disposed || version != Volatile.Read(ref _envRefreshVersion))
                    return;

                _cachedHardwareProbe = probe;
                _cachedModelChecks = modelChecks;
                _cachedModelsDirectory = modelsDir;

                ApplyFfmpegStatus(ffmpegStatus);

                var latestSettings = BuildCurrentSettings();
                var errors = latestSettings.Validate();
                ValidationMessage = errors.Count == 0 ? string.Empty : string.Join("；", errors);
                ApplyEnvironmentSnapshot(latestSettings, probe, modelChecks);
            }
            finally
            {
                tcs.TrySetResult();
            }
        });

        await tcs.Task.ConfigureAwait(false);
    }

    private void ApplyEnvironmentSnapshot(
        ClipSettings settings,
        HardwareProbeResult probe,
        IReadOnlyList<ComponentCheckItem> modelChecks)
    {
        var plan = HardwareAcceleratorDetector.ResolvePlan(settings.Device, probe);
        HardwareSummary = plan.Summary;
        SidebarGpuBadge = plan.OnnxBackend switch
        {
            OnnxBackendKind.Cuda => "NVIDIA CUDA",
            OnnxBackendKind.DirectMl => "DirectML GPU",
            _ => "CPU"
        };

        HardwareCards.ReplaceAll([
            new HardwareMetricCard(
                "NVIDIA CUDA",
                probe.HasNvidiaCudaDriver
                    ? (probe.HasCuda12RuntimeLibs ? "CUDA 12 / cuDNN 9 已就绪" : "驱动就绪 · 自动使用 DirectML + NVENC")
                    : "未检测到 NVIDIA 独立显卡",
                probe.HasNvidiaCudaDriver,
                probe.HasCuda12RuntimeLibs ? "满速就绪" : (probe.HasNvidiaCudaDriver ? "驱动就绪" : "不可用")),
            new HardwareMetricCard(
                "DirectML DX12",
                probe.HasDirectX12 ? "支持全系 DX12 独显与核显硬件推理" : "当前系统不支持 DirectX 12",
                probe.HasDirectX12,
                probe.HasDirectX12 ? "可用" : "不可用"),
            new HardwareMetricCard(
                "Vulkan 语音加速",
                probe.HasVulkanDriver ? "支持跨显卡高速本地语音转写" : "未检测到 Vulkan 显卡运行时",
                probe.HasVulkanDriver,
                probe.HasVulkanDriver ? "可用" : "不可用")
        ]);

        var envChecks = new List<ComponentCheckItem>(3 + modelChecks.Count)
        {
            new("gpu-cuda", "NVIDIA CUDA 驱动", probe.HasNvidiaCudaDriver,
                probe.HasNvidiaCudaDriver
                    ? (probe.HasCuda12RuntimeLibs ? "CUDA 12 / cuDNN 9 已就绪" : "驱动就绪（自动切换 DirectML + NVENC）")
                    : "未检测到 NVIDIA 驱动"),
            new("gpu-dml", "DirectX 12 / DirectML", probe.HasDirectX12, probe.HasDirectX12 ? "支持全显卡 DirectML 加速" : "不可用"),
            new("gpu-vk", "Vulkan 显卡加速", probe.HasVulkanDriver, probe.HasVulkanDriver ? "支持 Vulkan 语音推理加速" : "不可用")
        };
        envChecks.AddRange(modelChecks);
        EnvironmentChecks.ReplaceAll(envChecks);

        var required = ModelCatalog.GetRequiredComponents(settings);
        var existingById = ModelAssets.ToDictionary(m => m.ComponentId, StringComparer.OrdinalIgnoreCase);
        var resolvedSpecs = new List<(ModelAssetDescriptor Desc, bool IsRequired, bool IsReady, string StatusText, string? ToolTip)>(modelChecks.Count);
        var reqReady = 0;
        var reqTotal = 0;
        foreach (var check in modelChecks)
        {
            if (ModelCatalog.All.TryGetValue(check.Id, out var desc))
            {
                var isReq = required.Contains(desc.ComponentId);
                if (isReq)
                {
                    reqTotal++;
                    if (check.IsReady) reqReady++;
                }

                var filesSummary = desc.RequiredFiles.Count <= 4
                    ? string.Join("、", desc.RequiredFiles)
                    : $"{string.Join("、", desc.RequiredFiles.Where(f => f.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)))} 及词表权重（共 {desc.RequiredFiles.Count} 个文件）";
                var cleanDetail = check.IsReady
                    ? $"{desc.FormatNote} · 本地权重校验完整"
                    : $"{desc.FormatNote} · 待获取：{filesSummary}";
                var fullModelDir = check.IsReady
                    ? $"本地路径：{Path.GetFullPath(Path.Combine(settings.ModelsDirectory, desc.RelativePath))}"
                    : null;

                resolvedSpecs.Add((desc, isReq, check.IsReady, cleanDetail, fullModelDir));
            }
        }

        var sameOrder = ModelAssets.Count == resolvedSpecs.Count;
        if (sameOrder)
        {
            for (var i = 0; i < resolvedSpecs.Count; i++)
            {
                if (!string.Equals(ModelAssets[i].ComponentId, resolvedSpecs[i].Desc.ComponentId, StringComparison.OrdinalIgnoreCase))
                {
                    sameOrder = false;
                    break;
                }
            }
        }

        if (sameOrder)
        {
            for (var i = 0; i < resolvedSpecs.Count; i++)
            {
                var row = ModelAssets[i];
                var spec = resolvedSpecs[i];
                row.IsRequired = spec.IsRequired;
                row.IsReady = spec.IsReady;
                row.InstallPathToolTip = spec.ToolTip;
                if (spec.IsReady)
                {
                    row.IsQueued = false;
                    if (!row.IsDownloading)
                    {
                        row.StatusText = spec.StatusText;
                    }
                }
                else if (!row.IsDownloading && !row.IsQueued)
                {
                    row.StatusText = spec.StatusText;
                }
            }
        }
        else
        {
            var modelRows = new List<ModelAssetRowViewModel>(resolvedSpecs.Count);
            foreach (var spec in resolvedSpecs)
            {
                var row = new ModelAssetRowViewModel(
                    spec.Desc,
                    isRequired: spec.IsRequired,
                    isReady: spec.IsReady,
                    statusText: spec.StatusText,
                    installPathToolTip: spec.ToolTip);

                if (existingById.TryGetValue(spec.Desc.ComponentId, out var prev) && (prev.IsDownloading || prev.IsQueued))
                {
                    row.IsDownloading = prev.IsDownloading;
                    row.IsQueued = prev.IsQueued && !spec.IsReady;
                    row.DownloadProgress = prev.DownloadProgress;
                    row.StatusText = prev.StatusText;
                }

                modelRows.Add(row);
            }

            ModelAssets.ReplaceAll(modelRows);
        }

        AreRequiredModelsReady = reqTotal > 0 && reqReady == reqTotal;
        OnPropertyChanged(nameof(CanStartSupplement));
        if (AreRequiredModelsReady && ErrorAlertSuggestModelsPage && ErrorAlertTitle == "场景分析未能开始")
            DismissErrorAlert();
        SidebarModelBadge = AreRequiredModelsReady
            ? $"模型就绪 ({reqReady}/{reqTotal})"
            : $"待下载 ({reqReady}/{reqTotal})";
    }

    private void ApplyFfmpegStatus(FfmpegRuntimeStatus status)
    {
        IsFfmpegReady = status.IsReady;
        FfmpegExecutablePath = status.ExecutablePath;
        if (status.IsReady)
        {
            FfmpegStatusText = status.HasSharedDlls
                ? "CLI 与 Shared 动态库均已就绪 · 支持音轨分析、试听与无损剪辑"
                : "CLI 运行时已就绪 · 支持音轨分析、试听与成片导出";
            FfmpegPathToolTip = string.IsNullOrWhiteSpace(status.ExecutablePath)
                ? null
                : $"本地路径：{status.ExecutablePath}";
        }
        else
        {
            FfmpegStatusText = "音轨分析、试听与导出依赖 FFmpeg，可点击右侧一键下载（支持代理）";
            FfmpegPathToolTip = null;
        }
    }

    [RelayCommand]
    private async Task CopyLogsAsync()
    {
        if (LogLines.Count == 0) return;
        await _dialogService.CopyTextToClipboardAsync(string.Join(Environment.NewLine, LogLines));
        StatusText = $"已复制 {LogLines.Count} 条日志";
    }

    [RelayCommand]
    private void ClearLogs()
    {
        LogLines.Clear();
        OnPropertyChanged(nameof(LogCountBadge));
    }

    public void AppendLog(string message)
    {
        if (LogLines.Count >= MaxLogLines)
        {
            LogLines.RemoveAt(0);
        }

        LogLines.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        OnPropertyChanged(nameof(LogCountBadge));
    }

    internal static string FormatFileSize(long bytes)
    {
        if (bytes < 0)
            return string.Empty;

        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;
        const double tb = gb * 1024.0;

        if (bytes >= 1024L * 1024 * 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / tb:0.00} TB");
        if (bytes >= 1024L * 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:0.00} GB");
        if (bytes >= 1024L * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:0.0} MB");
        if (bytes >= 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / kb:0.0} KB");
        return $"{bytes} B";
    }

    private static string FormatFileSizeSafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return string.Empty;

        try
        {
            return FormatFileSize(new FileInfo(path).Length);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _updateLifetime.Cancel();
        FlushSelection();
        _selectionWrite.GetAwaiter().GetResult();
        StopElapsedClock();
        _audioPreview.PlaybackStateChanged -= OnPreviewPlaybackStateChanged;
        _audioPreview.Dispose();
        try { _activeJobCts?.Cancel(); } catch { }
        try { _activeDownloadCts?.Cancel(); } catch { }
        _activeJobCts?.Dispose();
        _activeDownloadCts?.Dispose();
    }
}
