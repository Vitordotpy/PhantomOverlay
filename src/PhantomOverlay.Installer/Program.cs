using System.Diagnostics;
using Avalonia;

namespace PhantomOverlay.Installer;

internal static class Program
{
    public static SetupOptions Options { get; private set; } = new();
    public static int ExitCode { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        L.Init(SetupOptions.FindLang(args));
        var o = Options = SetupOptions.Parse(args);
        bool console = o.Silent || o.Help || o.DryRun || o.Error != null;
        LogFile.Start(args);
        if (console) LogFile.EchoToConsole = !OperatingSystem.IsWindows() || WinIntegration.AttachParentConsole();

        if (o.Error != null)
        {
            LogFile.Write(o.Error);
            Say(SetupOptions.HelpText(Platform.SetupVersion));
            return 2;
        }
        if (o.Help)
        {
            Say(SetupOptions.HelpText(Platform.SetupVersion));
            return 0;
        }

        // Nunca ficar "dentro" da pasta que vai ser trocada (o app antigo nos chama com ela como pasta atual).
        try { Directory.SetCurrentDirectory(Path.GetTempPath()); } catch { }

        if (o.DryRun) return DryRun(o);
        if (!o.Uninstall && RelocateIfInsideInstall(o)) return 0;

        try
        {
            if (o.Silent) return o.Uninstall ? SilentUninstall(o) : SilentInstall(o);
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return ExitCode;
        }
        catch (Exception ex)
        {
            LogFile.Write(L.T("ERRO inesperado: ") + ex);
            return 1;
        }
        finally
        {
            if (OperatingSystem.IsWindows() && SetupEngine.PendingDirDelete is string dir)
                try { WinIntegration.DeleteDirAfterExit(dir); } catch (Exception ex) { LogFile.Write(L.F("Aviso: {0}", ex.Message)); }
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<SetupApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void Say(string text)
    {
        if (LogFile.EchoToConsole) try { Console.WriteLine(text); } catch { }
    }

    private static void Log(string text) => LogFile.Write(text);

    /// <summary>
    /// Rodando a cópia guardada na própria pasta instalada (ex.: "Reinstalar"): no Windows a pasta não pode ser trocada com
    /// este .exe aberto dentro dela, então copia para a pasta temporária e reabre de lá.
    /// </summary>
    private static bool RelocateIfInsideInstall(SetupOptions o)
    {
        if (!OperatingSystem.IsWindows() || o.Relocated || !Platform.IsSingleFile || Environment.ProcessPath is not string self)
            return false;
        string? dir = o.Dir ?? Platform.FindExisting()?.Dir;
        string here = Path.GetDirectoryName(self)!;
        if (!Platform.LooksLikeInstall(here) && (dir == null || !Platform.IsUnder(self, dir))) return false;

        string copy = Path.Combine(Path.GetTempPath(), $"PhantomOverlay-Setup-{Guid.NewGuid().ToString("N")[..8]}.exe");
        try
        {
            File.Copy(self, copy, overwrite: true);
            var psi = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() };
            foreach (var a in o.Raw) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--relocated");
            Process.Start(psi);
            WinIntegration.DeleteOnReboot(copy);
            Log(L.F("Instalador copiado para {0} e reaberto de lá.", copy));
            return true;
        }
        catch (Exception ex)
        {
            Log(L.F("Aviso: não consegui sair da pasta instalada ({0}); seguindo daqui.", ex.Message));
            return false;
        }
    }

    private static int SilentInstall(SetupOptions o)
    {
        if (!Payload.Exists) { Log(L.T("ERRO: ") + Payload.MissingMessage); return 3; }
        var existing = Platform.FindExisting();
        string target = o.Dir ?? existing?.Dir ?? Platform.DefaultInstallDir;
        // Atualização: mantém o atalho da área de trabalho como o usuário deixou.
        bool desktop = !o.NoDesktop;
        if (o.Update && existing != null)
            desktop = !o.NoDesktop && (Platform.IsWindows ? WinIntegration.DesktopShortcutExists : LinuxIntegration.DesktopShortcutExists);

        try
        {
            string exe = SetupEngine.Install(new InstallRequest(target, desktop, o.Pid, existing),
                (pct, text) => Log($"[{pct,3:0}%] {text}"), Log);
            if (!o.NoLaunch) SetupEngine.Launch(exe, Log);
            return 0;
        }
        catch (Exception ex)
        {
            Log(L.T("ERRO: ") + (ex is InstallException ? ex.Message : ex.ToString()));
            // Atualização que falhou: a versão anterior ficou no lugar; reabre-a para o usuário não ficar sem o app.
            string oldExe = Path.Combine(target, Platform.AppExeName);
            if (o.Update && !o.NoLaunch && File.Exists(oldExe)) SetupEngine.Launch(oldExe, Log);
            return 1;
        }
    }

    private static int SilentUninstall(SetupOptions o)
    {
        string? dir = SetupEngine.ResolveUninstallDir(o.Dir);
        if (dir == null) { Log(L.T("Nenhuma instalação do PhantomOverlay encontrada.")); return 1; }
        try
        {
            SetupEngine.Uninstall(dir, o.PurgeData, o.Pid, (pct, text) => Log($"[{pct,3:0}%] {text}"), Log);
            return 0;
        }
        catch (Exception ex)
        {
            Log(L.T("ERRO: ") + (ex is InstallException ? ex.Message : ex.ToString()));
            return 1;
        }
    }

    /// <summary>--dry-run: confere o pacote e mostra o plano, sem mudar nada no computador.</summary>
    private static int DryRun(SetupOptions o)
    {
        string yes = L.T("sim"), no = L.T("não");
        var existing = Platform.FindExisting();
        Log("[dry-run] " + L.F("Instalador {0} ({1}), arquivo único: {2}, administrador: {3}, idioma: {4}",
            Platform.SetupVersion, Platform.Rid, Platform.IsSingleFile ? yes : no, Platform.IsAdmin ? yes : no, L.Lang));
        Log("[dry-run] " + (existing == null ? L.T("Instalação existente: nenhuma")
            : L.F("Instalação existente: {0} em {1}", existing.Version ?? "?", existing.Dir)));
        if (o.Uninstall)
        {
            string what = SetupEngine.ResolveUninstallDir(o.Dir) ?? L.T("(nada encontrado)");
            Log("[dry-run] " + (o.PurgeData ? L.F("Desinstalaria: {0}; dados do usuário APAGADOS: {1}", what, Platform.UserDataDir)
                                            : L.F("Desinstalaria: {0}; dados do usuário mantidos: {1}", what, Platform.UserDataDir)));
            return 0;
        }
        if (!Payload.Exists) { Log("[dry-run] " + L.T("ERRO: ") + Payload.MissingMessage); return 3; }
        var (files, bytes, hasApp) = Payload.Inspect();
        Log("[dry-run] " + L.F("Payload: {0:0.0} MB compactado, {1} arquivos, {2:0.0} MB instalado, {3}: {4}",
            Payload.CompressedSize / 1048576.0, files, bytes / 1048576.0, Platform.AppExeName, hasApp ? L.T("presente") : L.T("AUSENTE")));
        string target = o.Dir ?? existing?.Dir ?? Platform.DefaultInstallDir;
        Log("[dry-run] " + L.F("Pasta de destino: {0}", target));
        Log("[dry-run] " + L.F("Esperaria o pid: {0}; abriria o app ao terminar: {1}", o.Pid?.ToString() ?? "-", !o.NoLaunch ? yes : no));
        if (Platform.IsWindows)
        {
            Log("[dry-run] " + L.F("Atalhos: {0}", WinIntegration.StartMenuLink + (o.NoDesktop ? "" : "; " + WinIntegration.DesktopLink)));
            Log("[dry-run] " + L.F("Registro: {0}", $@"HKLM\{Platform.UninstallKey}"));
        }
        else
        {
            Log("[dry-run] " + L.F("Link: {0}; menu: {1}; ícone: {2}", Platform.LinuxBinLink, Platform.LinuxDesktopFile, Platform.LinuxIcon));
        }
        Log("[dry-run] " + L.F("Configurações do usuário (mantidas): {0}", Platform.UserDataDir));
        return hasApp ? 0 : 1;
    }
}
