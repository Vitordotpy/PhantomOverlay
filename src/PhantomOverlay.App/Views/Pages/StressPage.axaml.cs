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
    }

    public override void OnShown()
    {
        UpdateStressHardware();
        DrawChart();
    }

    public override void OnAppClosing()
    {
        _stress.Stop();
        _burn.Stop();
        _gpuBurnOn = false;
    }

    private void BtnStress_Click(object? sender, RoutedEventArgs e)
    {
        if (TestRunning) StopStress("Parado pelo usuário");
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
        if (!cpu && !ram && !gpu) { StressHint.Text = "Ative CPU, RAM ou GPU."; return; }

        if (!double.TryParse(TempLimit.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out _tempLimit)
            || _tempLimit < 40 || _tempLimit > 110)
        {
            StressHint.Text = "Limite da CPU deve estar entre 40 e 110 °C.";
            return;
        }
        if (gpu && (!double.TryParse(GpuTempLimit.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out _gpuTempLimit)
                    || _gpuTempLimit < 40 || _gpuTempLimit > 100))
        {
            StressHint.Text = "Limite da GPU deve estar entre 40 e 100 °C.";
            return;
        }
        if (!double.TryParse(TxtDuration.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double minutes) || minutes < 0)
        {
            StressHint.Text = "Duração inválida.";
            return;
        }

        _starting = true; // evita um segundo clique enquanto a confirmação está aberta
        try
        {
            if ((cpu || ram) && Hub.Monitor.CpuTemperature == null)
            {
                string why = !OperatingSystem.IsWindows() || SensorMonitor.IsPawnIOInstalled
                    ? ""
                    : "\n\nCausa provável: o driver PawnIO não está instalado. Instale com:\n" +
                      "winget install namazso.PawnIO\ne reabra o PhantomOverlay.";
                if (!await Dialogs.Confirm("Nenhum sensor de temperatura da CPU foi encontrado, então o corte automático " +
                                           "por temperatura da CPU NÃO funcionará. Continuar mesmo assim?" + why)) return;
            }
            if (gpu && Hub.MainGpuTemp() == null)
            {
                if (!await Dialogs.Confirm("Nenhum sensor de temperatura da GPU foi encontrado, então o corte automático " +
                                           "por temperatura da GPU NÃO funcionará. Continuar mesmo assim?")) return;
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

        string gpuDesc = "não";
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
            gpuDesc = $"sim ({(full ? "tela cheia" : res)}, {(msaa > 1 ? $"MSAA {msaa}x" : "sem MSAA")}, " +
                      $"{GpuIntensityPanel.Children.OfType<RadioButton>().First(r => r.IsChecked == true).Content}, limite {_gpuTempLimit:0} °C)";
        }

        SetStressControls(running: true);
        SetStatus("Rodando", alert: false);
        UpdateStressHardware();
        Log($"Iniciado · CPU {(cpu ? $"sim (limite {_tempLimit:0} °C)" : "não")} · RAM {(ram ? $"sim ({fraction:P0} da livre)" : "não")} · " +
            $"GPU {gpuDesc} · {(minutes > 0 ? $"{minutes:0.##} min" : "sem limite de tempo")}");
    }

    private void StopStress(string reason)
    {
        if (TestRunning) Hub.AddEvent("Fire", "Stress test", reason, reason.StartsWith("ABORTADO") ? "abortado" : "ok");
        if (!TestRunning) return;
        var errors = _stress.MemoryErrors;
        var passes = _stress.MemoryPasses;
        bool hadRam = _stress.MemoryAllocatedBytes > 0;
        bool hadCpu = _stress.Running;
        _stress.Stop();

        string gpuSummary = "";
        if (_gpuBurnOn)
        {
            _burn.Stop();
            _gpuBurnOn = false;
            // "Pontuação" no estilo FurMark: frames renderizados e FPS médio.
            gpuSummary = $" · GPU: {_burn.Frames:N0} frames, média {_burn.AverageFps:0} FPS, temp. máx. {_gpuMaxTemp:0.#} °C";
        }
        SetStressControls(running: false);

        bool aborted = reason.StartsWith("ABORTADO");
        SetStatus(aborted ? "Abortado" : "Parado", alert: aborted);
        Log($"{reason} · duração {DateTime.Now - _stressStart:hh\\:mm\\:ss}" +
            (hadCpu ? $" · CPU temp. máx. {_stressMaxTemp:0.#} °C" : "") +
            (hadRam ? $" · RAM {passes} passes, {errors} erros" : "") + gpuSummary);
    }

    private void SetStressControls(bool running)
    {
        BtnStress.Content = running ? "PARAR" : "INICIAR";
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

        StTemp.Text = temp == null ? "—" : $"{temp:0.#} °C";
        StTempMax.Text = _stressMaxTemp > 0 ? $"máx. {_stressMaxTemp:0.#} °C" : "máx. —";
        StLoad.Text = load == null ? "carga —" : $"carga {load:0} %";
        StPower.Text = power == null ? "—" : $"{power:0.#} W";

        StGpuTemp.Text = gTemp == null ? "—" : $"{gTemp:0.#} °C";
        StGpuTempMax.Text = _gpuMaxTemp > 0 ? $"máx. {_gpuMaxTemp:0.#} °C" : "máx. —";
        StGpuPower.Text = gPower == null ? "—" : $"{gPower:0.#} W";
        string cap = Hub.MainGpuPerfCap();
        StGpuCap.Text = cap.Length > 0 ? $"limitador: {cap}" : "—";
        StFps.Text = _gpuBurnOn && _burn.Fps > 0 ? $"{_burn.Fps:0}" : "—";
        StFpsAvg.Text = _gpuBurnOn && _burn.AverageFps > 0 ? $"média {_burn.AverageFps:0}" : "média —";

        if (TestRunning)
        {
            var elapsed = DateTime.Now - _stressStart;
            StElapsed.Text = elapsed.ToString(@"hh\:mm\:ss");
            StRam.Text = _stress.MemoryAllocatedBytes > 0
                ? $"{_stress.MemoryPasses} / {_stress.MemoryErrors}"
                : "—";

            if (_stress.Running && temp >= _tempLimit)
                StopStress($"ABORTADO: CPU a {temp:0.#} °C atingiu o limite de {_tempLimit:0} °C");
            else if (_gpuBurnOn && gTemp >= _gpuTempLimit)
                StopStress($"ABORTADO: GPU a {gTemp:0.#} °C atingiu o limite de {_gpuTempLimit:0} °C");
            else if (_stress.MemoryErrors > 0)
                StopStress($"ABORTADO: {_stress.MemoryErrors} erros de memória detectados");
            else if (_gpuBurnOn && !_burn.Running)
                StopStress(_burn.Error != null ? $"ABORTADO: falha na GPU ({_burn.Error})"
                                               : "Janela da GPU fechada pelo usuário");
            else if (_stressDuration > TimeSpan.Zero && elapsed >= _stressDuration)
                StopStress("Concluído (tempo esgotado)");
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
            var lbl = new TextBlock { Text = $"{v:0}°", FontSize = 10, Foreground = faint, FontFamily = mono };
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
