using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Drivers (só Windows): inventário, NVIDIA (verifica e instala), AMD/placa-mãe (página oficial), Windows Update e backup.</summary>
public partial class DriverPage : PageBase
{
    private bool _drvInit, _drvBusy;
    private List<GpuDriverStatus> _drvGpus = new();
    private BoardInfo _drvBoardInfo = new();
    private List<WuDriver> _drvWu = new();
    private CancellationTokenSource? _drvCts;

    public DriverPage()
    {
        InitializeComponent();
    }

    public override void OnShown() => InitDriver();

    public override void OnAppClosing() => _drvCts?.Cancel();

    private void InitDriver()
    {
        if (_drvInit) return;
        _drvInit = true;
        BtnDrvScan_Click(this, new RoutedEventArgs());
    }

    private void DrvSet(string text, double? frac = null)
    {
        DrvStatus.Text = text;
        if (frac.HasValue) DrvProgress.RenderTransform = new ScaleTransform(Math.Clamp(frac.Value, 0, 1), 1);
    }

    private void DrvBusy(bool busy)
    {
        _drvBusy = busy;
        BtnDrvScan.IsEnabled = !busy;
        BtnDrvBackup.IsEnabled = !busy;
        BtnDrvWuSearch.IsEnabled = !busy;
        BtnDrvInstall.IsEnabled = !busy && _drvGpus.Any(g => g.CanAutoInstall);
        BtnDrvWuInstall.IsEnabled = !busy && _drvWu.Count > 0;
    }

    private async void BtnDrvScan_Click(object? sender, RoutedEventArgs e)
    {
        if (_drvBusy) return;
        DrvBusy(true);
        _drvCts = new CancellationTokenSource();
        try
        {
            DrvSet(L.T("Lendo drivers instalados…"), 0.1);
            var inv = await Task.Run(DriverManager.Inventory);
            DrvList.ItemsSource = inv;

            DrvSet(L.T("Lendo placa de vídeo e placa-mãe…"), 0.3);
            _drvGpus = await Task.Run(DriverManager.ReadGpus);
            _drvBoardInfo = await Task.Run(DriverManager.ReadBoard);
            ShowBoard();

            bool studio = DrvStudio.IsChecked == true;
            int i = 0;
            foreach (var g in _drvGpus)
            {
                DrvSet(L.F("Consultando {0} para {1}…", g.Vendor.ToUpperInvariant(), g.GpuName), 0.4 + 0.5 * i / Math.Max(1, _drvGpus.Count));
                if (g.Vendor == "NVIDIA") await DriverManager.CheckNvidiaAsync(g, studio, _drvCts.Token);
                else if (g.Vendor == "AMD") await DriverManager.CheckAmdAsync(g, _drvCts.Token);
                else if (g.Vendor == "Intel") g.Message = L.F("{0}: use a página oficial para ver a versão mais recente (instalado: {1}).", g.Vendor, g.Installed);
                else g.Message = L.T("Fabricante não reconhecido.");
                i++;
            }
            DrvGpus.ItemsSource = null;
            DrvGpus.ItemsSource = _drvGpus;
            DrvSet(L.F("Pronto às {0:HH:mm:ss}.", DateTime.Now), 1);
        }
        catch (Exception ex) { DrvSet(L.F("Falhou: {0}", ex.Message), 0); }
        finally { DrvBusy(false); }
    }

    private void ShowBoard()
    {
        var b = _drvBoardInfo;
        DrvBoard.Text = $"{b.Maker} {b.Model}\nBIOS: {(b.Bios.Length > 0 ? b.Bios : "—")}\n" +
                        (b.Brand.Length > 0 ? L.F("Fabricante reconhecido: {0}", b.Brand) : L.T("Fabricante não reconhecido"));
        BtnDrvBoardPage.IsEnabled = b.SupportUrl.Length > 0;
    }

    private void BtnDrvGpuPage_Click(object? sender, RoutedEventArgs e)
    {
        var g = _drvGpus.FirstOrDefault(x => x.OfficialPage.Length > 0 && x.Vendor != "Intel") ?? _drvGpus.FirstOrDefault(x => x.OfficialPage.Length > 0);
        Dialogs.OpenUrl(g?.OfficialPage ?? "https://www.nvidia.com/Download/index.aspx");
    }

    private void BtnDrvBoardPage_Click(object? sender, RoutedEventArgs e) => Dialogs.OpenUrl(_drvBoardInfo.SupportUrl);

    private async void BtnDrvInstall_Click(object? sender, RoutedEventArgs e)
    {
        var g = _drvGpus.FirstOrDefault(x => x.CanAutoInstall);
        if (g == null || _drvBusy) return;
        string msg = g.Vendor == "AMD"
            ? L.F("Baixar e abrir o instalador AMD Software {0}?\nO arquivo vem do servidor oficial da AMD.", g.Latest)
            : g.UpdateAvailable
            ? L.F("Instalar o driver NVIDIA {0} ({1})?\nO instalador oficial será baixado e aberto.", g.Latest, g.SizeText)
            : L.F("Você já está com a versão {0}. Baixar e abrir o instalador {1} mesmo assim (reinstalação)?", g.Installed, g.Latest);
        if (!await Dialogs.Confirm(msg, L.T("DRIVERS"))) return;

        DrvBusy(true);
        _drvCts = new CancellationTokenSource();
        try
        {
            string r = await DriverManager.DownloadAndLaunchAsync(g, (t, f) => Dispatcher.UIThread.Post(() => DrvSet(t, f)), _drvCts.Token);
            DrvSet(r, 1);
        }
        catch (Exception ex) { DrvSet(L.F("Falhou: {0}", ex.Message), 0); }
        finally { DrvBusy(false); }
    }

    private async void BtnDrvWuSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (_drvBusy) return;
        DrvBusy(true);
        DrvSet(L.T("Procurando drivers no Windows Update (pode levar 1 minuto)…"), 0.3);
        try
        {
            _drvWu = await DriverManager.SearchWindowsUpdateAsync();
            DrvWuList.Text = _drvWu.Count == 0
                ? L.T("Nenhum driver novo no Windows Update.")
                : string.Join("\n", _drvWu.Select(w => "• " + w.Title + (w.SizeBytes > 0 ? $" ({w.SizeBytes / 1048576.0:F0} MB)" : "")));
            DrvSet(L.F("{0} driver(s) encontrados.", _drvWu.Count), 1);
        }
        catch (Exception ex) { DrvWuList.Text = L.F("Falhou: {0}", ex.Message); DrvSet(L.F("Falhou: {0}", ex.Message), 0); }
        finally { DrvBusy(false); }
    }

    private async void BtnDrvWuInstall_Click(object? sender, RoutedEventArgs e)
    {
        if (_drvBusy || _drvWu.Count == 0) return;
        if (!await Dialogs.Confirm(L.F("Instalar {0} driver(s) do Windows Update? Pode ser preciso reiniciar.", _drvWu.Count), L.T("DRIVERS"))) return;
        DrvBusy(true);
        try
        {
            string r = await DriverManager.InstallWindowsUpdateAsync(_drvWu, t => Dispatcher.UIThread.Post(() => DrvSet(t, 0.5)));
            DrvSet(r, 1);
            _drvWu = new();
            DrvWuList.Text = r;
        }
        catch (Exception ex) { DrvSet(L.F("Falhou: {0}", ex.Message), 0); }
        finally { DrvBusy(false); }
    }

    private async void BtnDrvBackup_Click(object? sender, RoutedEventArgs e)
    {
        if (_drvBusy) return;
        DrvBusy(true);
        _drvCts = new CancellationTokenSource();
        try
        {
            string r = await DriverManager.BackupAsync(t => Dispatcher.UIThread.Post(() => DrvSet(t, 0.5)), _drvCts.Token);
            DrvSet(r, 1);
        }
        catch (Exception ex) { DrvSet(L.F("Falhou: {0}", ex.Message), 0); }
        finally { DrvBusy(false); }
    }
}
