using System.Diagnostics;

namespace PhantomOverlay.Share;

/// <summary>
/// Firewall do Windows: na primeira vez que o app escuta na rede, o Windows mostraria o aviso "Permitir acesso". Como o app
/// roda como administrador, ele mesmo cria uma regra de entrada só para o PhantomOverlay.exe nas redes privadas e de
/// domínio (nunca nas públicas), com um nome fixo para não duplicar. Sem administrador (Debug) a criação falha e o aviso
/// do Windows aparece normalmente. No Linux não há nada a fazer (o padrão das distribuições não bloqueia a entrada; com
/// ufw/firewalld ligado, a tela explica as portas). NUNCA EXECUTADO num Windows de verdade.
/// </summary>
public static class ShareFirewall
{
    public const string RuleName = "PhantomOverlay - Compartilhar tela";

    public enum Result { NotNeeded, AlreadyAllowed, Created, Failed }

    public static Result Ensure(out string? detail)
    {
        detail = null;
        if (!OperatingSystem.IsWindows()) return Result.NotNeeded;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return Result.Failed;
        try
        {
            var (code, output) = Netsh($"advfirewall firewall show rule name=\"{RuleName}\" verbose");
            if (code == 0 && output.Contains(exe, StringComparison.OrdinalIgnoreCase)) return Result.AlreadyAllowed;
            if (code == 0) Netsh($"advfirewall firewall delete rule name=\"{RuleName}\"");
            (code, output) = Netsh($"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" enable=yes profile=private,domain");
            if (code == 0) return Result.Created;
            detail = output.Trim();
            return Result.Failed;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return Result.Failed;
        }
    }

    private static (int Code, string Output) Netsh(string args)
    {
        var psi = new ProcessStartInfo("netsh", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(10_000);
        return (p.ExitCode, o);
    }
}
