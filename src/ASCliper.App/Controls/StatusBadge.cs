using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace ASCliper.App.Controls;

public enum BadgeTone
{
    Neutral,
    Accent,
    Success,
    Warning,
    Danger
}

/// <summary>
/// 通用语义状态徽章组件，支持色点、矢量图标、等宽数字与胶囊样式。
/// </summary>
public sealed class StatusBadge : TemplatedControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<StatusBadge, string?>(nameof(Text));

    public static readonly StyledProperty<BadgeTone> ToneProperty =
        AvaloniaProperty.Register<StatusBadge, BadgeTone>(nameof(Tone), BadgeTone.Neutral);

    public static readonly StyledProperty<IBrush?> DotBrushProperty =
        AvaloniaProperty.Register<StatusBadge, IBrush?>(nameof(DotBrush));

    public static readonly StyledProperty<Geometry?> IconDataProperty =
        AvaloniaProperty.Register<StatusBadge, Geometry?>(nameof(IconData));

    public static readonly StyledProperty<bool> IsMonospaceProperty =
        AvaloniaProperty.Register<StatusBadge, bool>(nameof(IsMonospace), false);

    public static readonly StyledProperty<bool> IsPillProperty =
        AvaloniaProperty.Register<StatusBadge, bool>(nameof(IsPill), false);

    public static readonly StyledProperty<bool> HasDotProperty =
        AvaloniaProperty.Register<StatusBadge, bool>(nameof(HasDot), false);

    public static readonly StyledProperty<bool> HasIconProperty =
        AvaloniaProperty.Register<StatusBadge, bool>(nameof(HasIcon), false);

    static StatusBadge()
    {
        ToneProperty.Changed.AddClassHandler<StatusBadge>((c, _) => c.SyncPseudoClasses());
        IsMonospaceProperty.Changed.AddClassHandler<StatusBadge>((c, _) => c.SyncPseudoClasses());
        IsPillProperty.Changed.AddClassHandler<StatusBadge>((c, _) => c.SyncPseudoClasses());
        DotBrushProperty.Changed.AddClassHandler<StatusBadge>((c, _) => c.HasDot = c.DotBrush is not null);
        IconDataProperty.Changed.AddClassHandler<StatusBadge>((c, _) => c.HasIcon = c.IconData is not null);
    }

    public StatusBadge()
    {
        SyncPseudoClasses();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public BadgeTone Tone
    {
        get => GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public IBrush? DotBrush
    {
        get => GetValue(DotBrushProperty);
        set => SetValue(DotBrushProperty, value);
    }

    public Geometry? IconData
    {
        get => GetValue(IconDataProperty);
        set => SetValue(IconDataProperty, value);
    }

    public bool IsMonospace
    {
        get => GetValue(IsMonospaceProperty);
        set => SetValue(IsMonospaceProperty, value);
    }

    public bool IsPill
    {
        get => GetValue(IsPillProperty);
        set => SetValue(IsPillProperty, value);
    }

    public bool HasDot
    {
        get => GetValue(HasDotProperty);
        private set => SetValue(HasDotProperty, value);
    }

    public bool HasIcon
    {
        get => GetValue(HasIconProperty);
        private set => SetValue(HasIconProperty, value);
    }

    private void SyncPseudoClasses()
    {
        PseudoClasses.Set(":neutral", Tone == BadgeTone.Neutral);
        PseudoClasses.Set(":accent", Tone == BadgeTone.Accent);
        PseudoClasses.Set(":success", Tone == BadgeTone.Success);
        PseudoClasses.Set(":warning", Tone == BadgeTone.Warning);
        PseudoClasses.Set(":danger", Tone == BadgeTone.Danger);
        PseudoClasses.Set(":mono", IsMonospace);
        PseudoClasses.Set(":pill", IsPill);
    }
}
