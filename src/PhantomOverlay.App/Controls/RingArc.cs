using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PhantomOverlay.Controls;

/// <summary>
/// Anel de progresso: trilha (Track) inteira + arco (Stroke) de 0 a Fraction, começando no topo, sentido horário.
/// Uso: &lt;c:RingArc Width="84" Height="84" Fraction="{Binding UsedFraction}" Thickness="8"/&gt;
/// </summary>
public class RingArc : Control
{
    public static readonly StyledProperty<double> FractionProperty =
        AvaloniaProperty.Register<RingArc, double>(nameof(Fraction));
    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<RingArc, double>(nameof(Thickness), 8);
    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<RingArc, IBrush?>(nameof(Stroke));
    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<RingArc, IBrush?>(nameof(Track));

    static RingArc() => AffectsRender<RingArc>(FractionProperty, ThicknessProperty, StrokeProperty, TrackProperty);

    public RingArc()
    {
        // Padrão: cores da paleta (seguem o tema).
        this[!StrokeProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Fg");
        this[!TrackProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line");
    }

    /// <summary>0..1</summary>
    public double Fraction { get => GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public override void Render(DrawingContext ctx)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;
        double r = (size - Thickness) / 2;
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (Track != null) ctx.DrawEllipse(null, new Pen(Track, Thickness), c, r, r);

        double frac = Math.Clamp(Fraction, 0, 0.9999);
        if (frac <= 0 || Stroke == null) return;
        double a = frac * 2 * Math.PI;
        var start = new Point(c.X, c.Y - r);
        var end = new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a));
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(start, false);
            g.ArcTo(end, new Size(r, r), 0, frac > 0.5, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(Stroke, Thickness, lineCap: PenLineCap.Flat), geo);
    }
}
