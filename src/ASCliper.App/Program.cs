using Avalonia;
using ASCliper.App.Services;

namespace ASCliper.App;

internal sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--apply-portable-update", var id] && int.TryParse(id, out var pid))
        {
            PortableUpdate.RunHelper(pid);
            return;
        }
        if (!PortableUpdate.RecoverOnStartup(AppContext.BaseDirectory))
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
