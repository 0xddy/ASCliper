using Avalonia;
using Avalonia.Controls;

namespace ASCliper.App.Controls;

/// <summary>
/// 通用双栏设置条目组件（左侧标题与说明，右侧承载开关、输入框、下拉框或按钮）。
/// </summary>
public sealed class SettingRow : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SettingRow, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<SettingRow, string?>(nameof(Description));

    public static readonly StyledProperty<bool> IsFirstProperty =
        AvaloniaProperty.Register<SettingRow, bool>(nameof(IsFirst), false);

    public static readonly StyledProperty<bool> IsDescriptionMonospaceProperty =
        AvaloniaProperty.Register<SettingRow, bool>(nameof(IsDescriptionMonospace), false);

    public static readonly StyledProperty<bool> HasDescriptionProperty =
        AvaloniaProperty.Register<SettingRow, bool>(nameof(HasDescription), false);

    static SettingRow()
    {
        IsFirstProperty.Changed.AddClassHandler<SettingRow>((c, _) => c.PseudoClasses.Set(":first", c.IsFirst));
        IsDescriptionMonospaceProperty.Changed.AddClassHandler<SettingRow>((c, _) => c.PseudoClasses.Set(":mono-desc", c.IsDescriptionMonospace));
        DescriptionProperty.Changed.AddClassHandler<SettingRow>((c, _) => c.HasDescription = !string.IsNullOrWhiteSpace(c.Description));
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public bool IsFirst
    {
        get => GetValue(IsFirstProperty);
        set => SetValue(IsFirstProperty, value);
    }

    public bool IsDescriptionMonospace
    {
        get => GetValue(IsDescriptionMonospaceProperty);
        set => SetValue(IsDescriptionMonospaceProperty, value);
    }

    public bool HasDescription
    {
        get => GetValue(HasDescriptionProperty);
        private set => SetValue(HasDescriptionProperty, value);
    }
}
