using ASCliper.App.Services;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Runtime.CompilerServices;

namespace ASCliper.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ProgramRelease? _availableRelease;
    private readonly CancellationTokenSource _updateLifetime = new();
    [ObservableProperty] private string _updateStatus = "可检查 GitHub Release 的最新版本";
    [ObservableProperty] private bool _hasProgramUpdate;
    [ObservableProperty] private bool _updateInProgress;
    [ObservableProperty] private string _releaseToken = "";
    private static string AutoUpdateFlag => Path.Combine(AppContext.BaseDirectory, "data", "config", "auto-update");
    [ObservableProperty] private bool _autoInstallUpdates = File.Exists(AutoUpdateFlag);
    partial void OnAutoInstallUpdatesChanged(bool value)
    {
        try
        {
            if (value)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoUpdateFlag)!);
                File.WriteAllText(AutoUpdateFlag, "1");
            }
            else File.Delete(AutoUpdateFlag);
        }
        catch (Exception ex) { UpdateStatus = $"自动升级偏好保存失败：{ex.Message}"; }
    }
    public string CurrentRelease => PortableUpdate.InstalledTag(AppContext.BaseDirectory);
    public string SettingsNavText => HasProgramUpdate ? "设置 · 有更新" : "设置";
    partial void OnHasProgramUpdateChanged(bool value) => OnPropertyChanged(nameof(SettingsNavText));

    internal async Task StartupUpdateAsync()
    {
        var error = Path.Combine(AppContext.BaseDirectory, ".ascl-update-error.txt");
        if (File.Exists(error))
        {
            try { UpdateStatus = "上次升级未完成：" + File.ReadAllText(error); File.Delete(error); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return;
        }
        if (CurrentRelease != "full-0.0")
        {
            await CheckProgramUpdateAsync();
            if (!_disposed && AutoInstallUpdates && HasProgramUpdate && !HasInputMedia && CanRestartForUpdate())
                await InstallUpdateAsync(automatic: true);
        }
    }

    [RelayCommand]
    private async Task CheckProgramUpdateAsync()
    {
        if (UpdateInProgress) return;
        UpdateInProgress = true;
        HasProgramUpdate = false;
        _availableRelease = null;
        UpdateStatus = "正在检查 GitHub Release…";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var release = await ReleaseUpdateClient.LatestAsync(timeout.Token);
            HasProgramUpdate = release.Version > ReleaseUpdateClient.ParseTag(CurrentRelease);
            _availableRelease = HasProgramUpdate ? release : null;
            UpdateStatus = HasProgramUpdate ? $"可升级至 {release.Tag} · {release.Size / 1048576:N0} MiB" : $"已是最新版本 {CurrentRelease}";
        }
        catch (OperationCanceledException) { UpdateStatus = "检查已取消或超时，可重新检查"; }
        catch (Exception ex) { UpdateStatus = ex.Message; }
        finally { UpdateInProgress = false; }
    }

    [RelayCommand]
    private async Task SaveReleaseTokenAsync()
    {
        if (UpdateInProgress || string.IsNullOrWhiteSpace(ReleaseToken)) return;
        try { ReleaseUpdateClient.SaveToken(ReleaseToken); ReleaseToken = ""; await CheckProgramUpdateAsync(); }
        catch (Exception ex) { UpdateStatus = $"保存读取令牌失败：{ex.Message}"; }
    }

    [RelayCommand]
    private void ForgetReleaseToken()
    {
        if (UpdateInProgress) return;
        try { ReleaseUpdateClient.ForgetToken(); ReleaseToken = ""; HasProgramUpdate = false; _availableRelease = null; UpdateStatus = "已清除本机保存的读取令牌"; }
        catch (Exception ex) { UpdateStatus = ex.Message; }
    }

    private bool CanRestartForUpdate() => !IsBusy && !IsDownloadingModels && !IsDownloadingFfmpeg;

    [RelayCommand]
    private Task InstallProgramUpdateAsync() => InstallUpdateAsync(automatic: false);

    private async Task InstallUpdateAsync(bool automatic)
    {
        if (UpdateInProgress || _availableRelease is not { } release) return;
        if (!CanRestartForUpdate()) { UpdateStatus = "请等待当前分析、导出或下载完成后再更新"; return; }
        if (!OperatingSystem.IsWindows() || RuntimeFeature.IsDynamicCodeSupported)
        { UpdateStatus = "请在 Windows Native AOT 便携版中安装更新"; return; }
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        string? stage = null;
        UpdateInProgress = true;
        try
        {
            stage = PortableUpdate.CreateStage(AppContext.BaseDirectory);
            var zip = Path.Combine(stage, "download.zip");
            var progress = new Progress<int>(p => UpdateStatus = $"正在下载 {release.Tag} · {p}%");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            await ReleaseUpdateClient.DownloadAsync(release, zip, progress, timeout.Token);
            UpdateStatus = "下载校验通过，正在准备程序文件…";
            await Task.Run(() => PortableUpdate.Extract(stage, release.Tag));
            File.Delete(zip);
            if (_disposed || !CanRestartForUpdate() || (automatic && (HasInputMedia || !AutoInstallUpdates)))
            { UpdateStatus = $"可升级至 {release.Tag}，空闲时点击「更新并重启」"; return; }
            PortableUpdate.StartHelper(stage);
            stage = null;
            desktop.Shutdown();
        }
        catch (OperationCanceledException) { UpdateStatus = "更新下载已取消"; }
        catch (Exception ex) { UpdateStatus = $"更新未完成：{ex.Message}"; }
        finally
        {
            if (stage is not null) await Task.Run(() => PortableUpdate.TryClean(stage));
            UpdateInProgress = false;
        }
    }
}
