using ASCliper.Core.Pipeline;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ASCliper.App.Views;

public sealed partial class LanguageConfirmWindow : Window
{
    private static readonly string[] Languages = ["zh", "ja", "ko", "en"];

    public LanguageConfirmWindow()
    {
        InitializeComponent();
        LanguageComboBox.ItemsSource = Languages;
        LanguageComboBox.SelectedIndex = 0;
    }

    public LanguageConfirmWindow(LanguageConfirmationRequest request) : this()
    {
        var detail = string.IsNullOrWhiteSpace(request.ConfidenceDetail)
            ? string.Empty
            : $"\n识别说明：{request.ConfidenceDetail}";
        SummaryTextBlock.Text = $"系统自动检测到音频语言为：{request.DetectedLanguage}{detail}";

        var options = Languages.ToList();
        if (!string.IsNullOrWhiteSpace(request.DetectedLanguage) && !options.Contains(request.DetectedLanguage, StringComparer.OrdinalIgnoreCase))
        {
            options.Insert(0, request.DetectedLanguage);
        }

        LanguageComboBox.ItemsSource = options;
        var idx = options.FindIndex(l => string.Equals(l, request.DetectedLanguage, StringComparison.OrdinalIgnoreCase));
        LanguageComboBox.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        var selected = LanguageComboBox.SelectedItem?.ToString() ?? "zh";
        Close(new LanguageConfirmationResponse(true, selected));
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        var selected = LanguageComboBox.SelectedItem?.ToString() ?? "zh";
        Close(new LanguageConfirmationResponse(false, selected));
    }
}
