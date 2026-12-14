using Avalonia.Interactivity;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Instalar apps (só Windows): essenciais pós-formatação pelo winget.</summary>
public partial class AppsPage : PageBase
{
    private List<InstallableApp>? _installApps;
    private bool _appsBusy, _appsStop;

    public AppsPage()
    {
        InitializeComponent();
    }

    public override void OnShown() => InitApps();

    public override void OnAppClosing() => _appsStop = true;

    private void SetProgress(double frac) => AppsProgress.RenderTransform = new ScaleTransform(Math.Clamp(frac, 0, 1), 1);

    private void InitApps()
    {
        if (_appsBusy) return;
        if (_installApps == null)
        {
            _installApps = AppInstaller.Catalog();
            AppsList.ItemsSource = _installApps;
            AppInstaller.RefreshInstalled(_installApps);
            foreach (var a in _installApps) a.Selected = a.PreSelect && !a.Installed;
        }
        else AppInstaller.RefreshInstalled(_installApps);

        bool winget = AppInstaller.WingetAvailable;
        BtnAppsStore.IsVisible = !winget;
        BtnAppsInstall.IsEnabled = winget;
        int installed = _installApps.Count(a => a.Installed);
        AppsStatus.Text = winget
            ? L.F("{0} de {1} já instalados. Marque o que quer e clique em INSTALAR SELECIONADOS.", installed, _installApps.Count)
            : L.T("O winget não foi encontrado. Em PC recém-formatado ele aparece depois que a Microsoft Store atualiza o \"Instalador de Aplicativo\": use o botão abaixo, espere atualizar e abra esta página de novo.");
    }

    private void BtnAppsAll_Click(object? sender, RoutedEventArgs e)
    {
        if (_installApps == null || _appsBusy) return;
        foreach (var a in _installApps) a.Selected = !a.Installed;
    }

    private void BtnAppsNone_Click(object? sender, RoutedEventArgs e)
    {
        if (_installApps == null || _appsBusy) return;
        foreach (var a in _installApps) a.Selected = false;
    }

    private void BtnAppsStore_Click(object? sender, RoutedEventArgs e)
    {
        // Página do "Instalador de Aplicativo" (App Installer), que traz o winget.
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-windows-store://pdp/?productid=9NBLGGH4NNS1")
                { UseShellExecute = true });
        }
        catch (Exception ex) { AppsStatus.Text = L.F("Não foi possível abrir a Microsoft Store: {0}", ex.Message); }
    }

    private async void BtnAppsInstall_Click(object? sender, RoutedEventArgs e)
    {
        if (_installApps == null) return;
        if (_appsBusy) { _appsStop = true; BtnAppsInstall.IsEnabled = false; AppsStatus.Text = L.T("Parando depois do app atual…"); return; }

        var sel = _installApps.Where(a => a.Selected && !a.Installed).ToList();
        if (sel.Count == 0) { AppsStatus.Text = L.T("Nenhum app selecionado."); return; }
        if (sel.Any(a => a.WingetId == "RARLab.WinRAR") && sel.Any(a => a.WingetId == "7zip.7zip"))
        {
            if (!await Dialogs.Confirm(L.T("WinRAR e 7-Zip fazem a mesma coisa. Instalar os dois mesmo assim?"), L.T("Instalar apps"))) return;
        }

        _appsBusy = true; _appsStop = false;
        BtnAppsInstall.Content = L.T("PARAR");
        foreach (var a in sel) a.Status = L.T("Na fila.");
        int ok = 0, done = 0;
        var failed = new List<string>();
        SetProgress(0);

        foreach (var app in sel)
        {
            if (_appsStop) { app.Status = L.T("Não instalado (parado)."); continue; }
            AppsStatus.Text = L.F("Instalando {0} ({1} de {2})… baixando do site oficial, pode levar alguns minutos.", app.Name, done + 1, sel.Count);
            app.Status = L.T("Instalando…");
            try
            {
                var (success, msg) = await AppInstaller.InstallAsync(app, CancellationToken.None);
                app.Status = msg;
                if (success) { ok++; app.Selected = false; }
                else failed.Add(app.Name);
            }
            catch (Exception ex) { app.Status = L.F("Falhou: {0}", ex.Message); failed.Add(app.Name); }
            done++;
            SetProgress((double)done / sel.Count);
        }

        AppInstaller.RefreshInstalled(_installApps);
        _appsBusy = false;
        BtnAppsInstall.Content = L.T("INSTALAR SELECIONADOS");
        BtnAppsInstall.IsEnabled = true;
        AppsStatus.Text = L.F("{0} de {1} instalados.", ok, sel.Count) +
                          (failed.Count > 0 ? " " + L.F("Falharam: {0} (veja o motivo na lista).", string.Join(", ", failed)) : "") +
                          (_appsStop ? " " + L.T("Instalação interrompida.") : "");
    }
}
