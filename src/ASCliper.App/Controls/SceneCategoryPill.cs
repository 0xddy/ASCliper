using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace ASCliper.App.Controls;

/// <summary>
/// 场景分类筛选胶囊开关（Scheme B 轻量去色块设计：白色描边 + 色点 + 时长统计）。
/// </summary>
public sealed class SceneCategoryPill : ToggleButton
{
    public static readonly StyledProperty<string?> CategoryNameProperty =
        AvaloniaProperty.Register<SceneCategoryPill, string?>(nameof(CategoryName));

    public static readonly StyledProperty<string?> StatsTextProperty =
        AvaloniaProperty.Register<SceneCategoryPill, string?>(nameof(StatsText));

    public static readonly StyledProperty<IBrush?> DotBrushProperty =
        AvaloniaProperty.Register<SceneCategoryPill, IBrush?>(nameof(DotBrush));

    public string? CategoryName
    {
        get => GetValue(CategoryNameProperty);
        set => SetValue(CategoryNameProperty, value);
    }

    public string? StatsText
    {
        get => GetValue(StatsTextProperty);
        set => SetValue(StatsTextProperty, value);
    }

    public IBrush? DotBrush
    {
        get => GetValue(DotBrushProperty);
        set => SetValue(DotBrushProperty, value);
    }
}
