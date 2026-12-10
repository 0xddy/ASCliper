using ASCliper.App.ViewModels;
using ASCliper.Core.Scenes;
using ASCliper.Core.Storage;
using Avalonia.Headless.XUnit;
using Xunit;

namespace ASCliper.App.Tests;

public sealed class SceneSelectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ascliper-choices-");

    private async Task<SceneAnalysisResult> SeedAsync(byte number)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root.FullName, number.ToString()));
        var file = Path.Combine(directory.FullName, "same-name.wav");
        await File.WriteAllBytesAsync(file, [number, 2, 3]);
        var fingerprint = TaskCacheManager.ComputeMediaFingerprint(file);
        var result = new SceneAnalysisResult(fingerprint, file, 12, "zh",
            [new("a", 0, 4, SceneCategory.EarCleaning, SceneGroup.Asmr, .9f),
             new("b", 4, 8, SceneCategory.EarCleaning, SceneGroup.Asmr, .9f),
             new("c", 8, 12, SceneCategory.Chatting, SceneGroup.NonAsmr, .9f)]);
        await TaskCacheManager.SaveSceneAnalysisAtomicAsync(Path.Combine(_root.FullName, fingerprint), result);
        return result;
    }

    private MainWindowViewModel Create() => new(cacheDirectory: _root.FullName);

    private static async Task OpenAsync(MainWindowViewModel vm, SceneAnalysisResult media)
    {
        vm.InputMediaPath = media.InputPath;
        for (int i = 0; i < 300 && vm.CheckingSceneCache; i++) await Task.Delay(10);
        Assert.Equal(media.MediaFingerprint, vm.CurrentAnalysis?.MediaFingerprint);
    }

    [AvaloniaFact]
    public async Task AutosaveRestoresCategoriesAndBothKindsOfManualOverrideBeforeExit()
    {
        var media = await SeedAsync(1);
        using var vm = Create();
        await OpenAsync(vm, media);
        vm.AsmrSceneCategories.Single().IsSelected = false;
        vm.NonAsmrSceneCategories.Single().IsSelected = true;
        vm.TimelineSegments[1].IsSelected = true;
        vm.TimelineSegments[2].IsSelected = false;
        for (int i = 0; i < 300 && vm.SelectionStatus == "正在保存勾选…"; i++) await Task.Delay(10);
        Assert.Equal("勾选已自动保存", vm.SelectionStatus);
        var folder = Path.Combine(_root.FullName, media.MediaFingerprint);
        TaskCacheManager.PurgeHeavyScratchFiles(_root.FullName, folder);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        using var reopened = Create();
        await OpenAsync(reopened, media);
        Assert.Equal("已恢复上次勾选", reopened.SelectionStatus);
        Assert.False(reopened.AsmrSceneCategories.Single().IsSelected);
        Assert.True(reopened.NonAsmrSceneCategories.Single().IsSelected);
        Assert.Equal([false, true, true], reopened.TimelineSegments.Select(i => i.IsManualOverride));
        var selection = reopened.BuildCurrentSelection();
        Assert.Equal("b", Assert.Single(selection.IncludeSegmentIds));
        Assert.Equal("c", Assert.Single(selection.ExcludeSegmentIds));
        Assert.Equal("b", Assert.Single(selection.ResolveSelectedSegments(media)).Id);
    }

    [AvaloniaFact]
    public async Task SwitchingAndClosingImmediatelySaveOnlyTheLatestChoicesPerFingerprint()
    {
        var first = await SeedAsync(1);
        var second = await SeedAsync(2);
        using (var vm = Create())
        {
            await OpenAsync(vm, first);
            vm.SelectAllScenesCommand.Execute(null);
            vm.ClearAllScenesCommand.Execute(null);
            await OpenAsync(vm, second);
            Assert.Equal([true, true, false], vm.TimelineSegments.Select(s => s.IsSelected));
            vm.InvertSceneSelectionCommand.Execute(null);
            await OpenAsync(vm, first);
            Assert.All(vm.TimelineSegments, i => Assert.False(i.IsSelected));
            vm.TimelineSegments[0].IsSelected = true;
            vm.InputMediaPath = second.InputPath;
            await OpenAsync(vm, first);
            Assert.Equal([true, false, false], vm.TimelineSegments.Select(s => s.IsSelected));
            vm.TimelineSegments[1].IsSelected = true;
        }
        using var reopened = Create();
        await OpenAsync(reopened, second);
        Assert.Equal([false, false, true], reopened.TimelineSegments.Select(s => s.IsSelected));
        await OpenAsync(reopened, first);
        Assert.False(reopened.AsmrSceneCategories.Single().IsSelected);
        Assert.Equal([true, true, false], reopened.TimelineSegments.Select(s => s.IsSelected));
    }

    [AvaloniaFact]
    public async Task TemporaryWriteFailureIsVisibleAndClosingRetriesTheLatestChoices()
    {
        var media = await SeedAsync(1);
        var path = Path.Combine(_root.FullName, media.MediaFingerprint, "scene-selection.json");
        Directory.CreateDirectory(path);
        using (var vm = Create())
        {
            await OpenAsync(vm, media);
            vm.TimelineSegments[0].IsSelected = false;
            for (int i = 0; i < 300 && vm.SelectionStatus == "正在保存勾选…"; i++) await Task.Delay(10);
            Assert.Contains("保存失败", vm.SelectionStatus);
            Directory.Delete(path);
        }
        using var reopened = Create();
        await OpenAsync(reopened, media);
        Assert.False(reopened.TimelineSegments[0].IsSelected);
        Assert.True(reopened.TimelineSegments[0].IsManualOverride);
    }

    [AvaloniaFact]
    public async Task ChangedBoundariesRejectOldOverridesAndBrokenSelectionKeepsAnalysis()
    {
        var media = await SeedAsync(1);
        var folder = Path.Combine(_root.FullName, media.MediaFingerprint);
        using (var vm = Create())
        {
            await OpenAsync(vm, media);
            vm.AsmrSceneCategories.Single().IsSelected = false;
            vm.TimelineSegments[0].IsSelected = true;
        }
        var changed = media with { Segments = [media.Segments[0] with { End = 3 }, media.Segments[1], media.Segments[2]] };
        await TaskCacheManager.SaveSceneAnalysisAtomicAsync(folder, changed);
        using var restored = Create();
        await OpenAsync(restored, changed);
        Assert.False(restored.TimelineSegments[0].IsSelected);
        Assert.False(restored.TimelineSegments[0].IsManualOverride);
        await File.WriteAllTextAsync(Path.Combine(folder, "scene-selection.json"), "{bad-json");
        using var fallback = Create();
        await OpenAsync(fallback, changed);
        Assert.Equal([true, true, false], fallback.TimelineSegments.Select(s => s.IsSelected));
        Assert.Contains("读取失败", fallback.SelectionStatus);
    }

    public void Dispose() => _root.Delete(true);
}
