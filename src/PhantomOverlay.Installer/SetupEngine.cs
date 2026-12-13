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
            throw new InstallException("É preciso permissão de administrador para instalar. Abra o instalador de novo e aceite o pedido do Windows.");

        string target = Platform.Normalize(req.TargetDir);
        string leaf = Path.GetFileName(target);
        string parent = Path.GetDirectoryName(target) ?? throw new InstallException("Escolha uma pasta válida (não a raiz do disco).");
        if (Platform.IsDangerousDir(target) || leaf.Length == 0)
            throw new InstallException($"Essa pasta não pode ser usada para instalar:\n{target}\n\nEscolha uma pasta própria, por exemplo {Platform.DefaultInstallDir}");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() && !Platform.LooksLikeInstall(target))
            throw new InstallException($"A pasta escolhida já tem outros arquivos:\n{target}\n\nEscolha uma pasta vazia (ou a pasta onde o PhantomOverlay já está instalado).");

        log($"Instalando {Platform.SetupVersion} em {target}" + (req.Previous != null ? $" (instalada: {req.Previous.Version} em {req.Previous.Dir})" : ""));

        // 1. Fechar o app antigo
        report(2, "Fechando o PhantomOverlay, se estiver aberto...");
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
            report(5, "Copiando arquivos...");
            Payload.ExtractTo(staging, (n, total) => report(5 + 65.0 * n / total, $"Copiando arquivos... {n}/{total}"));
            string newExe = Path.Combine(staging, Platform.AppExeName);
            if (!File.Exists(newExe))
                throw new InstallException($"O pacote embutido não contém {Platform.AppExeName}. Baixe o instalador de novo.");

            report(72, "Preparando a instalação...");
            CopySelf(staging, log);
            WriteInstallJson(staging, target);
            if (!Platform.IsWindows)
            {
                LinuxIntegration.MakeExecutable(newExe);
                LinuxIntegration.MakeExecutable(Path.Combine(staging, "createdump"));
                LinuxIntegration.MakeExecutable(Path.Combine(staging, Platform.SetupCopyName));
            }

            // 3. Trocar
            report(78, "Substituindo a versão anterior...");
            Swap(staging, target, old, log);
        }
        finally
        {
            Platform.TryDeleteDir(staging, log); // só sobra se a troca falhou ou caiu no modo "copiar por cima"
        }
        Platform.TryDeleteDir(old, log);

        string exe = Path.Combine(target, Platform.AppExeName);

        // 4. Atalhos, registro, tarefa agendada
        report(86, "Criando atalhos...");
        if (Platform.IsWindows)
        {
            try { WinIntegration.CreateShortcuts(exe, req.DesktopShortcut, log); }
            catch (Exception ex) { log($"Aviso: atalhos: {ex.Message}"); }
            report(92, "Registrando em Aplicativos instalados...");
            WinIntegration.Register(target, Platform.SetupVersion, log);
            try { WinIntegration.RepointTask(exe, log); }
            catch (Exception ex) { log($"Aviso: tarefa agendada: {ex.Message}"); }
        }
        else
        {
            try { LinuxIntegration.Install(target, req.DesktopShortcut, log); }
            catch (Exception ex) { log($"Aviso: integração com a área de trabalho: {ex.Message}"); }
        }

        // 5. Instalação anterior em outra pasta: some (a entrada do registro agora aponta para a nova)
        if (req.Previous is { } prev && !Platform.SamePath(prev.Dir, target)
            && Platform.LooksLikeInstall(prev.Dir) && !Platform.IsDangerousDir(prev.Dir))
        {
            report(96, "Removendo a pasta da instalação anterior...");
            log($"Removendo a instalação anterior em {prev.Dir}");
            Platform.TryDeleteDir(prev.Dir, log);
        }

        report(100, "Concluído");
        log($"Instalado: {exe}");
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
            log($"Não consegui renomear a pasta atual ({ex.Message}); copiando os arquivos por cima.");
        }

        if (movedAside)
        {
            try { Platform.Retry(() => Directory.Move(staging, target)); }
            catch (Exception ex)
            {
                log($"Falha ao colocar a versão nova no lugar ({ex.Message}); restaurando a anterior.");
                try { Platform.Retry(() => Directory.Move(old, target)); } catch (Exception ex2) { log($"ERRO ao restaurar: {ex2.Message}"); }
                throw new InstallException($"Não consegui colocar a versão nova em {target}:\n{ex.Message}\n\nA versão anterior foi mantida.");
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
                throw new InstallException($"Não consegui substituir {rel}:\n{ex.Message}\n\nFeche o PhantomOverlay (inclusive na bandeja) e tente de novo.");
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
            log("Aviso: instalador não é arquivo único (modo de desenvolvimento); a cópia para desinstalar não foi gravada.");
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
            log($"Aberto: {exe}");
        }
        catch (Exception ex) { log($"Aviso: não consegui abrir o PhantomOverlay: {ex.Message}"); }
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
            throw new InstallException("É preciso permissão de administrador para desinstalar.");
        dir = Platform.Normalize(dir);
        bool removeDir = Directory.Exists(dir);
        if (removeDir && (Platform.IsDangerousDir(dir) || !Platform.LooksLikeInstall(dir)))
            throw new InstallException($"A pasta não parece uma instalação do PhantomOverlay; nada foi apagado:\n{dir}");

        log($"Desinstalando de {dir}" + (purgeData ? " (apagando também as configurações)" : ""));
        report(5, "Fechando o PhantomOverlay...");
        if (waitPid is int pid) Platform.WaitForPid(pid, PidTimeout, log);
        Platform.KillAppsIn(new[] { dir }, log);

        report(25, "Removendo atalhos e registros...");
        if (Platform.IsWindows)
        {
            WinIntegration.DeleteTask(log);
            WinIntegration.RemoveShortcuts(log);
            WinIntegration.Unregister(log);
        }
        else LinuxIntegration.Uninstall(log);

        report(50, "Removendo arquivos...");
        if (removeDir)
        {
            string? self = Environment.ProcessPath;
            bool selfInside = self != null && Platform.IsUnder(self, dir);
            if (selfInside && Platform.IsWindows)
            {
                // O .exe em uso não pode ser apagado agora: apaga o resto e deixa a pasta para depois que este processo sair.
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
                    if (!Platform.SamePath(f, self!)) try { File.Delete(f); } catch (Exception ex) { log($"Aviso: {ex.Message}"); }
                PendingDirDelete = dir;
                log($"A pasta {dir} será apagada assim que o desinstalador fechar.");
            }
            else
            {
                Platform.Retry(() => Directory.Delete(dir, recursive: true), attempts: 10);
                log($"Pasta removida: {dir}");
            }
        }

        if (purgeData)
        {
            report(85, "Apagando configurações...");
            Platform.TryDeleteDir(Platform.UserDataDir, log);
            log($"Configurações apagadas: {Platform.UserDataDir}");
        }
        report(100, "Concluído");
    }
}
