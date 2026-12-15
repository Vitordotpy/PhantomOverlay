using System.Diagnostics;

namespace PhantomOverlay.Services;

/// <summary>
/// Iniciar com o sistema.
/// Windows: tarefa agendada "PhantomOverlay" no logon com privilégio máximo. A chave Run não serve: o app pede administrador
/// e o Windows bloqueia programas elevados na chave Run sem avisar. Criar/remover a tarefa exige o app aberto como admin.
/// Linux: arquivo ~/.config/autostart/phantomoverlay.desktop (padrão XDG, vale para GNOME, KDE, XFCE...).
/// O app abre com --minimized (só na bandeja) quando Settings.StartMinimized.
/// </summary>
public static class AutoStart
{
    private const string TaskName = "PhantomOverlay";

    private static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "PhantomOverlay");

    private static string LinuxFile => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "autostart", "phantomoverlay.desktop");

    public static bool IsEnabled()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Run("schtasks.exe", $"/Query /TN \"{TaskName}\"").Code == 0;
            // Desligado na tela Inicialização: o arquivo continua, com Hidden=true / X-GNOME-Autostart-enabled=false.
            return File.Exists(LinuxFile) && DesktopFile.Read(LinuxFile) is { } d && !d.IsTrue("Hidden") && !d.IsFalse("X-GNOME-Autostart-enabled");
        }
        catch { return false; }
    }

    /// <summary>Liga/desliga. Retorna null em caso de sucesso, ou a mensagem de erro.</summary>
    public static string? Set(bool enabled, bool minimized)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return SetWindows(enabled, minimized);
            if (enabled)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LinuxFile)!);
                File.WriteAllText(LinuxFile,
                    "[Desktop Entry]\nType=Application\nName=PhantomOverlay\nComment=" + L.T("Monitor de hardware e overlay") + "\n" +
                    $"Exec=\"{ExePath}\"{(minimized ? " --minimized" : "")}\nIcon=phantomoverlay\nTerminal=false\n" +
                    "X-GNOME-Autostart-enabled=true\nX-GNOME-Autostart-Delay=5\n");
            }
            else if (File.Exists(LinuxFile)) File.Delete(LinuxFile);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    private static string? SetWindows(bool enabled, bool minimized)
    {
        if (!enabled)
        {
            var del = Run("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F");
            return del.Code == 0 || !IsEnabled() ? null : del.Output.Trim();
        }
        if (!SensorMonitor.IsElevated)
            return L.T("Para iniciar com o Windows, abra o PhantomOverlay como administrador uma vez e ligue esta opção de novo.");

        // XML da tarefa: logon do usuário atual, privilégio máximo, sem limite de tempo, funciona na bateria, atraso de 10 s.
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        string args = minimized ? "--minimized" : "";
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{Escape(L.T("Abre o PhantomOverlay ao entrar no Windows."))}</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><UserId>{Escape(user)}</UserId><Delay>PT10S</Delay></LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author"><UserId>{Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{Escape(ExePath)}</Command><Arguments>{args}</Arguments><WorkingDirectory>{Escape(Path.GetDirectoryName(ExePath) ?? "")}</WorkingDirectory></Exec>
              </Actions>
            </Task>
            """;
        string tmp = Path.Combine(Path.GetTempPath(), $"phantomoverlay-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
            var r = Run("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{tmp}\" /F");
            return r.Code == 0 ? null : r.Output.Trim();
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Depois de uma atualização o caminho do .exe pode mudar: regrava a tarefa se ela existir.</summary>
    public static void Refresh(bool minimized)
    {
        if (IsEnabled()) Set(true, minimized);
    }

    private static string Escape(string s) => System.Security.SecurityElement.Escape(s) ?? s;

    private static (int Code, string Output) Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15000);
        return (p.ExitCode, output);
    }
}
