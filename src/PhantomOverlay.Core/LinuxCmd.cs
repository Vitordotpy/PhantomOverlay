using System.Diagnostics;
using System.IO;
using System.Text;

namespace PhantomOverlay;

/// <summary>
/// Programas de linha de comando no Linux: achar no PATH e rodar com tempo limite, sem shell (argumentos um a um,
/// sem risco de aspas ou espaços virarem outro comando).
/// </summary>
internal static class LinuxCmd
{
    /// <summary>Pastas olhadas além do PATH (apps abertos pelo menu às vezes herdam um PATH curto).</summary>
    private static readonly string[] ExtraDirs = { "/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/games" };

    /// <summary>Caminho completo do programa, ou null se não estiver instalado.</summary>
    public static string? Which(string name)
    {
        if (name.Contains('/')) return File.Exists(name) ? name : null;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Concat(ExtraDirs);
        foreach (var dir in dirs.Distinct())
        {
            try
            {
                string full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    /// <summary>Roda e espera até <paramref name="timeoutMs"/>. Code -1 = não terminou a tempo (o processo é encerrado).</summary>
    public static (int Code, string Out, string Err) Run(string file, IEnumerable<string> args, int timeoutMs = 5000)
    {
        var psi = Start(file, args, english: true);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(L.F("Não foi possível iniciar {0}.", file));
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            return (-1, "", "");
        }
        return (p.ExitCode, o.Result, e.Result);
    }

    /// <summary>
    /// Versão assíncrona, sem tempo limite (instalações longas); cancelável. Mensagens no idioma do sistema, porque
    /// a última linha pode ser mostrada ao usuário.
    /// </summary>
    public static async Task<(int Code, string Out, string Err)> RunAsync(string file, IEnumerable<string> args, CancellationToken ct = default)
    {
        using var p = Process.Start(Start(file, args, english: false)) ?? throw new InvalidOperationException(L.F("Não foi possível iniciar {0}.", file));
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return (p.ExitCode, await o, await e);
    }

    /// <summary>Última linha não vazia de uma saída (mensagem de erro curta).</summary>
    public static string LastLine(string s) =>
        s.Split('\n', '\r').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";

    private static ProcessStartInfo Start(string file, IEnumerable<string> args, bool english)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Mensagens em inglês quando a saída é interpretada pelo app (ex.: "gamemode is active").
        if (english) psi.Environment["LC_ALL"] = "C";
        return psi;
    }

    /// <summary>Lê um arquivo pequeno (sysfs/proc) sem lançar erro.</summary>
    public static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }

    /// <summary>Pasta de configuração do usuário ($XDG_CONFIG_HOME ou ~/.config).</summary>
    public static string ConfigHome =>
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x && Path.IsPathRooted(x)
            ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
}
