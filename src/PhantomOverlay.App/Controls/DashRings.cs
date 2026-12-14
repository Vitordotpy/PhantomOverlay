using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Controls;

/// <summary>
/// Anéis concêntricos da Visão geral (RAM, VRAM, disco C:): trilha cheia + arco de 0 a Frac com pontas arredondadas,
/// do maior (externo) para o menor, e a porcentagem do anel externo no centro.
/// </summary>
public sealed class DashRings : Control
{
    private IReadOnlyList<(double Frac, string BrushKey)> _rings = Array.Empty<(double, string)>();
    private string _center = "";

    public DashRings() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    /// <summary>rings: fração 0..1 e chave do pincel da paleta (Fg, Muted, Faint...).</summary>
    public void SetRings(IReadOnlyList<(double Frac, string BrushKey)> rings, string center)
    {
        _rings = rings; _center = center;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        double cx = Bounds.Width / 2, cy = Bounds.Height / 2;
        if (cx <= 0 || cy <= 0) return;
        const double thick = 12;
        var track = new Pen(ThemeService.Brush("Line"), thick);
        for (int i = 0; i < _rings.Count; i++)
        {
            double r = 86 - i * 22;
            if (r <= thick / 2) break;
            ctx.DrawEllipse(null, track, new Point(cx, cy), r, r);

            double frac = Math.Clamp(_rings[i].Frac, 0, 0.9999);
            if (frac <= 0.001) continue;
            double a = frac * 2 * Math.PI;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(cx, cy - r), false);
                g.ArcTo(new Point(cx + r * Math.Sin(a), cy - r * Math.Cos(a)), new Size(r, r), 0, frac > 0.5, SweepDirection.Clockwise);
                g.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(ThemeService.Brush(_rings[i].BrushKey), thick, lineCap: PenLineCap.Round), geo);
        }

        if (_center.Length == 0) return;
        var mono = Application.Current != null && Application.Current.TryGetResource("Mono", null, out var v) && v is FontFamily f ? f : FontFamily.Default;
        var t = new FormattedText(_center, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                                  new Typeface(mono, FontStyle.Normal, FontWeight.SemiBold), 16, ThemeService.Brush("Fg"));
        ctx.DrawText(t, new Point(cx - t.Width / 2, cy - t.Height / 2));
    }
}
