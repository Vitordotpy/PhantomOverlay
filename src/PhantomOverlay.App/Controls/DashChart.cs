using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Controls;

/// <summary>
/// Gráfico de área da Visão geral: CPU (área com degradê + linha), GPU (linha tracejada), grade tracejada com rótulos,
/// eixo de tempo e marcador do valor atual com balão. Os dados vêm prontos da tela (SetData).
/// </summary>
public sealed class DashChart : Control
{
    private IReadOnlyList<(float? Cpu, float? Gpu)> _data = Array.Empty<(float?, float?)>();
    private int _range = 300;
    private string _unit = " °C";
    private double _yMin = 20, _yMax = 90;
    private string _bubble = "—";

    public DashChart()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>data: amostras do período (mais antiga primeiro); range: tamanho do período em amostras (1 s cada).</summary>
    public void SetData(IReadOnlyList<(float? Cpu, float? Gpu)> data, int range, string unit, double yMin, double yMax, string bubble)
    {
        _data = data; _range = range; _unit = unit; _yMin = yMin; _yMax = yMax; _bubble = bubble;
        InvalidateVisual();
    }

    private static FontFamily Mono =>
        Application.Current != null && Application.Current.TryGetResource("Mono", null, out var v) && v is FontFamily f ? f : FontFamily.Default;

    private static FormattedText Text(string s, double size, IBrush brush, FontFamily? family = null, FontWeight weight = FontWeight.Normal)
        => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(family ?? FontFamily.Default, FontStyle.Normal, weight), size, brush);

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 80 || h < 60) return;

        IBrush fg = ThemeService.Brush("Fg"), faint = ThemeService.Brush("Faint"), muted = ThemeService.Brush("Muted"),
               line = ThemeService.Brush("Line"), card = ThemeService.Brush("Card"), hover = ThemeService.Brush("Hover");
        var mono = Mono;
        int range = Math.Max(2, _range);
        var data = _data;

        const double left = 48, bottom = 22, top = 8;
        double plotW = w - left, plotH = h - top - bottom;
        double X(int i) => left + plotW * i / Math.Max(1, range - 1) + plotW * (range - data.Count) / Math.Max(1, range - 1);
        double Y(double v) => top + plotH * (1 - (Math.Clamp(v, _yMin, _yMax) - _yMin) / (_yMax - _yMin));

        // Grade tracejada horizontal + rótulos
        var gridPen = new Pen(line, 1, new DashStyle(new double[] { 5, 5 }, 0));
        for (int k = 0; k <= 2; k++)
        {
            double v = _yMin + (_yMax - _yMin) * k / 2, y = Y(v);
            ctx.DrawLine(gridPen, new Point(left, y), new Point(w, y));
            var lbl = Text($"{v:0}{_unit.Trim()}", 11, faint, mono);
            ctx.DrawText(lbl, new Point(0, y - lbl.Height / 2));
        }

        // Eixo de tempo
        string[] xs = { range >= 60 ? $"-{range / 60} min" : $"-{range} s", range >= 120 ? $"-{range / 120} min" : $"-{range / 2} s", L.T("agora") };
        for (int k = 0; k < 3; k++)
        {
            var t = Text(xs[k], 11, faint);
            double x = Math.Clamp(left + plotW * k / 2 - t.Width / 2, left, Math.Max(left, w - t.Width));
            ctx.DrawText(t, new Point(x, h - 16));
        }

        if (data.Count < 2) return;

        // GPU: linha tracejada discreta
        var gpts = new List<Point>();
        for (int i = 0; i < data.Count; i++) if (data[i].Gpu is float g) gpts.Add(new Point(X(i), Y(g)));
        if (gpts.Count >= 2)
            ctx.DrawGeometry(null, new Pen(muted, 1.5, new DashStyle(new double[] { 3, 2 }, 0), lineJoin: PenLineJoin.Round), Poly(gpts, false));

        // CPU: área com degradê monocromático + linha
        var pts = new List<Point>();
        for (int i = 0; i < data.Count; i++) if (data[i].Cpu is float c) pts.Add(new Point(X(i), Y(c)));
        if (pts.Count < 2) return;
        var col = ThemeService.GetColor("Fg");
        var fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x55, col.R, col.G, col.B), 0),
                new GradientStop(Color.FromArgb(0x00, col.R, col.G, col.B), 1),
            }
        };
        var area = new List<Point>(pts) { new(pts[^1].X, top + plotH), new(pts[0].X, top + plotH) };
        ctx.DrawGeometry(fill, null, Poly(area, true));
        ctx.DrawGeometry(null, new Pen(fg, 2, lineJoin: PenLineJoin.Round), Poly(pts, false));

        // Marcador do valor atual com balão
        var last = pts[^1];
        ctx.DrawLine(new Pen(faint, 1, new DashStyle(new double[] { 3, 3 }, 0)), new Point(last.X, top), new Point(last.X, top + plotH));
        ctx.DrawEllipse(card, new Pen(fg, 2), last, 4.5, 4.5);

        var bt = Text(_bubble, 13, fg, mono, FontWeight.SemiBold);
        double bw = bt.Width + 20, bh = bt.Height + 10;
        double bx = Math.Max(left, last.X - bw - 10);
        double by = Math.Clamp(last.Y - bh - 10, 0, Math.Max(0, h - bh));
        ctx.DrawRectangle(hover, null, new RoundedRect(new Rect(bx, by, bw, bh), 8));
        ctx.DrawText(bt, new Point(bx + 10, by + 5));
    }

    private static StreamGeometry Poly(List<Point> pts, bool closed)
    {
        var geo = new StreamGeometry();
        using var g = geo.Open();
        g.BeginFigure(pts[0], closed);
        for (int i = 1; i < pts.Count; i++) g.LineTo(pts[i]);
        g.EndFigure(closed);
        return geo;
    }
}
