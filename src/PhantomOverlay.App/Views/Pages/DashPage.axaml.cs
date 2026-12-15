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
        public string When => At.Date == DateTime.Today ? L.F("hoje {0:HH:mm}", At) : $"{At:dd/MM HH:mm}";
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
        BtnOptimize.IsVisible = OperatingSystem.IsWindows() || OperatingSystem.IsLinux(); // a tela OTIMIZAÇÃO existe nesses dois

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

    private static (long Total, long Available) MemoryStatus() => Optimizer.MemoryStatus();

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
            if (r.Multi is double m) yield return new DashEventRow(MaterialIconKind.Speedometer, "PHANTOM BENCH", L.T("Render · multi-core"), $"{m:N0} pts", r.Date);
            else if (r.Single is double s) yield return new DashEventRow(MaterialIconKind.Speedometer, "PHANTOM BENCH", L.T("Render · single-core"), $"{s:N0} pts", r.Date);
        }
        foreach (var r in Hub.Settings.BenchRecords)
        {
            var (icon, title) = r.Test switch
            {
                "gpu" => (MaterialIconKind.Monitor, L.T("Cena de jogo (GPU)")),
                "sim" => (MaterialIconKind.GamepadVariantOutline, L.T("Simulação de jogo")),
                "mem" => (MaterialIconKind.Memory, L.T("Memória e carregamento")),
                "oc" => (MaterialIconKind.FlashOutline, L.T("Verificação de estabilidade")),
                "disk" => (MaterialIconKind.Harddisk, L.T("Benchmark de disco")),
                _ => (MaterialIconKind.ChartBar, r.Test)
            };
            // Resumos salvos podem estar em português (versões antigas): traduz o que for chave conhecida (ex.: "estável").
            string first = L.T(r.Summary.Split('·')[0].Trim());
            string rest = r.Summary.Contains('·') ? r.Summary[(r.Summary.IndexOf('·') + 1)..].Trim() : "";
            yield return new DashEventRow(icon, title, rest, first, r.Date);
        }
    }

    private void ShowEvents()
    {
        // L.T: eventos criados com texto fixo em português aparecem traduzidos (texto sem tradução fica como está).
        var list = Hub.Events.Select(e => new DashEventRow(Kind(e.Icon), L.T(e.Title), L.T(e.Detail), L.T(e.Value), e.At))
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
    /// <summary>Temperatura (lida em °C) na unidade escolhida.</summary>
    private static string Temp(float? c) => c is float x ? Units.FormatTemp(x) : "—";

    private void UpdateDashComponents()
    {
        var m = Hub.Monitor;
        var gpus = Hub.Gpus;
        var rows = new List<DashComponent>
        {
            new(MaterialIconKind.Cpu64Bit, L.T("Processador"), GameCatalog.ShortCpuName(Hub.CpuName),
                Temp(m.CpuTemperature), F(m.CpuLoad, "0", " %"), F(CpuClockAvg(), "0", " MHz"),
                F(m.CpuPower, "0", " W"), "Sensors"),
        };
        if (gpus.Count > 0)
        {
            uint? clk = gpus[0].NvmlHandle != IntPtr.Zero ? Nvml.Clock(gpus[0].NvmlHandle, Nvml.ClockGraphics) : null;
            rows.Add(new(MaterialIconKind.Monitor, L.T("Placa de vídeo"), GameCatalog.ShortGpuName(gpus[0].Name),
                         Temp(Hub.MainGpuTemp()), F(Hub.MainGpuLoad(), "0", " %"), clk is uint c ? $"{c} MHz" : "—",
                         F(Hub.MainGpuPower(), "0", " W"), "Gpu"));
        }
        var (total, avail) = MemoryStatus();
        if (total > 0)
        {
            double used = total - avail;
            rows.Add(new(MaterialIconKind.Memory, L.T("Memória RAM"), L.F("{0:0} GB instalados", total / 1073741824.0), "—", $"{used / total:P0}", "—",
                         $"{used / 1073741824.0:0.0} GB", "System"));
        }
        if (SystemDrive() is { } c0)
            rows.Add(new(MaterialIconKind.Harddisk, L.F("Disco {0}", c0.Letter), c0.Disk.Length > 0 ? c0.Disk : c0.Kind, "—", c0.UsedPercent, "—",
                         L.F("{0} livres", DriveCard.Fmt(c0.Free)), "Disks"));
        DashComponents.ItemsSource = rows;
    }

    private void UpdateDashScores()
    {
        var s = Hub.Settings;
        var runs = s.BenchRuns.Where(r => r.Multi != null).ToList();
        if (runs.Count > 0)
        {
            DashScore.Text = $"{runs[0].Multi:N0}";
            DashScoreSub.Text = L.F("pts · render multi-core · {0:dd/MM HH:mm}", runs[0].Date);
            if (runs.Count > 1)
            {
                double d = runs[0].Multi!.Value - runs[1].Multi!.Value;
                DashScoreDelta.Text = d >= 0 ? $"▲ {d:N0}" : $"▼ {-d:N0}";
            }
            else DashScoreDelta.Text = "";
        }
        else { DashScore.Text = "—"; DashScoreDelta.Text = ""; DashScoreSub.Text = L.T("rode o PHANTOM BENCH para ter uma nota"); }

        string Last(string test) => s.BenchRecords.FirstOrDefault(r => r.Test == test)?.Summary.Split('·')[0].Trim() ?? "—";
        var single = s.BenchRuns.FirstOrDefault(r => r.Single != null)?.Single;
        DashScores.ItemsSource = new[]
        {
            new KeyValuePair<string, string>(L.T("Render single-core"), single is double sc ? $"{sc:N0} pts" : "—"),
            new KeyValuePair<string, string>(L.T("Cena de jogo (GPU)"), Last("gpu")),
            new KeyValuePair<string, string>(L.T("Simulação de jogo"), Last("sim")),
        };
        DashCpuName.Text = GameCatalog.ShortCpuName(Hub.CpuName);
        DashGpuName.Text = Hub.Gpus.Count > 0 ? GameCatalog.ShortGpuName(Hub.Gpus[0].Name) : "—";
    }

    // ---------------- gráfico de área ----------------

    private void DrawDashChart()
    {
        int range = int.Parse(CheckedTag(DashRangePanel) ?? "300");
        string metric = CheckedTag(DashMetricPanel) ?? "temp";
        // Temperaturas: amostras em °C, convertidas aqui para a unidade escolhida (gráfico, escala e variação).
        static float? T(float? c) => c is float x ? (float)Units.Temp(x) : null;
        Func<DashSample, float?> cpu = metric switch { "load" => s => s.CpuL, "power" => s => s.CpuW, _ => s => T(s.CpuT) };
        Func<DashSample, float?> gpu = metric switch { "load" => s => s.GpuL, "power" => s => s.GpuW, _ => s => T(s.GpuT) };
        string unit = metric switch { "load" => " %", "power" => " W", _ => " " + Units.TempUnit };
        string name = metric switch { "load" => L.T("CARGA"), "power" => L.T("CONSUMO"), _ => L.T("TEMPERATURA") };
        var data = _dash.Skip(Math.Max(0, _dash.Count - range)).ToList();

        // Cabeçalho: valor atual grande + variação no período.
        float? cNow = data.Count > 0 ? cpu(data[^1]) : null, gNow = data.Count > 0 ? gpu(data[^1]) : null;
        DashChartLabel.Text = $"CPU · {name}";
        DashChartValue.Text = cNow is float cv ? $"{cv:0.#}{unit}" : "—";
        DashChartValue2.Text = gNow is float gv ? $"{gv:0.#}{unit}" : "—";
        var firstC = data.Select(cpu).FirstOrDefault(v => v != null);
        DashChartDelta.Text = cNow is float a && firstC is float b
            ? L.F("{0} em {1}", $"{(a - b >= 0 ? "+" : "")}{a - b:0.#}{unit}", range >= 60 ? $"{range / 60} min" : $"{range} s")
            : cNow == null && metric != "load" ? L.T("sem leitura da CPU (veja o aviso no menu)") : L.T("coletando…");

        var all = data.SelectMany(s => new[] { cpu(s), gpu(s) }).Where(v => v != null).Select(v => (double)v!.Value).ToList();
        double yMin = metric == "temp" ? Units.Temp(20) : 0;
        double yMax = metric switch
        {
            "load" => 100,
            "power" => Math.Max(50, all.Count > 0 ? all.Max() * 1.2 : 50),
            _ => Math.Max(Units.Temp(90), all.Count > 0 ? all.Max() + Units.TempDelta(5) : Units.Temp(90))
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
        DashMemSub.Text = total > 0 ? L.F("de RAM em uso · {0:0} GB instalados", total / 1073741824.0) : "";

        var rings = new List<(double Frac, string Brush, string Label)> { (ram, "Fg", "RAM") };
        if (vram is double v) rings.Add((v, "Muted", "VRAM"));
        if (c0 != null) rings.Add((c0.UsedFraction, "Faint", L.F("Disco {0}", c0.Letter)));

        DashRings.SetRings(rings.Select(r => (r.Frac, r.Brush)).ToList(), $"{ram:P0}");
        DashRingLegend.ItemsSource = rings.Select(r => new DashRingItem(ThemeService.Brush(r.Brush), r.Label, $"{r.Frac:P0}")).ToList();
    }

    // ---------------- saúde do PC ----------------

    private static DashCheck Item(bool ok, string title, string okText, string badText) => new(title, ok ? okText : badText, ok);

    private void UpdateDashHealth()
    {
        _healthAt = DateTime.Now;
        if (OperatingSystem.IsLinux()) { _ = UpdateLinuxHealth(); return; }

        var list = new List<DashCheck>();
        if (Hub.Monitor.IsOpen && OperatingSystem.IsWindows()) // enquanto detecta o hardware, ainda não dá para saber
        {
            var sensors = Hub.Monitor.DiagnoseCpuSensors();
            list.Add(Item(sensors == SensorMonitor.CpuSensorProblem.None, L.T("Sensores da CPU"),
                          L.T("Temperatura e consumo disponíveis."), SensorMonitor.Explain(sensors).Split('.')[0] + "."));
        }

        if (OperatingSystem.IsWindows())
        {
            var errs = OcCheck.ErrorsSince(DateTime.Now.AddDays(-7));
            list.Add(Item(errs.Error == null && errs.Total == 0, L.T("Sem erros de hardware"),
                          L.T("Nenhum WHEA ou reinício do driver de vídeo em 7 dias."),
                          errs.Error != null ? L.T("Não foi possível ler o registro do Windows.")
                                             : L.F("{0} WHEA · {1} reinícios do driver em 7 dias.", errs.Whea, errs.GpuResets)));

            _tweaks ??= WindowsTweaks.All();
            var gm = _tweaks.FirstOrDefault(t => t.Id == "gamemode");
            var dvr = _tweaks.FirstOrDefault(t => t.Id == "gamedvr");
            try { gm?.Refresh(); dvr?.Refresh(); } catch { }
            if (gm != null) list.Add(Item(gm.IsOn, L.T("Modo de Jogo ligado"), L.T("O Windows prioriza o jogo."), L.T("Desligado: ligue em OTIMIZAÇÃO.")));
            if (dvr != null) list.Add(Item(dvr.IsOn, L.T("Gravação em segundo plano desligada"), L.T("O Game Bar não grava o tempo todo."),
                                           L.T("O Game DVR está gravando: custa FPS.")));

            try
            {
                var (reserved, inUse) = UsbCleaner.ComStatus();
                int stuck = reserved.Except(inUse).Count();
                list.Add(Item(stuck == 0, L.T("Portas COM livres"), L.T("Nenhum número COM preso."),
                              L.F("{0} números presos por dispositivos antigos.", stuck)));
            }
            catch { }
        }

        DashHealth.ItemsSource = list;
    }

    private bool _linuxHealthBusy;

    /// <summary>
    /// Saúde do PC no Linux: sensores (já lidos pelo app) e, fora da tela, os comandos (journalctl, powerprofilesctl,
    /// gamemoded), que podem levar alguns segundos. Itens que não dá para conferir neste PC ficam de fora.
    /// </summary>
    private async Task UpdateLinuxHealth()
    {
        if (_linuxHealthBusy) return;
        _linuxHealthBusy = true;
        try
        {
            var list = new List<DashCheck>();
            if (Hub.SensorsReady) // enquanto detecta o hardware, ainda não dá para saber
            {
                var sensors = Hub.Monitor.DiagnoseCpuSensors();
                list.Add(Item(sensors == SensorMonitor.CpuSensorProblem.None, L.T("Sensores da CPU"),
                              L.T("Temperatura disponível."), SensorMonitor.Explain(sensors).Split('.')[0] + "."));
            }
            if (Hub.GpusReady && LinuxHardware.Gpus.FirstOrDefault(g => g.Ven == "10DE") is { } nv)
                list.Add(Item(nv.NvmlHandle != IntPtr.Zero, L.T("Leituras da GPU NVIDIA"), L.T("Temperatura, uso e consumo disponíveis."),
                              nv.Driver == "nvidia" ? L.T("O driver NVIDIA não respondeu.") : L.T("Falta o driver proprietário da NVIDIA.")));

            var (kernel, profile, gameMode, governor) = await Task.Run(() =>
                (LinuxTweaks.KernelErrors(), LinuxTweaks.PowerProfile(), LinuxTweaks.GameModeInstalled, LinuxTweaks.Governor()));

            if (kernel is (int count, string last))
                list.Add(Item(count == 0, L.T("Sem erros do kernel"), L.T("Nenhum erro no registro do kernel desde que o PC ligou."),
                              L.F("{0} erros desde que o PC ligou. Último: {1}", count, last.Length > 90 ? last[..90] + "…" : last)));
            if (profile != null)
                list.Add(Item(profile != "power-saver", L.T("Perfil de energia"),
                              L.F("{0}: a CPU e a GPU podem usar todo o desempenho.", LinuxTweaks.ProfileText(profile)),
                              L.T("Economia de energia: a CPU fica presa em clock baixo e os jogos travam. Troque em OTIMIZAÇÃO.")));
            if (governor is (string gov, string driver))
                list.Add(Item(!LinuxTweaks.GovernorIsSlow(gov, driver), L.T("Governor da CPU"),
                              L.F("{0} ({1}): o clock sobe quando precisa.", gov, driver),
                              L.F("{0} ({1}): a CPU fica no clock mínimo.", gov, driver)));
            list.Add(Item(gameMode, L.T("GameMode instalado"), L.T("Jogos podem pedir o modo de desempenho do Feral GameMode."),
                          L.T("Não instalado: veja como em OTIMIZAÇÃO.")));
            DashHealth.ItemsSource = list;
        }
        catch { }
        finally { _linuxHealthBusy = false; }
    }
}
