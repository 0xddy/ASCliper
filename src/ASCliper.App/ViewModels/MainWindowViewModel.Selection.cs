using ASCliper.App.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ASCliper.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string SelectionHint = "标签和片段勾选会自动保存";
    [ObservableProperty] private string _selectionStatus = SelectionHint;

    private readonly DispatcherTimer _selectionTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private Task _selectionWrite = Task.CompletedTask;
    private long _selectionVersion;
    private bool _hasSavedOrEditedSelection;
    private bool _selectionDirty;

    private void ScheduleSelectionSave()
    {
        if (_disposed || CurrentAnalysis is not { } analysis
            || !SceneSelectionStore.IsFingerprint(analysis.MediaFingerprint)) return;
        _hasSavedOrEditedSelection = true;
        _selectionDirty = true;
        _selectionVersion++;
        SelectionStatus = "正在保存勾选…";
        _selectionTimer.Stop();
        _selectionTimer.Start();
    }

    private void FlushSelection()
    {
        _selectionTimer.Stop();
        if (!_selectionDirty) return;
        _selectionDirty = false;
        if (CurrentAnalysis is not { } analysis) return;

        // 只在操作暂停、切换素材或退出时读取一次 UI 集合，后台按顺序写入独立快照。
        var snapshot = new SceneSelectionSnapshot(analysis.MediaFingerprint,
            AsmrSceneCategories.Concat(NonAsmrSceneCategories).ToDictionary(c => c.Category, c => c.IsSelected),
            TimelineSegments.Where(i => i.IsManualOverride).ToDictionary(i => i.Segment.Id,
                i => new SavedSegmentChoice(i.Segment.Start, i.Segment.End, i.IsSelected), StringComparer.Ordinal));
        var previous = _selectionWrite;
        var version = _selectionVersion;
        var inputVersion = _inputVersion;
        _selectionWrite = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            string? failure = null;
            try { SceneSelectionStore.Save(_cacheDirectory, snapshot); }
            catch (Exception ex) { failure = ex.Message; }
            if (_disposed) return;
            DispatchUi(() =>
            {
                if (_disposed) return;
                if (failure is not null) AppendLog($"未能保存 {Path.GetFileName(analysis.InputPath)} 的勾选记录：{failure}");
                if (inputVersion != _inputVersion || version != _selectionVersion) return;
                // 写入暂时失败时，切换素材或退出前还可以再试一次。
                _selectionDirty = failure is not null;
                SelectionStatus = failure is null ? "勾选已自动保存" : "勾选保存失败，请查看日志";
            });
        });
    }
}
