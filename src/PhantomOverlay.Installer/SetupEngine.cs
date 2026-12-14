using System.Diagnostics;
using System.Text.Json;

namespace PhantomOverlay.Installer;

public sealed record InstallRequest(string TargetDir, bool DesktopShortcut, int? WaitPid, ExistingInstall? Previous);

/// <summary>
/// Instalação, atualização e desinstalação (sem interface). Estratégia de troca: extrai numa pasta irmã temporária,
/// confere, e só então renomeia a pasta antiga para o lado e a nova para o lugar; se algo falhar, a antiga volta.
/// Assim uma atualização que dá errado não deixa o app quebrado. Configurações do usuário (%AppData% / ~/.config) nunca são tocadas.
/// </summary>
public static class SetupEngine
{
    public static readonly TimeSpan PidTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Instala; devolve o caminho do executável instalado. report(0..100, texto).</summary>
    public static string Install(InstallRequest req, Action<double, string> report, Action<string> log)
    {
        if (!Payload.Exists) throw new InstallException(Payload.MissingMessage);
        if (Platform.IsWindows && !Platform.IsAdmin)
            throw new InstallException(L.T("É preciso permissão de administrador para instalar. Abra o instalador de novo e aceite o pedido do Windows."));

        string target = Platform.Normalize(req.TargetDir);
        string leaf = Path.GetFileName(target);
        string parent = Path.GetDirectoryName(target) ?? throw new InstallException(L.T("Escolha uma pasta válida (não a raiz do disco)."));
        if (Platform.IsDangerousDir(target) || leaf.Length == 0)
            throw new InstallException(L.F("Essa pasta não pode ser usada para instalar:\n{0}\n\nEscolha uma pasta própria, por exemplo {1}", target, Platform.DefaultInstallDir));
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() && !Platform.LooksLikeInstall(target))
            throw new InstallException(L.F("A pasta escolhida já tem outros arquivos:\n{0}\n\nEscolha uma pasta vazia (ou a pasta onde o PhantomOverlay já está instalado).", target));

        log(L.F("Instalando {0} em {1}", Platform.SetupVersion, target) + (req.Previous != null ? " " + L.F("(instalada: {0} em {1})", req.Previous.Version, req.Previous.Dir) : ""));

        // 1. Fechar o app antigo
        report(2, L.T("Fechando o PhantomOverlay, se estiver aberto..."));
        if (req.WaitPid is int pid) Platform.WaitForPid(pid, PidTimeout, log);
        Platform.KillAppsIn(new[] { target, req.Previous?.Dir ?? "" }, log);

        // 2. Extrair numa pasta temporária ao lado da final (mesmo disco: a troca é só renomear)
        Directory.CreateDirectory(parent);
        CleanLeftovers(parent, leaf, log);
        string tag = Guid.NewGuid().ToString("N")[..8];
        string staging = Path.Combine(parent, $".{leaf}.novo-{tag}");
        string old = Path.Combine(parent, $".{leaf}.antigo-{tag}");
        Directory.CreateDirectory(staging);
        try
        {
            report(5, L.T("Copiando arquivos..."));
            Payload.ExtractTo(staging, (n, total) => report(5 + 65.0 * n / total, L.F("Copiando arquivos... {0}/{1}", n, total)));
            string newExe = Path.Combine(staging, Platform.AppExeName);
            if (!File.Exists(newExe))
                throw new InstallException(L.F("O pacote embutido não contém {0}. Baixe o instalador de novo.", Platform.AppExeName));

            report(72, L.T("Preparando a instalação..."));
            CopySelf(staging, log);
            WriteInstallJson(staging, target);
            if (!Platform.IsWindows)
            {
                LinuxIntegration.MakeExecutable(newExe);
                LinuxIntegration.MakeExecutable(Path.Combine(staging, "createdump"));
                LinuxIntegration.MakeExecutable(Path.Combine(staging, Platform.SetupCopyName));
            }

            // 3. Trocar
            report(78, L.T("Substituindo a versão anterior..."));
            Swap(staging, target, old, log);
        }
        finally
        {
            Platform.TryDeleteDir(staging, log); // só sobra se a troca falhou ou caiu no modo "copiar por cima"
        }
        Platform.TryDeleteDir(old, log);

        string exe = Path.Combine(target, Platform.AppExeName);

        // 4. Atalhos, registro, tarefa agendada
        report(86, L.T("Criando atalhos..."));
        if (Platform.IsWindows)
        {
            try { WinIntegration.CreateShortcuts(exe, req.DesktopShortcut, log); }
            catch (Exception ex) { log(L.F("Aviso: atalhos: {0}", ex.Message)); }
            report(92, L.T("Registrando em Aplicativos instalados..."));
            WinIntegration.Register(target, Platform.SetupVersion, log);
            try { WinIntegration.RepointTask(exe, log); }
            catch (Exception ex) { log(L.F("Aviso: tarefa agendada: {0}", ex.Message)); }
        }
        else
        {
            try { LinuxIntegration.Install(target, req.DesktopShortcut, log); }
            catch (Exception ex) { log(L.F("Aviso: integração com a área de trabalho: {0}", ex.Message)); }
        }

        // 5. Instalação anterior em outra pasta: some (a entrada do registro agora aponta para a nova)
        if (req.Previous is { } prev && !Platform.SamePath(prev.Dir, target)
            && Platform.LooksLikeInstall(prev.Dir) && !Platform.IsDangerousDir(prev.Dir))
        {
            report(96, L.T("Removendo a pasta da instalação anterior..."));
            log(L.F("Removendo a instalação anterior em {0}", prev.Dir));
            Platform.TryDeleteDir(prev.Dir, log);
        }

        report(100, L.T("Concluído"));
        log(L.F("Instalado: {0}", exe));
        return exe;
    }

    /// <summary>Renomeia target -> old e staging -> target; se a renomeação da pasta antiga não for possível, copia por cima.</summary>
    private static void Swap(string staging, string target, string old, Action<string> log)
    {
        if (!Directory.Exists(target))
        {
            Platform.Retry(() => Directory.Move(staging, target));
            return;
        }

        bool movedAside = false;
        try
        {
            Platform.Retry(() => Directory.Move(target, old), attempts: 12);
            movedAside = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log(L.F("Não consegui renomear a pasta atual ({0}); copiando os arquivos por cima.", ex.Message));
        }

        if (movedAside)
        {
            try { Platform.Retry(() => Directory.Move(staging, target)); }
            catch (Exception ex)
            {
                log(L.F("Falha ao colocar a versão nova no lugar ({0}); restaurando a anterior.", ex.Message));
                try { Platform.Retry(() => Directory.Move(old, target)); } catch (Exception ex2) { log(L.F("ERRO ao restaurar: {0}", ex2.Message)); }
                throw new InstallException(L.F("Não consegui colocar a versão nova em {0}:\n{1}\n\nA versão anterior foi mantida.", target, ex.Message));
            }
            return;
        }

        // Plano B (pasta presa por algum processo): sobrescreve arquivo a arquivo e tira o que sobrou da versão antiga.
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(staging, file);
            keep.Add(rel);
            string dst = Path.Combine(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            try { Platform.Retry(() => File.Copy(file, dst, overwrite: true)); }
            catch (Exception ex)
            {
                throw new InstallException(L.F("Não consegui substituir {0}:\n{1}\n\nFeche o PhantomOverlay (inclusive na bandeja) e tente de novo.", rel, ex.Message));
            }
        }
        foreach (var file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).ToList())
        {
            if (keep.Contains(Path.GetRelativePath(target, file))) continue;
            try { File.Delete(file); } catch { }
        }
    }

    /// <summary>Restos de uma instalação interrompida (.PhantomOverlay.novo-xxxx / .antigo-xxxx).</summary>
    private static void CleanLeftovers(string parent, string leaf, Action<string> log)
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories(parent, $".{leaf}.*"))
            {
                string n = Path.GetFileName(d);
                if (n.StartsWith($".{leaf}.novo-", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith($".{leaf}.antigo-", StringComparison.OrdinalIgnoreCase))
                    Platform.TryDeleteDir(d, log);
            }
        }
        catch { }
    }

    /// <summary>Guarda uma cópia deste instalador na pasta instalada (é ela que desinstala).</summary>
    private static void CopySelf(string dir, Action<string> log)
    {
        string? self = Environment.ProcessPath;
        if (self == null || !Platform.IsSingleFile)
        {
            log(L.T("Aviso: instalador não é arquivo único (modo de desenvolvimento); a cópia para desinstalar não foi gravada."));
            return;
        }
        File.Copy(self, Path.Combine(dir, Platform.SetupCopyName), overwrite: true);
    }

    private static void WriteInstallJson(string dir, string finalDir)
    {
        var info = new Dictionary<string, string>
        {
            ["version"] = Platform.SetupVersion,
            ["installedAt"] = DateTime.UtcNow.ToString("o"),
            ["installDir"] = finalDir,
            ["platform"] = Platform.Rid,
        };
        File.WriteAllText(Path.Combine(dir, Platform.InstallJson),
            JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Abre o app instalado (no Windows já sai elevado, como o app exige).</summary>
    public static void Launch(string exe, Action<string> log)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = Platform.IsWindows,
            };
            Process.Start(psi);
            log(L.F("Aberto: {0}", exe));
        }
        catch (Exception ex) { log(L.F("Aviso: não consegui abrir o PhantomOverlay: {0}", ex.Message)); }
    }

    // ------------------------------------------------------------------ desinstalação

    /// <summary>Pasta a desinstalar: --dir, a pasta deste exe (cópia guardada na instalação) ou a registrada.</summary>
    public static string? ResolveUninstallDir(string? dirOption)
    {
        if (dirOption != null) return Platform.Normalize(dirOption);
        if (Environment.ProcessPath is string self && Path.GetDirectoryName(self) is string here && Platform.LooksLikeInstall(here))
            return Platform.Normalize(here);
        return Platform.FindExisting()?.Dir;
    }

    /// <summary>Pasta a apagar quando este processo sair (desinstalador rodando de dentro dela, no Windows).</summary>
    public static string? PendingDirDelete { get; private set; }

    public static void Uninstall(string dir, bool purgeData, int? waitPid, Action<double, string> report, Action<string> log)
    {
        if (Platform.IsWindows && !Platform.IsAdmin)
            throw new InstallException(L.T("É preciso permissão de administrador para desinstalar."));
        dir = Platform.Normalize(dir);
        bool removeDir = Directory.Exists(dir);
        if (removeDir && (Platform.IsDangerousDir(dir) || !Platform.LooksLikeInstall(dir)))
            throw new InstallException(L.F("A pasta não parece uma instalação do PhantomOverlay; nada foi apagado:\n{0}", dir));

        log(purgeData ? L.F("Desinstalando de {0} (apagando também as configurações)", dir) : L.F("Desinstalando de {0}", dir));
        report(5, L.T("Fechando o PhantomOverlay..."));
        if (waitPid is int pid) Platform.WaitForPid(pid, PidTimeout, log);
        Platform.KillAppsIn(new[] { dir }, log);

        report(25, L.T("Removendo atalhos e registros..."));
        if (Platform.IsWindows)
        {
            WinIntegration.DeleteTask(log);
            WinIntegration.RemoveShortcuts(log);
            WinIntegration.Unregister(log);
        }
        else LinuxIntegration.Uninstall(log);

        report(50, L.T("Removendo arquivos..."));
        if (removeDir)
        {
            string? self = Environment.ProcessPath;
            bool selfInside = self != null && Platform.IsUnder(self, dir);
            if (selfInside && Platform.IsWindows)
            {
                // O .exe em uso não pode ser apagado agora: apaga o resto e deixa a pasta para depois que este processo sair.
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
                    if (!Platform.SamePath(f, self!)) try { File.Delete(f); } catch (Exception ex) { log(L.F("Aviso: {0}", ex.Message)); }
                PendingDirDelete = dir;
                log(L.F("A pasta {0} será apagada assim que o desinstalador fechar.", dir));
            }
            else
            {
                Platform.Retry(() => Directory.Delete(dir, recursive: true), attempts: 10);
                log(L.F("Pasta removida: {0}", dir));
            }
        }

        if (purgeData)
        {
            report(85, L.T("Apagando configurações..."));
            Platform.TryDeleteDir(Platform.UserDataDir, log);
            log(L.F("Configurações apagadas: {0}", Platform.UserDataDir));
        }
        report(100, L.T("Concluído"));
    }
}
