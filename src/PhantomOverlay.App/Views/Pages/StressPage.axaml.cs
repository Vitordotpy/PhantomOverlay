using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Stress test: carga de CPU/RAM (StressTester) e de GPU (GpuBurn, estilo FurMark) com corte automático por temperatura.</summary>
public partial class StressPage : PageBase
{
    private static StressPage? _instance;

    /// <summary>Stress de CPU/RAM ou GPU em andamento (usado por outras telas antes de iniciar um teste pesado).</summary>
    public static bool IsTestRunning => _instance?.TestRunning == true;

    private readonly StressTester _stress = new();
    private readonly List<double> _tempHistory = new();
    private const int HistoryLength = 300; // 5 min a 1 amostra/s
    private DateTime _stressStart;
    private TimeSpan _stressDuration;
    private double _tempLimit = 90;
    private float _stressMaxTemp;

    // Stress de GPU (estilo FurMark)
    private readonly GpuBurn _burn = new();
    private bool _gpuBurnOn;
    private double _gpuTempLimit = 85;
    private float _gpuMaxTemp;
    private readonly List<double> _gpuTempHistory = new();

    private readonly ObservableCollection<string> _log = new();
    private bool _starting;
    private bool? _limitsInF; // unidade em que os campos de limite estão escritos (null = padrão do .axaml, em °C)

    private bool TestRunning => _stress.Running || _gpuBurnOn;

    public StressPage()
    {
        InitializeComponent();
        _instance = this;
        StressLog.ItemsSource = _log;

        // O stress de GPU (GpuBurn) usa Direct3D numa janela Win32 própria.
        if (!OperatingSystem.IsWindows())
        {
            ChkGpu.IsEnabled = false;
            GpuWinOnlyNote.IsVisible = true;
        }

        Hub.Tick += UpdateStressPanel;
        ApplyTempUnit();
    }

    public override void OnShown()
    {
        ApplyTempUnit();
        UpdateStressHardware();
        DrawChart();
    }

    /// <summary>
    /// Rótulos e campos de limite na unidade escolhida (°C/°F). Os limites digitados são convertidos de volta para °C
    /// ao iniciar: o corte automático sempre compara em °C.
    /// </summary>
    private void ApplyTempUnit()
    {
        if (TestRunning || _limitsInF == Units.Fahrenheit) return;
        LblCpuLimit.Text = L.F("LIMITE CPU {0}", Units.TempUnit);
        LblGpuLimit.Text = L.F("LIMITE GPU {0}", Units.TempUnit);
        bool wasF = _limitsInF ?? false;
        foreach (var tb in new[] { TempLimit, GpuTempLimit })
            if (double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double v))
                tb.Text = Units.Temp(wasF ? (v - 32) * 5 / 9 : v).ToString("0", CultureInfo.CurrentCulture);
        _limitsInF = Units.Fahrenheit;
    }

    /// <summary>Lê um limite digitado na unidade da tela e devolve em °C (null se inválido ou fora da faixa em °C).</summary>
    private static double? ReadLimitC(TextBox tb, double minC, double maxC)
    {
        if (!double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double shown)) return null;
        double c = Units.ToCelsius(shown);
        return c < minC - 1e-6 || c > maxC + 1e-6 ? null : c;
    }

    public override void OnAppClosing()
    {
        _stress.Stop();
        _burn.Stop();
        _gpuBurnOn = false;
    }

    private void BtnStress_Click(object? sender, RoutedEventArgs e)
    {
        if (TestRunning) StopStress(L.T("Parado pelo usuário"));
        else StartStress();
    }

    private void ChkRam_Click(object? sender, RoutedEventArgs e)
    {
        if (RamFractionPanel != null) RamFractionPanel.IsEnabled = ChkRam.IsChecked == true;
    }

    private void ChkGpu_Click(object? sender, RoutedEventArgs e)
    {
        if (GpuOptions != null) GpuOptions.IsEnabled = GpuTempLimit.IsEnabled = ChkGpu.IsChecked == true;
        if (TempChart != null) DrawChart(); // mostra/oculta a linha de limite da GPU
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private async void StartStress()
    {
        if (_starting) return;
        StressHint.Text = "";
        bool cpu = ChkCpu.IsChecked == true, ram = ChkRam.IsChecked == true;
        bool gpu = ChkGpu.IsChecked == true && OperatingSystem.IsWindows();
        if (!cpu && !ram && !gpu) { StressHint.Text = L.T("Ative CPU, RAM ou GPU."); return; }

        // Limites digitados na unidade da tela (°C/°F), guardados e comparados sempre em °C.
        if (ReadLimitC(TempLimit, 40, 110) is not double cpuLimitC)
        {
            StressHint.Text = L.F("Limite da CPU deve estar entre {0} e {1}.", Units.FormatTemp(40), Units.FormatTemp(110));
            return;
        }
        _tempLimit = cpuLimitC;
        if (gpu)
        {
            if (ReadLimitC(GpuTempLimit, 40, 100) is not double gpuLimitC)
            {
                StressHint.Text = L.F("Limite da GPU deve estar entre {0} e {1}.", Units.FormatTemp(40), Units.FormatTemp(100));
                return;
            }
            _gpuTempLimit = gpuLimitC;
        }
        if (!double.TryParse(TxtDuration.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double minutes) || minutes < 0)
        {
            StressHint.Text = L.T("Duração inválida.");
            return;
        }

        _starting = true; // evita um segundo clique enquanto a confirmação está aberta
        try
        {
            if ((cpu || ram) && Hub.Monitor.CpuTemperature == null)
            {
                string why = !OperatingSystem.IsWindows() || SensorMonitor.IsPawnIOInstalled
                    ? ""
                    : "\n\n" + L.F("Causa provável: o driver PawnIO não está instalado. Instale com:\n{0}\ne reabra o PhantomOverlay.",
                                   "winget install namazso.PawnIO");
                if (!await Dialogs.Confirm(L.T("Nenhum sensor de temperatura da CPU foi encontrado, então o corte automático por temperatura da CPU NÃO funcionará. Continuar mesmo assim?") + why)) return;
            }
            if (gpu && Hub.MainGpuTemp() == null)
            {
                if (!await Dialogs.Confirm(L.T("Nenhum sensor de temperatura da GPU foi encontrado, então o corte automático por temperatura da GPU NÃO funcionará. Continuar mesmo assim?"))) return;
            }
            if (TestRunning) return;
        }
        finally { _starting = false; }

        double fraction = double.Parse(CheckedTag(RamFractionPanel) ?? "0.6", CultureInfo.InvariantCulture);

        _stressDuration = TimeSpan.FromMinutes(minutes);
        _stressStart = DateTime.Now;
        _stressMaxTemp = 0;
        _gpuMaxTemp = 0;
        _tempHistory.Clear();
        _gpuTempHistory.Clear();

        if (cpu || ram) _stress.Start(cpu, ram, fraction);

        string gpuDesc = L.T("não");
        if (gpu)
        {
            string res = CheckedTag(GpuResPanel) ?? "1920x1080";
            int msaa = int.Parse(CheckedTag(GpuMsaaPanel) ?? "4");
            var intensity = (CheckedTag(GpuIntensityPanel) ?? "128,48").Split(',').Select(int.Parse).ToArray();
            bool full = res == "full";
            var size = full ? new[] { 0, 0 } : res.Split('x').Select(int.Parse).ToArray();
            _burn.Start(new GpuBurnSettings
            {
                Fullscreen = full, Width = size[0], Height = size[1], Msaa = msaa,
                Shells = intensity[0], Iterations = intensity[1],
                AdapterName = Hub.Gpus.Count > 0 ? Hub.Gpus[0].Name : ""
            });
            _gpuBurnOn = true;
            gpuDesc = L.F("sim ({0}, {1}, {2}, limite {3})",
                          full ? L.T("tela cheia") : res,
                          msaa > 1 ? $"MSAA {msaa}x" : L.T("sem MSAA"),
                          GpuIntensityPanel.Children.OfType<RadioButton>().First(r => r.IsChecked == true).Content,
                          Units.FormatTemp(_gpuTempLimit));
        }

        SetStressControls(running: true);
        SetStatus(L.T("Rodando"), alert: false);
        UpdateStressHardware();
        string cpuDesc = cpu ? L.F("sim (limite {0})", Units.FormatTemp(_tempLimit)) : L.T("não");
        string ramDesc = ram ? L.F("sim ({0:P0} da livre)", fraction) : L.T("não");
        string timeDesc = minutes > 0 ? $"{minutes:0.##} min" : L.T("sem limite de tempo");
        Log(L.F("Iniciado · CPU {0} · RAM {1} · GPU {2} · {3}", cpuDesc, ramDesc, gpuDesc, timeDesc));
    }

    /// <summary>Para o teste. aborted = corte automático (temperatura, erros, falha), mostrado em destaque.</summary>
    private void StopStress(string reason, bool aborted = false)
    {
        if (TestRunning) Hub.AddEvent("Fire", "Stress test", reason, aborted ? L.T("abortado") : "ok");
        if (!TestRunning) return;
        var errors = _stress.MemoryErrors;
        var passes = _stress.MemoryPasses;
        bool hadRam = _stress.MemoryAllocatedBytes > 0;
        bool hadCpu = _stress.Running;
        _stress.Stop();

        var parts = new List<string> { reason, L.F("duração {0}", (DateTime.Now - _stressStart).ToString(@"hh\:mm\:ss")) };
        if (hadCpu) parts.Add(L.F("CPU temp. máx. {0}", Units.FormatTemp(_stressMaxTemp, "0.#")));
        if (hadRam) parts.Add(L.F("RAM {0} passes, {1} erros", passes, errors));
        if (_gpuBurnOn)
        {
            _burn.Stop();
            _gpuBurnOn = false;
            // "Pontuação" no estilo FurMark: frames renderizados e FPS médio.
            parts.Add(L.F("GPU: {0:N0} frames, média {1:0} FPS, temp. máx. {2}", _burn.Frames, _burn.AverageFps,
                          Units.FormatTemp(_gpuMaxTemp, "0.#")));
        }
        SetStressControls(running: false);

        SetStatus(aborted ? L.T("Abortado") : L.T("Parado"), alert: aborted);
        Log(string.Join(" · ", parts));
    }

    private void SetStressControls(bool running)
    {
        BtnStress.Content = running ? L.T("PARAR") : L.T("INICIAR");
        BtnStress.Classes.Set("primary", !running);
        BtnStress.Classes.Set("outline", running);
        ChkCpu.IsEnabled = ChkRam.IsEnabled = !running;
        ChkGpu.IsEnabled = !running && OperatingSystem.IsWindows();
        RamFractionPanel.IsEnabled = !running && ChkRam.IsChecked == true;
        GpuOptions.IsEnabled = GpuTempLimit.IsEnabled = !running && ChkGpu.IsChecked == true;
        TempLimit.IsEnabled = TxtDuration.IsEnabled = !running;
        Hub.TestStatus = running ? "rodando" : "parado";
        Hub.BenchBusy = running || BenchPage.IsAnyBenchRunning;
    }

    /// <summary>Alerta = cartão invertido (fundo Fg com texto Ink), pela classe "alert".</summary>
    private void SetStatus(string text, bool alert)
    {
        StStatus.Text = text;
        StatusCard.Classes.Set("alert", alert);
    }

    /// <summary>A cada 1 s (também com a tela fechada): histórico, leituras e cortes automáticos.</summary>
    private void UpdateStressPanel()
    {
        var mon = Hub.Monitor;
        float? temp = mon.CpuTemperature;
        float? load = mon.CpuLoad;
        float? power = mon.CpuPower;
        float? gTemp = Hub.MainGpuTemp();
        float? gPower = Hub.MainGpuPower();

        if (temp is float t)
        {
            _tempHistory.Add(t);
            if (_tempHistory.Count > HistoryLength) _tempHistory.RemoveAt(0);
            if (_stress.Running && t > _stressMaxTemp) _stressMaxTemp = t;
        }
        if (gTemp is float gt)
        {
            _gpuTempHistory.Add(gt);
            if (_gpuTempHistory.Count > HistoryLength) _gpuTempHistory.RemoveAt(0);
            if (_gpuBurnOn && gt > _gpuMaxTemp) _gpuMaxTemp = gt;
        }

        StTemp.Text = temp == null ? "—" : Units.FormatTemp(temp, "0.#");
        StTempMax.Text = _stressMaxTemp > 0 ? L.F("máx. {0}", Units.FormatTemp(_stressMaxTemp, "0.#")) : L.T("máx. —");
        StLoad.Text = load == null ? L.T("carga —") : L.F("carga {0:0} %", load);
        StPower.Text = power == null ? "—" : $"{power:0.#} W";

        StGpuTemp.Text = gTemp == null ? "—" : Units.FormatTemp(gTemp, "0.#");
        StGpuTempMax.Text = _gpuMaxTemp > 0 ? L.F("máx. {0}", Units.FormatTemp(_gpuMaxTemp, "0.#")) : L.T("máx. —");
        StGpuPower.Text = gPower == null ? "—" : $"{gPower:0.#} W";
        string cap = Hub.MainGpuPerfCap();
        StGpuCap.Text = cap.Length > 0 ? L.F("limitador: {0}", cap) : "—";
        StFps.Text = _gpuBurnOn && _burn.Fps > 0 ? $"{_burn.Fps:0}" : "—";
        StFpsAvg.Text = _gpuBurnOn && _burn.AverageFps > 0 ? L.F("média {0:0}", _burn.AverageFps) : L.T("média —");

        if (TestRunning)
        {
            var elapsed = DateTime.Now - _stressStart;
            StElapsed.Text = elapsed.ToString(@"hh\:mm\:ss");
            StRam.Text = _stress.MemoryAllocatedBytes > 0
                ? $"{_stress.MemoryPasses} / {_stress.MemoryErrors}"
                : "—";

            // Cortes automáticos: comparação sempre em °C (leitura dos sensores e limites guardados em °C).
            if (_stress.Running && temp >= _tempLimit)
                StopStress(L.F("ABORTADO: CPU a {0} atingiu o limite de {1}", Units.FormatTemp(temp, "0.#"), Units.FormatTemp(_tempLimit)), aborted: true);
            else if (_gpuBurnOn && gTemp >= _gpuTempLimit)
                StopStress(L.F("ABORTADO: GPU a {0} atingiu o limite de {1}", Units.FormatTemp(gTemp, "0.#"), Units.FormatTemp(_gpuTempLimit)), aborted: true);
            else if (_stress.MemoryErrors > 0)
                StopStress(L.F("ABORTADO: {0} erros de memória detectados", _stress.MemoryErrors), aborted: true);
            else if (_gpuBurnOn && !_burn.Running)
            {
                if (_burn.Error != null) StopStress(L.F("ABORTADO: falha na GPU ({0})", _burn.Error), aborted: true);
                else StopStress(L.T("Janela da GPU fechada pelo usuário"));
            }
            else if (_stressDuration > TimeSpan.Zero && elapsed >= _stressDuration)
                StopStress(L.T("Concluído (tempo esgotado)"));
        }

        if (IsVisible) DrawChart();
    }

    /// <summary>Linha com CPU, GPU e RAM da máquina no topo do registro, para constar em capturas de tela.</summary>
    private void UpdateStressHardware()
    {
        long total = OperatingSystem.IsWindows()
            ? Optimizer.MemoryStatus().Total
            : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var gpus = Hub.Gpus;
        string gpuNames = gpus.Count > 0 ? string.Join(" + ", gpus.Select(g => g.Name)) : "—";
        string ram = total > 0 ? $"{total / 1073741824.0:0.#} GB" : "—";
        StressHw.Text = $"CPU: {(Hub.CpuName.Length > 0 ? Hub.CpuName : "—")}  ·  GPU: {gpuNames}  ·  RAM: {ram}";
    }

    private void Log(string msg)
    {
        _log.Add($"{DateTime.Now:HH:mm:ss}  {msg}");
        StressLog.ScrollIntoView(_log.Count - 1);
    }

    private void TempChart_SizeChanged(object? sender, SizeChangedEventArgs e) => DrawChart();

    /// <summary>Desenha o histórico de temperatura da CPU (Fg) e da GPU (Muted) com as linhas de limite.</summary>
    private void DrawChart()
    {
        TempChart.Children.Clear();
        double w = TempChart.Bounds.Width, h = TempChart.Bounds.Height;
        if (w < 50 || h < 40) return;

        const double left = 36, top = 6, bottom = 6;
        double plotW = w - left, plotH = h - top - bottom;
        double yMin = 20, yMax = Math.Max(110, Math.Max(_tempLimit, _gpuTempLimit) + 10);
        double Y(double v) => top + plotH * (1 - (Math.Clamp(v, yMin, yMax) - yMin) / (yMax - yMin));

        IBrush fg = ThemeService.Brush("Fg"), muted = ThemeService.Brush("Muted"), faint = ThemeService.Brush("Faint");
        IBrush gridBrush = ThemeService.Brush("Line");
        var mono = this.TryFindResource("Mono", out var f) && f is FontFamily ff ? ff : FontFamily.Default;

        for (double v = yMin; v <= yMax; v += 20)
        {
            TempChart.Children.Add(new Line { StartPoint = new Point(left, Y(v)), EndPoint = new Point(w, Y(v)), Stroke = gridBrush, StrokeThickness = 1 });
            // Escala em °C (sensores); o rótulo mostra a unidade escolhida.
            var lbl = new TextBlock { Text = $"{Units.Temp(v):0}°", FontSize = 10, Foreground = faint, FontFamily = mono };
            Canvas.SetLeft(lbl, 0); Canvas.SetTop(lbl, Y(v) - 7);
            TempChart.Children.Add(lbl);
        }

        void LimitLine(double v, IBrush b) => TempChart.Children.Add(new Line
        {
            StartPoint = new Point(left, Y(v)), EndPoint = new Point(w, Y(v)),
            Stroke = b, StrokeThickness = 1, StrokeDashArray = new AvaloniaList<double> { 4, 3 }
        });
        LimitLine(_tempLimit, muted);
        if (ChkGpu.IsChecked == true) LimitLine(_gpuTempLimit, faint);

        double step = plotW / (HistoryLength - 1);
        void Series(List<double> data, IBrush stroke, bool fill)
        {
            if (data.Count < 2) return;
            int offset = HistoryLength - data.Count; // alinha à direita
            var points = new List<Point>(data.Count);
            for (int i = 0; i < data.Count; i++)
                points.Add(new Point(left + (offset + i) * step, Y(data[i])));
            if (fill)
            {
                var c = ThemeService.GetColor("Fg");
                var area = new List<Point>(points)
                {
                    new Point(points[^1].X, top + plotH),
                    new Point(points[0].X, top + plotH),
                };
                TempChart.Children.Add(new Polygon { Points = area, Fill = new SolidColorBrush(Color.FromArgb(0x16, c.R, c.G, c.B)) });
            }
            TempChart.Children.Add(new Polyline { Points = points, Stroke = stroke, StrokeThickness = 1.6, StrokeJoin = PenLineJoin.Round });
        }
        Series(_gpuTempHistory, muted, fill: false);
        Series(_tempHistory, fg, fill: true);
    }
}
