using Avalonia.Interactivity;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Instalar apps: essenciais pós-formatação pelo winget (Windows) ou pelo Flatpak/Flathub (Linux).</summary>
public partial class AppsPage : PageBase
{
    private List<InstallableApp>? _installApps;
    private bool _appsBusy, _appsStop, _appsLoading;

    public AppsPage()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux())
        {
            AppsSub.Text = L.T("Os essenciais depois de instalar o Linux · pelo Flathub, sem senha de administrador");
            AppsNote.Text = L.T("Usa o Flatpak com o Flathub, a loja de apps que funciona em qualquer distribuição. A instalação é só para o seu usuário (não pede senha) e um app de cada vez; o primeiro pode demorar porque baixa também a base comum dos apps. Só aparecem os apps que existem no Flathub. O que já está instalado (pelo Flatpak ou pelo pacote da distribuição) aparece marcado como INSTALADO.");
        }
    }

    public override void OnShown()
    {
        if (OperatingSystem.IsLinux()) _ = InitAppsLinux();
        else InitApps();
    }

    /// <summary>Linux: "flatpak list" leva alguns segundos, então roda fora da tela.</summary>
    private async Task InitAppsLinux()
    {
        if (_appsBusy || _appsLoading) return;
        _appsLoading = true;
        try
        {
            bool first = _installApps == null;
            _installApps ??= AppInstaller.Catalog();
            AppsList.ItemsSource = _installApps;
            bool flatpak = AppInstaller.FlatpakAvailable;
            BtnAppsInstall.IsEnabled = false;
            AppsStatus.Text = L.T("Conferindo o que já está instalado…");
            var apps = _installApps;
            AppInstaller.ApplyInstalled(apps, await Task.Run(() => AppInstaller.ProbeInstalled(apps)));
            if (first) foreach (var a in apps) a.Selected = a.PreSelect && !a.Installed;
            BtnAppsStore.IsVisible = false;
            BtnAppsInstall.IsEnabled = flatpak;
            int installed = apps.Count(a => a.Installed);
            AppsStatus.Text = flatpak
                ? L.F("{0} de {1} já instalados. Marque o que quer e clique em INSTALAR SELECIONADOS.", installed, apps.Count)
                : L.T("O Flatpak não está instalado. Instale pelo terminal (Ubuntu, Zorin, Mint: sudo apt install flatpak) ou pela loja de apps da sua distribuição, entre de novo na sessão e abra esta tela outra vez.");
        }
        finally { _appsLoading = false; }
    }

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
        if (OperatingSystem.IsWindows() && sel.Any(a => a.WingetId == "RARLab.WinRAR") && sel.Any(a => a.WingetId == "7zip.7zip"))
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
            AppsStatus.Text = OperatingSystem.IsLinux()
                ? L.F("Instalando {0} ({1} de {2})… baixando do Flathub, pode levar alguns minutos.", app.Name, done + 1, sel.Count)
                : L.F("Instalando {0} ({1} de {2})… baixando do site oficial, pode levar alguns minutos.", app.Name, done + 1, sel.Count);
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

        var all = _installApps;
        AppInstaller.ApplyInstalled(all, await Task.Run(() => AppInstaller.ProbeInstalled(all)));
        _appsBusy = false;
        BtnAppsInstall.Content = L.T("INSTALAR SELECIONADOS");
        BtnAppsInstall.IsEnabled = true;
        AppsStatus.Text = L.F("{0} de {1} instalados.", ok, sel.Count) +
                          (failed.Count > 0 ? " " + L.F("Falharam: {0} (veja o motivo na lista).", string.Join(", ", failed)) : "") +
                          (_appsStop ? " " + L.T("Instalação interrompida.") : "");
    }
}
