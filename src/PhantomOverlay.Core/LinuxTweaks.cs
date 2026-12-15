namespace PhantomOverlay;

/// <summary>
/// Ajustes e verificações do Linux para jogos: perfil de energia (power-profiles-daemon), Feral GameMode, governor da
/// CPU e erros recentes do kernel. Tudo sem administrador: o powerprofilesctl troca o perfil pelo polkit da sessão.
/// </summary>
internal static class LinuxTweaks
{
    // ---------------------------------------------------------------- perfil de energia

    /// <summary>Perfil ativo ("performance", "balanced", "power-saver") ou null sem power-profiles-daemon.</summary>
    public static string? PowerProfile()
    {
        if (LinuxCmd.Which("powerprofilesctl") is not { } ppc) return null;
        try
        {
            var (code, o, _) = LinuxCmd.Run(ppc, new[] { "get" }, 4000);
            return code == 0 && o.Trim() is { Length: > 0 } p ? p : null;
        }
        catch { return null; }
    }

    /// <summary>Perfis que este PC oferece (o "performance" só aparece se o hardware tiver).</summary>
    public static List<string> PowerProfiles()
    {
        var list = new List<string>();
        if (LinuxCmd.Which("powerprofilesctl") is not { } ppc) return list;
        try
        {
            var (code, o, _) = LinuxCmd.Run(ppc, new[] { "list" }, 4000);
            if (code != 0) return list;
            // Linhas "* performance:" / "  balanced:"; as de detalhe ("Driver:", "Degraded:") começam com maiúscula.
            foreach (var line in o.Split('\n'))
            {
                string t = line.Trim().TrimStart('*').Trim();
                if (t.EndsWith(':') && t.Length > 1 && char.IsLower(t[0]) && !t.Contains(' ')) list.Add(t[..^1]);
            }
        }
        catch { }
        return list;
    }

    /// <summary>Troca o perfil. Retorna null se deu certo, senão a mensagem de erro.</summary>
    public static string? SetPowerProfile(string profile)
    {
        if (LinuxCmd.Which("powerprofilesctl") is not { } ppc) return L.T("O powerprofilesctl não está instalado.");
        try
        {
            var (code, o, e) = LinuxCmd.Run(ppc, new[] { "set", profile }, 10000);
            if (code == 0) return null;
            return code == -1 ? L.T("o powerprofilesctl não respondeu") : LinuxCmd.LastLine(e + "\n" + o);
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Nome amigável do perfil.</summary>
    public static string ProfileText(string raw) => raw switch
    {
        "performance" => L.T("Desempenho"),
        "balanced" => L.T("Equilibrado"),
        "power-saver" => L.T("Economia de energia"),
        _ => raw,
    };

    // ---------------------------------------------------------------- GameMode

    /// <summary>Feral GameMode instalado (o gamemoded vem junto com o gamemoderun).</summary>
    public static bool GameModeInstalled => LinuxCmd.Which("gamemoded") != null || LinuxCmd.Which("gamemoderun") != null;

    /// <summary>GameMode agindo agora (algum jogo o pediu), pelo "gamemoded -s"; null se não deu para saber.</summary>
    public static bool? GameModeActive()
    {
        if (LinuxCmd.Which("gamemoded") is not { } gm) return null;
        try
        {
            var (code, o, e) = LinuxCmd.Run(gm, new[] { "-s" }, 3000);
            string text = (o + e).ToLowerInvariant();
            if (code != 0 && text.Length == 0) return null;
            return text.Contains("is active") ? true : text.Contains("inactive") ? false : null;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- governor

    /// <summary>Governor e driver de frequência da CPU 0 (ex.: "powersave", "intel_pstate"); null sem cpufreq (VM).</summary>
    public static (string Governor, string Driver)? Governor()
    {
        const string dir = "/sys/devices/system/cpu/cpu0/cpufreq";
        string? gov = LinuxCmd.ReadText($"{dir}/scaling_governor");
        if (string.IsNullOrEmpty(gov)) return null;
        return (gov, LinuxCmd.ReadText($"{dir}/scaling_driver") ?? "");
    }

    /// <summary>
    /// O governor prende a CPU no clock mínimo. Com intel_pstate e amd-pstate-epp no modo ativo, "powersave" é o
    /// padrão e é dinâmico (sobe quando precisa); nos demais drivers (acpi-cpufreq, intel_cpufreq, amd-pstate passivo)
    /// "powersave" fixa a frequência mínima.
    /// </summary>
    public static bool GovernorIsSlow(string governor, string driver) =>
        governor == "powersave" && driver is not ("intel_pstate" or "amd-pstate-epp");

    // ---------------------------------------------------------------- erros do kernel

    /// <summary>
    /// Erros do kernel desde que o PC ligou (journalctl -k -p err -b). Null quando o usuário não pode ler o registro
    /// do sistema (fora dos grupos adm/systemd-journal) ou não há journalctl: aí não dá para afirmar nada.
    /// </summary>
    public static (int Count, string Last)? KernelErrors()
    {
        if (LinuxCmd.Which("journalctl") is not { } jc) return null;
        try
        {
            var (code, o, e) = LinuxCmd.Run(jc, new[] { "-k", "-p", "err", "-b", "--no-pager", "-o", "cat" }, 8000);
            if (code != 0) return null;
            // Sem permissão o journalctl só avisa ("not seeing messages from other users and the system" /
            // "insufficient permissions") e devolve vazio, o que pareceria "nenhum erro".
            if (e.Contains("not seeing messages", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("insufficient permissions", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("No journal files", StringComparison.OrdinalIgnoreCase)) return null;
            var lines = o.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return (lines.Count, lines.LastOrDefault() ?? "");
        }
        catch { return null; }
    }
}
