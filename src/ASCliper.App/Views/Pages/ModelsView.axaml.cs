using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace ASCliper.App.Views.Pages;

public sealed partial class ModelsView : UserControl
{
    public ModelsView()
    {
        InitializeComponent();
    }

    private void OnMoreMenuItemClick(object? sender, RoutedEventArgs e)
    {
        // Button runs its bound command after Click. Closing the flyout synchronously
        // detaches the menu item and clears the command before it can run.
        Dispatcher.UIThread.Post(() => ModelsDirMoreButton.Flyout?.Hide());
    }
}
