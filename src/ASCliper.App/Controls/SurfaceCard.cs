using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ASCliper.App.Controls;

/// <summary>
/// 通用纯白 Bento 表面卡片容器，支持可选顶栏（标题、副标题、左侧附加槽、右侧操作槽）与自定义内边距。
/// </summary>
public class SurfaceCard : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SurfaceCard, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<SurfaceCard, string?>(nameof(Subtitle));

    public static readonly StyledProperty<object?> HeaderExtraProperty =
        AvaloniaProperty.Register<SurfaceCard, object?>(nameof(HeaderExtra));

    public static readonly StyledProperty<object?> HeaderRightProperty =
        AvaloniaProperty.Register<SurfaceCard, object?>(nameof(HeaderRight));

    public static readonly StyledProperty<Thickness> ContentPaddingProperty =
        AvaloniaProperty.Register<SurfaceCard, Thickness>(nameof(ContentPadding), new Thickness(16));

    public static readonly StyledProperty<CornerRadius> CardCornerRadiusProperty =
        AvaloniaProperty.Register<SurfaceCard, CornerRadius>(nameof(CardCornerRadius), new CornerRadius(14));

    public static readonly StyledProperty<bool> HasHeaderProperty =
        AvaloniaProperty.Register<SurfaceCard, bool>(nameof(HasHeader), false);

    public static readonly StyledProperty<IBrush?> CardBorderBrushProperty =
        AvaloniaProperty.Register<SurfaceCard, IBrush?>(nameof(CardBorderBrush));

    static SurfaceCard()
    {
        TitleProperty.Changed.AddClassHandler<SurfaceCard>((c, _) => c.UpdateHasHeader());
        HeaderExtraProperty.Changed.AddClassHandler<SurfaceCard>((c, _) => c.UpdateHasHeader());
        HeaderRightProperty.Changed.AddClassHandler<SurfaceCard>((c, _) => c.UpdateHasHeader());
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public object? HeaderExtra
    {
        get => GetValue(HeaderExtraProperty);
        set => SetValue(HeaderExtraProperty, value);
    }

    public object? HeaderRight
    {
        get => GetValue(HeaderRightProperty);
        set => SetValue(HeaderRightProperty, value);
    }

    public Thickness ContentPadding
    {
        get => GetValue(ContentPaddingProperty);
        set => SetValue(ContentPaddingProperty, value);
    }

    public CornerRadius CardCornerRadius
    {
        get => GetValue(CardCornerRadiusProperty);
        set => SetValue(CardCornerRadiusProperty, value);
    }

    public bool HasHeader
    {
        get => GetValue(HasHeaderProperty);
        set => SetValue(HasHeaderProperty, value);
    }

    public IBrush? CardBorderBrush
    {
        get => GetValue(CardBorderBrushProperty);
        set => SetValue(CardBorderBrushProperty, value);
    }

    private void UpdateHasHeader()
    {
        HasHeader = !string.IsNullOrWhiteSpace(Title) || HeaderExtra is not null || HeaderRight is not null;
    }
}
