namespace PhantomOverlay.Services;

/// <summary>
/// A Steam e o Heroic guardam as configurações dos jogos na memória e regravam o arquivo: antes de mexer nele, o lançador
/// precisa estar fechado. Usado pela tela Jogos (opções da Steam) e pelo "ATIVAR FPS NESTE JOGO" da tela Overlay.
/// </summary>
public static class LauncherClose
{
    /// <summary>Pede confirmação e fecha a Steam. False = não fechou (ou o usuário desistiu). status recebe o andamento.</summary>
    public static async Task<bool> EnsureSteamClosedAsync(Action<string> status)
    {
        if (!SteamInfo.IsRunning) return true;
        bool ok = await Dialogs.Confirm(
            L.T("A Steam precisa ser fechada para gravar as opções de inicialização (senão ela as sobrescreve ao sair).\n\nFechar a Steam agora? Jogos abertos serão encerrados. Feito um backup do arquivo antes de alterar."),
            L.T("JOGOS · Steam"));
        if (!ok) return false;
        status(L.T("Fechando a Steam…"));
        if (await SteamInfo.ShutdownAsync()) return true;
        status(L.T("A Steam não fechou. Feche-a manualmente e tente de novo."));
        return false;
    }

    /// <summary>
    /// Pede ao usuário para fechar o jogo e o Heroic (o app não o encerra à força: um jogo aberto por ele cairia junto) e
    /// espera até 10 s. False = continua aberto (ou o usuário desistiu).
    /// </summary>
    public static async Task<bool> EnsureHeroicClosedAsync(MangoHudPaths p, Action<string> status)
    {
        if (!MangoHudLaunchers.HeroicRunning(p)) return true;
        bool ok = await Dialogs.Confirm(
            L.T("O Heroic está aberto. Ele guarda as configurações dos jogos na memória e pode desfazer a mudança ao gravar as dele.\n\nFeche o jogo e o Heroic (no Heroic: menu > Sair) e clique em CONTINUAR. Feito um backup do arquivo antes de alterar."),
            L.T("FPS · Heroic"), L.T("CONTINUAR"), L.T("Cancelar"));
        if (!ok) return false;
        status(L.T("Esperando o Heroic fechar…"));
        for (int i = 0; i < 20 && MangoHudLaunchers.HeroicRunning(p); i++) await Task.Delay(500);
        if (!MangoHudLaunchers.HeroicRunning(p)) return true;
        status(L.T("O Heroic continua aberto. Feche-o (menu > Sair) e tente de novo."));
        return false;
    }
}
