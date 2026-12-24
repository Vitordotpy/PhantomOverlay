using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace PhantomOverlay.Installer;

/// <summary>Uma instalação encontrada no computador.</summary>
public sealed record ExistingInstall(string Dir, string? Version);

/// <summary>Nomes, pastas e detecção de instalação por plataforma.</summary>
public static class Platform
{
    public const string AppName = "PhantomOverlay";
    public const string Publisher = "Vitordotpy";
    public const string RepoUrl = "https://github.com/Vitordotpy/PhantomOverlay";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PhantomOverlay";
    public const string TaskName = "PhantomOverlay";
    public const string InstallJson = "install.json";

    public static bool IsWindows => OperatingSystem.IsWindows();

    public static string SetupVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";

    public static string Rid => RuntimeInformation.RuntimeIdentifier;

    public static string AppExeName => IsWindows ? "PhantomOverlay.exe" : "PhantomOverlay";
    /// <summary>Cópia do instalador guardada na pasta instalada (usada para desinstalar).</summary>
    public static string SetupCopyName => IsWindows ? "PhantomOverlay-Setup.exe" : "PhantomOverlay-Setup";

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string XdgData =>
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".local", "share");

    public static string XdgConfig =>
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".config");

    public static string DefaultInstallDir => IsWindows
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName)
        : Path.Combine(XdgData, AppName);

    /// <summary>Onde o app guarda configurações e histórico (o mesmo que AppSettings usa). Nunca tocado na instalação.</summary>
    public static string UserDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);

    // ---- Linux (XDG) ----
    public static string LinuxBinLink => Path.Combine(Home, ".local", "bin", "phantomoverlay");
    public static string LinuxDesktopFile => Path.Combine(XdgData, "applications", "phantomoverlay.desktop");
    /// <summary>Criado pelo app para o link phantomoverlay:// (Compartilhar tela).</summary>
    public static string LinuxLinkDesktopFile => Path.Combine(XdgData, "applications", "phantomoverlay-link.desktop");
    public static string LinuxIcon => Path.Combine(XdgData, "icons", "hicolor", "256x256", "apps", "phantomoverlay.png");
    public static string LinuxAutostartFile => Path.Combine(XdgConfig, "autostart", "phantomoverlay.desktop");

    public static bool IsAdmin
    {
        get
        {
            if (!IsWindows) return true; // no Linux instala na pasta do usuário
            try
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>Este executável é um arquivo único (publicado) e pode ser copiado sozinho para a pasta instalada.</summary>
    public static bool IsSingleFile =>
        !File.Exists(Path.Combine(AppContext.BaseDirectory, typeof(Platform).Assembly.GetName().Name + ".dll"));

    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static bool IsUnder(string path, string dir)
    {
        string d = Normalize(dir) + Path.DirectorySeparatorChar;
        return Normalize(path).StartsWith(d, IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>A pasta tem cara de instalação do PhantomOverlay (nunca apagamos uma pasta que não tenha).</summary>
    public static bool LooksLikeInstall(string dir) =>
        Directory.Exists(dir) &&
        (File.Exists(Path.Combine(dir, InstallJson)) || File.Exists(Path.Combine(dir, AppExeName)));

    public static bool IsDangerousDir(string dir)
    {
        string n = Normalize(dir);
        if (Path.GetPathRoot(n) is string root && SamePath(n, root)) return true;
        string[] system =
        {
            Home, XdgData, XdgConfig,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        };
        return system.Any(s => !string.IsNullOrEmpty(s) && SamePath(s, n));
    }

    public static string? ReadInstalledVersion(string dir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, InstallJson)));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>Instalação existente: registro (Windows) / link em ~/.local/bin (Linux) / pasta padrão com install.json.</summary>
    public static ExistingInstall? FindExisting()
    {
        try
        {
            if (IsWindows)
            {
                using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var k = hk.OpenSubKey(UninstallKey);
                if (k?.GetValue("InstallLocation") is string loc && loc.Length > 0 && LooksLikeInstall(loc))
                    return new ExistingInstall(Normalize(loc), ReadInstalledVersion(loc) ?? k.GetValue("DisplayVersion") as string);
            }
            else
            {
                var fi = new FileInfo(LinuxBinLink);
                if (fi.LinkTarget is string target)
                {
                    string full = Path.IsPathRooted(target) ? target : Path.Combine(fi.DirectoryName!, target);
                    string? dir = Path.GetDirectoryName(full);
                    if (dir != null && File.Exists(Path.Combine(dir, InstallJson)))
                        return new ExistingInstall(Normalize(dir), ReadInstalledVersion(dir));
                }
            }
        }
        catch (Exception ex) { LogFile.Write(L.F("Aviso ao procurar instalação existente: {0}", ex.Message)); }

        string def = DefaultInstallDir;
        return File.Exists(Path.Combine(def, InstallJson)) ? new ExistingInstall(Normalize(def), ReadInstalledVersion(def)) : null;
    }

    /// <summary>Compara versões "X.Y.Z" (1 = a é maior, -1 = menor, 0 = igual).</summary>
    public static int CompareVersions(string? a, string? b)
    {
        static int[] P(string? s) => System.Text.RegularExpressions.Regex.Matches(s ?? "", @"\d+")
            .Select(m => int.TryParse(m.Value, out int n) ? n : 0).Take(4).ToArray();
        int[] x = P(a), y = P(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int p = i < x.Length ? x[i] : 0, q = i < y.Length ? y[i] : 0;
            if (p != q) return p > q ? 1 : -1;
        }
        return 0;
    }

    public static long DirSizeBytes(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch { return 0; }
    }

    /// <summary>Roda um programa e devolve (código, saída). -1 se não existir.</summary>
    public static (int Code, string Output) Run(string exe, string args, int timeoutMs = 20000, System.Text.Encoding? encoding = null)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            if (encoding != null) { psi.StandardOutputEncoding = encoding; psi.StandardErrorEncoding = encoding; }
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, output + L.T("(tempo esgotado)")); }
            return (p.ExitCode, output + err.Result);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    public static (int Code, string Output) Run(string exe, IEnumerable<string> args, int timeoutMs = 20000)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, output + L.T("(tempo esgotado)")); }
            return (p.ExitCode, output + err.Result);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    /// <summary>Espera o processo pid sair (o app antigo, no --update).</summary>
    public static void WaitForPid(int pid, TimeSpan timeout, Action<string> log)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            log(L.F("Esperando o PhantomOverlay (pid {0}) fechar...", pid));
            if (p.WaitForExit((int)timeout.TotalMilliseconds)) { log(L.T("O app fechou.")); return; }
            log(L.F("O processo {0} não fechou em {1:0} s; ele será encerrado.", pid, timeout.TotalSeconds));
        }
        catch (ArgumentException) { log(L.F("O processo {0} já tinha fechado.", pid)); }
        catch (Exception ex) { log(L.F("Aviso ao esperar o pid {0}: {1}", pid, ex.Message)); }
    }

    /// <summary>Encerra cópias do PhantomOverlay rodando de dentro das pastas indicadas (nunca este instalador).</summary>
    public static int KillAppsIn(IEnumerable<string> dirs, Action<string> log)
    {
        var list = dirs.Where(d => !string.IsNullOrEmpty(d)).Select(Normalize).Distinct().ToList();
        if (list.Count == 0) return 0;
        int killed = 0;
        foreach (var name in new[] { "PhantomOverlay", "PhantomOverlay-Setup" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == Environment.ProcessId) continue;
                        string? path = p.MainModule?.FileName;
                        if (path == null || !list.Any(d => IsUnder(path, d))) continue;
                        log(L.F("Fechando {0} (pid {1})...", Path.GetFileName(path), p.Id));
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(8000);
                        killed++;
                    }
                    catch (Exception ex) { log(L.F("Aviso: não consegui fechar o pid {0}: {1}", p.Id, ex.Message)); }
                }
            }
        }
        return killed;
    }

    /// <summary>Repete uma operação de arquivo algumas vezes (antivírus e o app recém-fechado seguram arquivos por instantes).</summary>
    public static void Retry(Action action, int attempts = 20, int delayMs = 500)
    {
        for (int i = 1; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (i < attempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    public static void TryDeleteDir(string dir, Action<string>? log = null)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            Retry(() => Directory.Delete(dir, recursive: true), attempts: 6, delayMs: 500);
        }
        catch (Exception ex) { log?.Invoke(L.F("Aviso: não consegui apagar {0}: {1}", dir, ex.Message)); }
    }
}
