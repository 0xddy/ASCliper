using System.Globalization;
using System.Windows.Input;
using ASCliper.App.ViewModels;
using ASCliper.Core.Scenes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace ASCliper.App.Controls;

/// <summary>
/// 方案 B 纸感清透声学波形时间轴：
/// - 顶部等宽时间标尺（#94A3B8）与 1× / 2× / 4× 平滑缩放
/// - 保留场景以低饱和四色系声学纹理 + 防遮挡半透明胶囊标签呈现，剪除场景退为浅灰斜纹底衬
/// - 左键点击试听 / 停止，右键点击快捷切换保留 / 剪除
/// </summary>
public sealed class SceneTimelineBar : Control
{
    public static readonly StyledProperty<IEnumerable<SceneSegmentSelectionItem>?> SegmentsProperty =
        AvaloniaProperty.Register<SceneTimelineBar, IEnumerable<SceneSegmentSelectionItem>?>(nameof(Segments));

    public static readonly StyledProperty<double> TotalDurationSecondsProperty =
        AvaloniaProperty.Register<SceneTimelineBar, double>(nameof(TotalDurationSeconds), 1.0);

    public static readonly StyledProperty<string?> ActivePreviewSegmentIdProperty =
        AvaloniaProperty.Register<SceneTimelineBar, string?>(nameof(ActivePreviewSegmentId));

    public static readonly StyledProperty<string?> FocusedSegmentIdProperty =
        AvaloniaProperty.Register<SceneTimelineBar, string?>(nameof(FocusedSegmentId));

    public static readonly StyledProperty<double> ViewportWidthProperty =
        AvaloniaProperty.Register<SceneTimelineBar, double>(nameof(ViewportWidth));

    public static readonly StyledProperty<double> ViewportOffsetProperty =
        AvaloniaProperty.Register<SceneTimelineBar, double>(nameof(ViewportOffset));

    public double ViewportOffset
    {
        get => GetValue(ViewportOffsetProperty);
        set => SetValue(ViewportOffsetProperty, value);
    }

    public double ViewportWidth
    {
        get => GetValue(ViewportWidthProperty);
        set => SetValue(ViewportWidthProperty, value);
    }

    public static readonly StyledProperty<double> ZoomFactorProperty =
        AvaloniaProperty.Register<SceneTimelineBar, double>(nameof(ZoomFactor), 1.0);

    public static readonly StyledProperty<int> RedrawVersionProperty =
        AvaloniaProperty.Register<SceneTimelineBar, int>(nameof(RedrawVersion));

    public static readonly StyledProperty<ICommand?> SegmentClickCommandProperty =
        AvaloniaProperty.Register<SceneTimelineBar, ICommand?>(nameof(SegmentClickCommand));

    public static readonly StyledProperty<ICommand?> SegmentToggleCommandProperty =
        AvaloniaProperty.Register<SceneTimelineBar, ICommand?>(nameof(SegmentToggleCommand));

    private static readonly IBrush TrackBedBrush = new SolidColorBrush(Color.Parse("#FCFDFE"));
    private static readonly IPen TrackBorderPen = new Pen(new SolidColorBrush(Color.Parse("#EAECF2")), 1);
    private static readonly IPen CenterAxisPen = new Pen(new SolidColorBrush(Color.Parse("#F1F3F8")), 1);
    private static readonly IPen RulerTickPen = new Pen(new SolidColorBrush(Color.Parse("#E2E6EF")), 1);
    private static readonly IBrush RulerTextBrush = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush ExcludedBlockBrush = new SolidColorBrush(Color.Parse("#F8F9FC"));
    private static readonly IPen ExcludedHatchPen = new Pen(new SolidColorBrush(Color.Parse("#EBEEF5")), 1);
    private static readonly IBrush ExcludedWaveBrush = new SolidColorBrush(Color.Parse("#D2D8E4"));
    private static readonly IBrush LabelPillBgBrush = new SolidColorBrush(Color.FromArgb(228, 255, 255, 255));
    private static readonly IPen ActiveOutlinePen = new Pen(new SolidColorBrush(Color.Parse("#4F46E5")), 1.6);
    private static readonly IPen HoverOutlinePen = new Pen(new SolidColorBrush(Color.FromArgb(98, 79, 70, 229)), 1.0);
    private static readonly IPen PlayheadPen = new Pen(new SolidColorBrush(Color.Parse("#4F46E5")), 1.6);
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#4F46E5"));
    private static readonly Typeface RulerTypeface = new("Cascadia Code, Consolas, monospace");
    private static readonly Typeface LabelTypeface = new("Segoe UI Variable, Microsoft YaHei UI, Segoe UI, sans-serif", FontStyle.Normal, FontWeight.SemiBold);

    private readonly List<(Rect Bounds, SceneSegmentSelectionItem Item)> _hitRegions = [];
    private SceneSegmentSelectionItem? _hoveredItem;

    static SceneTimelineBar()
    {
        AffectsMeasure<SceneTimelineBar>(ZoomFactorProperty, ViewportWidthProperty);
        AffectsRender<SceneTimelineBar>(
            SegmentsProperty,
            TotalDurationSecondsProperty,
            ViewportOffsetProperty,
            ViewportWidthProperty,
            ActivePreviewSegmentIdProperty,
            FocusedSegmentIdProperty,
            ZoomFactorProperty,
            RedrawVersionProperty);
    }

    public SceneTimelineBar()
    {
        MinHeight = 104;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public IEnumerable<SceneSegmentSelectionItem>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public double TotalDurationSeconds
    {
        get => GetValue(TotalDurationSecondsProperty);
        set => SetValue(TotalDurationSecondsProperty, value);
    }

    public string? ActivePreviewSegmentId
    {
        get => GetValue(ActivePreviewSegmentIdProperty);
        set => SetValue(ActivePreviewSegmentIdProperty, value);
    }

    public string? FocusedSegmentId
    {
        get => GetValue(FocusedSegmentIdProperty);
        set => SetValue(FocusedSegmentIdProperty, value);
    }

    public double ZoomFactor
    {
        get => GetValue(ZoomFactorProperty);
        set => SetValue(ZoomFactorProperty, value);
    }

    public int RedrawVersion
    {
        get => GetValue(RedrawVersionProperty);
        set => SetValue(RedrawVersionProperty, value);
    }

    public ICommand? SegmentClickCommand
    {
        get => GetValue(SegmentClickCommandProperty);
        set => SetValue(SegmentClickCommandProperty, value);
    }

    public ICommand? SegmentToggleCommand
    {
        get => GetValue(SegmentToggleCommandProperty);
        set => SetValue(SegmentToggleCommandProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var zoom = Math.Clamp(ZoomFactor, 1.0, 8.0);
        var h = double.IsInfinity(availableSize.Height) ? MinHeight : Math.Max(MinHeight, availableSize.Height);
        var baseWidth = double.IsFinite(availableSize.Width) ? availableSize.Width : ViewportWidth;
        var w = Math.Max(1, baseWidth) * zoom;
        return new Size(w, h);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _hitRegions.Clear();

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 12 || height <= 36) return;

        const double rulerHeight = 19;
        var trackTop = rulerHeight + 5;
        var trackHeight = Math.Max(42, height - trackTop - 2);
        var centerY = trackTop + trackHeight / 2.0;

        var items = Segments as IReadOnlyList<SceneSegmentSelectionItem> ?? Segments?.ToArray() ?? [];
        var total = Math.Max(TotalDurationSeconds, items.Count > 0 ? items.Max(i => i.Segment.End) : 1.0);
        if (total <= 0.01) total = 1.0;

        var zoomDivisions = 6 * (int)Math.Max(1, Math.Round(ZoomFactor));
        DrawTimeRuler(context, width, rulerHeight, total, zoomDivisions);

        // 清透纸白轨道底衬与中心线
        var trackRect = new Rect(0, trackTop, width, trackHeight);
        context.DrawRectangle(TrackBedBrush, TrackBorderPen, trackRect, 9, 9);
        context.DrawLine(CenterAxisPen, new Point(6, centerY), new Point(width - 6, centerY));

        if (items.Count == 0) return;

        var highlightId = !string.IsNullOrEmpty(ActivePreviewSegmentId) ? ActivePreviewSegmentId : FocusedSegmentId;
        const double padY = 5;
        var innerHeight = Math.Max(20, trackHeight - padY * 2);
        var segTop = trackTop + padY;
        double? playheadX = null;
        Rect? compactHover = null;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var visibleLeft = ViewportOffset;
        var visibleRight = ViewportWidth > 0 ? visibleLeft + ViewportWidth : width;

        foreach (var item in items)
        {
            var seg = item.Segment;
            var x1 = Math.Clamp(seg.Start / total, 0, 1) * width;
            var x2 = Math.Clamp(seg.End / total, 0, 1) * width;
            if (x2 < visibleLeft || x1 > visibleRight) continue;

            var isSelected = item.IsSelected;
            var isFocusedOrPlaying = !string.IsNullOrEmpty(highlightId) && string.Equals(highlightId, seg.Id, StringComparison.Ordinal);

            if (isFocusedOrPlaying)
            {
                playheadX = x1;
            }

            // Keep exact hit targets even when several scenes share a screen pixel.
            _hitRegions.Add((new Rect(x1, trackTop, Math.Max(0, x2 - x1), trackHeight), item));
            if (x2 - x1 < 8)
            {
                var left = Math.Round(x1 * scale) / scale;
                var right = Math.Round(x2 * scale) / scale;
                if (!isFocusedOrPlaying && ReferenceEquals(item, _hoveredItem))
                    compactHover = new Rect(left, segTop, Math.Max(1 / scale, right - left), innerHeight);
                if (right > left)
                {
                    var stripe = new Rect(left, segTop, right - left, innerHeight);
                    context.DrawRectangle(isSelected ? item.CategorySoftBrush : ExcludedBlockBrush, null, stripe);
                    if (isSelected)
                        context.DrawRectangle(item.CategoryAccentBrush, null, new Rect(left, segTop, stripe.Width, 3));
                }
                continue;
            }

            var baseColor = GetCategoryColor(seg.Category);
            var segW = x2 - x1 - 2;
            var segRect = new Rect(x1, segTop, segW, innerHeight);
            if (isSelected)
            {
                var fillAlpha = (byte)(isFocusedOrPlaying ? 28 : 17);
                var fillBrush = new SolidColorBrush(Color.FromArgb(fillAlpha, baseColor.R, baseColor.G, baseColor.B));
                var topEdgeBrush = new SolidColorBrush(Color.FromArgb(218, baseColor.R, baseColor.G, baseColor.B));
                var waveBrush = new SolidColorBrush(Color.FromArgb(174, baseColor.R, baseColor.G, baseColor.B));

                context.DrawRectangle(fillBrush, null, segRect, 5, 5);
                context.DrawRectangle(topEdgeBrush, null, new Rect(x1, segTop, segW, 3), 2, 2);

                var hasLabel = segW > 56;
                var waveCenterY = hasLabel ? segTop + innerHeight * 0.62 : centerY;
                var waveHalfMax = hasLabel ? innerHeight * 0.28 : innerHeight * 0.34;
                DrawAcousticTexture(context, x1 + 3, x1 + segW - 3, waveCenterY, waveHalfMax, seg, waveBrush);

                if (hasLabel)
                {
                    DrawCategoryLabelPill(context, x1, segTop, segW, seg.Category, baseColor);
                }
            }
            else
            {
                context.DrawRectangle(ExcludedBlockBrush, null, segRect, 5, 5);
                DrawDiagonalHatch(context, segRect);
                DrawAcousticTexture(context, x1 + 3, x1 + segW - 3, centerY, innerHeight * 0.13, seg, ExcludedWaveBrush);
            }

            if (isFocusedOrPlaying)
            {
                context.DrawRectangle(null, ActiveOutlinePen, segRect.Deflate(0.5), 5, 5);
            }
            else if (ReferenceEquals(item, _hoveredItem))
            {
                context.DrawRectangle(null, HoverOutlinePen, segRect.Deflate(0.5), 5, 5);
            }

        }

        if (compactHover is { } hoverRect)
            context.DrawRectangle(null, HoverOutlinePen, hoverRect);

        // 播放指针线与圆点
        if (playheadX.HasValue)
        {
            var px = Math.Clamp(playheadX.Value, 1.5, width - 1.5);
            context.DrawLine(PlayheadPen, new Point(px, rulerHeight - 2), new Point(px, height - 2));
            context.DrawEllipse(PlayheadBrush, null, new Point(px, rulerHeight + 1), 3.8, 3.8);
            context.DrawEllipse(Brushes.White, null, new Point(px, rulerHeight + 1), 1.5, 1.5);
        }
    }

    private static void DrawDiagonalHatch(DrawingContext context, Rect rect)
    {
        if (rect.Width < 4 || rect.Height < 4) return;
        using (context.PushClip(new RoundedRect(rect, 5)))
        {
            const double spacing = 8.0;
            for (double x = rect.Left - rect.Height; x < rect.Right + rect.Height; x += spacing)
            {
                context.DrawLine(
                    ExcludedHatchPen,
                    new Point(x, rect.Bottom),
                    new Point(x + rect.Height, rect.Top));
            }
        }
    }

    private static void DrawCategoryLabelPill(DrawingContext context, double x1, double segTop, double segW, SceneCategory category, Color baseColor)
    {
        var shortName = SceneCatalog.Get(category).DisplayName.Split(" / ")[0];
        var labelBrush = new SolidColorBrush(baseColor);
        var ft = new FormattedText(
            shortName,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            LabelTypeface,
            10.0,
            labelBrush);

        var pillW = Math.Min(segW - 10, ft.Width + 10);
        if (pillW <= 12) return;

        var pillRect = new Rect(x1 + 5, segTop + 6, pillW, 15);
        context.DrawRectangle(LabelPillBgBrush, null, pillRect, 3.5, 3.5);
        using (context.PushClip(pillRect))
        {
            context.DrawText(ft, new Point(x1 + 10, segTop + 7.5));
        }
    }

    private static void DrawAcousticTexture(
        DrawingContext context,
        double left,
        double right,
        double centerY,
        double maxHalfHeight,
        SceneSegment seg,
        IBrush brush)
    {
        if (right - left < 3 || maxHalfHeight < 2) return;

        var seed = (uint)(seg.Id.GetHashCode() ^ (int)(seg.Start * 100));
        var confidenceScale = 0.55 + Math.Clamp(seg.Confidence, 0.2f, 1.0f) * 0.45;
        const double step = 3.8;
        const double barWidth = 1.8;

        for (double x = left; x < right - 1; x += step)
        {
            seed = seed * 1664525u + 1013904223u;
            var rnd = ((seed >> 16) & 0xFF) / 255.0;

            double amp = seg.Category switch
            {
                SceneCategory.Heartbeat => (((x - left) % 24.0) / 24.0) switch
                {
                    < 0.18 => 0.92,
                    > 0.26 and < 0.38 => 0.65,
                    _ => 0.14
                },
                SceneCategory.MouthClicks or SceneCategory.Kissing or SceneCategory.Tapping
                    or SceneCategory.MouthSuction or SceneCategory.Swallowing
                    or SceneCategory.ScissorsHaircut or SceneCategory.EatingCrunching
                    or SceneCategory.KeyboardMouse or SceneCategory.LoudLaughter
                    or SceneCategory.CoughSneeze or SceneCategory.AlertNotification
                    or SceneCategory.SuddenImpact =>
                    rnd > 0.72 ? 0.95 : 0.18 + rnd * 0.30,
                SceneCategory.FanAmbientNoise => 0.16 + rnd * 0.09,
                SceneCategory.SilenceOrNoise => 0.08 + rnd * 0.08,
                SceneCategory.Whispering or SceneCategory.EarBlowing or SceneCategory.BreathMoan or SceneCategory.SoftLaughter =>
                    0.20 + Math.Sin(x * 0.14) * 0.15 + rnd * 0.35,
                _ => (0.24 + 0.70 * rnd) * confidenceScale
            };

            var halfH = Math.Max(1.5, maxHalfHeight * amp);
            context.DrawRectangle(brush, null, new Rect(x, centerY - halfH, barWidth, halfH * 2), 0.9, 0.9);
        }
    }

    private static void DrawTimeRuler(DrawingContext context, double width, double rulerHeight, double totalSeconds, int divisions)
    {
        for (int i = 0; i <= divisions; i++)
        {
            var ratio = (double)i / divisions;
            var x = ratio * width;
            var tickX = Math.Clamp(x, 0.5, width - 0.5);
            context.DrawLine(RulerTickPen, new Point(tickX, rulerHeight - 4), new Point(tickX, rulerHeight + 1));

            var label = SceneCategorySelectionItem.FormatDuration(totalSeconds * ratio);
            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                RulerTypeface,
                10.0,
                RulerTextBrush);

            var textX = i == 0
                ? 2.0
                : (i == divisions ? Math.Max(2.0, width - ft.Width - 2.0) : Math.Clamp(x - ft.Width / 2.0, 2.0, Math.Max(2.0, width - ft.Width - 2.0)));
            context.DrawText(ft, new Point(textX, 0));
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var hit = FindHit(e.GetPosition(this));
        if (!ReferenceEquals(hit, _hoveredItem))
        {
            _hoveredItem = hit;
            if (hit is not null)
            {
                var state = hit.IsSelected ? "保留" : "剪除";
                var extra = string.IsNullOrWhiteSpace(hit.DetailText) ? string.Empty : $"\n{hit.DetailText}";
                ToolTip.SetTip(this, $"{hit.CategoryName} · {hit.TimeRangeText} ({hit.DurationBadgeText})\n状态：{state} · 置信度 {hit.ConfidenceText}\n左键试听 · 右键切换保留/剪除{extra}");
            }
            else
            {
                ToolTip.SetTip(this, null);
            }

            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredItem is not null)
        {
            _hoveredItem = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var hit = FindHit(e.GetPosition(this));
        if (hit is null) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed && SegmentToggleCommand?.CanExecute(hit) == true)
        {
            SegmentToggleCommand.Execute(hit);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed && SegmentClickCommand?.CanExecute(hit) == true)
        {
            SegmentClickCommand.Execute(hit);
            e.Handled = true;
        }
    }

    private SceneSegmentSelectionItem? FindHit(Point pt)
    {
        foreach (var (bounds, item) in _hitRegions)
        {
            if (bounds.Contains(pt)) return item;
        }

        return null;
    }

    /// <summary>
    /// 方案 B 低饱和四色系声学色板（触感近麦 / 口腔气息 / 非ASMR干扰 / 待复听）。
    /// </summary>
    public static Color GetCategoryColor(SceneCategory category) => category switch
    {
        SceneCategory.EarCleaning => Color.Parse("#4F46E5"),
        SceneCategory.EarMassage => Color.Parse("#4F46E5"),
        SceneCategory.MixedAsmr => Color.Parse("#4F46E5"),
        SceneCategory.EarLicking => Color.Parse("#A25375"),
        SceneCategory.MouthClicks => Color.Parse("#A25375"),
        SceneCategory.MouthSuction => Color.Parse("#B44978"),
        SceneCategory.Swallowing => Color.Parse("#96518A"),
        SceneCategory.PropVibration => Color.Parse("#197D86"),
        SceneCategory.PropFriction => Color.Parse("#4674A1"),
        SceneCategory.Kissing => Color.Parse("#A25375"),
        SceneCategory.BreathMoan => Color.Parse("#B06152"),
        SceneCategory.Heartbeat => Color.Parse("#B06152"),
        SceneCategory.EatingCrunching => Color.Parse("#B06152"),
        SceneCategory.Whispering => Color.Parse("#7C5CBF"),
        SceneCategory.EarBlowing => Color.Parse("#7C5CBF"),
        SceneCategory.SoftLaughter => Color.Parse("#7C5CBF"),
        SceneCategory.Brushing => Color.Parse("#3B73B0"),
        SceneCategory.Tapping => Color.Parse("#3B73B0"),
        SceneCategory.WaterLiquid => Color.Parse("#3B73B0"),
        SceneCategory.SprayingFizz => Color.Parse("#3B73B0"),
        SceneCategory.RubbingScratching => Color.Parse("#2F827B"),
        SceneCategory.Crinkling => Color.Parse("#2F827B"),
        SceneCategory.WritingPageTurn => Color.Parse("#2F827B"),
        SceneCategory.ScissorsHaircut => Color.Parse("#2F827B"),
        SceneCategory.Chatting => Color.Parse("#B4782C"),
        SceneCategory.SingingHumming => Color.Parse("#B4782C"),
        SceneCategory.Uncertain => Color.Parse("#B4782C"),
        SceneCategory.LoudLaughter => Color.Parse("#B24747"),
        SceneCategory.CoughSneeze => Color.Parse("#B24747"),
        SceneCategory.AlertNotification => Color.Parse("#B24747"),
        SceneCategory.SuddenImpact => Color.Parse("#B24747"),
        SceneCategory.DrinkingBreak => Color.Parse("#7B8494"),
        SceneCategory.VapingAirflow => Color.Parse("#7B8494"),
        SceneCategory.ChairMicHandling => Color.Parse("#7B8494"),
        SceneCategory.KeyboardMouse => Color.Parse("#7B8494"),
        SceneCategory.BackgroundMusic => Color.Parse("#7B8494"),
        SceneCategory.FanAmbientNoise => Color.Parse("#858E9F"),
        SceneCategory.SilenceOrNoise => Color.Parse("#8D95A5"),
        _ => Color.Parse("#8D95A5")
    };
}
