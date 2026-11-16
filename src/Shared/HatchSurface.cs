using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HIS.Portal.Shared;

/// <summary>
/// Draws the design's 135° hatch used only for synthetic ("待开发 · 合成演示") surfaces and for
/// the neutral locked-session veil. It is a plain drawing control so it needs no bitmap assets and
/// stays crisp at any DPI. It carries no business state.
/// </summary>
public sealed class HatchSurface : Control
{
    public static readonly StyledProperty<Color> LineColorProperty =
        AvaloniaProperty.Register<HatchSurface, Color>(nameof(LineColor), Color.Parse("#577B4B94"));

    public static readonly StyledProperty<double> LineThicknessProperty =
        AvaloniaProperty.Register<HatchSurface, double>(nameof(LineThickness), 1.5);

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<HatchSurface, double>(nameof(Spacing), 7.07);

    public static readonly StyledProperty<IBrush?> SurfaceBrushProperty =
        AvaloniaProperty.Register<HatchSurface, IBrush?>(nameof(SurfaceBrush));

    public Color LineColor
    {
        get => GetValue(LineColorProperty);
        set => SetValue(LineColorProperty, value);
    }

    public double LineThickness
    {
        get => GetValue(LineThicknessProperty);
        set => SetValue(LineThicknessProperty, value);
    }

    /// <summary>Horizontal distance between stripes; 7.07 ≈ 5 px perpendicular to a 135° stripe.</summary>
    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public IBrush? SurfaceBrush
    {
        get => GetValue(SurfaceBrushProperty);
        set => SetValue(SurfaceBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        var rect = new Rect(0, 0, width, height);
        if (SurfaceBrush is not null)
            context.FillRectangle(SurfaceBrush, rect);

        var spacing = Spacing > 0.1 ? Spacing : 7.07;
        var pen = new Pen(new SolidColorBrush(LineColor), LineThickness);
        using (context.PushClip(rect))
        {
            for (var x = -height; x < width + spacing; x += spacing)
                context.DrawLine(pen, new Point(x, height), new Point(x + height, 0));
        }
    }
}
