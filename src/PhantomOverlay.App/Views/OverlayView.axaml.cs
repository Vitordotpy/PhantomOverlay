using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views;

/// <summary>
/// O desenho do overlay (FPS, gráfico de frametime, linhas de sensores), sem a janela. A janela sobre o jogo
/// (OverlayWindow) e a pré-visualização da tela Overlay usam o mesmo controle, então o que se vê na prévia é o que vai para o jogo.
/// </summary>
public partial class OverlayView : UserControl
{
    private IBrush _label = Brush("#8C8C8C"), _value = Brush("#F5F5F5"), _warn = Brush("#FFC24B"), _crit = Brush("#FF5A5A");
    private bool _colorize = true;
    private Dictionary<string, OverlayColorRule> _rules = new();
    private readonly Dictionary<string, IBrush> _ruleBrush = new();
    private readonly Dictionary<string, IBrush> _labelBrush = new();
    private bool _horizontal;

    private static readonly IBrush GraphBase = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));

    public OverlayView()
    {
        InitializeComponent();
        UiTranslator.Apply(this);
        ApplyStyle(Hub.Settings.Overlay);
    }

    private static IBrush Brush(string hex)
    {
        try { return new SolidColorBrush(Color.Parse(hex)); } catch { return Brushes.White; }
    }

    /// <summary>Aplica cores, fundo e disposição salvos.</summary>
    public void ApplyStyle(OverlayStyle s)
    {
        _label = Brush(s.LabelColor);
        _value = Brush(s.ValueColor);
        _warn = Brush(s.WarnColor);
        _crit = Brush(s.CritColor);
        _colorize = s.Colorize;
        _rules = s.Rules;
        _ruleBrush.Clear();
        foreach (var (k, r) in _rules)
            if (!string.IsNullOrEmpty(r.Color)) _ruleBrush[k] = Brush(r.Color);
        _labelBrush.Clear();
        foreach (var (k, _) in OverlayStyle.Labels) _labelBrush[k] = Brush(s.LabelColorOf(k));
        OGame.Foreground = LabelBrush("game");

        byte a = (byte)Math.Round(Math.Clamp(s.Opacity, 0, 100) * 2.55);
        Box.Background = new SolidColorBrush(Color.FromArgb(a, 0, 0, 0));
        Box.BorderBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Min(0x33, (int)a), 0xFF, 0xFF, 0xFF));

        _horizontal = s.Horizontal;
        Root.Orientation = _horizontal ? Orientation.Horizontal : Orientation.Vertical;
        Root.Spacing = _horizontal ? 16 : 0;
        ORows.Orientation = _horizontal ? Orientation.Horizontal : Orientation.Vertical;
        ORows.Spacing = _horizontal ? 16 : 0;
        ORows.Margin = _horizontal ? new Thickness(0) : new Thickness(0, 2, 0, 0);
        ORows.VerticalAlignment = VerticalAlignment.Center;
        OGraph.Margin = _horizontal ? new Thickness(0) : new Thickness(0, 6, 0, 4);
        OGame.Margin = _horizontal ? new Thickness(0) : new Thickness(0, 5, 0, 0);
        OGame.VerticalAlignment = VerticalAlignment.Center;
        FpsBlock.VerticalAlignment = VerticalAlignment.Center;
        // Em linha, o 1% low fica ao lado do FPS (na mesma linha de base) em vez de embaixo: a barra fica mais baixa.
        FpsBlock.Orientation = _horizontal ? Orientation.Horizontal : Orientation.Vertical;
        OLow.VerticalAlignment = _horizontal ? VerticalAlignment.Bottom : VerticalAlignment.Top;

        OFpsUnit.Foreground = OFrameTime.Foreground = LabelBrush("fps");
        OLow.Foreground = LabelBrush("low1");

        // Tamanhos de fonte: texto geral e número de FPS ajustáveis separadamente.
        double text = Math.Clamp(s.TextSize, 8, 32), fpsSize = Math.Clamp(s.FpsSize, 10, 72);
        FontSize = text;
        OFps.FontSize = fpsSize;
        OGame.FontSize = text; // relógio e nome do jogo no mesmo tamanho dos outros rótulos
        OEditHint.FontSize = Math.Max(8, text * 0.84);
        // A unidade "FPS" e o frametime ficam na linha de base do número grande.
        double baseline = Math.Max(0, (fpsSize - text) * 0.2);
        OFpsUnit.Margin = new Thickness(0, 0, 0, baseline);
        _fpsBaseline = baseline;
        OGraph.Height = Math.Round(30 * text / 12);
        OGraph.Width = Math.Round((_horizontal ? 120 : 190) * text / 12);
    }

    private double _fpsBaseline = 4;

    public void SetEditMode(bool on)
    {
        OEditHint.IsVisible = on;
        Box.BorderBrush = on ? Brush("#FFC24B") : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        Box.BorderThickness = new Thickness(on ? 2 : 1);
    }

    private IBrush LabelBrush(string key) => _labelBrush.TryGetValue(key, out var b) ? b : _label;

    private IBrush ValueBrush(string key, double? value)
    {
        if (_colorize)
        {
            var level = OverlayMetrics.Level(key, value, _rules);
            if (level == OverlayLevel.Crit) return _crit;
            if (level == OverlayLevel.Warn) return _warn;
        }
        return _ruleBrush.TryGetValue(key, out var b) ? b : _value;
    }

    /// <summary>Atualiza o conteúdo. <paramref name="show"/> = itens escolhidos (chaves de OverlayMetrics).</summary>
    public void Update(FrameStats? f, IReadOnlyList<OverlayLine> lines, IReadOnlySet<string> show, string? extra)
    {
        bool fps = show.Contains("fps"), ft = show.Contains("frametime"), low = show.Contains("low1");
        OFpsRow.IsVisible = fps || ft;
        OFps.IsVisible = OFpsUnit.IsVisible = fps;
        OFrameTime.IsVisible = ft;
        OFrameTime.Margin = new Thickness(fps ? 12 : 0, 0, 0, fps ? _fpsBaseline : 0);
        OLow.IsVisible = low;
        bool beside = _horizontal && (fps || ft);
        OLow.Margin = beside ? new Thickness(12, 0, 0, fps ? _fpsBaseline : 0) : new Thickness(0);
        FpsBlock.IsVisible = fps || ft || low;
        OGraph.IsVisible = show.Contains("graph");

        if (f is { HasFps: true })
        {
            OFps.Text = $"{f.Fps:0}";
            OFps.Foreground = ValueBrush("fps", f.Fps);
            OFrameTime.Text = $"{f.FrameTimeMs:0.0} ms";
            // Frametime: cor própria se escolhida; senão a do rótulo "FPS" (só muda de cor ao passar dos limites).
            OFrameTime.Foreground = _colorize && OverlayMetrics.Level("frametime", f.FrameTimeMs, _rules) != OverlayLevel.Normal
                ? ValueBrush("frametime", f.FrameTimeMs)
                : _ruleBrush.TryGetValue("frametime", out var ftb) ? ftb : LabelBrush("fps");
            OLow.Inlines = new InlineCollection
            {
                new Run("1% low ") { Foreground = LabelBrush("low1") },
                new Run($"{f.Low1Fps:0}") { Foreground = ValueBrush("low1", f.Low1Fps) },
            };
        }
        else
        {
            OFps.Text = "—";
            OFps.Foreground = _value;
            OFrameTime.Text = fps ? "" : "— ms";
            OFrameTime.Foreground = LabelBrush("fps");
            OLow.Inlines = null;
            OLow.Text = f == null ? L.T("aguardando jogo") : "";
        }

        // Rodapé: nome do jogo e/ou hora.
        var foot = new List<string>();
        if (show.Contains("game") && f != null) foot.Add(f.ProcessName);
        if (extra != null) foot.Add(extra);
        OGame.Text = string.Join("  ·  ", foot);
        OGame.IsVisible = foot.Count > 0;

        BuildRows(lines);
        ORows.IsVisible = lines.Count > 0;
        if (OGraph.IsVisible) DrawGraph(f?.RecentFrameTimes);
    }

    /// <summary>Uma linha por componente: rótulo + valores, cada valor com a sua cor. Reaproveita os TextBlocks.</summary>
    private void BuildRows(IReadOnlyList<OverlayLine> lines)
    {
        while (ORows.Children.Count > lines.Count) ORows.Children.RemoveAt(ORows.Children.Count - 1);
        // Coluna dos rótulos: 6 letras (GPU, VRAM...) ou mais, se um rótulo for maior (ex.: "DISCO D:").
        int pad = Math.Max(6, lines.Count > 0 ? lines.Max(l => l.Label.Length) + 1 : 0);
        for (int i = 0; i < lines.Count; i++)
        {
            TextBlock tb;
            if (i < ORows.Children.Count) tb = (TextBlock)ORows.Children[i];
            else { tb = new TextBlock(); ORows.Children.Add(tb); }
            var inl = new InlineCollection();
            // Rótulo com largura fixa na coluna (monoespaçada): GPU, VRAM, CPU, RAM alinham.
            inl.Add(new Run(_horizontal ? lines[i].Label + " " : lines[i].Label.PadRight(pad)) { Foreground = LabelBrush(lines[i].Key ?? lines[i].Label) });
            for (int p = 0; p < lines[i].Parts.Count; p++)
            {
                var part = lines[i].Parts[p];
                if (p > 0) inl.Add(new Run("  "));
                inl.Add(new Run(part.Text) { Foreground = ValueBrush(part.Key, part.Value) });
            }
            tb.Inlines = inl;
        }
    }

    /// <summary>Frametimes recentes: picos para cima = engasgos.</summary>
    private void DrawGraph(IReadOnlyList<double>? ft)
    {
        OGraph.Children.Clear();
        double w = OGraph.Width, h = OGraph.Height;
        OGraph.Children.Add(new Line { StartPoint = new Point(0, h - 0.5), EndPoint = new Point(w, h - 0.5), Stroke = GraphBase, StrokeThickness = 1 });
        if (ft == null || ft.Count < 2) return;

        double max = Math.Max(ft.Max(), ft.Average() * 2); // escala que mostra picos sem achatar o normal
        double step = w / (ft.Count - 1);
        var pts = new List<Point>(ft.Count);
        for (int i = 0; i < ft.Count; i++)
            pts.Add(new Point(i * step, h - 1 - (h - 2) * Math.Min(1, ft[i] / max)));
        OGraph.Children.Add(new Polyline { Stroke = _ruleBrush.TryGetValue("graph", out var g) ? g : _value, StrokeThickness = 1, Points = pts });
    }
}
