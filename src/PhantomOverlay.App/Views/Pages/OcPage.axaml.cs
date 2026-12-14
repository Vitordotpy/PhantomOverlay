using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>OVERCLOCK: ajustes da GPU (NVML), verificador de estabilidade e guia de overclock na BIOS.</summary>
public partial class OcPage : PageBase
{
    public sealed record GuideStep(string Number, string Title, string Where, string Text);
    /// <summary>Linha do histórico (o "Meter" do WPF).</summary>
    public sealed record OcMeterItem(string Label, string Value, double Fraction);

    private uint? _ocClockCap;
    private uint? _ocPendingCap;
    private CancellationTokenSource? _ocCts;
    private bool _ocRunning;
    private bool _ocInited;
    private BenchRenderer? _bench;
    private StressTester? _stress;
    private GpuBurn? _burn;

    private static IntPtr OcGpu => Hub.Gpus.Count > 0 ? Hub.Gpus[0].NvmlHandle : IntPtr.Zero;

    public OcPage()
    {
        InitializeComponent();
        // Testes de GPU (cena e stress) usam Direct3D: só no Windows.
        if (!OperatingSystem.IsWindows()) OcTargetGpu.IsEnabled = OcTargetBoth.IsEnabled = false;
        OcPowerValue.Text = $"{OcPower.Value:0} W";
        Hub.GpusLoaded += InitOc;
        if (Hub.GpusReady) InitOc();
    }

    public override void OnShown()
    {
        UpdateOcGpuState();
        UpdateRecentErrors();
    }

    public override void OnAppClosing()
    {
        _ocCts?.Cancel();
        try { _stress?.Stop(); } catch { }
        try { _burn?.Stop(); } catch { }
    }

    private void InitOc()
    {
        if (_ocInited) return;
        _ocInited = true;
        IntPtr gpu = OcGpu;
        OcGpuTitle.Text = Hub.Gpus.Count > 0 ? "GPU · " + GameCatalog.ShortGpuName(Hub.Gpus[0].Name).ToUpperInvariant() : "GPU";
        if (gpu == IntPtr.Zero)
        {
            OcGpuState.Text = L.T("Ajustes disponíveis só para placas NVIDIA (via driver oficial).");
            OcPower.IsEnabled = BtnOcApply.IsEnabled = false;
        }
        else
        {
            if (Nvml.PowerConstraintsMw(gpu) is (uint min, uint max))
            {
                // Ordem segura: o Avalonia corrige Minimum/Maximum um contra o outro.
                OcPower.Minimum = 0;
                OcPower.Maximum = max / 1000.0;
                OcPower.Minimum = min / 1000.0;
            }
            if (Nvml.PowerLimitMw(gpu) is uint lim) OcPower.Value = lim / 1000.0;
            uint top = Nvml.MaxClock(gpu, 0) ?? 3000u;
            Chip(L.T("Sem teto"), null, on: true);
            Chip(L.F("Leve · {0} MHz", top - 300), top - 300, on: false);
            Chip(L.F("Equilibrado · {0} MHz", top - 500), top - 500, on: false);
            Chip(L.F("Econômico · {0} MHz", top - 800), top - 800, on: false);
            UpdateOcGpuState();
        }
        BuildOcGuide();
        UpdateOcHistory();
        UpdateRecentErrors();

        void Chip(string label, uint? cap, bool on)
        {
            var rb = new RadioButton { Content = label, GroupName = "OcClock", IsChecked = on, Tag = cap == null ? "none" : null };
            rb.Classes.Add("chip");
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) _ocPendingCap = cap; };
            OcClockPanel.Children.Add(rb);
        }
    }

    private void UpdateOcGpuState()
    {
        IntPtr gpu = OcGpu;
        if (gpu == IntPtr.Zero) return;
        string limit = Nvml.PowerLimitMw(gpu) is uint l ? $"{l / 1000.0:0} W" : "—";
        string def = Nvml.PowerDefaultMw(gpu) is uint d ? $"{d / 1000.0:0} W" : "—";
        string cap = _ocClockCap is uint c ? $"{c} MHz" : L.T("nenhum");
        string clock = Nvml.Clock(gpu, 0) is uint k ? $"{k} MHz" : "—";
        OcGpuState.Text = L.F("Limite de energia atual {0} (padrão {1}) · teto de clock: {2} · clock máximo atual: {3}", limit, def, cap, clock);
    }

    private void OcPower_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (OcPowerValue != null) OcPowerValue.Text = $"{OcPower.Value:0} W";
    }

    private static async Task<bool> RequireAdmin()
    {
        bool elevated = OperatingSystem.IsWindows() ? SensorMonitor.IsElevated : Environment.IsPrivilegedProcess;
        if (elevated) return true;
        await Dialogs.Warn(L.T("Esta ação precisa do PhantomOverlay aberto como administrador."));
        return false;
    }

    private async void BtnOcApply_Click(object? sender, RoutedEventArgs e)
    {
        IntPtr gpu = OcGpu;
        if (gpu == IntPtr.Zero || !await RequireAdmin()) return;
        var parts = new List<string>();
        int code = Nvml.SetPowerLimitMw(gpu, (uint)(OcPower.Value * 1000.0));
        string? why = Nvml.Explain(code);
        parts.Add(why != null ? L.F("Energia: não aplicado ({0}).", why) : L.F("Energia: {0:0} W aplicado.", OcPower.Value));

        int code2 = _ocPendingCap is uint cap ? Nvml.LockGpuClocks(gpu, 210u, cap) : Nvml.ResetGpuClocks(gpu);
        string? why2 = Nvml.Explain(code2);
        if (why2 != null) parts.Add(L.F("Teto de clock: não aplicado ({0}).", why2));
        else
        {
            _ocClockCap = _ocPendingCap;
            parts.Add(_ocClockCap is uint c ? L.F("Teto de clock: {0} MHz aplicado.", c) : L.T("Teto de clock: removido."));
        }
        parts.Add(L.T("Rode o verificador para confirmar a estabilidade."));
        OcGpuResult.Text = string.Join(" ", parts);
        UpdateOcGpuState();
    }

    private async void BtnOcReset_Click(object? sender, RoutedEventArgs e)
    {
        IntPtr gpu = OcGpu;
        if (gpu == IntPtr.Zero || !await RequireAdmin()) return;
        int code = Nvml.PowerDefaultMw(gpu) is uint def ? Nvml.SetPowerLimitMw(gpu, def) : 3;
        int code2 = Nvml.ResetGpuClocks(gpu);
        if (Nvml.PowerDefaultMw(gpu) is uint def2) OcPower.Value = def2 / 1000.0;
        foreach (var rb in OcClockPanel.Children.OfType<RadioButton>())
            rb.IsChecked = rb.Tag as string == "none"; // chip "Sem teto"
        if (code2 == 0) _ocClockCap = null;
        string? why = Nvml.Explain(code) ?? Nvml.Explain(code2);
        OcGpuResult.Text = why != null ? L.F("Restauração parcial: {0}.", why) : L.T("GPU de volta ao padrão de fábrica.");
        UpdateOcGpuState();
    }

    private void UpdateRecentErrors()
    {
        if (!OperatingSystem.IsWindows())
        {
            OcRecentErrors.Text = L.T("Não foi possível ler o registro: disponível só no Windows.");
            return;
        }
        var h = OcCheck.ErrorsSince(DateTime.Now.AddDays(-7.0));
        OcRecentErrors.Text = h.Error != null ? L.F("Não foi possível ler o registro: {0}", h.Error)
            : h.Total == 0 ? L.T("Nenhum erro de hardware nem reinício do driver de vídeo nos últimos 7 dias.")
            : L.F("Últimos 7 dias: {0} erros WHEA · {1} reinícios do driver de vídeo.\nÚltimo: {2}", h.Whea, h.GpuResets, h.LastDetail);
    }

    private static HardwareErrors ErrorsSince(DateTime since)
        => OperatingSystem.IsWindows() ? OcCheck.ErrorsSince(since) : new HardwareErrors(0, 0, null, null);

    private void UpdateOcHistory()
    {
        OcHistory.ItemsSource = Hub.Settings.BenchRecords.Where(r => r.Test == "oc")
            .Select(r => new OcMeterItem($"{r.Date:dd/MM HH:mm}", r.Summary, r.Score)).ToList();
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private void SetCheckButton(bool running)
    {
        BtnOcCheck.Content = running ? L.T("CANCELAR") : L.T("INICIAR VERIFICAÇÃO");
        BtnOcCheck.Classes.Set("primary", !running);
        BtnOcCheck.Classes.Set("outline", running);
    }

    private async void BtnOcCheck_Click(object? sender, RoutedEventArgs e)
    {
        if (_ocRunning) { _ocCts?.Cancel(); return; }
        // Outro teste (stress, benchmark) em andamento: as outras telas ligam Hub.BenchBusy.
        if (Hub.BenchBusy) { OcStatus.Text = L.T("Termine o outro teste antes."); return; }

        string target = CheckedTag(OcTargetPanel) ?? "cpu";
        bool cpu = target is "cpu" or "both";
        bool gpu = (target is "gpu" or "both") && OperatingSystem.IsWindows();
        var duration = TimeSpan.FromMinutes(int.Parse(CheckedTag(OcDurPanel) ?? "15"));
        string text = (OcLabel.Text ?? "").Trim();
        string label = text.Length > 0 ? text : L.T("sem descrição");
        string adapter = Hub.Gpus.Count > 0 ? Hub.Gpus[0].Name : "";

        _ocCts = new CancellationTokenSource();
        var ct = _ocCts.Token;
        _ocRunning = true;
        Hub.TestStatus = "rodando";
        Hub.BenchBusy = true;
        SetCheckButton(true);
        OcVerdictCard.IsVisible = false;
        OcTargetPanel.IsEnabled = OcDurPanel.IsEnabled = false;

        DateTime start = DateTime.Now;
        double? cpuScore = null, gpuScore = null;
        float maxCpu = 0f, maxGpu = 0f;
        double sumCpuW = 0, sumGpuW = 0;
        int nCpuW = 0, nGpuW = 0;
        string? fail = null;
        var stress = _stress = new StressTester();
        var burn = _burn = new GpuBurn();
        try
        {
            if (cpu)
            {
                OcStatus.Text = L.T("Medindo a nota da CPU (render multi-core)…");
                _bench ??= new BenchRenderer();
                var bench = _bench;
                var r = await Task.Run(() => bench.Run(Environment.ProcessorCount, TimeSpan.Zero, ct), ct);
                if (!ct.IsCancellationRequested) cpuScore = r.Score;
            }
            if (gpu && !ct.IsCancellationRequested)
            {
                OcStatus.Text = L.T("Medindo a nota da GPU (cena de jogo, 30 s)…");
                var gb = new GpuGameBench { Duration = TimeSpan.FromSeconds(30.0), AdapterName = adapter };
                Hub.PauseSensors = true;
                try
                {
                    using (ct.Register(gb.Cancel))
                    {
                        var res = await Task.Factory.StartNew((Func<GpuGameResult?>)gb.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        if (res != null) gpuScore = res.Score;
                        else if (!gb.Cancelled) fail = L.F("a cena de GPU falhou ({0})", gb.Error);
                    }
                }
                finally { Hub.PauseSensors = false; }
            }
            if (fail == null && !ct.IsCancellationRequested)
            {
                if (cpu) stress.Start(cpu: true, ram: true);
                if (gpu)
                    burn.Start(new GpuBurnSettings { Width = 1920, Height = 1080, Msaa = 4, Shells = 128, Iterations = 48, AdapterName = adapter });

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < duration && !ct.IsCancellationRequested)
                {
                    await Task.Delay(1000);
                    float? cpuT = Hub.Monitor.CpuTemperature;
                    float? gpuT = Hub.MainGpuTemp();
                    if (cpuT is float ct1) maxCpu = Math.Max(maxCpu, ct1);
                    if (gpuT is float gt1) maxGpu = Math.Max(maxGpu, gt1);
                    if (cpu && Hub.Monitor.CpuPower is float cw) { sumCpuW += cw; nCpuW++; }
                    if (gpu && Hub.MainGpuPower() is float gw) { sumGpuW += gw; nGpuW++; }

                    OcProgress.Value = Math.Clamp(sw.Elapsed / duration, 0, 1);
                    OcStatus.Text = L.F("Stress {0} · {1} de {2} · máx. CPU {3} · máx. GPU {4}",
                                        cpu && gpu ? "CPU + RAM + GPU" : cpu ? "CPU + RAM" : "GPU",
                                        sw.Elapsed.ToString(@"mm\:ss"), duration.ToString(@"mm\:ss"),
                                        maxCpu > 0f ? Units.FormatTemp(maxCpu) : "—", maxGpu > 0f ? Units.FormatTemp(maxGpu) : "—");

                    // Limites de segurança fixos em °C (só o texto é convertido para a unidade escolhida).
                    if (cpu && cpuT >= 95f) { fail = L.F("CPU chegou a {0} (limite de segurança {1})", Units.FormatTemp(cpuT), Units.FormatTemp(95)); break; }
                    if (gpu && gpuT >= 88f) { fail = L.F("GPU chegou a {0} (limite de segurança {1})", Units.FormatTemp(gpuT), Units.FormatTemp(88)); break; }
                    if (cpu && stress.MemoryErrors > 0) { fail = L.F("{0} erros de memória (RAM/EXPO instável)", stress.MemoryErrors); break; }
                    if (gpu && !burn.Running)
                    {
                        fail = burn.Error != null ? L.F("a GPU falhou ({0})", burn.Error) : L.T("a janela do teste de GPU foi fechada");
                        break;
                    }
                    if ((int)sw.Elapsed.TotalSeconds % 5 == 0)
                    {
                        var he = ErrorsSince(start);
                        if (he.Total > 0)
                        {
                            fail = L.F("o Windows registrou {0} erros WHEA e {1} reinícios do driver de vídeo", he.Whea, he.GpuResets);
                            break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            stress.Stop();
            burn.Stop();
            Hub.PauseSensors = false;
        }

        _ocRunning = false;
        Hub.TestStatus = "parado";
        Hub.BenchBusy = false;
        SetCheckButton(false);
        OcTargetPanel.IsEnabled = OcDurPanel.IsEnabled = true;
        OcProgress.Value = 0;
        if (ct.IsCancellationRequested && fail == null)
        {
            OcStatus.Text = L.T("Verificação cancelada.");
            return;
        }

        var errs = ErrorsSince(start);
        if (fail == null && errs.Total > 0)
            fail = L.F("o Windows registrou {0} erros WHEA e {1} reinícios do driver de vídeo", errs.Whea, errs.GpuResets);
        bool stable = fail == null;
        OcStatus.Text = L.F("Concluído em {0}.", (DateTime.Now - start).ToString(@"mm\:ss"));
        OcVerdict.Text = stable ? L.T("ESTÁVEL") : L.T("INSTÁVEL");
        OcVerdictWhy.Text = stable
            ? L.F("Nenhum erro em {0:0} min de stress. Para Curve Optimizer, use o PC normalmente por um dia e confira os erros recentes.", duration.TotalMinutes)
            : L.F("Motivo: {0}. Volte um passo no ajuste e teste de novo.", fail);
        OcVerdictCard.Classes.Set("bad", !stable);

        var list = new List<KeyValuePair<string, string>> { new(L.T("Configuração"), label) };
        if (cpuScore is double cs) list.Add(new(L.T("Nota CPU (render)"), $"{cs:N0} pts"));
        if (gpuScore is double gs) list.Add(new(L.T("Nota GPU (cena)"), $"{gs:N0} pts"));
        if (maxCpu > 0f) list.Add(new(L.T("Temp. máx. CPU"), Units.FormatTemp(maxCpu)));
        if (maxGpu > 0f) list.Add(new(L.T("Temp. máx. GPU"), Units.FormatTemp(maxGpu)));
        if (nCpuW > 0) list.Add(new(L.T("Consumo médio CPU"), $"{sumCpuW / nCpuW:0} W"));
        if (nGpuW > 0) list.Add(new(L.T("Consumo médio GPU"), $"{sumGpuW / nGpuW:0} W"));
        list.Add(new(L.T("Erros WHEA / resets de vídeo"), $"{errs.Whea} / {errs.GpuResets}"));
        OcResult.ItemsSource = list;
        OcVerdictCard.IsVisible = true;

        // Resumo salvo no histórico (no idioma em uso; a 1ª parte, antes do "·", é o veredito).
        string summary = (stable ? L.T("estável") : L.T("INSTÁVEL")) + " · " + label
                         + (cpuScore is double c2 ? $" · CPU {c2:N0}" : "")
                         + (gpuScore is double g2 ? $" · GPU {g2:N0}" : "");
        Hub.Settings.BenchRecords.Insert(0, new BenchRecord(DateTime.Now, "oc", stable ? 1.0 : 0.15, summary));
        Hub.Settings.Save();
        UpdateOcHistory();
        UpdateRecentErrors();
    }

    private void BuildOcGuide()
    {
        var (maker, model) = OperatingSystem.IsWindows() ? OcCheck.Motherboard() : ("", "");
        bool giga = maker.Contains("Gigabyte", StringComparison.OrdinalIgnoreCase);
        bool asus = maker.Contains("ASUS", StringComparison.OrdinalIgnoreCase);
        bool msi = maker.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase) || maker.Contains("MSI", StringComparison.OrdinalIgnoreCase);
        string cpuShort = GameCatalog.ShortCpuName(Hub.CpuName);
        bool ryzen = Hub.CpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase);
        string board = ((giga ? "Gigabyte" : (maker.Split(' ').FirstOrDefault() ?? "")) + " " + model).Trim();
        OcGuideTitle.Text = L.F("GUIA: OVERCLOCK NA BIOS · {0} · {1}", board.ToUpperInvariant(), cpuShort.ToUpperInvariant());
        OcGuideIntro.Text = L.T("Faça uma mudança por vez e rode o verificador depois de cada uma. Os menus podem mudar um pouco com a versão da BIOS. Valores são pontos de partida seguros, não garantia: cada chip é diferente.");
        string pbo = giga ? "Tweaker → Advanced CPU Settings → Precision Boost Overdrive  (ou Settings → AMD Overclocking)"
                   : asus ? "Advanced → AMD Overclocking → Precision Boost Overdrive  (ou AI Tweaker → PBO)"
                   : msi ? "OC → Advanced CPU Configuration → AMD Overclocking → Precision Boost Overdrive"
                   : "Advanced → AMD Overclocking → Precision Boost Overdrive";
        // Caminhos de menu da BIOS ficam em inglês (é como aparecem na placa); só o "ou" é traduzido.
        pbo = pbo.Replace("(ou ", $"({L.T("ou")} ");
        string expo = giga ? "Tweaker → Extreme Memory Profile (X.M.P.) → EXPO1"
                    : asus ? "AI Tweaker → Ai Overclock Tuner → EXPO I"
                    : msi ? "OC → A-XMP/EXPO → Profile 1"
                    : L.T("procure EXPO / XMP no menu de memória");
        var list = new List<GuideStep>
        {
            new("0", L.T("Antes de começar"), giga ? "Save & Exit → Save Profiles" : "Save & Exit → Save Profile",
                L.T("Salve o perfil atual da BIOS. Se o PC não ligar depois de um ajuste, espere 3 tentativas (muitas placas voltam sozinhas) ou limpe a CMOS (jumper CLR_CMOS na placa ou tirando a bateria por 1 minuto).")),
            new("1", L.T("Ative o perfil da memória (EXPO)"), expo,
                L.T("É o maior ganho em jogos para a maioria dos PCs: a RAM sai do padrão lento e vai para a velocidade da etiqueta. Teste: verificador \"CPU + RAM\" por 15 min (o teste de RAM acusa erro se o perfil não for estável).")),
        };
        if (ryzen)
        {
            list.Add(new("2", "Precision Boost Overdrive (PBO)", pbo,
                L.T("Precision Boost Overdrive → Advanced. PBO Limits → Motherboard. Isso libera os limites de energia para o boost durar mais. Teste com o verificador.")));
            list.Add(new("3", L.T("Curve Optimizer (undervolt da CPU)"), pbo + " → Curve Optimizer",
                L.F("All Cores → Negative → 10. Teste. Se passar, tente 15, 20, 25… até falhar; volte 5 a partir de onde falhou. No {0} costuma ficar entre -15 e -30. Instabilidade de Curve Optimizer aparece muito em uso leve: use o PC normalmente por um dia e veja \"Erros de hardware recentes\" aqui — erro WHEA = volte um passo.", cpuShort)));
            list.Add(new("4", L.T("Max CPU Boost Clock Override (opcional)"), pbo,
                L.T("Depois do Curve Optimizer estável: +100 MHz, teste; depois +200 MHz. Ganho pequeno; pode exigir reduzir o Curve Optimizer.")));
            list.Add(new("5", L.T("Alternativa fria: Eco Mode"), pbo + " → Eco Mode",
                L.T("Em vez de mais desempenho: limita a CPU a 65 W (ou 105 W). Perde ~5–10% em tarefas pesadas multi-core, quase nada em jogos, e roda bem mais frio e silencioso.")));
        }
        else
        {
            list.Add(new("2", L.T("Processador Intel"), "Tweaker / Ai Tweaker / OC → CPU",
                L.T("Para Intel, prefira undervolt (offset negativo de tensão) e limites de energia (PL1/PL2) em vez de aumentar multiplicadores. Teste cada passo com o verificador.")));
        }
        OcGuide.ItemsSource = list;
    }
}
