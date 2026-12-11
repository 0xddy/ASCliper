using System.Net;
using ASCliper.App;
using ASCliper.App.Services;
using ASCliper.App.ViewModels;
using ASCliper.App.Views;
using ASCliper.Core.Configuration;
using ASCliper.Core.Ipc;
using ASCliper.Core.Models;
using ASCliper.Core.Pipeline;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using ASCliper.Inference.Catalog;
using ASCliper.Inference.Download;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(ASCliper.App.Tests.TestAppBuilder))]

namespace ASCliper.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class AvaloniaHeadlessTests
{
    [AvaloniaFact]
    public async Task ModelFolderMenu_OpensTheApplicationFolderAndPersistsAnExplicitSelection()
    {
        var chosen = Path.Combine(Path.GetTempPath(), "模型 目录", Guid.NewGuid().ToString("N"));
        var dialogs = new FakeDialogService("", chosen, "zh");
        var store = new InMemoryAppStateStore();
        using var vm = new MainWindowViewModel(dialogService: dialogs, stateStore: store);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            vm.NavigateCommand.Execute(AppPage.Environment);
            window.UpdateLayout();
            var menu = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ModelsDirMoreButton");
            var flyout = Assert.IsType<Flyout>(menu.Flyout);
            void ClickItem(string label)
            {
                flyout.ShowAt(menu);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var root = Assert.IsAssignableFrom<Control>(flyout.Content);
                var popup = TopLevel.GetTopLevel(root)!;
                popup.UpdateLayout();
                var button = root.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == label));
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), popup)!.Value;
                popup.MouseDown(point, Avalonia.Input.MouseButton.Left);
                popup.MouseUp(point, Avalonia.Input.MouseButton.Left);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.False(flyout.IsOpen);
            }

            ClickItem("打开所在目录");
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "models"), Assert.Single(dialogs.OpenedFolders));
            ClickItem("更改模型目录…");
            if (vm.PickModelsDirectoryCommand.ExecutionTask is { } task) await task;
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "models"), Assert.Single(dialogs.SuggestedFolders));
            Assert.Equal(chosen, vm.ModelsDirectory);
            Assert.Equal(chosen, store.Preferences?.Settings.ModelsDirectory);
            ClickItem("打开所在目录");
            Assert.Equal(chosen, dialogs.OpenedFolders.Last());
            Assert.Equal(2, dialogs.OpenedFolders.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LongWorkspace_ReusesVisibleRowsAndRefreshesOnlyWhenFilterMembershipChanges()
    {
        using var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            var segments = Enumerable.Range(0, 2000).Select(i =>
            {
                var category = i % 2 == 0 ? SceneCategory.EarCleaning : SceneCategory.Chatting;
                return new SceneSegment($"s{i}", i * 6, i * 6 + 6, category, SceneCatalog.Get(category).Group, 0.9f);
            }).ToArray();
            vm.LoadAnalysisResult(new SceneAnalysisResult("long", "long.mp4", 12000, "zh", segments));
            void RenderFrame()
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
            }
            RenderFrame();
            var details = window.GetVisualDescendants().OfType<ItemsControl>()
                .Single(control => ReferenceEquals(control.ItemsSource, vm.FilteredTimelineSegments));
            var scroller = details.GetVisualAncestors().OfType<ScrollViewer>().First();
            scroller.ScrollToEnd();
            RenderFrame();
            var visible = details.GetRealizedContainers().ToArray();
            Assert.InRange(visible.Length, 1, 50);
            Assert.Same(vm.TimelineSegments[^1], details.ContainerFromIndex(1999)?.DataContext);
            var refreshes = 0;
            vm.FilteredTimelineSegments.CollectionChanged += (_, _) => refreshes++;
            vm.NonAsmrSceneCategories.Single().IsSelected = true;
            RenderFrame();
            Assert.Equal(0, refreshes);
            Assert.Equal(visible, details.GetRealizedContainers().ToArray());
            Assert.True(vm.TimelineSegments[^1].IsSelected);
            Assert.Equal("保留 2000", vm.SelectedSegmentsCountText);

            vm.AsmrSceneCategories.Single().IsSelected = false;
            vm.SegmentFilterMode = SegmentFilterMode.Selected;
            RenderFrame();
            Assert.Equal(1, refreshes);
            Assert.Equal(1000, vm.FilteredTimelineSegments.Count);
            scroller.ScrollToEnd();
            RenderFrame();
            var last = details.ContainerFromIndex(999);
            Assert.NotNull(last);
            Assert.Same(vm.TimelineSegments[^1], last.DataContext);
            var toggle = Assert.Single(last.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>());
            Assert.True(toggle.IsChecked);
            toggle.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
            RenderFrame();
            Assert.True(vm.TimelineSegments[^1].IsManualOverride);
            Assert.Equal(999, vm.FilteredTimelineSegments.Count);
            Assert.Contains("s1999", vm.BuildCurrentSelection().ExcludeSegmentIds);
            Assert.InRange(details.GetRealizedContainers().Count(), 1, 50);
            vm.SegmentFilterMode = SegmentFilterMode.Excluded;
            RenderFrame();
            Assert.Equal(3, refreshes);
            Assert.Equal(1001, vm.FilteredTimelineSegments.Count);

            // The compact overview may render several segments per pixel. Right-clicks
            // still resolve against source intervals after horizontal scrolling.
            var timeline = window.GetVisualDescendants().OfType<ASCliper.App.Controls.SceneTimelineBar>().Single();
            var horizontal = timeline.GetVisualAncestors().OfType<ScrollViewer>().First();
            timeline.BringIntoView();
            vm.TimelineZoom = 2;
            RenderFrame();
            horizontal.Offset = new Vector(horizontal.Viewport.Width / 2, 0);
            RenderFrame();
            Assert.True(timeline.ViewportOffset > 0);
            var screenPoint = timeline.TranslatePoint(new Point(horizontal.Offset.X + 90, 52), window)!.Value;
            var mouse = new Point(Math.Round(screenPoint.X), Math.Round(screenPoint.Y));
            var local = window.TranslatePoint(mouse, timeline)!.Value;
            var target = vm.TimelineSegments[(int)(local.X / timeline.Bounds.Width * segments.Length)];
            var wasSelected = target.IsSelected;
            window.MouseDown(mouse, Avalonia.Input.MouseButton.Right);
            window.MouseUp(mouse, Avalonia.Input.MouseButton.Right);
            Assert.Equal(!wasSelected, target.IsSelected);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MainWindow_SceneAnalysisMultiSelectAndSegmentOverride_WorkInHeadlessMode()
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();

        try
        {
            Assert.True(vm.IsWorkspacePage);
            Assert.False(vm.HasAnalysis);
            Assert.False(vm.CanExport);

            // 模拟阶段 A 场景分析完成（包含棉签掏耳、舔耳、低语、心跳、聊天杂谈）
            var analysis = new SceneAnalysisResult(
                MediaFingerprint: "test-fp",
                InputPath: "sample.m4a",
                TotalDurationSeconds: 180,
                DetectedLanguage: "zh",
                Segments:
                [
                    new SceneSegment("seg-1", 0, 40, SceneCategory.Chatting, SceneGroup.NonAsmr, 0.96f, TranscriptSnippet: "今天来给大家做掏耳"),
                    new SceneSegment("seg-2", 40, 95, SceneCategory.EarCleaning, SceneGroup.Asmr, 0.91f, EvidenceSummary: "棉签掏耳"),
                    new SceneSegment("seg-3", 95, 140, SceneCategory.EarLicking, SceneGroup.Asmr, 0.93f, EvidenceSummary: "舔耳"),
                    new SceneSegment("seg-4", 140, 160, SceneCategory.Whispering, SceneGroup.Asmr, 0.87f, TranscriptSnippet: "晚安好梦"),
                    new SceneSegment("seg-5", 160, 180, SceneCategory.Heartbeat, SceneGroup.Asmr, 0.90f, EvidenceSummary: "心跳")
                ]);

            vm.LoadAnalysisResult(analysis);

            window.UpdateLayout();
            var timeline = window.GetVisualDescendants().OfType<ASCliper.App.Controls.SceneTimelineBar>().Single();
            Assert.True(timeline.ViewportWidth > 0);
            vm.TimelineZoom = 4;
            window.UpdateLayout();
            Assert.InRange(timeline.Bounds.Width, timeline.ViewportWidth * 4 - 1, timeline.ViewportWidth * 4 + 1);
            vm.TimelineZoom = 1;

            Assert.True(vm.HasAnalysis);
            Assert.True(vm.CanExport);
            Assert.Equal(4, vm.AsmrSceneCategories.Count);
            Assert.Single(vm.NonAsmrSceneCategories);
            Assert.True(vm.JoinFadeEnabled);
            Assert.Equal(3, vm.BuildCurrentSettings().MinExportClipSeconds);
            vm.MinExportClipSeconds = 30;
            Assert.Equal("01:40", vm.EstimateDurationText);
            vm.SelectedBoundaryMode = BoundaryRefinementMode.Exact;
            Assert.Equal("02:20", vm.EstimateDurationText);
            vm.SelectedBoundaryMode = BoundaryRefinementMode.NaturalSmooth;
            vm.MinExportClipSeconds = 3;

            // 默认勾选全部 ASMR 场景（140s），不勾选聊天杂谈
            var defaultSelection = vm.BuildCurrentSelection();
            Assert.Equal(4, defaultSelection.ResolveSelectedSegments(analysis).Count);
            Assert.Equal(140.0, defaultSelection.EstimateDurationSeconds(analysis), precision: 2);

            // 用户取消勾选「舔耳」类别，但保留棉签掏耳/低语/心跳
            var earLicking = vm.AsmrSceneCategories.Single(c => c.Category == SceneCategory.EarLicking);
            earLicking.IsSelected = false;

            var customSelection = vm.BuildCurrentSelection();
            Assert.Equal(3, customSelection.ResolveSelectedSegments(analysis).Count);
            Assert.Equal(95.0, customSelection.EstimateDurationSeconds(analysis), precision: 2);

            // 导航切换验证
            vm.NavigateCommand.Execute(AppPage.Settings);
            Assert.True(vm.IsSettingsPage);
            Assert.Empty(vm.BuildCurrentSettings().Validate());

            // 按需导出无头 Skia 渲染截图供视觉验收（仅在设置 ASCLIPER_DUMP_UI_DIR 时生效）
            var dumpDir = Environment.GetEnvironmentVariable("ASCLIPER_DUMP_UI_DIR");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);
                vm.NavigateCommand.Execute(AppPage.Workspace);
                vm.InputMediaPath = string.Empty;
                vm.CurrentAnalysis = null;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "01_empty.png"));

                vm.InputMediaPath = @"D:\ASMR\晚安助眠_棉签掏耳与舔耳实录.m4a";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "02_loaded.png"));

                vm.LoadAnalysisResult(analysis);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "03_analyzed.png"));
                vm.IsExportPopoverOpen = true;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "03b_transitions.png"));
                vm.IsExportPopoverOpen = false;

                vm.NavigateCommand.Execute(AppPage.History);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "04_history.png"));

                vm.NavigateCommand.Execute(AppPage.Environment);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "05_models.png"));

                vm.NavigateCommand.Execute(AppPage.Settings);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "06_settings.png"));

                vm.NavigateCommand.Execute(AppPage.Logs);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "07_logs.png"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SettingsView_LongContentScrollsCleanlyAndNumericUpDownDoesNotHijackWheel()
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
        window.Show();

        try
        {
            vm.NavigateCommand.Execute(AppPage.Settings);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.GetVisualDescendants().OfType<ASCliper.App.Views.Pages.SettingsView>().Single();
            var scroller = settingsView.GetVisualDescendants().OfType<Avalonia.Controls.ScrollViewer>()
                .Single(s => s.Name == "SettingsScroller");
            var firstNud = settingsView.GetVisualDescendants().OfType<Avalonia.Controls.NumericUpDown>().First();
            var innerTextBox = firstNud.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>().Single();

            // 1. 验证设置页长内容可滚动，且 NumericUpDown 与内部 TextBox 无纵向裁切
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
            Assert.Equal(32, firstNud.Bounds.Height, precision: 1);
            Assert.True(innerTextBox.Bounds.Height <= firstNud.Bounds.Height);

            // 2. 聚焦 NumericUpDown 后在其上方滚动鼠标滚轮，应滚动页面而非误改数值
            var beforeValue = vm.ContextPreSeconds;
            innerTextBox.Focus();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var dumpDir = Environment.GetEnvironmentVariable("ASCLIPER_DUMP_UI_DIR");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "06a_settings_nud_focused.png"));
            }

            var nudCenter = firstNud.TranslatePoint(new Point(firstNud.Bounds.Width / 2, firstNud.Bounds.Height / 2), window);
            Assert.NotNull(nudCenter);
            window.MouseWheel(nudCenter!.Value, new Vector(0, -3));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal(beforeValue, vm.ContextPreSeconds);
            Assert.True(scroller.Offset.Y > 0);

            // 3. 滚到底部确认底部代理区完整可见且无裁切
            scroller.Offset = new Vector(0, scroller.Extent.Height - scroller.Viewport.Height);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "06b_settings_bottom.png"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainWindow_ChromeAvoidsLinuxDuplicationAndNavTabShadowIsUnclipped()
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();

        try
        {
            // 1. Windows 自绘标题栏模式：启用客户端扩展并显示自绘圆角窗口控制按钮
            window.ConfigureWindowChrome(preferNativeDecorations: false);
            vm.NavigateCommand.Execute(AppPage.Environment);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(window.ExtendClientAreaToDecorationsHint);
            Assert.True(window.IsCustomWindowControlsVisible);

            // 验证居中导航胶囊选中项存在阴影呼吸边距且未开启 ClipToBounds
            var checkedNavPill = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.RadioButton>()
                .Single(r => r.Classes.Contains("nav-pill") && r.IsChecked == true);
            Assert.False(checkedNavPill.ClipToBounds);
            var pillBg = checkedNavPill.GetVisualDescendants()
                .OfType<Avalonia.Controls.Border>()
                .Single(b => b.Name == "PART_Bg");
            Assert.True(pillBg.Margin.Bottom >= 3);

            var dumpDir = Environment.GetEnvironmentVariable("ASCLIPER_DUMP_UI_DIR");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);

                // 模拟悬停最小化按钮以便视觉验收圆角悬停态
                var minBtn = window.GetVisualDescendants()
                    .OfType<Avalonia.Controls.Button>()
                    .First(b => b.Classes.Contains("caption-btn"));
                var minCenter = minBtn.TranslatePoint(new Point(minBtn.Bounds.Width / 2, minBtn.Bounds.Height / 2), window);
                if (minCenter.HasValue)
                {
                    window.MouseMove(minCenter.Value);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }

                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "08_header_win_hover_min.png"));

                // 模拟悬停关闭按钮
                var closeBtn = window.GetVisualDescendants()
                    .OfType<Avalonia.Controls.Button>()
                    .Single(b => b.Classes.Contains("caption-close"));
                var closeCenter = closeBtn.TranslatePoint(new Point(closeBtn.Bounds.Width / 2, closeBtn.Bounds.Height / 2), window);
                if (closeCenter.HasValue)
                {
                    window.MouseMove(closeCenter.Value);
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }

                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "09_header_win_hover_close.png"));
            }

            // 2. Linux 原生标题栏模式：禁用客户端扩展并隐藏自绘最小化/最大化/关闭按钮，防止出现双标题栏重复控件
            window.ConfigureWindowChrome(preferNativeDecorations: true);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.False(window.ExtendClientAreaToDecorationsHint);
            Assert.False(window.IsCustomWindowControlsVisible);

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "10_header_linux_native.png"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WorkspaceDropzone_DragOverCausesZeroLayoutShift()
    {
        var vm = new MainWindowViewModel();
        var window = new MainWindow { DataContext = vm };
        window.Show();

        try
        {
            vm.NavigateCommand.Execute(AppPage.Workspace);
            vm.InputMediaPath = string.Empty;
            vm.CurrentAnalysis = null;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var dropzone = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Panel>()
                .Single(p => p.Name == "MediaDropzonePanel");
            var beforeBounds = dropzone.Bounds;
            var beforePos = dropzone.TranslatePoint(new Point(0, 0), window);

            vm.IsDragOver = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var activeBounds = dropzone.Bounds;
            var activePos = dropzone.TranslatePoint(new Point(0, 0), window);

            Assert.Equal(beforeBounds.Width, activeBounds.Width, precision: 2);
            Assert.Equal(beforeBounds.Height, activeBounds.Height, precision: 2);
            Assert.Equal(beforePos!.Value.Y, activePos!.Value.Y, precision: 2);

            var dumpDir = Environment.GetEnvironmentVariable("ASCLIPER_DUMP_UI_DIR");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "11_empty_dragover.png"));
            }

            vm.IsDragOver = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(beforeBounds.Height, dropzone.Bounds.Height, precision: 2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ComboBox_UsesCleanRoundedControlThemeWithoutSharpInnerRectOrFocusAdorner()
    {
        var vm = new MainWindowViewModel
        {
            InputMediaPath = @"D:\ASMR\sample.m4a",
            SelectedSpeechModel = SpeechModelId.WhisperLargeV3Turbo
        };
        var window = new MainWindow { DataContext = vm };
        window.Show();

        try
        {
            vm.NavigateCommand.Execute(AppPage.Workspace);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var combo = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.ComboBox>()
                .First(c => c.IsEffectivelyVisible);

            Assert.Null(combo.FocusAdorner);
            var trigger = combo.GetVisualDescendants()
                .OfType<Avalonia.Controls.Border>()
                .Single(b => b.Name == "PART_Trigger");
            Assert.Equal(new CornerRadius(8), trigger.CornerRadius);

            // 打开下拉并聚焦，验证选中项内部 ContentPresenter 保持透明（不再出现 FluentTheme 直角灰蓝底块）
            combo.Focus();
            combo.IsDropDownOpen = true;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var popup = combo.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().Single();
            Assert.True(popup.IsOpen);
            var popupRoot = popup.Child;
            Assert.NotNull(popupRoot);

            var selectedItem = popupRoot!.GetVisualDescendants()
                .OfType<Avalonia.Controls.ComboBoxItem>()
                .Single(i => i.IsSelected);
            Assert.Null(selectedItem.FocusAdorner);

            var innerPresenter = selectedItem.GetVisualDescendants()
                .OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter");
            Assert.Equal(Avalonia.Media.Brushes.Transparent, innerPresenter.Background);

            var dumpDir = Environment.GetEnvironmentVariable("ASCLIPER_DUMP_UI_DIR");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "12_combobox_open.png"));

                combo.IsDropDownOpen = false;
                combo.Focus();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "13_combobox_focused.png"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void StrictnessCards_SwitchingSelectionCausesZeroVerticalShift()
    {
        var vm = new MainWindowViewModel { InputMediaPath = @"D:\ASMR\stream_sample.mkv" };
        var window = new MainWindow { DataContext = vm };
        window.Show();

        try
        {
            vm.NavigateCommand.Execute(AppPage.Workspace);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var strictGrid = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Grid>()
                .Single(g => g.Name == "StrictnessCardsGrid");
            var firstComboBelow = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.ComboBox>()
                .First(c => c.IsEffectivelyVisible);

            var baseGridHeight = strictGrid.Bounds.Height;
            var baseComboY = firstComboBelow.TranslatePoint(new Point(0, 0), window)!.Value.Y;

            foreach (var mode in new[] { RecognitionStrictness.Relaxed, RecognitionStrictness.Strict, RecognitionStrictness.Balanced })
            {
                vm.SetStrictnessCommand.Execute(mode);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                Assert.Equal(baseGridHeight, strictGrid.Bounds.Height, precision: 2);
                Assert.Equal(baseComboY, firstComboBelow.TranslatePoint(new Point(0, 0), window)!.Value.Y, precision: 2);
            }

            // 验证动态场景总数与分类数准确同步到 UI 展示
            Assert.Equal($"{SceneCatalog.All.Count} 类场景", vm.TotalSceneCountBadge);
            Assert.Equal(24, vm.AsmrCapabilities.Count);
            Assert.Equal(14, vm.NonAsmrCapabilities.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void FormatFileSize_FormatsAllUnitsAccuratelyWithoutFormatLiteralCorruption()
    {
        // 回归验证：此前误用 C# 自定义格式 ":0.2" / ":0.1" 会将 8.85 GB 渲染为 "92 GB"、500 MB 渲染为 "5001 MB"
        Assert.Equal("512 B", MainWindowViewModel.FormatFileSize(512));
        Assert.Equal("1.5 KB", MainWindowViewModel.FormatFileSize(1536));
        Assert.Equal("500.0 MB", MainWindowViewModel.FormatFileSize(500L * 1024 * 1024));
        Assert.Equal("1.00 GB", MainWindowViewModel.FormatFileSize(1024L * 1024 * 1024));
        Assert.Equal("8.85 GB", MainWindowViewModel.FormatFileSize(9_500_000_000L));
        Assert.Equal("9.00 GB", MainWindowViewModel.FormatFileSize(9L * 1024 * 1024 * 1024));
        Assert.Equal("1.50 TB", MainWindowViewModel.FormatFileSize(1536L * 1024 * 1024 * 1024));
        Assert.Equal(string.Empty, MainWindowViewModel.FormatFileSize(-1));
    }

    [AvaloniaFact]
    public void Windows_LoadEmbeddedAppIconForTaskbar()
    {
        var mainWindow = new MainWindow { DataContext = new MainWindowViewModel() };
        var confirmWindow = new LanguageConfirmWindow();
        try
        {
            Assert.NotNull(mainWindow.Icon);
            Assert.NotNull(confirmWindow.Icon);
        }
        finally
        {
            confirmWindow.Close();
            mainWindow.Close();
        }
    }

    [AvaloniaFact]
    public async Task AnalysisFailure_ShowsPersistentActionableErrorAlertAndFfmpegDialogAndModelsMoreMenu()
    {
        // 构造模拟 FFmpeg ZIP，用于验证代理设置透传与一键下载闭环
        byte[] fakeFfmpegZip;
        using (var ms = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                using (var s = zip.CreateEntry($"ffmpeg-7.1.1-full_build-shared/bin/{exeName}").Open())
                    s.Write("FAKE-FFMPEG"u8);
                if (OperatingSystem.IsWindows())
                {
                    using (var s = zip.CreateEntry("ffmpeg-7.1.1-full_build-shared/bin/avcodec-61.dll").Open())
                        s.Write("FAKE-DLL"u8);
                }
            }
            fakeFfmpegZip = ms.ToArray();
        }

        var tempFfmpegRoot = Directory.CreateTempSubdirectory("ascliper-ui-ff-");
        var tempFfmpegDir = Path.Combine(tempFfmpegRoot.FullName, "runtimes", "ffmpeg");
        bool? capturedProxyEnabled = null;
        string? capturedProxyUrl = null;

        var failingWorker = new FailingWorkerClient("未找到 ffmpeg 可执行文件。请将 ffmpeg.exe 放置于 runtimes/ffmpeg/ 或在设置中指定路径。");
        using var vm = new MainWindowViewModel(
            workerClient: failingWorker,
            downloadManagerFactory: (proxyEnabled, proxyUrl) =>
            {
                capturedProxyEnabled = proxyEnabled;
                capturedProxyUrl = proxyUrl;
                return new ModelDownloadManager(new FakeStaticBytesHandler(fakeFfmpegZip));
            },
            ffmpegInstallDirectory: tempFfmpegDir,
            probeSystemPathForFfmpeg: false)
        {
            InputMediaPath = @"D:\ASMR\sample_stream.mp4",
            ProxyEnabled = true,
            ProxyUrl = "http://127.0.0.1:7897"
        };
        var window = new MainWindow { DataContext = vm };
        window.Show();

        try
        {
            var dumpDir = Environment.GetEnvironmentVariable("ASCLIPER_DUMP_UI_DIR");
            await vm.RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
            Assert.False(vm.IsFfmpegReady);

            // 1. 触发缺少 FFmpeg 的运行期异常：弹出风格统一的 FFmpeg 缺失弹窗（自带代理状态与下载按钮）
            await vm.StartSceneAnalysisAsync();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.False(vm.IsBusy);
            Assert.True(vm.IsFfmpegPromptOpen);
            Assert.False(vm.HasErrorAlert);
            Assert.Contains("http://127.0.0.1:7897", vm.FfmpegProxyStatusText);

            var ffmpegDialog = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Grid>()
                .Single(g => g.Name == "FfmpegMissingDialogOverlay");
            Assert.True(ffmpegDialog.IsVisible);

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Directory.CreateDirectory(dumpDir);
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "17_ffmpeg_missing_dialog.png"));

                // 同时验证下载中态（禁用「代理设置」不应出现灰色底块，进度文案精简）
                vm.IsDownloadingFfmpeg = true;
                vm.FfmpegDownloadProgress = 72;
                vm.FfmpegDownloadDetailText = "下载中 · 49.3 / 68.5 MB";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "18_ffmpeg_downloading_dialog.png"));
                vm.IsDownloadingFfmpeg = false;
            }

            // 1b. 验证弹窗内一键下载 FFmpeg 吃到代理设置，并在安装完成后自动关闭弹窗
            var pkg = FfmpegRuntimeDownloader.ResolveCurrentPlatformPackage();
            if (pkg.ExpectedArchiveSizeBytes is null)
            {
                await vm.DownloadFfmpegAsync();
                Assert.True(capturedProxyEnabled);
                Assert.Equal("http://127.0.0.1:7897", capturedProxyUrl);
                Assert.True(vm.IsFfmpegReady);
                Assert.False(vm.IsFfmpegPromptOpen);
            }
            else
            {
                // Windows 固定包启用严格大小校验：验证代理参数已正确传入下载器工厂，且失败时在弹窗内给出清晰内联提示
                await vm.DownloadFfmpegAsync();
                Assert.True(capturedProxyEnabled);
                Assert.Equal("http://127.0.0.1:7897", capturedProxyUrl);
                Assert.True(vm.HasFfmpegPromptError);
                vm.CloseFfmpegPrompt();
            }

            // 2. 验证非 FFmpeg 错误（如缺失模型）弹出统一风格错误弹窗、隐藏冗余长路径并显示「前往模型页」
            vm.ShowErrorAlert("场景分析未能完成", @"Silero VAD 模型尚未安装：H:\Apps\ASCliper\dist\ASCliper-universal-win-x64-native\models\silero-vad\silero_vad.onnx");
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(vm.HasErrorAlert);
            Assert.False(vm.IsFfmpegPromptOpen);
            Assert.True(vm.ErrorAlertSuggestModelsPage);
            Assert.Equal("Silero VAD 模型尚未安装", vm.ErrorAlertMessage);
            Assert.DoesNotContain(@"H:\", vm.ErrorAlertMessage);
            Assert.DoesNotContain(".onnx", vm.ErrorAlertMessage);
            var alertBanner = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Grid>()
                .Single(g => g.Name == "GlobalErrorAlertBanner");
            Assert.True(alertBanner.IsVisible);

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "14_error_alert.png"));
            }

            // 验证素材元信息不再重复显示「视频 / 音频」前缀
            Assert.DoesNotContain("视频", vm.InputMediaMetaLine);
            Assert.DoesNotContain("音频", vm.InputMediaMetaLine);

            const string runtimeError = @"加载 CLAP 模型失败：C:\models\clap\audio_model.onnx 输入张量维度不匹配";
            vm.ShowErrorAlert("场景分析未能完成", runtimeError);
            Assert.False(vm.ErrorAlertSuggestModelsPage);
            Assert.DoesNotContain("缺少", vm.ErrorAlertSubtitle);
            Assert.Equal(runtimeError, vm.ErrorAlertMessage);

            vm.OpenLogsFromAlertCommand.Execute(null);
            Assert.False(vm.HasErrorAlert);
            Assert.True(vm.IsLogsPage);

            // 3. 验证任务执行中居中进度弹窗完整展示加载模型、实时细节、阶段列表与动态日志，并支持收起到后台再展开
            vm.NavigateCommand.Execute(AppPage.Workspace);
            vm.InputMediaPath = @"D:\Media\Demo2026-04-22.mp4";
            const string mediaName = "Demo2026-04-22.mp4";
            const string detail = "已检测 65%（427,008 / 659,440 帧）";
            vm.BeginTaskProgress(false, mediaName);
            vm.UpdateTaskProgress(new(PipelinePhase.SpeechRecognition, 5, "执行语音活动检测 (Silero VAD)", detail, 25), false, mediaName);
            vm.TaskRecentLogs.Add("[20:46:08] 已探测媒体：视频 h264 1280x720 · 时长 21102.1s");
            vm.TaskRecentLogs.Add("[20:46:46] 分析轨就绪：21102.1s，检测到 17363 段静音");
            vm.TaskRecentLogs.Add("[20:46:51] 正在加载 Silero VAD 语音活动检测模型…");
            vm.IsBusy = true;
            vm.ElapsedText = "01:13";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(vm.IsTaskProgressModalVisible);
            Assert.False(vm.IsTaskMinimizedBannerVisible);
            Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.Contains("25%") == true);

            var taskModal = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Grid>()
                .Single(g => g.Name == "TaskProgressDialogOverlay");
            Assert.True(taskModal.IsVisible);
            Assert.Single(taskModal.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == detail);
            Assert.Equal(25, Assert.Single(taskModal.GetVisualDescendants().OfType<ProgressBar>()).Value);
            Assert.Equal(PipelinePhase.SpeechRecognition, Assert.Single(vm.TaskSteps, s => s.IsActive).Phase);

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "19_task_progress_modal.png"));
            }

            vm.MinimizeTaskProgressModalCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(vm.IsTaskProgressModalVisible);
            Assert.True(vm.IsTaskMinimizedBannerVisible);
            Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.Contains("25%") == true);
            Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.Command == vm.CancelCurrentJobCommand);
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "20_task_minimized_banner.png"));
            }

            vm.RestoreTaskProgressModalCommand.Execute(null);
            Assert.True(vm.IsTaskProgressModalVisible);
            Assert.False(vm.IsTaskMinimizedBannerVisible);
            vm.BeginTaskProgress(true, mediaName, includeReview: false);
            vm.UpdateTaskProgress(new(PipelinePhase.FinalizeAndValidateExport, 4, "执行成片完整解码校验", mediaName, 82), true, mediaName);
            Assert.Equal($"{mediaName} · 阶段 2 / 3", vm.TaskModalSubtitle);
            Assert.False(vm.HasTaskCurrentDetail);
            Assert.DoesNotContain(vm.TaskSteps, s => s.Phase == PipelinePhase.CandidateReviewLoop);
            vm.BeginTaskProgress(true, mediaName, includeReview: true);
            Assert.Equal(4, vm.TaskSteps.Count);
            vm.IsBusy = false;

            // 4. 验证模型页 FFmpeg 运行时卡与目录「更多」下拉菜单
            vm.NavigateCommand.Execute(AppPage.Environment);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var dlFfmpegBtn = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Single(b => b.Name == "ModelsPageDownloadFfmpegButton");
            Assert.True(dlFfmpegBtn.IsVisible);

            var moreBtn = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Single(b => b.Name == "ModelsDirMoreButton");
            Assert.NotNull(moreBtn.Flyout);
            moreBtn.Flyout!.ShowAt(moreBtn);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "16_models_more_menu.png"));
            }

            moreBtn.Flyout.Hide();

            // 5. 验证 FFmpeg 已就绪状态展示绿色状态标签 + Tooltip 路径（不展示灰色禁用按钮与长路径正文）
            vm.IsFfmpegReady = true;
            vm.FfmpegStatusText = "CLI 与 Shared 动态库均已就绪 · 支持音轨分析、试听与无损剪辑";
            vm.FfmpegPathToolTip = @"本地路径：H:\ASCliper\runtimes\ffmpeg\ffmpeg.exe";
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(dlFfmpegBtn.IsVisible);

            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                window.CaptureRenderedFrame()?.Save(Path.Combine(dumpDir, "19_models_ffmpeg_ready.png"));
            }
        }
        finally
        {
            window.Close();
            if (tempFfmpegRoot.Exists) tempFfmpegRoot.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_AsyncAnalyzeSelectExportFlow_UpdatesHistoryAndProgress()
    {
        var fakeWorker = new FakeWorkerClient();
        var vm = new MainWindowViewModel(fakeWorker)
        {
            InputMediaPath = "demo_asmr.m4a",
            SelectedStrictness = RecognitionStrictness.Strict
        };

        await vm.StartSceneAnalysisAsync();
        Assert.True(vm.HasAnalysis);
        Assert.Equal(2, vm.AsmrSceneCategories.Count); // 棉签掏耳 + 娇喘
        Assert.False(vm.IsBusy);

        await vm.ExportSelectedScenesAsync();
        Assert.True(vm.HasHistory);
        Assert.Single(vm.HistoryItems);
        Assert.Equal(100, vm.ProgressPercent);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task RealWorkerExportResolvesSelectionOverridesBeforeMediaAccess()
    {
        var analysis = new SceneAnalysisResult("outdated", typeof(AvaloniaHeadlessTests).Assembly.Location, 2, "zh",
            [new("x", 0, 2, SceneCategory.Whispering, SceneGroup.Asmr, 1)]);
        var selection = new SceneExportSelection(new HashSet<SceneCategory> { SceneCategory.Whispering },
            new HashSet<string> { "x" }, new HashSet<string> { "x" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var oldTrace = Environment.GetEnvironmentVariable("DOTNET_HOST_TRACE");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_HOST_TRACE", "1");
            var worker = new WorkerProcessClient();
            Task<JobExecutionReport> Export(SceneExportSelection s) =>
                worker.ExportSelectionAsync(analysis, s, ".", new ClipSettings(), _ => { }, _ => { }, timeout.Token);
            var excluded = await Assert.ThrowsAsync<InvalidOperationException>(() => Export(selection));
            Assert.Contains("请至少勾选", excluded.Message);
            var included = await Assert.ThrowsAsync<InvalidOperationException>(() => Export(selection with
                { SelectedCategories = new HashSet<SceneCategory>(), ExcludeSegmentIds = new HashSet<string>() }));
            Assert.Contains("源素材已变更", included.Message);
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_HOST_TRACE", oldTrace); }
    }

    [AvaloniaFact]
    public void BulkSelectionAppliesToOverridesAndNewInputClearsAnalysis()
    {
        using var vm = new MainWindowViewModel();
        vm.InputMediaPath = "first.wav";
        var analysis = new SceneAnalysisResult("", vm.InputMediaPath, 4, "zh",
            [new("1", 0, 2, SceneCategory.EarCleaning, SceneGroup.Asmr, 1),
             new("2", 2, 4, SceneCategory.Chatting, SceneGroup.NonAsmr, 1)]);
        vm.LoadAnalysisResult(analysis);
        vm.TimelineSegments[0].IsSelected = false;
        vm.SelectAllScenesCommand.Execute(null);
        Assert.All(vm.TimelineSegments, s => Assert.True(s.IsSelected && !s.IsManualOverride));
        vm.ClearAllScenesCommand.Execute(null);
        vm.TimelineSegments[1].IsSelected = true;
        vm.ClearAllScenesCommand.Execute(null);
        Assert.Empty(vm.BuildCurrentSelection().ResolveSelectedSegments(analysis));
        vm.TimelineSegments[1].IsSelected = true;
        vm.SelectOnlyAsmrScenesCommand.Execute(null);
        Assert.Equal(["1"], vm.BuildCurrentSelection().ResolveSelectedSegments(analysis).Select(s => s.Id));
        vm.TimelineSegments[0].IsSelected = false;
        vm.InvertSceneSelectionCommand.Execute(null);
        Assert.All(vm.TimelineSegments, s => Assert.True(s.IsSelected));
        vm.InputMediaPath = "second.wav";
        Assert.False(vm.HasAnalysis);
        Assert.False(vm.CanExport);
        Assert.Empty(vm.TimelineSegments);
        vm.LoadAnalysisResult(analysis with { InputPath = vm.InputMediaPath });
        vm.ClearInputMediaCommand.Execute(null);
        Assert.Null(vm.CurrentAnalysis);
    }

    private sealed class WorkerMediaFactAttribute : FactAttribute
    {
        public WorkerMediaFactAttribute()
        {
            try { _ = new ASCliper.Media.FfmpegCliMediaEngine(Environment.GetEnvironmentVariable("ASCLIPER_TEST_FFMPEG_PATH")).ResolveExecutablePath(); }
            catch (FileNotFoundException) { Skip = "Requires FFmpeg for the export worker."; }
        }
    }

    [WorkerMediaFact]
    public async Task CancelledWorkerExportRemovesOnlyItsStagingDirectory()
    {
        var root = Directory.CreateTempSubdirectory("ascliper-cancel-");
        try
        {
            var source = Path.Combine(root.FullName, "source.wav");
            var pcm = new float[16000 * 8];
            for (var i = 0; i < pcm.Length; i++) pcm[i] = .1f * MathF.Sin(i * .2f);
            ASCliper.Media.WavAudioIo.WritePcm16Wav(source, pcm, 16000);
            var analysis = new SceneAnalysisResult(TaskCacheManager.ComputeMediaFingerprint(source), source, 8, "en",
                [new("clip", 0, 8, SceneCategory.EarCleaning, SceneGroup.Asmr, 1)]);
            var output = Directory.CreateDirectory(Path.Combine(root.FullName, "output")).FullName;
            var sibling = Directory.CreateDirectory(SceneExportRequest.StagingPath(output, Guid.NewGuid())).FullName;
            var settings = new ClipSettings { CacheDirectory = Path.Combine(root.FullName, "cache"), ReviewEnabled = false,
                FfmpegPath = Environment.GetEnvironmentVariable("ASCLIPER_TEST_FFMPEG_PATH") };
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            bool sawStage = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new WorkerProcessClient().ExportSelectionAsync(
                analysis, analysis.CreateDefaultSelection(), output, settings, _ => { }, p =>
                {
                    if (p.Title != "导出选中场景成片") return;
                    sawStage = Directory.GetDirectories(output, ".staging-*").Length == 2;
                    cancel.Cancel();
                }, cancel.Token));
            Assert.True(sawStage);
            Assert.Equal(sibling, Assert.Single(Directory.GetFileSystemEntries(output)));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task MatchingMediaRestoresCacheAndSupplementPreservesManualChoices()
    {
        var root = Directory.CreateTempSubdirectory("ascliper-ui-cache-");
        try
        {
            var file = Path.Combine(root.FullName, "cached.wav");
            await File.WriteAllBytesAsync(file, [1, 2, 3]);
            var fp = TaskCacheManager.ComputeMediaFingerprint(file);
            var folder = Path.Combine(root.FullName, fp);
            var original = new SceneAnalysisResult(fp, file, 10, "zh",
                [new("seg", 0, 6, SceneCategory.EarLicking, SceneGroup.Asmr, .75f),
                 new("unknown", 6, 10, SceneCategory.Uncertain, SceneGroup.Uncertain, .12f)]);
            await TaskCacheManager.SaveSceneAnalysisAtomicAsync(folder, original);
            using var vm = new MainWindowViewModel(cacheDirectory: root.FullName) { InputMediaPath = file };
            for (var i = 0; i < 100 && vm.CheckingSceneCache; i++) await Task.Delay(10);
            Assert.True(vm.HasAnalysis);
            Assert.True(vm.CanSupplementScenes);
            Assert.Equal(original.Segments, vm.CurrentAnalysis!.Segments);
            vm.TimelineSegments[0].IsSelected = false;
            var snapshot = (await TaskCacheManager.ReadSceneCacheAsync(folder, fp))!.Value;
            var completed = snapshot.Supplement with
            {
                Processed = 2, Complete = true, Updates = [new("seg", SceneCategory.MouthSuction, .54f),
                    new("unknown", SceneCategory.PropVibration, .45f)]
            };
            await TaskCacheManager.WriteSupplementAsync(folder, completed, default);
            vm.LoadAnalysisResult(completed.Apply(original), preserveSelection: true);
            Assert.False(vm.CanSupplementScenes);
            Assert.False(vm.TimelineSegments[0].IsSelected);
            Assert.True(vm.TimelineSegments[0].IsManualOverride);
            Assert.Contains("seg", vm.BuildCurrentSelection().ExcludeSegmentIds);
            Assert.True(vm.TimelineSegments[1].IsSelected);
            Assert.False(vm.TimelineSegments[1].IsManualOverride);
            vm.Dispose(); // 补跑后立即退出也应保存最后一个选择。
            using var second = new MainWindowViewModel(cacheDirectory: root.FullName) { InputMediaPath = file };
            for (var i = 0; i < 100 && second.CheckingSceneCache; i++) await Task.Delay(10);
            Assert.False(second.CanSupplementScenes);
            Assert.Equal(SceneCategory.MouthSuction, second.TimelineSegments[0].Segment.Category);
            Assert.Equal(SceneCategory.PropVibration, second.TimelineSegments[1].Segment.Category);
            Assert.False(second.TimelineSegments[0].IsSelected);
            Assert.True(second.TimelineSegments[0].IsManualOverride);
            Assert.True(second.TimelineSegments[1].IsSelected);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task OldAnalysisCannotReturnAfterSwitchingAwayAndBack()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new MainWindowViewModel(new FakeWorkerClient(gate.Task)) { InputMediaPath = "first.wav" };
        var pending = vm.StartSceneAnalysisAsync();
        Assert.True(vm.IsBusy);
        vm.InputMediaPath = "second.wav";
        vm.InputMediaPath = "first.wav";
        gate.SetResult();
        await pending;
        Assert.False(vm.HasAnalysis);
        Assert.False(vm.CanExport);
    }

    [AvaloniaFact]
    public void TimelineZoomScalesScrollExtent()
    {
        var bar = new ASCliper.App.Controls.SceneTimelineBar { ViewportWidth = 600 };
        var size = new Size(double.PositiveInfinity, 108);
        bar.Measure(size);
        Assert.Equal(600, bar.DesiredSize.Width);
        bar.ZoomFactor = 4;
        bar.Measure(size);
        Assert.Equal(2400, bar.DesiredSize.Width);
    }

    [Fact]
    public async Task LocateMissingHistoryEntryDoesNotCreateOutputDirectory()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "clip.m4a");
        await new AvaloniaPlatformDialogService(() => null).OpenInExplorerAsync(missing, selectFile: true);
        Assert.False(Directory.Exists(missing));
        Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));
    }

    [Fact]
    public async Task OldExtractionCannotStopNewPreview()
    {
        var a = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var b = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var preview = new WindowsSegmentAudioPreviewService(async (_, _, start, _, _, token) =>
        {
            await (start == 0 ? a.Task : b.Task);
            token.ThrowIfCancellationRequested();
        });
        var path = typeof(AvaloniaHeadlessTests).Assembly.Location;
        var first = preview.PlaySegmentAsync(path, "a", 0, 1, path);
        var second = preview.PlaySegmentAsync(path, "b", 1, 2, path);
        a.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal("b", preview.ActiveSegmentId);
        preview.Stop();
        b.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Fact]
    public async Task WorkerProcessClient_RealCrossProcessDoctorRpc_RunsUnderWindowsJobObject()
    {
        var client = new WorkerProcessClient();
        var resp = await client.RunDoctorAsync(new ClipSettings(), CancellationToken.None);

        Assert.NotNull(resp);
        Assert.NotEmpty(resp.SelectedOnnxBackend);
        Assert.NotEmpty(resp.SelectedWhisperBackend);
        Assert.NotEmpty(resp.Components);
    }

    [Fact]
    public void AppStateStore_PersistsPreferencesAndHistoryAtomically()
    {
        var tempConfig = Path.Combine(Path.GetTempPath(), "ascliper-cfg-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JsonAppStateStore(tempConfig);
            Directory.CreateDirectory(tempConfig);
            var legacyPath = Path.Combine(tempConfig, "preferences.json");
            File.WriteAllText(legacyPath, """{"settings":{"edgeFadeEnabled":true,"joinFadeEnabled":false}}""");
            Assert.True(store.LoadPreferences()!.Settings.JoinFadeEnabled);
            File.WriteAllText(legacyPath, """{"settings":{"edgeFadeEnabled":false,"joinFadeEnabled":false}}""");
            Assert.False(store.LoadPreferences()!.Settings.JoinFadeEnabled);
            var prefs = new AppPreferencesSnapshot(
                new ClipSettings
                {
                    MinExportClipSeconds = 1.5,
                    JoinFadeEnabled = false,
                    Strictness = RecognitionStrictness.Strict,
                    SpeechModel = SpeechModelId.Qwen3Asr17B,
                    ProxyEnabled = true,
                    ProxyUrl = "http://127.0.0.1:7890"
                },
                OutputDirectory: @"D:\ASMR\Out",
                DownloadMirror: ModelDownloadMirror.HfMirrorCn);

            store.SavePreferences(prefs);
            store.SaveHistory([
                new JobExecutionReport("in.m4a", @"D:\ASMR\Out\clip.flac", @"D:\ASMR\Out", 123.4, 3.2, ReviewOutcome.Passed, 1, false, false, [], [])
            ]);

            var reloaded = new JsonAppStateStore(tempConfig);
            var loadedPrefs = reloaded.LoadPreferences();
            var loadedHistory = reloaded.LoadHistory();

            Assert.NotNull(loadedPrefs);
            Assert.Equal(1.5, loadedPrefs.Settings.MinExportClipSeconds);
            Assert.False(loadedPrefs.Settings.JoinFadeEnabled);
            Assert.Equal(RecognitionStrictness.Strict, loadedPrefs!.Settings.Strictness);
            Assert.Equal(SpeechModelId.Qwen3Asr17B, loadedPrefs.Settings.SpeechModel);
            Assert.Equal(ModelDownloadMirror.HfMirrorCn, loadedPrefs.DownloadMirror);
            Assert.Equal(@"D:\ASMR\Out", loadedPrefs.OutputDirectory);
            Assert.Single(loadedHistory);
            Assert.Equal(@"D:\ASMR\Out\clip.flac", loadedHistory[0].OutputPath);
        }
        finally
        {
            if (Directory.Exists(tempConfig)) Directory.Delete(tempConfig, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_M4DialogsLanguageConfirmPreviewTimelineAndModelDownload_WorkEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ascliper-m4ui-" + Guid.NewGuid().ToString("N")[..8]);
        var configDir = Path.Combine(tempRoot, "config");
        var modelsDir = Path.Combine(tempRoot, "models");
        Directory.CreateDirectory(modelsDir);

        try
        {
            var fakeWorker = new FakeWorkerClient();
            var fakeDialog = new FakeDialogService(@"C:\media\asmr_session.m4a", Path.Combine(tempRoot, "out"), confirmedLanguage: "zh");
            var stateStore = new JsonAppStateStore(configDir);
            var preview = new NoOpAudioPreviewService();

            using var vm = new MainWindowViewModel(
                workerClient: fakeWorker,
                dialogService: fakeDialog,
                stateStore: stateStore,
                audioPreview: preview,
                downloadManagerFactory: (_, _) => new ModelDownloadManager(new FakeStaticBytesHandler([0x08, 0x09, 0x10, 0x11])))
            {
                ModelsDirectory = modelsDir,
                SelectedStrictness = RecognitionStrictness.Strict,
                SelectedDownloadMirror = ModelDownloadMirror.HfMirrorCn
            };

            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                // 1. 文件选择与目录选择弹窗
                await vm.PickInputMediaAsync();
                await vm.PickOutputDirectoryAsync();
                Assert.Equal(@"C:\media\asmr_session.m4a", vm.InputMediaPath);

                // 2. 分析并触发交互式语言确认弹窗
                await vm.StartSceneAnalysisAsync();
                Assert.Equal(1, fakeDialog.LanguageConfirmCount);
                Assert.True(vm.HasAnalysis);
                Assert.Equal(3, vm.TimelineSegments.Count);

                // 3. 筛选仅显示已选片段（排除聊天杂谈 s1）+ 关键词搜索
                vm.ShowOnlySelectedSegments = true;
                Assert.Equal(2, vm.FilteredTimelineSegments.Count);
                vm.SegmentSearchText = "轻声呻吟";
                Assert.Equal("喘息与轻声呻吟", Assert.Single(vm.FilteredTimelineSegments).CategoryName);
                vm.SegmentSearchText = string.Empty;

                // 3b. 右键快捷开关片段保留/排除 + 主题切换持久化
                var firstSeg = vm.TimelineSegments.First();
                var beforeToggle = firstSeg.IsSelected;
                vm.ToggleSegmentSelection(firstSeg);
                Assert.Equal(!beforeToggle, firstSeg.IsSelected);
                vm.ToggleSegmentSelection(firstSeg); // 恢复

                Assert.False(vm.IsDarkTheme);
                vm.ToggleTheme();
                Assert.True(vm.IsDarkTheme);

                // 4. 分段试听开始与二次点击停止
                var earCleaningSeg = vm.FilteredTimelineSegments.First();
                await vm.ToggleSegmentPreviewAsync(earCleaningSeg);
                Assert.True(vm.IsPreviewPlaying);
                Assert.Equal(earCleaningSeg.Segment.Id, vm.ActivePreviewSegmentId);

                await vm.ToggleSegmentPreviewAsync(earCleaningSeg);
                Assert.False(vm.IsPreviewPlaying);
                Assert.Null(vm.ActivePreviewSegmentId);

                // 5. 模型下载管理：下载 Silero VAD 并刷新就绪状态
                var vadRow = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.SileroVad);
                Assert.False(vadRow.IsReady);
                await vm.DownloadModelAsync(vadRow);
                Assert.True(File.Exists(Path.Combine(modelsDir, "silero-vad", "silero_vad.onnx")));
                Assert.True(vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.SileroVad).IsReady);

                // 6. 导出并验证重启后自动恢复历史、主题与设置
                await vm.ExportSelectedScenesAsync();
                using var reloadedVm = new MainWindowViewModel(stateStore: new JsonAppStateStore(configDir));
                Assert.Equal(RecognitionStrictness.Strict, reloadedVm.SelectedStrictness);
                Assert.Equal(ModelDownloadMirror.HfMirrorCn, reloadedVm.SelectedDownloadMirror);
                Assert.True(reloadedVm.IsDarkTheme);
                Assert.Single(reloadedVm.HistoryItems);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ReviewToggleImmediatelyUpdatesRequiredModels()
    {
        using var vm = new MainWindowViewModel
        {
            SelectedSpeechModel = SpeechModelId.WhisperLargeV3Turbo,
            SelectedReviewModel = SpeechModelId.Qwen3Asr17B,
            ReviewEnabled = false
        };
        await vm.RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);
        var review = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.Qwen3Asr17B);
        var aligner = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.Qwen3ForcedAligner06B);
        Assert.False(review.IsRequired);
        vm.ReviewEnabled = true;
        Assert.True(review.IsRequired);
        Assert.True(aligner.IsRequired);
        vm.ReviewEnabled = false;
        Assert.False(review.IsRequired);
        Assert.False(aligner.IsRequired);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstModelInstallationAllowsImmediateWorkerStartup(bool batch)
    {
        var root = Directory.CreateTempSubdirectory("ascliper-first-install-");
        try
        {
            var models = Path.Combine(root.FullName, "models");
            var ffmpeg = Directory.CreateDirectory(Path.Combine(root.FullName, "runtimes", "ffmpeg"));
            File.WriteAllBytes(Path.Combine(ffmpeg.FullName, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"), [1]);
            foreach (var id in new[] { ModelComponentIds.AstAudioSet, ModelComponentIds.ClapHtsat, ModelComponentIds.WhisperLargeV3Turbo })
            {
                foreach (var asset in ModelCatalog.All[id].DefaultDownloadItems)
                {
                    var path = Path.Combine(models, asset.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var stream = File.Create(path);
                    stream.SetLength(asset.ExpectedSizeBytes ?? 1);
                }
            }

            using var vm = new MainWindowViewModel(
                downloadManagerFactory: (_, _) => new ModelDownloadManager(new FakeStaticBytesHandler([1, 2])),
                ffmpegInstallDirectory: ffmpeg.FullName, probeSystemPathForFfmpeg: false)
            {
                ModelsDirectory = models, SelectedSpeechModel = SpeechModelId.WhisperLargeV3Turbo, ReviewEnabled = false,
                InputMediaPath = Path.Combine(root.FullName, "missing-input.wav")
            };
            await vm.StartSceneAnalysisAsync();
            Assert.True(vm.ErrorAlertSuggestModelsPage);
            Assert.Contains("Silero", vm.ErrorAlertMessage);

            var vad = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.SileroVad);
            var reportedReady = false;
            vad.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vad.DownloadProgress) && vad.DownloadProgress == 100)
                    reportedReady = vad.IsReady;
            };
            // The batch should also detect a missing file even if its row still shows ready.
            if (batch) File.Delete(Path.Combine(models, "clap", "merges.txt"));
            var install = batch ? vm.DownloadRequiredModelsAsync() : vm.DownloadModelAsync(vad);
            Assert.False(vm.CanStartAnalysis);
            await vm.StartSceneAnalysisAsync();
            await install;

            Assert.True(reportedReady);
            Assert.True(vm.AreRequiredModelsReady);
            Assert.False(vm.HasErrorAlert);
            Assert.True(vm.CanStartAnalysis);
            await vm.StartSceneAnalysisAsync();
            // Only the real worker checks the media fingerprint, after its own model preflight.
            Assert.Contains("无法计算指纹", vm.ErrorAlertMessage);
            Assert.False(vm.ErrorAlertSuggestModelsPage);
        }
        finally { root.Delete(recursive: true); }
    }

    [AvaloniaFact]
    public async Task DownloadRequiredModels_UpdatesLiveRowProgressAcrossAllQueuedModels()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ascliper-batch-dl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        var modelsDir = Path.Combine(tempRoot, "models");
        var ffmpegDir = Path.Combine(tempRoot, "runtimes", "ffmpeg");
        Directory.CreateDirectory(modelsDir);
        Directory.CreateDirectory(ffmpegDir);

        try
        {
            // 预置 FFmpeg 与 AST（仅检查文件大小），保留 Silero VAD、CLAP（4 文件）与 Whisper large-v3 三个必需模型连续下载
            File.WriteAllBytes(Path.Combine(ffmpegDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"), [1, 2, 3, 4]);
            var astDesc = ModelCatalog.All[ModelComponentIds.AstAudioSet];
            foreach (var item in astDesc.DefaultDownloadItems)
            {
                var full = Path.Combine(modelsDir, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                using var fs = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
                fs.SetLength(item.ExpectedSizeBytes ?? 64);
            }

            var observedClapQueuedDuringVad = false;
            var observedWhisperQueuedDuringClap = false;
            var observedClapDownloadingLiveRow = false;
            var observedWhisperDownloadingLiveRow = false;
            var observedVadReadyBeforeClapDone = false;
            var observedClapReadyBeforeWhisperDone = false;
            MainWindowViewModel? vmRef = null;

            Func<HttpRequestMessage, byte[]> bodyFactory = req =>
            {
                var url = req.RequestUri?.AbsoluteUri ?? string.Empty;
                var vm = vmRef!;
                if (url.Contains("silero-vad", StringComparison.OrdinalIgnoreCase))
                {
                    var clapLive = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.ClapHtsat);
                    if (clapLive.IsQueued && clapLive.ActionButtonText == "排队中…")
                        observedClapQueuedDuringVad = true;
                }
                else if (url.Contains("clap-htsat", StringComparison.OrdinalIgnoreCase))
                {
                    var vadLive = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.SileroVad);
                    var clapLive = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.ClapHtsat);
                    var whisperLive = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.WhisperLargeV3);
                    if (vadLive.IsReady)
                        observedVadReadyBeforeClapDone = true;
                    if (clapLive.IsDownloading && !clapLive.IsQueued && clapLive.ActionButtonText == "下载中…")
                        observedClapDownloadingLiveRow = true;
                    if (whisperLive.IsQueued && whisperLive.ActionButtonText == "排队中…")
                        observedWhisperQueuedDuringClap = true;
                }
                else if (url.Contains("ggml-large-v3", StringComparison.OrdinalIgnoreCase))
                {
                    var clapLive = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.ClapHtsat);
                    var whisperLive = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.WhisperLargeV3);
                    if (clapLive.IsReady)
                        observedClapReadyBeforeWhisperDone = true;
                    if (whisperLive.IsDownloading && !whisperLive.IsQueued && whisperLive.ActionButtonText == "下载中…")
                        observedWhisperDownloadingLiveRow = true;
                }

                return new byte[4096];
            };

            using var vm = new MainWindowViewModel(
                stateStore: new InMemoryAppStateStore(),
                downloadManagerFactory: (_, _) => new ModelDownloadManager(new CallbackHttpHandler(bodyFactory)),
                ffmpegInstallDirectory: ffmpegDir,
                probeSystemPathForFfmpeg: false);
            vmRef = vm;
            vm.ModelsDirectory = modelsDir;
            await vm.RefreshEnvironmentCoreAsync(forceHardwareReprobe: false);

            var vadRowBefore = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.SileroVad);
            var clapRowBefore = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.ClapHtsat);
            var whisperRowBefore = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.WhisperLargeV3);
            Assert.False(vadRowBefore.IsReady);
            Assert.False(clapRowBefore.IsReady);
            Assert.False(whisperRowBefore.IsReady);

            var clapObservedProgress = false;
            var whisperObservedProgress = false;
            clapRowBefore.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ModelAssetRowViewModel.DownloadProgress) && clapRowBefore.DownloadProgress > 0)
                    clapObservedProgress = true;
            };
            whisperRowBefore.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ModelAssetRowViewModel.DownloadProgress) && whisperRowBefore.DownloadProgress > 0)
                    whisperObservedProgress = true;
            };

            await vm.DownloadRequiredModelsAsync();

            // 原地刷新应复用同一行实例，确保第 2、3 项及后续模型的实时进度条绑定不断开
            var vadRowAfter = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.SileroVad);
            var clapRowAfter = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.ClapHtsat);
            var whisperRowAfter = vm.ModelAssets.Single(m => m.ComponentId == ModelComponentIds.WhisperLargeV3);
            Assert.Same(vadRowBefore, vadRowAfter);
            Assert.Same(clapRowBefore, clapRowAfter);
            Assert.Same(whisperRowBefore, whisperRowAfter);

            Assert.True(observedClapQueuedDuringVad, "下载第 1 个模型时，第 2 个模型应显示排队中状态");
            Assert.True(observedVadReadyBeforeClapDone, "第 1 个模型完成后应立即刷新为已就绪，再继续下载第 2 个模型");
            Assert.True(observedClapDownloadingLiveRow, "下载第 2 个模型时，UI 绑定的实时行实例应显示下载中与进度条");
            Assert.True(observedWhisperQueuedDuringClap, "下载第 2 个模型时，第 3 个模型应保持排队中状态");
            Assert.True(observedClapReadyBeforeWhisperDone, "第 2 个模型完成后应立即刷新为已就绪，再继续下载第 3 个模型");
            Assert.True(observedWhisperDownloadingLiveRow, "下载第 3 个模型时，UI 绑定的实时行实例应显示下载中与进度条");
            Assert.True(clapObservedProgress, "第 2 个模型在实时行实例上应持续收到下载进度更新");
            Assert.True(whisperObservedProgress, "第 3 个模型在实时行实例上应持续收到下载进度更新");

            Assert.True(vadRowAfter.IsReady);
            Assert.True(clapRowAfter.IsReady);
            // The tiny fixture response must fail the production Whisper weight check.
            Assert.False(whisperRowAfter.IsReady);
            Assert.False(vadRowAfter.IsDownloading);
            Assert.False(clapRowAfter.IsDownloading);
            Assert.False(whisperRowAfter.IsDownloading);
            Assert.False(clapRowAfter.IsQueued);
            Assert.False(whisperRowAfter.IsQueued);
            Assert.False(vm.IsDownloadingModels);
            Assert.False(vm.AreRequiredModelsReady);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class CallbackHttpHandler(Func<HttpRequestMessage, byte[]> bodyFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var data = bodyFactory(request);
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data)
            };
            resp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(resp);
        }
    }

    private sealed class FakeDialogService(string mediaPath, string folderPath, string confirmedLanguage) : IPlatformDialogService
    {
        public List<string> OpenedFolders { get; } = [];
        public List<string?> SuggestedFolders { get; } = [];
        public int LanguageConfirmCount { get; private set; }
        public Task<string?> PickInputMediaFileAsync() => Task.FromResult<string?>(mediaPath);
        public Task<string?> PickFolderAsync(string title, string? suggestedStartPath = null)
        {
            SuggestedFolders.Add(suggestedStartPath);
            return Task.FromResult<string?>(folderPath);
        }

        public Task<LanguageConfirmationResponse> ConfirmLanguageAsync(LanguageConfirmationRequest request)
        {
            LanguageConfirmCount++;
            return Task.FromResult(new LanguageConfirmationResponse(true, confirmedLanguage));
        }

        public Task OpenInExplorerAsync(string path, bool selectFile = false)
        {
            OpenedFolders.Add(path);
            return Task.CompletedTask;
        }
        public Task CopyTextToClipboardAsync(string text) => Task.CompletedTask;
    }

    private sealed class FakeStaticBytesHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data)
            };
            resp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(resp);
        }
    }

    private sealed class FakeWorkerClient(Task? analysisGate = null) : IWorkerClient
    {
        public Task<WorkerDoctorResponse> RunDoctorAsync(ClipSettings settings, CancellationToken ct) =>
            Task.FromResult(new WorkerDoctorResponse(true, "10.0", "DirectMl", "Vulkan -> Cpu", ["GPU"], []));

        public async Task<SceneAnalysisResult> AnalyzeScenesAsync(
            string inputPath, ClipSettings settings, Action<string> onLog, Action<PipelineProgressEvent> onProgress,
            Func<LanguageConfirmationRequest, Task<LanguageConfirmationResponse>> onLanguageConfirm, CancellationToken ct, bool supplementOnly = false)
        {
            Assert.True(Path.IsPathFullyQualified(settings.ModelsDirectory));
            if (analysisGate is not null) await analysisGate;
            onLog("开始模拟分析");
            var confirm = await onLanguageConfirm(new LanguageConfirmationRequest("ja", "自动检测 92%"));
            onProgress(new PipelineProgressEvent(PipelinePhase.SceneTimelineSynthesis, 5, "合成场景", "OK", 95));
            return new SceneAnalysisResult("fp", inputPath, 60, confirm.SelectedLanguage,
            [
                new SceneSegment("s1", 0, 20, SceneCategory.Chatting, SceneGroup.NonAsmr, 0.95f, "你好"),
                new SceneSegment("s2", 20, 40, SceneCategory.EarCleaning, SceneGroup.Asmr, 0.90f),
                new SceneSegment("s3", 40, 60, SceneCategory.BreathMoan, SceneGroup.Asmr, 0.88f)
            ]);
        }

        public Task<JobExecutionReport> ExportSelectionAsync(
            SceneAnalysisResult analysis, SceneExportSelection selection, string outputDirectory, ClipSettings settings,
            Action<string> onLog, Action<PipelineProgressEvent> onProgress, CancellationToken ct)
        {
            Assert.True(Path.IsPathFullyQualified(settings.ModelsDirectory));
            onProgress(new PipelineProgressEvent(PipelinePhase.GenerateProgramMenu, 4, "完成", "OK", 100));
            return Task.FromResult(new JobExecutionReport(
                analysis.InputPath, Path.Combine(outputDirectory, "demo_clip.flac"), outputDirectory,
                40.0, 1.2, ReviewOutcome.Passed, 0, false, false, [], []));
        }
    }

    private sealed class FailingWorkerClient(string errorMessage) : IWorkerClient
    {
        public Task<WorkerDoctorResponse> RunDoctorAsync(ClipSettings settings, CancellationToken ct) =>
            Task.FromException<WorkerDoctorResponse>(new InvalidOperationException(errorMessage));

        public Task<SceneAnalysisResult> AnalyzeScenesAsync(
            string inputPath, ClipSettings settings, Action<string> onLog, Action<PipelineProgressEvent> onProgress,
            Func<LanguageConfirmationRequest, Task<LanguageConfirmationResponse>> onLanguageConfirm, CancellationToken ct, bool supplementOnly = false) =>
            Task.FromException<SceneAnalysisResult>(new FileNotFoundException(errorMessage));

        public Task<JobExecutionReport> ExportSelectionAsync(
            SceneAnalysisResult analysis, SceneExportSelection selection, string outputDirectory, ClipSettings settings,
            Action<string> onLog, Action<PipelineProgressEvent> onProgress, CancellationToken ct) =>
            Task.FromException<JobExecutionReport>(new InvalidOperationException(errorMessage));
    }
}
