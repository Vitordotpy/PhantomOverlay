using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace PhantomOverlay.Controls;

/// <summary>
/// Miniatura do monitor com um retângulo do tamanho proporcional do overlay: arraste o retângulo para qualquer lugar.
/// PosX/PosY são frações do espaço livre (0 = encostado à esquerda/topo, 1 = direita/base), como Settings.OverlayPosX/Y.
/// Gruda nos cantos, no centro e nas bordas quando chega perto (segure Shift para soltar livre).
/// </summary>
public sealed class OverlayPositionPad : Control
{
    public static readonly StyledProperty<double> PosXProperty = AvaloniaProperty.Register<OverlayPositionPad, double>(nameof(PosX));
    public static readonly StyledProperty<double> PosYProperty = AvaloniaProperty.Register<OverlayPositionPad, double>(nameof(PosY));
    /// <summary>Largura e altura do overlay como fração da tela (ex.: 0.12 × 0.2).</summary>
    public static readonly StyledProperty<Size> BoxFractionProperty =
        AvaloniaProperty.Register<OverlayPositionPad, Size>(nameof(BoxFraction), new Size(0.12, 0.2));
    /// <summary>Proporção da tela (largura / altura).</summary>
    public static readonly StyledProperty<double> AspectProperty = AvaloniaProperty.Register<OverlayPositionPad, double>(nameof(Aspect), 16.0 / 9);
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<OverlayPositionPad, string?>(nameof(Caption));

    public double PosX { get => GetValue(PosXProperty); set => SetValue(PosXProperty, value); }
    /// <summary>Distância da borda como fração da altura da tela (OverlayWindow.EdgeFraction do perfil).</summary>
    public double EdgeFraction { get; set; } = 12 / 1080.0;
    public double PosY { get => GetValue(PosYProperty); set => SetValue(PosYProperty, value); }
    public Size BoxFraction { get => GetValue(BoxFractionProperty); set => SetValue(BoxFractionProperty, value); }
    public double Aspect { get => GetValue(AspectProperty); set => SetValue(AspectProperty, value); }
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    /// <summary>Durante o arraste (para mover o overlay ao vivo).</summary>
    public event Action<double, double>? Dragging;
    /// <summary>Ao soltar (para salvar).</summary>
    public event Action<double, double>? Picked;

    private bool _drag;
    private Point _grab; // ponto do retângulo onde o usuário pegou

    static OverlayPositionPad()
    {
        AffectsRender<OverlayPositionPad>(PosXProperty, PosYProperty, BoxFractionProperty, AspectProperty, CaptionProperty);
        AffectsMeasure<OverlayPositionPad>(AspectProperty);
    }

    public OverlayPositionPad()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = false;
    }

    protected override Size MeasureOverride(Size available)
    {
        double w = double.IsInfinity(available.Width) ? 360 : available.Width;
        return new Size(w, w / Math.Max(0.5, Aspect));
    }

    private Rect Screen => new(0.5, 0.5, Bounds.Width - 1, Bounds.Height - 1);

    private Rect BoxRect()
    {
        var s = Screen;
        double bw = Math.Clamp(BoxFraction.Width, 0.02, 1) * s.Width, bh = Math.Clamp(BoxFraction.Height, 0.02, 1) * s.Height;
        double m = s.Height * EdgeFraction; // mesma distância da borda do overlay de verdade
        double x = s.X + m + Math.Clamp(PosX, 0, 1) * Math.Max(0, s.Width - bw - 2 * m);
        double y = s.Y + m + Math.Clamp(PosY, 0, 1) * Math.Max(0, s.Height - bh - 2 * m);
        return new Rect(x, y, bw, bh);
    }

    private static IBrush Res(Control c, string key, IBrush fallback)
        => c.TryFindResource(key, c.ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    public override void Render(DrawingContext ctx)
    {
        var s = Screen;
        var panel = Res(this, "Bg", Brushes.Black);
        var line = Res(this, "LineStrong", Brushes.Gray);
        var faint = Res(this, "Line", Brushes.DimGray);
        var fg = Res(this, "Fg", Brushes.White);
        var muted = Res(this, "Muted", Brushes.Gray);

        ctx.DrawRectangle(panel, new Pen(line, 1), s, 6, 6);
        // Guias de terços e centro.
        var guide = new Pen(faint, 1, new DashStyle(new double[] { 3, 4 }, 0));
        for (int i = 1; i < 3; i++)
        {
            ctx.DrawLine(guide, new Point(s.X + s.Width * i / 3, s.Y + 4), new Point(s.X + s.Width * i / 3, s.Bottom - 4));
            ctx.DrawLine(guide, new Point(s.X + 4, s.Y + s.Height * i / 3), new Point(s.Right - 4, s.Y + s.Height * i / 3));
        }
        if (!string.IsNullOrEmpty(Caption))
        {
            var ft = new FormattedText(Caption, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default), 11, muted);
            ctx.DrawText(ft, new Point(s.Right - ft.Width - 8, s.Bottom - ft.Height - 6));
        }
        var box = BoxRect();
        ctx.DrawRectangle(_drag ? fg : new SolidColorBrush(((ISolidColorBrush)fg).Color, 0.85), null, box, 3, 3);
        // Três "linhas de texto" dentro do retângulo para lembrar o overlay.
        var ink = Res(this, "Ink", Brushes.Black);
        double lh = Math.Max(2, box.Height / 7);
        for (int i = 0; i < 3; i++)
        {
            double w = box.Width * (i == 0 ? 0.55 : 0.75) - 6;
            if (w > 2) ctx.DrawRectangle(ink, null, new Rect(box.X + 4, box.Y + 4 + i * lh * 1.8, w, lh), 1, 1);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        var box = BoxRect();
        // Clicou fora do retângulo: centraliza nele o ponto clicado.
        _grab = box.Contains(p) ? p - box.TopLeft : new Point(box.Width / 2, box.Height / 2);
        _drag = true;
        e.Pointer.Capture(this);
        MoveTo(p, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag) MoveTo(e.GetPosition(this), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_drag) return;
        _drag = false;
        e.Pointer.Capture(null);
        InvalidateVisual();
        Picked?.Invoke(PosX, PosY);
    }

    private void MoveTo(Point p, bool free)
    {
        var s = Screen;
        var box = BoxRect();
        double m = s.Height * EdgeFraction;
        double spanX = Math.Max(1, s.Width - box.Width - 2 * m), spanY = Math.Max(1, s.Height - box.Height - 2 * m);
        double fx = Math.Clamp((p.X - _grab.X - s.X - m) / spanX, 0, 1);
        double fy = Math.Clamp((p.Y - _grab.Y - s.Y - m) / spanY, 0, 1);
        if (!free)
        {
            static double Snap(double v) => new[] { 0, 0.5, 1 }.FirstOrDefault(t => Math.Abs(v - t) < 0.04, v);
            fx = Snap(fx); fy = Snap(fy);
        }
        PosX = fx; PosY = fy;
        Dragging?.Invoke(fx, fy);
    }
}
