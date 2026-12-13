using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using LibreHardwareMonitor.Hardware;
using Material.Icons;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Visão geral: painel de blocos com gráfico de área (CPU × GPU), desempenho, tabela de componentes, anéis de
/// memória/disco, eventos recentes e lista de verificação da saúde do PC.
/// </summary>
public partial class DashPage : PageBase
{
    public sealed record DashComponent(MaterialIconKind Icon, string Name, string Model, string Temp, string Load, string Clock, string Power, string Target);
    public sealed record DashEventRow(MaterialIconKind Icon, string Title, string Detail, string Value, DateTime At)
    {
        public string When => At.Date == DateTime.Today ? $"hoje {At:HH:mm}" : $"{At:dd/MM HH:mm}";
    }
    public sealed record DashRingItem(IBrush Swatch, string Label, string Value);
    public sealed record DashCheck(string Title, string Detail, bool Ok);

    private readonly record struct DashSample(float? CpuT, float? GpuT, float? CpuL, float? GpuL, float? CpuW, float? GpuW);

    private const int DashMax = 900; // 15 min a 1 amostra/s
    private readonly List<DashSample> _dash = new();
    private DateTime _healthAt = DateTime.MinValue;
    private List<Tweak>? _tweaks; // só as definições (Windows); o estado é lido a cada verificação

    public DashPage()
    {
        InitializeComponent();
        BtnOptimize.IsVisible = OperatingSystem.IsWindows(); // OTIMIZAÇÃO só existe no Windows

        // A coleta roda a cada segundo mesmo com a tela fechada: o histórico do gráfico continua acumulando.
        Hub.Tick += CollectDashSample;
        Hub.SensorsLoaded += () => { if (IsVisible) UpdateDashboard(); };
        Hub.GpusLoaded += () => { if (IsVisible) UpdateDashboard(); };
        Hub.EventsChanged += () => { if (IsVisible) ShowEvents(); };
        DeviceWatcher.DrivesChanged += () => { if (IsVisible) { UpdateDashComponents(); UpdateDashRings(); } };
    }

    public override void OnShown() => UpdateDashboard();

    // ---------------- coleta (a cada segundo, mesmo com a página fechada) ----------------

    /// <summary>
    /// Clock da CPU para exibição: média só dos núcleos que estão trabalhando (carga ≥ 10%), como o Gerenciador de Tarefas.
    /// Núcleos parados caem para ~800 MHz e derrubavam a média; se todos estiverem ociosos, usa o núcleo mais rápido.
    /// </summary>
    private static (float? Active, float? Max) CpuClockStats()
    {
        // Clocks: "Core #3", e "P-Core #3" / "E-Core #3" nos Intel híbridos. Cargas: "CPU Core #3" (sem "Thread").
        var clocks = new List<(int Index, float Mhz)>();
        var loads = new Dictionary<int, float>();
        foreach (var r in Hub.Monitor.Rows)
        {
            if (r.HardwareType != HardwareType.Cpu || r.RawValue is not float v) continue;
            if (r.Type == SensorType.Clock && v > 0 && Regex.Match(r.Name, @"^(?:[PE]-)?Core #(\d+)$") is { Success: true } mc)
                clocks.Add((int.Parse(mc.Groups[1].Value), v));
            else if (r.Type == SensorType.Load && Regex.Match(r.Name, @"^CPU Core #(\d+)$") is { Success: true } ml)
                loads[int.Parse(ml.Groups[1].Value)] = v;
        }
        if (clocks.Count == 0) return (null, null);
        float max = clocks.Max(c => c.Mhz);
        var busy = clocks.Where(c => loads.TryGetValue(c.Index, out var l) && l >= 10f).Select(c => c.Mhz).ToList();
        return (busy.Count > 0 ? busy.Average() : max, max);
    }

    private static float? CpuClockAvg() => CpuClockStats().Active;

    private void CollectDashSample()
    {
        var m = Hub.Monitor;
        _dash.Add(new DashSample(m.CpuTemperature, Hub.MainGpuTemp(), m.CpuLoad, Hub.MainGpuLoad(), m.CpuPower, Hub.MainGpuPower()));
        if (_dash.Count > DashMax) _dash.RemoveAt(0);
        if (IsVisible) UpdateDashboard(full: false);
    }

    /// <summary>RAM total e disponível em bytes. Windows: GlobalMemoryStatusEx; Linux: /proc/meminfo.</summary>
    private static (long Total, long Available) MemoryStatus()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Optimizer.MemoryStatus();
            if (File.Exists("/proc/meminfo"))
            {
                long total = 0, avail = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 || !long.TryParse(parts[1], out long kb)) continue;
                    if (parts[0] == "MemTotal:") total = kb * 1024;
                    else if (parts[0] == "MemAvailable:") avail = kb * 1024;
                }
                return (total, avail);
            }
        }
        catch { }
        return (0, 0);
    }

    private static DriveCard? SystemDrive()
    {
        var drives = DeviceWatcher.Drives;
        return drives.FirstOrDefault(d => d.Letter.StartsWith("C", StringComparison.OrdinalIgnoreCase))
               ?? (OperatingSystem.IsWindows() ? null : drives.FirstOrDefault(d => d.Letter == "/"));
    }

    // ---------------- eventos recentes ----------------

    private static MaterialIconKind Kind(string icon)
        => Enum.TryParse<MaterialIconKind>(icon, true, out var k) ? k : MaterialIconKind.BellOutline;

    /// <summary>Eventos já registrados antes desta sessão (resultados de benchmark e verificações salvos).</summary>
    private static IEnumerable<DashEventRow> SavedEvents()
    {
        foreach (var r in Hub.Settings.BenchRuns)
        {
            if (r.Multi is double m) yield return new DashEventRow(MaterialIconKind.Speedometer, "PHANTOM BENCH", "Render · multi-core", $"{m:N0} pts", r.Date);
            else if (r.Single is double s) yield return new DashEventRow(MaterialIconKind.Speedometer, "PHANTOM BENCH", "Render · single-core", $"{s:N0} pts", r.Date);
        }
        foreach (var r in Hub.Settings.BenchRecords)
        {
            var (icon, title) = r.Test switch
            {
                "gpu" => (MaterialIconKind.Monitor, "Cena de jogo (GPU)"),
                "sim" => (MaterialIconKind.GamepadVariantOutline, "Simulação de jogo"),
                "mem" => (MaterialIconKind.Memory, "Memória e carregamento"),
                "oc" => (MaterialIconKind.FlashOutline, "Verificação de estabilidade"),
                "disk" => (MaterialIconKind.Harddisk, "Benchmark de disco"),
                _ => (MaterialIconKind.ChartBar, r.Test)
            };
            string first = r.Summary.Split('·')[0].Trim();
            string rest = r.Summary.Contains('·') ? r.Summary[(r.Summary.IndexOf('·') + 1)..].Trim() : "";
            yield return new DashEventRow(icon, title, rest, first, r.Date);
        }
    }

    private void ShowEvents()
    {
        var list = Hub.Events.Select(e => new DashEventRow(Kind(e.Icon), e.Title, e.Detail, e.Value, e.At))
                             .Concat(SavedEvents()).OrderByDescending(e => e.At).Take(4).ToList();
        DashEvents.ItemsSource = list;
        DashEventsEmpty.IsVisible = list.Count == 0;
    }

    // ---------------- atualização ----------------

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private void DashOption_Checked(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true } && DashChart != null) DrawDashChart();
    }

    private void DashChart_SizeChanged(object? sender, SizeChangedEventArgs e) => DashChart.InvalidateVisual();
    private void DashBench_Click(object? sender, RoutedEventArgs e) => Hub.Navigate?.Invoke("Bench");
    private void DashOptimize_Click(object? sender, RoutedEventArgs e) => Hub.Navigate?.Invoke("Optimize");

    private void DashGo_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string page }) Hub.Navigate?.Invoke(page);
    }

    private void UpdateDashboard(bool full = true)
    {
        DrawDashChart();
        UpdateDashComponents();
        UpdateDashRings();
        if (full)
        {
            UpdateDashScores();
            ShowEvents();
        }
        if (full || (DateTime.Now - _healthAt).TotalSeconds > 60) UpdateDashHealth();
    }

    private static string F(float? v, string fmt, string unit) => v is float x ? x.ToString(fmt) + unit : "—";

    private void UpdateDashComponents()
    {
        var m = Hub.Monitor;
        var gpus = Hub.Gpus;
        var rows = new List<DashComponent>
        {
            new(MaterialIconKind.Cpu64Bit, "Processador", GameCatalog.ShortCpuName(Hub.CpuName),
                F(m.CpuTemperature, "0", " °C"), F(m.CpuLoad, "0", " %"), F(CpuClockAvg(), "0", " MHz"),
                F(m.CpuPower, "0", " W"), "Sensors"),
        };
        if (gpus.Count > 0)
        {
            uint? clk = gpus[0].NvmlHandle != IntPtr.Zero ? Nvml.Clock(gpus[0].NvmlHandle, Nvml.ClockGraphics) : null;
            rows.Add(new(MaterialIconKind.Monitor, "Placa de vídeo", GameCatalog.ShortGpuName(gpus[0].Name),
                         F(Hub.MainGpuTemp(), "0", " °C"), F(Hub.MainGpuLoad(), "0", " %"), clk is uint c ? $"{c} MHz" : "—",
                         F(Hub.MainGpuPower(), "0", " W"), "Gpu"));
        }
        var (total, avail) = MemoryStatus();
        if (total > 0)
        {
            double used = total - avail;
            rows.Add(new(MaterialIconKind.Memory, "Memória RAM", $"{total / 1073741824.0:0} GB instalados", "—", $"{used / total:P0}", "—",
                         $"{used / 1073741824.0:0.0} GB", "System"));
        }
        if (SystemDrive() is { } c0)
            rows.Add(new(MaterialIconKind.Harddisk, $"Disco {c0.Letter}", c0.Disk.Length > 0 ? c0.Disk : c0.Kind, "—", c0.UsedPercent, "—",
                         $"{DriveCard.Fmt(c0.Free)} livres", "Disks"));
        DashComponents.ItemsSource = rows;
    }

    private void UpdateDashScores()
    {
        var s = Hub.Settings;
        var runs = s.BenchRuns.Where(r => r.Multi != null).ToList();
        if (runs.Count > 0)
        {
            DashScore.Text = $"{runs[0].Multi:N0}";
            DashScoreSub.Text = $"pts · render multi-core · {runs[0].Date:dd/MM HH:mm}";
            if (runs.Count > 1)
            {
                double d = runs[0].Multi!.Value - runs[1].Multi!.Value;
                DashScoreDelta.Text = d >= 0 ? $"▲ {d:N0}" : $"▼ {-d:N0}";
            }
            else DashScoreDelta.Text = "";
        }
        else { DashScore.Text = "—"; DashScoreDelta.Text = ""; DashScoreSub.Text = "rode o PHANTOM BENCH para ter uma nota"; }

        string Last(string test) => s.BenchRecords.FirstOrDefault(r => r.Test == test)?.Summary.Split('·')[0].Trim() ?? "—";
        var single = s.BenchRuns.FirstOrDefault(r => r.Single != null)?.Single;
        DashScores.ItemsSource = new[]
        {
            new KeyValuePair<string, string>("Render single-core", single is double sc ? $"{sc:N0} pts" : "—"),
            new KeyValuePair<string, string>("Cena de jogo (GPU)", Last("gpu")),
            new KeyValuePair<string, string>("Simulação de jogo", Last("sim")),
        };
        DashCpuName.Text = GameCatalog.ShortCpuName(Hub.CpuName);
        DashGpuName.Text = Hub.Gpus.Count > 0 ? GameCatalog.ShortGpuName(Hub.Gpus[0].Name) : "—";
    }

    // ---------------- gráfico de área ----------------

    private void DrawDashChart()
    {
        int range = int.Parse(CheckedTag(DashRangePanel) ?? "300");
        string metric = CheckedTag(DashMetricPanel) ?? "temp";
        Func<DashSample, float?> cpu = metric switch { "load" => s => s.CpuL, "power" => s => s.CpuW, _ => s => s.CpuT };
        Func<DashSample, float?> gpu = metric switch { "load" => s => s.GpuL, "power" => s => s.GpuW, _ => s => s.GpuT };
        string unit = metric switch { "load" => " %", "power" => " W", _ => " °C" };
        string name = metric switch { "load" => "CARGA", "power" => "CONSUMO", _ => "TEMPERATURA" };
        var data = _dash.Skip(Math.Max(0, _dash.Count - range)).ToList();

        // Cabeçalho: valor atual grande + variação no período.
        float? cNow = data.Count > 0 ? cpu(data[^1]) : null, gNow = data.Count > 0 ? gpu(data[^1]) : null;
        DashChartLabel.Text = $"CPU · {name}";
        DashChartValue.Text = cNow is float cv ? $"{cv:0.#}{unit}" : "—";
        DashChartValue2.Text = gNow is float gv ? $"{gv:0.#}{unit}" : "—";
        var firstC = data.Select(cpu).FirstOrDefault(v => v != null);
        DashChartDelta.Text = cNow is float a && firstC is float b
            ? $"{(a - b >= 0 ? "+" : "")}{a - b:0.#}{unit} em {(range >= 60 ? $"{range / 60} min" : $"{range} s")}"
            : cNow == null && metric != "load" ? "sem leitura da CPU (veja o aviso no menu)" : "coletando…";

        var all = data.SelectMany(s => new[] { cpu(s), gpu(s) }).Where(v => v != null).Select(v => (double)v!.Value).ToList();
        double yMin = metric == "temp" ? 20 : 0;
        double yMax = metric switch
        {
            "load" => 100,
            "power" => Math.Max(50, all.Count > 0 ? all.Max() * 1.2 : 50),
            _ => Math.Max(90, all.Count > 0 ? all.Max() + 5 : 90)
        };

        DashChart.SetData(data.Select(s => (cpu(s), gpu(s))).ToList(), range, unit, yMin, yMax, DashChartValue.Text ?? "—");
    }

    // ---------------- anéis concêntricos ----------------

    private void UpdateDashRings()
    {
        var (total, avail) = MemoryStatus();
        double ram = total > 0 ? (double)(total - avail) / total : 0;
        double? vram = null;
        var gpus = Hub.Gpus;
        if (gpus.Count > 0 && gpus[0].NvmlHandle != IntPtr.Zero && Nvml.MemoryInfo(gpus[0].NvmlHandle) is Nvml.Memory m && m.Total > 0)
            vram = (double)m.Used / m.Total;
        var c0 = SystemDrive();

        DashMemHero.Text = total > 0 ? $"{(total - avail) / 1073741824.0:0.0} GB" : "—";
        DashMemSub.Text = total > 0 ? $"de RAM em uso · {total / 1073741824.0:0} GB instalados" : "";

        var rings = new List<(double Frac, string Brush, string Label)> { (ram, "Fg", "RAM") };
        if (vram is double v) rings.Add((v, "Muted", "VRAM"));
        if (c0 != null) rings.Add((c0.UsedFraction, "Faint", $"Disco {c0.Letter}"));

        DashRings.SetRings(rings.Select(r => (r.Frac, r.Brush)).ToList(), $"{ram:P0}");
        DashRingLegend.ItemsSource = rings.Select(r => new DashRingItem(ThemeService.Brush(r.Brush), r.Label, $"{r.Frac:P0}")).ToList();
    }

    // ---------------- saúde do PC ----------------

    private void UpdateDashHealth()
    {
        _healthAt = DateTime.Now;
        DashCheck Item(bool ok, string title, string okText, string badText) => new(title, ok ? okText : badText, ok);

        var list = new List<DashCheck>();
        if (Hub.Monitor.IsOpen && OperatingSystem.IsWindows()) // enquanto detecta o hardware, ainda não dá para saber
        {
            var sensors = Hub.Monitor.DiagnoseCpuSensors();
            list.Add(Item(sensors == SensorMonitor.CpuSensorProblem.None, "Sensores da CPU",
                          "Temperatura e consumo disponíveis.", SensorMonitor.Explain(sensors).Split('.')[0] + "."));
        }

        if (OperatingSystem.IsWindows())
        {
            var errs = OcCheck.ErrorsSince(DateTime.Now.AddDays(-7));
            list.Add(Item(errs.Error == null && errs.Total == 0, "Sem erros de hardware",
                          "Nenhum WHEA ou reinício do driver de vídeo em 7 dias.",
                          errs.Error != null ? "Não foi possível ler o registro do Windows."
                                             : $"{errs.Whea} WHEA · {errs.GpuResets} reinícios do driver em 7 dias."));

            _tweaks ??= WindowsTweaks.All();
            var gm = _tweaks.FirstOrDefault(t => t.Id == "gamemode");
            var dvr = _tweaks.FirstOrDefault(t => t.Id == "gamedvr");
            try { gm?.Refresh(); dvr?.Refresh(); } catch { }
            if (gm != null) list.Add(Item(gm.IsOn, "Modo de Jogo ligado", "O Windows prioriza o jogo.", "Desligado: ligue em OTIMIZAÇÃO."));
            if (dvr != null) list.Add(Item(dvr.IsOn, "Gravação em segundo plano desligada", "O Game Bar não grava o tempo todo.",
                                           "O Game DVR está gravando: custa FPS."));

            try
            {
                var (reserved, inUse) = UsbCleaner.ComStatus();
                int stuck = reserved.Except(inUse).Count();
                list.Add(Item(stuck == 0, "Portas COM livres", "Nenhum número COM preso.",
                              $"{stuck} números presos por dispositivos antigos."));
            }
            catch { }
        }

        DashHealth.ItemsSource = list;
    }
}
