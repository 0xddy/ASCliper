using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace ASCliper.App.Views.Pages;

public sealed partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        AddHandler(PointerWheelChangedEvent, OnPreviewPointerWheelChanged, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// 阻止已聚焦或悬停的 NumericUpDown 劫持页面滚轮事件，确保在长设置页上始终流畅滚动。
    /// </summary>
    private void OnPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || SettingsScroller is null)
            return;

        if (e.Source is Visual visual && visual.FindAncestorOfType<NumericUpDown>(includeSelf: true) is not null)
        {
            var maxOffsetY = Math.Max(0, SettingsScroller.Extent.Height - SettingsScroller.Viewport.Height);
            if (maxOffsetY > 0)
            {
                var nextY = Math.Clamp(SettingsScroller.Offset.Y - e.Delta.Y * 56, 0, maxOffsetY);
                SettingsScroller.Offset = new Vector(SettingsScroller.Offset.X, nextY);
                e.Handled = true;
            }
        }
    }
}
