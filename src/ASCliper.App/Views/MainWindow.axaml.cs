using ASCliper.App.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace ASCliper.App.Views;

public sealed partial class MainWindow : Window
{
    private bool _useCustomTitleBar;
    private readonly DispatcherTimer _dragLeaveTimer;

    public MainWindow()
    {
        InitializeComponent();

        _dragLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _dragLeaveTimer.Tick += OnDragLeaveTimerTick;

        // Linux (X11/Wayland) 与 macOS 下由系统窗口管理器提供原生标题栏，
        // 避免 ExtendClientAreaToDecorationsHint 在 Linux X11 下无效导致出现“系统标题栏 + 自绘标题栏”双重重复窗口控件。
        ConfigureWindowChrome(preferNativeDecorations: !OperatingSystem.IsWindows());

        AddHandler(DragDrop.DragEnterEvent, OnMediaDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnMediaDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnMediaDragLeave);
        AddHandler(DragDrop.DropEvent, OnMediaDrop);
        AddHandler(KeyDownEvent, OnWindowKeyDown);
    }

    internal bool IsCustomWindowControlsVisible => CustomWindowControlsPanel.IsVisible;

    internal void ConfigureWindowChrome(bool preferNativeDecorations)
    {
        if (preferNativeDecorations)
        {
            ExtendClientAreaToDecorationsHint = false;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.Default;
            ExtendClientAreaTitleBarHeightHint = -1;
            ApplyCustomChromeVisibility(showCustomControls: false);
        }
        else
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = 64;
            ApplyCustomChromeVisibility(showCustomControls: true);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SyncWindowChromeFromPlatform();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsExtendedIntoWindowDecorationsProperty
            || change.Property == OffScreenMarginProperty)
        {
            SyncWindowChromeFromPlatform();
        }
        else if (change.Property == WindowStateProperty)
        {
            UpdateMaximizeButtonState();
            SyncOffScreenMargin();
        }
    }

    private void SyncWindowChromeFromPlatform()
    {
        if (!ExtendClientAreaToDecorationsHint)
        {
            ApplyCustomChromeVisibility(showCustomControls: false);
            return;
        }

        // 若真实桌面窗口管理器拒绝了客户端区扩展（IsExtendedIntoWindowDecorations == false），
        // 说明系统已绘制原生标题栏，此时自动隐藏自绘窗口按钮以防重复。
        var isHeadless = PlatformImpl?.GetType().Name.Contains("Headless", StringComparison.OrdinalIgnoreCase) == true;
        var shouldShow = IsExtendedIntoWindowDecorations || isHeadless;
        ApplyCustomChromeVisibility(shouldShow);
    }

    private void ApplyCustomChromeVisibility(bool showCustomControls)
    {
        _useCustomTitleBar = showCustomControls;
        if (CustomWindowControlsPanel is not null)
        {
            CustomWindowControlsPanel.IsVisible = showCustomControls;
        }

        if (GpuStatusBadgeButton is not null)
        {
            GpuStatusBadgeButton.Margin = showCustomControls
                ? new Thickness(0, 0, 12, 0)
                : new Thickness(0, 0, 20, 0);
        }

        SyncOffScreenMargin();
        UpdateMaximizeButtonState();
    }

    private void SyncOffScreenMargin()
    {
        if (RootDockPanel is null) return;
        RootDockPanel.Margin = _useCustomTitleBar && IsExtendedIntoWindowDecorations
            ? OffScreenMargin
            : default;
    }

    private void UpdateMaximizeButtonState()
    {
        if (MaximizeIcon is null || MaximizeButton is null) return;

        var isMaximized = WindowState == WindowState.Maximized;
        var iconKey = isMaximized ? "IconWindowRestore" : "IconWindowMaximize";
        if (Application.Current?.TryFindResource(iconKey, out var resource) == true && resource is Geometry geometry)
        {
            MaximizeIcon.Data = geometry;
        }

        ToolTip.SetTip(MaximizeButton, isMaximized ? "还原" : "最大化");
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_useCustomTitleBar)
            return;

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized
                    ? WindowState.Normal
                    : WindowState.Maximized;
            }
            else
            {
                BeginMoveDrag(e);
            }
        }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (e.Key == Key.Escape)
        {
            if (vm.IsFfmpegPromptOpen)
            {
                vm.CloseFfmpegPrompt();
                e.Handled = true;
                return;
            }

            if (vm.HasErrorAlert)
            {
                vm.DismissErrorAlert();
                e.Handled = true;
                return;
            }

            if (vm.IsExportPopoverOpen || vm.IsAnalyzeDrawerOpen)
            {
                vm.CloseOverlays();
                e.Handled = true;
                return;
            }

            if (vm.IsPreviewPlaying)
            {
                vm.StopPreview();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.O && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            await vm.PickInputMediaAsync();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _dragLeaveTimer.Stop();
        base.OnClosed(e);
    }

    private void OnDragLeaveTimerTick(object? sender, EventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (DataContext is MainWindowViewModel vm && vm.IsDragOver)
            vm.IsDragOver = false;
    }

    private void OnMediaDragEnter(object? sender, DragEventArgs e) => UpdateDragOverState(e);

    private void OnMediaDragOver(object? sender, DragEventArgs e) => UpdateDragOverState(e);

    private void UpdateDragOverState(DragEventArgs e)
    {
        _dragLeaveTimer.Stop();

        var files = e.DataTransfer.TryGetFiles();
        var hasFiles = files is not null && files.Any();
        e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (DataContext is MainWindowViewModel vm && vm.IsDragOver != hasFiles)
            vm.IsDragOver = hasFiles;
    }

    private void OnMediaDragLeave(object? sender, DragEventArgs e)
    {
        // 子控件边界切换会冒泡触发 DragLeave，随后同帧或下一帧会立刻触发新子控件的 DragEnter/DragOver；
        // 使用短延迟防抖，仅在真正离开窗口后才清除高亮态，彻底消除闪烁抖动。
        _dragLeaveTimer.Stop();
        _dragLeaveTimer.Start();
    }

    private void OnMediaDrop(object? sender, DragEventArgs e)
    {
        _dragLeaveTimer.Stop();
        if (DataContext is not MainWindowViewModel vm) return;
        vm.IsDragOver = false;
        e.Handled = true;

        var firstFile = e.DataTransfer.TryGetFiles()?.FirstOrDefault();
        var localPath = firstFile?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            vm.AcceptDroppedMediaFile(localPath);
        }
    }
}
