using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace ASCliper.App.Controls;

/// <summary>
/// 统一 24×24 坐标空间几何矢量图标控件，支持等比缩放与描边/填充两种渲染模式。
/// </summary>
public sealed class AppIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<AppIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<AppIcon>();

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<AppIcon, double>(nameof(StrokeThickness), 1.65);

    public static readonly StyledProperty<bool> IsFilledProperty =
        AvaloniaProperty.Register<AppIcon, bool>(nameof(IsFilled), false);

    public static readonly StyledProperty<double> ViewBoxSizeProperty =
        AvaloniaProperty.Register<AppIcon, double>(nameof(ViewBoxSize), 24.0);

    static AppIcon()
    {
        AffectsRender<AppIcon>(DataProperty, ForegroundProperty, StrokeThicknessProperty, IsFilledProperty, ViewBoxSizeProperty);
    }

    public AppIcon()
    {
        Width = 14;
        Height = 14;
        IsHitTestVisible = false;
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool IsFilled
    {
        get => GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public double ViewBoxSize
    {
        get => GetValue(ViewBoxSizeProperty);
        set => SetValue(ViewBoxSizeProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var geometry = Data;
        if (geometry is null || Bounds.Width <= 0 || Bounds.Height <= 0 || ViewBoxSize <= 0)
            return;

        var brush = Foreground ?? TextElement.GetForeground(this) ?? Brushes.Black;
        var scale = Math.Min(Bounds.Width / ViewBoxSize, Bounds.Height / ViewBoxSize);
        var ox = (Bounds.Width - ViewBoxSize * scale) / 2.0;
        var oy = (Bounds.Height - ViewBoxSize * scale) / 2.0;

        var transform = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(ox, oy);
        using (context.PushTransform(transform))
        {
            if (IsFilled)
            {
                context.DrawGeometry(brush, null, geometry);
            }
            else
            {
                var strokeWidth = StrokeThickness / Math.Max(0.25, scale);
                var pen = new Pen(brush, strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                context.DrawGeometry(null, pen, geometry);
            }
        }
    }
}
