using ASCliper.App.Services;
using ASCliper.App.ViewModels;
using ASCliper.App.Views;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace ASCliper.App;

public sealed partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainWindow? window = null;
            var vm = new MainWindowViewModel(
                workerClient: new WorkerProcessClient(),
                dialogService: new AvaloniaPlatformDialogService(() => window),
                stateStore: new JsonAppStateStore(),
                audioPreview: new WindowsSegmentAudioPreviewService());

            window = new MainWindow { DataContext = vm };
            desktop.MainWindow = window;
            window.Opened += async (_, _) => await vm.StartupUpdateAsync();
            desktop.Exit += (_, _) => vm.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
