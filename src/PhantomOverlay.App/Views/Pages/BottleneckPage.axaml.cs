using Avalonia.Controls;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Gargalo: equilíbrio teórico CPU × GPU, veredito ao vivo a cada segundo e análise de uma sessão de jogo.</summary>
public partial class BottleneckPage : PageBase
{
    /// <summary>Linha "rótulo · valor · barra" (no WPF era MainWindow.MeterItem).</summary>
    public sealed record MeterItem(string Label, string Value, double Fraction);

    private BottleneckSession? _bnSession;
    private double _balanceRatio = 1;

    public BottleneckPage()
    {
        InitializeComponent();
        Hub.GpusLoaded += InitBottleneck;
        if (Hub.GpusReady) InitBottleneck();
        Hub.Tick += UpdateBottleneck;
    }

    public override void OnShown() => UpdateBottleneck();

    public override void OnAppClosing() => _bnSession = null;

    private void InitBottleneck()
    {
        // Monitor de FPS (ETW) começa quando o hardware é conhecido, como no WPF. Start() ignora se já estiver rodando.
        if (OperatingSystem.IsWindows()) Hub.Frames.Start();

        string cpuName = Hub.CpuName, gpuName = Hub.GpuName;
        double gpuIdx = GameCatalog.GpuPerf(gpuName) ?? 50;
        double cpuIdx = GameCatalog.CpuPerf(cpuName) ?? 80;
        var (ratio, text) = BottleneckAnalyzer.Balance(gpuIdx, cpuIdx);
        _balanceRatio = ratio;
        BnCpuName.Text = $"CPU · {GameCatalog.ShortCpuName(cpuName)}";
        BnGpuName.Text = $"GPU · {GameCatalog.ShortGpuName(gpuName)}";
        BnBalanceText.Text = text;
        PlaceBalanceDot();
    }

    private void BnBalanceCanvas_SizeChanged(object? sender, SizeChangedEventArgs e) => PlaceBalanceDot();

    /// <summary>Posição do marcador: escala logarítmica da razão GPU/CPU (0,4× … 2,5×), centro = equilibrado.</summary>
    private void PlaceBalanceDot()
    {
        double w = BnBalanceCanvas.Bounds.Width;
        double t = Math.Clamp((Math.Log(_balanceRatio) - Math.Log(0.4)) / (Math.Log(2.5) - Math.Log(0.4)), 0, 1);
        Canvas.SetLeft(BnBalanceDot, Math.Max(0, t * (w - BnBalanceDot.Width)));
    }

    private static MeterItem Meter(string label, double? pct, string? suffix = null)
        => new(label, pct == null ? "—" : $"{pct:0} %{suffix}", Math.Clamp((pct ?? 0) / 100, 0, 1));

    private void UpdateBottleneck()
    {
        if (!IsVisible && _bnSession == null) return;

        var frames = OperatingSystem.IsWindows() ? Hub.Frames.GetForegroundStats() : null;
        var s = BottleneckAnalyzer.Sample(Hub.Monitor, Hub.Gpus.FirstOrDefault(), frames);
        var lim = s.Classify();

        BnLiveTitle.Text = BottleneckAnalyzer.Title(lim);
        BnLiveAdvice.Text = BottleneckAnalyzer.Advice(lim);
        BnLiveGame.Text = frames != null
            ? $"{frames.ProcessName} · {frames.Fps:0} FPS · 1% low {frames.Low1Fps:0}"
            : "Nenhum jogo em primeiro plano (o FPS aparece quando o jogo estiver na tela)";
        bool alert = lim is Limiter.Cpu or Limiter.Vram or Limiter.Ram or Limiter.Thermal;
        BnLiveCard.Classes.Set("alert", alert);

        BnMeters.ItemsSource = new[]
        {
            Meter("Carga da GPU", s.GpuLoad),
            Meter("Carga total da CPU", s.CpuTotal),
            Meter(s.BusiestCore != null ? $"Núcleo mais ocupado ({s.BusiestCore})" : "Núcleo mais ocupado", s.CpuMaxCore),
            Meter("VRAM em uso", s.VramPct),
            Meter("RAM em uso", s.RamPct),
            new MeterItem("Temperaturas (GPU / CPU)",
                          $"{(s.GpuTemp is float g ? $"{g:0} °C" : "—")} / {(s.CpuTemp is float c ? $"{c:0} °C" : "—")}",
                          Math.Clamp(Math.Max(s.GpuTemp ?? 0, s.CpuTemp ?? 0) / 100.0, 0, 1)),
        };

        if (_bnSession != null)
        {
            _bnSession.Add(s);
            var el = DateTime.Now - _bnSession.Start;
            BnSessionStatus.Text = $"Coletando… {el:m\\:ss} de {_bnSession.Duration:m\\:ss} · {_bnSession.Count} amostras · " +
                                   (frames != null ? $"jogo detectado: {frames.ProcessName}" : "abra o jogo agora");
            if (_bnSession.Done) FinishBottleneckSession();
        }
    }

    private void SetSessionButton(bool running)
    {
        BtnBnSession.Content = running ? "CANCELAR" : "INICIAR ANÁLISE";
        BtnBnSession.Classes.Set("primary", !running);
        BtnBnSession.Classes.Set("outline", running);
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private void BtnBnSession_Click(object? sender, RoutedEventArgs e)
    {
        if (_bnSession != null)
        {
            _bnSession = null;
            SetSessionButton(false);
            BnSessionStatus.Text = "Análise cancelada.";
            return;
        }
        int minutes = int.Parse(CheckedTag(BnDurationPanel) ?? "1");
        _bnSession = new BottleneckSession { Duration = TimeSpan.FromMinutes(minutes) };
        BnResult.IsVisible = false;
        SetSessionButton(true);
        BnSessionStatus.Text = "Coletando… abra o jogo agora.";
    }

    private void FinishBottleneckSession()
    {
        var sess = _bnSession!;
        _bnSession = null;
        SetSessionButton(false);
        BnSessionStatus.Text = $"Análise concluída às {DateTime.Now:HH:mm} ({sess.Count} amostras).";

        var main = sess.Main ?? Limiter.Capped;
        BnResultTitle.Text = $"Resultado: {BottleneckAnalyzer.Title(main)}";
        var parts = new List<string>();
        if (sess.AvgFps is double fps) parts.Add($"FPS médio {fps:0}");
        if (sess.Avg(x => x.GpuLoad) is double g) parts.Add($"GPU média {g:0} %");
        if (sess.Avg(x => x.CpuTotal) is double c) parts.Add($"CPU média {c:0} %");
        if (sess.Avg(x => x.CpuMaxCore) is double k) parts.Add($"núcleo mais ocupado {k:0} %");
        if (sess.Max(x => x.VramPct) is double v) parts.Add($"VRAM máx. {v:0} %");
        if (sess.Max(x => x.GpuTemp) is double gt) parts.Add($"GPU máx. {gt:0} °C");
        BnResultSummary.Text = string.Join(" · ", parts);
        BnDistribution.ItemsSource = sess.Distribution()
            .Select(d => new MeterItem($"{BottleneckAnalyzer.Title(d.Limiter)} — % do tempo", $"{d.Pct:0} %", d.Pct / 100)).ToList();
        BnResultAdvice.Text = BottleneckAnalyzer.Advice(main);
        BnResult.IsVisible = true;
    }
}
