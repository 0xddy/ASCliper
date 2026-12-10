using System.Diagnostics;
using ASCliper.App.Views;
using ASCliper.Core.Pipeline;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace ASCliper.App.Services;

public interface IPlatformDialogService
{
    Task<string?> PickInputMediaFileAsync();
    Task<string?> PickFolderAsync(string title, string? suggestedStartPath = null);
    Task<LanguageConfirmationResponse> ConfirmLanguageAsync(LanguageConfirmationRequest request);
    Task OpenInExplorerAsync(string path, bool selectFile = false);
    Task CopyTextToClipboardAsync(string text);
}

/// <summary>
/// Avalonia 原生桌面文件选择、目录选择、语言确认弹窗与资源管理器定位服务。
/// </summary>
public sealed class AvaloniaPlatformDialogService : IPlatformDialogService
{
    private readonly Func<Window?> _ownerProvider;

    private static readonly FilePickerFileType MediaFileType = new("音视频文件")
    {
        Patterns =
        [
            "*.mp4", "*.mkv", "*.mov", "*.webm", "*.avi", "*.flv",
            "*.m4a", "*.flac", "*.wav", "*.mp3", "*.ogg", "*.opus", "*.aac", "*.mka", "*.wma"
        ]
    };

    public AvaloniaPlatformDialogService(Func<Window?> ownerProvider)
    {
        _ownerProvider = ownerProvider;
    }

    public async Task<string?> PickInputMediaFileAsync()
    {
        var owner = _ownerProvider();
        var storage = owner?.StorageProvider;
        if (storage is null || !storage.CanOpen)
            return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要分析的 ASMR 音频或视频文件",
            AllowMultiple = false,
            FileTypeFilter = [MediaFileType, FilePickerFileTypes.All]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title, string? suggestedStartPath = null)
    {
        var owner = _ownerProvider();
        var storage = owner?.StorageProvider;
        if (storage is null || !storage.CanPickFolder)
            return null;

        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(suggestedStartPath) && Directory.Exists(suggestedStartPath))
        {
            try
            {
                startFolder = await storage.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(suggestedStartPath)));
            }
            catch
            {
                // 忽略无效初始目录
            }
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder
        });

        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<LanguageConfirmationResponse> ConfirmLanguageAsync(LanguageConfirmationRequest request)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var owner = _ownerProvider();
            if (owner is null)
                return new LanguageConfirmationResponse(true, request.DetectedLanguage);

            var dialog = new LanguageConfirmWindow(request);
            var result = await dialog.ShowDialog<LanguageConfirmationResponse?>(owner);
            return result ?? new LanguageConfirmationResponse(false, request.DetectedLanguage);
        });
    }

    public Task OpenInExplorerAsync(string path, bool selectFile = false)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return Task.CompletedTask;

        // 将磁盘探测与 explorer.exe 启动放到后台线程，避免慢速盘或网盘路径阻塞 UI 线程
        return Task.Run(() =>
        {
            var full = Path.GetFullPath(path);
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (selectFile && !File.Exists(full))
            {
                var parent = Path.GetDirectoryName(full);
                if (parent is null || !Directory.Exists(parent)) return;
                psi.ArgumentList.Add(parent);
            }
            else if (selectFile)
            {
                psi.ArgumentList.Add($"/select,{full}");
            }
            else
            {
                var dir = File.Exists(full) ? Path.GetDirectoryName(full) ?? full : full;
                Directory.CreateDirectory(dir);
                psi.ArgumentList.Add(dir);
            }
            using var process = Process.Start(psi);
        });
    }

    public async Task CopyTextToClipboardAsync(string text)
    {
        var owner = _ownerProvider();
        var clipboard = owner?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text ?? string.Empty);
        }
    }
}

/// <summary>
/// 无头环境/默认回退对话框服务（自动确认语言，不弹出阻塞窗口）。
/// </summary>
public sealed class HeadlessPlatformDialogService : IPlatformDialogService
{
    public Task<string?> PickInputMediaFileAsync() => Task.FromResult<string?>(null);
    public Task<string?> PickFolderAsync(string title, string? suggestedStartPath = null) => Task.FromResult<string?>(null);

    public Task<LanguageConfirmationResponse> ConfirmLanguageAsync(LanguageConfirmationRequest request) =>
        Task.FromResult(new LanguageConfirmationResponse(true, request.DetectedLanguage));

    public Task OpenInExplorerAsync(string path, bool selectFile = false) => Task.CompletedTask;
    public Task CopyTextToClipboardAsync(string text) => Task.CompletedTask;
}
