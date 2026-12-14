using Avalonia.Threading;

namespace PhantomOverlay.Services;

/// <summary>
/// Verificação de atualização em segundo plano: ao abrir o app (se ligado, no máximo a cada 6 h) e a cada 12 h enquanto aberto.
/// Havendo versão nova: avisa (bandeja + eventos) ou, com "instalar sozinho", baixa e instala.
/// </summary>
public static class UpdateService
{
    public static ReleaseInfo? Available { get; private set; }
    public static event Action? AvailableChanged;

    private static DispatcherTimer? _timer;
    private static bool _installing;

    public static void Start()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        _timer.Tick += async (_, _) => await AutoCheckAsync(force: true);
        _timer.Start();
        // Espera o app assentar (sensores, telas) antes de ir à rede.
        DispatcherTimer.RunOnce(async () => await AutoCheckAsync(force: false), TimeSpan.FromSeconds(8));
    }

    private static async Task AutoCheckAsync(bool force)
    {
        var s = Hub.Settings;
        if (!s.AutoCheckUpdates) return;
        if (!force && s.LastUpdateCheck is DateTime last && DateTime.Now - last < TimeSpan.FromHours(6)) return;
        ReleaseInfo? r;
        try { r = await CheckNowAsync(); }
        catch { return; } // sem internet: tenta de novo mais tarde, sem incomodar
        if (r == null || r.Version == s.SkippedVersion) return;

        if (s.AutoInstallUpdates && Updater.CanSelfUpdate(r))
        {
            try { await InstallAsync(r); } catch (Exception ex) { Hub.AddEvent("AlertCircleOutline", L.T("Atualização falhou"), ex.Message); }
            return;
        }
        Hub.Toast(L.F("PhantomOverlay {0} disponível", r.Version), L.T("Abra Configurações para ver as novidades e atualizar."), "Update");
    }

    /// <summary>Consulta agora. Retorna a release se for mais nova (e guarda em Available).</summary>
    public static async Task<ReleaseInfo?> CheckNowAsync()
    {
        var r = await Updater.CheckAsync();
        Hub.Settings.LastUpdateCheck = DateTime.Now;
        Hub.Settings.Save();
        Available = r;
        AvailableChanged?.Invoke();
        return r;
    }

    /// <summary>Baixa, confere e roda o instalador; o instalador fecha este app. progress 0..1.</summary>
    public static async Task InstallAsync(ReleaseInfo r, Action<double>? progress = null)
    {
        if (_installing) return;
        _installing = true;
        try
        {
            string path = await Updater.DownloadAsync(r, (done, total) => progress?.Invoke(total > 0 ? (double)done / total : 0));
            Hub.AddEvent("Update", L.F("Atualizando para {0}", r.Version), L.T("O app vai reiniciar sozinho."));
            Updater.RunInstaller(path);
            // O instalador espera este processo sair (--pid); sai já para liberar os arquivos.
            await Task.Delay(500);
            (Avalonia.Application.Current as App)?.Exit();
        }
        finally { _installing = false; }
    }
}
