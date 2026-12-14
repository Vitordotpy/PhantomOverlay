using Avalonia.Controls;
using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>MAKER · Drivers seriais (só Windows): CH340, CP210x, FTDI, Prolific, Arduino e Arduino IDE.</summary>
public partial class MakerDrvPage : PageBase
{
    private bool _makerInit, _makerBusy;
    private List<SerialDeviceRow> _makerDevices = new();

    public MakerDrvPage()
    {
        InitializeComponent();
        // Placa plugada/removida: atualiza o diagnóstico se a tela está aberta.
        DeviceWatcher.UsbChanged += () => { if (IsVisible && _makerInit) RefreshMakerDevices(); };
    }

    public override void OnShown()
    {
        if (_makerInit) { RefreshMakerDevices(); return; }
        _makerInit = true;
        BtnMakerScan_Click(this, new RoutedEventArgs());
    }

    private void MakerBusy(bool busy, string? status = null)
    {
        _makerBusy = busy;
        BtnMakerScan.IsEnabled = BtnMakerBundleAll.IsEnabled = BtnMakerIde.IsEnabled = !busy;
        if (status != null) MakerStatus.Text = status;
    }

    private static async Task<bool> RequireAdmin()
    {
        if (SensorMonitor.IsElevated) return true;
        await Dialogs.Warn(L.T("Esta ação precisa do PhantomOverlay aberto como administrador."));
        return false;
    }

    private async void BtnMakerScan_Click(object? sender, RoutedEventArgs e)
    {
        if (_makerBusy) return;
        MakerBusy(true, L.T("Verificando placas, conversores e drivers…"));
        RefreshMakerDevices();
        await RefreshMakerPackagesAsync();
        RefreshMakerIde();
        MakerBusy(false);
        int bad = _makerDevices.Count(d => !d.Ok);
        MakerStatus.Text = _makerDevices.Count == 0 ? L.T("Nenhuma placa conectada agora. Os drivers instalados aparecem abaixo.")
                         : bad == 0 ? L.F("{0} conectados, todos funcionando.", _makerDevices.Count)
                         : L.F("{0} de {1} com problema: veja a orientação em cada um.", bad, _makerDevices.Count);
    }

    private void RefreshMakerDevices()
    {
        try { _makerDevices = MakerDrivers.ConnectedDevices(); }
        catch (Exception ex) { MakerStatus.Text = L.F("Não foi possível listar os dispositivos: {0}", ex.Message); _makerDevices = new(); }
        MakerDevices.ItemsSource = _makerDevices;
        MakerNoDevices.IsVisible = _makerDevices.Count == 0;
    }

    private async Task RefreshMakerPackagesAsync()
    {
        List<SerialDriverPackage> pkgs;
        try { pkgs = await MakerDrivers.DriverPackagesAsync(_makerDevices); }
        catch (Exception ex) { MakerStatus.Text = L.F("Não foi possível ler os drivers: {0}", ex.Message); pkgs = new(); }
        MakerPackages.ItemsSource = pkgs;
        MakerNoPackages.IsVisible = pkgs.Count == 0;
        MakerBundled.ItemsSource = MakerDrivers.Bundled(pkgs);
        BtnMakerRestore.IsEnabled = MakerDrivers.HasBackups;
    }

    private void RefreshMakerIde()
    {
        string? v = MakerDrivers.IdeVersion();
        MakerIde.Text = v == null ? L.T("Arduino IDE não instalada.")
                      : MakerDrivers.IdeRunning ? L.F("Arduino IDE {0} instalada · aberta agora.", v)
                      : L.F("Arduino IDE {0} instalada.", v);
        BtnMakerIde.Content = v != null ? L.T("ATUALIZAR A IDE") : L.T("INSTALAR A IDE");
        var holders = MakerDrivers.RunningPortHolders();
        MakerHolders.Text = holders.Count == 0 ? L.T("Nenhum programa conhecido prendendo portas COM agora.")
                          : L.F("Podem estar prendendo a porta: {0}.", string.Join(", ", holders.Select(p => p.ProcessName).Distinct()));
    }

    private async void MakerReinstall_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: SerialDeviceRow row } || _makerBusy) return;
        if (!await RequireAdmin()) return;
        MakerBusy(true, L.F("Reinstalando {0}…", row.Name));
        try { MakerStatus.Text = await MakerDrivers.ReinstallAsync(row.Device); }
        catch (Exception ex) { MakerStatus.Text = L.F("Falhou: {0}", ex.Message); }
        await Task.Delay(1500); // dá tempo do Windows terminar a instalação antes de reler
        RefreshMakerDevices();
        MakerBusy(false);
    }

    private void MakerOfficial_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: SerialChip chip }) return;
        Dialogs.OpenUrl(chip.OfficialUrl);
    }

    private async void MakerInstallBundled_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: BundledDriver b } || _makerBusy) return;
        if (!await RequireAdmin()) return;
        await InstallBundledAsync(new[] { b.Chip });
    }

    private async void BtnMakerBundleAll_Click(object? sender, RoutedEventArgs e)
    {
        if (_makerBusy || !await RequireAdmin()) return;
        var chips = MakerDrivers.Chips.Where(c => c.Bundle != null).ToList();
        await InstallBundledAsync(chips);
    }

    private async Task InstallBundledAsync(IReadOnlyList<SerialChip> chips)
    {
        var results = new List<string>();
        foreach (var c in chips)
        {
            MakerBusy(true, L.F("Instalando o driver do {0}…", c.Name));
            try
            {
                string r = await MakerDrivers.InstallBundledAsync(c);
                if (r != L.F("O driver do {0} não está incluído nesta versão.", c.Name)) results.Add(r);
            }
            catch (Exception ex) { results.Add(L.F("{0}: falhou ({1})", c.Name, ex.Message)); }
        }
        await Task.Delay(1000);
        RefreshMakerDevices();
        await RefreshMakerPackagesAsync();
        MakerBusy(false, string.Join(" ", results));
    }

    private async void MakerRemovePackage_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: SerialDriverPackage p } || _makerBusy) return;
        if (!await RequireAdmin()) return;
        if (!await Dialogs.Confirm(L.F("Remover o driver {0} ({1}) do Windows?", p.Title, p.PublishedName) + "\n\n" +
                                   (p.InUse ? L.T("Ele está EM USO por uma placa conectada: o Windows troca para outra versão guardada, ou a placa fica sem driver se esta for a única.") + "\n\n" : "") +
                                   L.T("Um backup é feito antes; dá para desfazer em \"Restaurar removidos\"."), L.T("MAKER"))) return;
        MakerBusy(true, L.F("Removendo {0}…", p.Title));
        try { MakerStatus.Text = await MakerDrivers.RemovePackageAsync(p); }
        catch (Exception ex) { MakerStatus.Text = L.F("Falhou: {0}", ex.Message); }
        await Task.Delay(1000);
        RefreshMakerDevices();
        await RefreshMakerPackagesAsync();
        MakerBusy(false);
    }

    private async void BtnMakerRestore_Click(object? sender, RoutedEventArgs e)
    {
        if (_makerBusy || !await RequireAdmin()) return;
        if (!await Dialogs.Confirm(L.T("Devolver ao Windows todos os drivers seriais removidos pelo MAKER?"), L.T("MAKER"))) return;
        MakerBusy(true, L.T("Restaurando drivers…"));
        try { MakerStatus.Text = await MakerDrivers.RestoreBackupsAsync(); }
        catch (Exception ex) { MakerStatus.Text = L.F("Falhou: {0}", ex.Message); }
        RefreshMakerDevices();
        await RefreshMakerPackagesAsync();
        MakerBusy(false);
    }

    private async void BtnMakerIde_Click(object? sender, RoutedEventArgs e)
    {
        if (_makerBusy) return;
        if (!AppInstaller.WingetAvailable)
        {
            MakerIdeResult.Text = L.T("O winget não foi encontrado: abra FERRAMENTAS › Instalar apps para ver como resolver, ou baixe a IDE no site.");
            return;
        }
        if (MakerDrivers.IdeRunning)
        {
            MakerIdeResult.Text = L.T("Feche a Arduino IDE antes (salve o sketch) e clique de novo.");
            return;
        }
        bool installed = MakerDrivers.IdeVersion() != null;
        var app = new InstallableApp { Name = "Arduino IDE", WingetId = "ArduinoSA.IDE.stable" };
        MakerBusy(true);
        MakerIdeResult.Text = installed ? L.T("Atualizando a Arduino IDE… (pode levar alguns minutos)") : L.T("Instalando a Arduino IDE… (pode levar alguns minutos)");
        try
        {
            var (ok, msg) = await AppInstaller.InstallAsync(app, CancellationToken.None, upgrade: installed);
            // "upgrade" sem versão nova responde com o código de "nada para atualizar"
            MakerIdeResult.Text = installed && ok && msg != L.T("Instalado.") ? L.T("A IDE já está na versão mais recente.") : msg;
        }
        catch (Exception ex) { MakerIdeResult.Text = L.F("Falhou: {0}", ex.Message); }
        RefreshMakerIde();
        MakerBusy(false);
    }

    private async void BtnMakerHolders_Click(object? sender, RoutedEventArgs e)
    {
        var procs = MakerDrivers.RunningPortHolders();
        if (procs.Count == 0) { MakerIdeResult.Text = L.T("Nenhum programa conhecido prendendo portas COM."); RefreshMakerIde(); return; }
        var names = procs.Select(p => p.ProcessName).Distinct().ToList();
        if (!await Dialogs.Confirm(L.T("Fechar estes programas? Trabalho não salvo neles pode ser perdido.") + "\n\n" + string.Join("\n", names.Select(n => "  • " + n)),
                                   L.T("MAKER"))) return;
        int closed = 0;
        foreach (var p in procs)
            try { p.Kill(entireProcessTree: true); closed++; } catch { }
        MakerIdeResult.Text = L.F("{0} programas fechados. Tente o upload de novo.", closed);
        RefreshMakerIde();
    }

    private void BtnMakerCache_Click(object? sender, RoutedEventArgs e)
    {
        if (MakerDrivers.IdeRunning) { MakerIdeResult.Text = L.T("Feche a Arduino IDE antes de limpar o cache."); return; }
        try { MakerIdeResult.Text = MakerDrivers.ClearIdeCache(); }
        catch (Exception ex) { MakerIdeResult.Text = L.F("Falhou: {0}", ex.Message); }
    }
}
