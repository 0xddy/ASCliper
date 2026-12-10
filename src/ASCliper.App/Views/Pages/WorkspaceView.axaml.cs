using ASCliper.App.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;

namespace ASCliper.App.Views.Pages;

public sealed partial class WorkspaceView : UserControl
{
    public WorkspaceView()
    {
        InitializeComponent();
    }

    private async void OnDropzonePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && DataContext is MainWindowViewModel vm)
        {
            await vm.PickInputMediaAsync();
        }
    }

    private void OnSegmentRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: SceneSegmentSelectionItem item } && DataContext is MainWindowViewModel vm)
        {
            vm.FocusSegmentCommand.Execute(item);
        }
    }

    private void OnExportBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.IsExportPopoverOpen = false;
        }
    }
}
