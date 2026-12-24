using System.Diagnostics;

namespace PhantomOverlay.Services;

/// <summary>
/// Registra o link phantomoverlay:// no sistema, sem administrador, para o convite abrir o app e entrar na sala (#29):
/// - Windows: HKCU\Software\Classes\phantomoverlay ("URL Protocol") com o comando "app.exe" "%1";
/// - Linux: phantomoverlay-link.desktop em $XDG_DATA_HOME/applications (MimeType x-scheme-handler/phantomoverlay,
///   escondido do menu) e xdg-mime para torná-lo o padrão.
/// Roda a cada início normal do app (o caminho do executável muda nas atualizações) e só grava quando algo mudou.
/// </summary>
public static class LinkProtocol
{
    public const string Scheme = Share.ShareInvite.Scheme;
    private const string DesktopName = "phantomoverlay-link.desktop";

    public static void Register()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            if (OperatingSystem.IsWindows()) RegisterWindows(exe);
            else if (OperatingSystem.IsLinux()) RegisterLinux(exe);
        }
        catch (Exception ex) { AppLog.Warn("App", $"Link {Scheme}://: não registrou: {ex.Message}"); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RegisterWindows(string exe)
    {
        string command = $"\"{exe}\" \"%1\"";
        using var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Scheme);
        using (var cmd = root.CreateSubKey(@"shell\open\command"))
        {
            if (cmd.GetValue(null) as string == command) return;
            cmd.SetValue(null, command);
        }
        root.SetValue(null, "URL:PhantomOverlay");
        root.SetValue("URL Protocol", "");
        using (var icon = root.CreateSubKey("DefaultIcon")) icon.SetValue(null, $"\"{exe}\",0");
        AppLog.Info("App", $"Link {Scheme}:// registrado para este usuário (HKCU)");
    }

    private static string DataHome =>
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d && Path.IsPathRooted(d)
            ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");

    private static void RegisterLinux(string exe)
    {
        string dir = Path.Combine(DataHome, "applications");
        string file = Path.Combine(dir, DesktopName);
        string content =
            "[Desktop Entry]\n" +
            "Type=Application\n" +
            "Name=PhantomOverlay\n" +
            "Comment=" + L.T("Abre convites do Compartilhar tela") + "\n" +
            $"Exec=\"{exe.Replace("\\", "\\\\").Replace("\"", "\\\"")}\" %u\n" +
            "Icon=phantomoverlay\n" +
            "Terminal=false\n" +
            "NoDisplay=true\n" +
            $"MimeType=x-scheme-handler/{Scheme};\n";
        bool same = File.Exists(file) && File.ReadAllText(file) == content;
        if (!same)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, content);
            Run("update-desktop-database", "-q", dir);
        }
        // O padrão pode ter sido trocado por outro app; xdg-mime grava em $XDG_CONFIG_HOME/mimeapps.list.
        string? current = Run("xdg-mime", "query", "default", $"x-scheme-handler/{Scheme}")?.Trim();
        if (current != DesktopName)
        {
            Run("xdg-mime", "default", DesktopName, $"x-scheme-handler/{Scheme}");
            AppLog.Info("App", $"Link {Scheme}:// registrado para este usuário ({file})");
        }
    }

    private static string? Run(string cmd, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(cmd) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? output : null;
        }
        catch { return null; }
    }

    /// <summary>O link entre os argumentos da linha de comando (o sistema passa como um argumento só).</summary>
    public static string? FromArgs(IEnumerable<string>? args) =>
        args?.FirstOrDefault(a => a.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase));
}
