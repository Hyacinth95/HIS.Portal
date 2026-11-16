using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Media;

namespace HIS.Portal.Shared;

/// <summary>
/// A compact dashed outline used for synthetic and unavailable surfaces. Avalonia's Border has no
/// dash support, and the design's dashed edge is the non-colour cue that separates synthetic
/// previews from real, operable pages, so it is drawn explicitly here.
/// </summary>
public sealed class DashedBorder : Decorator
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<DashedBorder, IBrush?>(nameof(Background));

    public static readonly StyledProperty<IBrush?> BorderBrushProperty =
        AvaloniaProperty.Register<DashedBorder, IBrush?>(nameof(BorderBrush));

    public static readonly StyledProperty<Thickness> BorderThicknessProperty =
        AvaloniaProperty.Register<DashedBorder, Thickness>(nameof(BorderThickness), new Thickness(1));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<DashedBorder, CornerRadius>(nameof(CornerRadius), new CornerRadius(4));

    public static readonly StyledProperty<AvaloniaList<double>?> DashArrayProperty =
        AvaloniaProperty.Register<DashedBorder, AvaloniaList<double>?>(nameof(DashArray));

    static DashedBorder()
    {
        AffectsRender<DashedBorder>(BackgroundProperty, BorderBrushProperty, BorderThicknessProperty, CornerRadiusProperty);
        AffectsMeasure<DashedBorder>(BorderThicknessProperty, PaddingProperty);
        AffectsArrange<DashedBorder>(BorderThicknessProperty, PaddingProperty);
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public IBrush? BorderBrush
    {
        get => GetValue(BorderBrushProperty);
        set => SetValue(BorderBrushProperty, value);
    }

    public Thickness BorderThickness
    {
        get => GetValue(BorderThicknessProperty);
        set => SetValue(BorderThicknessProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public AvaloniaList<double>? DashArray
    {
        get => GetValue(DashArrayProperty);
        set => SetValue(DashArrayProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var inset = Inset();
        var child = Child;
        if (child is null)
            return new Size(inset.Left + inset.Right, inset.Top + inset.Bottom);

        child.Measure(Deflate(availableSize, inset));
        return new Size(
            child.DesiredSize.Width + inset.Left + inset.Right,
            child.DesiredSize.Height + inset.Top + inset.Bottom);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var inset = Inset();
        Child?.Arrange(new Rect(inset.Left, inset.Top, Math.Max(0, finalSize.Width - inset.Left - inset.Right), Math.Max(0, finalSize.Height - inset.Top - inset.Bottom)));
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        var thickness = BorderThickness;
        var penThickness = Math.Max(1, (thickness.Left + thickness.Top + thickness.Right + thickness.Bottom) / 4);
        var pen = BorderBrush is null
            ? null
            : new Pen(BorderBrush, penThickness)
            {
                DashStyle = new DashStyle(DashArray ?? new AvaloniaList<double> { 2, 1.5 }, 0),
            };

        var radius = CornerRadius.TopLeft;
        var drawRect = rect.Deflate(penThickness / 2);
        context.DrawRectangle(Background, pen, drawRect, radius, radius);
    }

    private Thickness Inset()
    {
        var t = BorderThickness;
        var p = Padding;
        return new Thickness(t.Left + p.Left, t.Top + p.Top, t.Right + p.Right, t.Bottom + p.Bottom);
    }

    private static Size Deflate(Size size, Thickness inset) =>
        new(
            Math.Max(0, size.Width - inset.Left - inset.Right),
            Math.Max(0, size.Height - inset.Top - inset.Bottom));
}
