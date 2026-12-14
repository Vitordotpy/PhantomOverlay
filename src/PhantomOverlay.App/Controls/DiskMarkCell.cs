using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PhantomOverlay.DiskMark;

namespace PhantomOverlay.Controls;

/// <summary>
/// Célula de resultado do Disk Mark: número grande, unidade, linha secundária (IOPS/latência) e uma barra fina
/// na base (escala logarítmica, relativa ao melhor valor da tela). Monocromática, segue a paleta.
/// </summary>
public sealed class DiskMarkCell : Border
{
    private readonly TextBlock _value = new() { FontSize = 30, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _unit = new() { FontSize = 12, Margin = new Thickness(8, 0, 0, 5), VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _detail = new() { FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _bar = new() { Height = 3, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2) };
    private readonly Border _track = new() { Height = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 10, 0, 0) };

    public DmMeasure? Result { get; private set; }

    public DiskMarkCell()
    {
        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(18, 10, 18, 12);
        Margin = new Thickness(0, 0, 0, 10);
        Bind(BackgroundProperty, this.GetResourceObservable("Card"));
        Bind(BorderBrushProperty, this.GetResourceObservable("Line"));
        _value.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Fg"));
        _value.Bind(TextBlock.FontFamilyProperty, this.GetResourceObservable("Mono"));
        _unit.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        _detail.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Faint"));
        _bar.Bind(BackgroundProperty, this.GetResourceObservable("Fg"));
        _track.Bind(BackgroundProperty, this.GetResourceObservable("Line"));
        _track.Child = _bar;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { _value, _unit } };
        Child = new StackPanel { Children = { row, _detail, _track } };
        Clear();
    }

    public void Clear()
    {
        Result = null;
        _value.Text = "0";
        _value.Opacity = 0.25;
        _detail.Text = " ";
        _bar.Width = 0;
        SetRunning(false);
    }

    public void SetRunning(bool running)
    {
        if (running) Bind(BorderBrushProperty, this.GetResourceObservable("Fg"));
        else Bind(BorderBrushProperty, this.GetResourceObservable("Line"));
        if (running && Result == null) { _value.Text = "…"; _value.Opacity = 0.6; }
        else if (!running && Result == null) { _value.Text = "0"; _value.Opacity = 0.25; }
    }

    public void SetMeasure(DmMeasure? m) { Result = m; }

    /// <summary>Redesenha com a unidade escolhida. best = maior vazão (ou menor latência) entre as células visíveis.</summary>
    public void Render(DmUnit unit, double best)
    {
        _unit.Text = DmMeasure.UnitText(unit);
        if (Result is not { } m) { if (_value.Text != "…") { _value.Text = "0"; _value.Opacity = 0.25; } _detail.Text = " "; _bar.Width = 0; return; }
        double v = m.Value(unit);
        _value.Text = DmMeasure.Format(v, unit);
        _value.Opacity = 1;
        _detail.Text = unit switch
        {
            DmUnit.Iops => $"{DmMeasure.Format(m.MBps, DmUnit.MBps)} MB/s · {DmMeasure.Format(m.LatencyUs, DmUnit.LatencyUs)} μs",
            DmUnit.LatencyUs => $"{DmMeasure.Format(m.Iops, DmUnit.Iops)} IOPS · {DmMeasure.Format(m.MBps, DmUnit.MBps)} MB/s",
            _ => $"{DmMeasure.Format(m.Iops, DmUnit.Iops)} IOPS · {DmMeasure.Format(m.LatencyUs, DmUnit.LatencyUs)} μs",
        };
        double frac = unit == DmUnit.LatencyUs
            ? (v > 0 ? Math.Log10(1 + best) / Math.Log10(1 + v) : 0)        // latência: menor é melhor
            : (best > 0 ? Math.Log10(1 + v) / Math.Log10(1 + best) : 0);
        frac = Math.Clamp(frac, 0.02, 1);
        double w = _track.Bounds.Width;
        if (w <= 0) w = Bounds.Width - Padding.Left - Padding.Right;
        _bar.Width = Math.Max(2, w * frac);
        _pendingFrac = frac;
    }

    private double _pendingFrac;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (Result != null) _bar.Width = Math.Max(2, (e.NewSize.Width - Padding.Left - Padding.Right - 2) * _pendingFrac);
    }
}
