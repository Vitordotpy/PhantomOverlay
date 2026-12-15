using System.Globalization;
using System.IO;

namespace PhantomOverlay;

/// <summary>
/// Inicialização no Linux, pelo padrão XDG Autostart (vale para GNOME, KDE, XFCE, Cinnamon...): arquivos .desktop em
/// ~/.config/autostart (do usuário) e /etc/xdg/autostart (do sistema). Um arquivo do usuário com o mesmo nome substitui
/// o do sistema; é assim que um item do sistema é desligado só para este usuário, sem administrador.
/// Também lista os serviços do systemd do usuário ligados por ele (~/.config/systemd/user/*.wants).
/// </summary>
internal static class LinuxStartup
{
    /// <summary>Marca nas cópias criadas pelo app para desligar um item do sistema: ao religar, a cópia é apagada.</summary>
    private const string OverrideKey = "X-PhantomOverlay-Override";

    public static string UserDir => Path.Combine(LinuxCmd.ConfigHome, "autostart");

    /// <summary>Pastas do sistema em ordem de prioridade ($XDG_CONFIG_DIRS, padrão /etc/xdg).</summary>
    private static IEnumerable<string> SystemDirs =>
        (Environment.GetEnvironmentVariable("XDG_CONFIG_DIRS") is { Length: > 0 } d ? d : "/etc/xdg")
        .Split(':', StringSplitOptions.RemoveEmptyEntries).Where(Path.IsPathRooted).Select(p => Path.Combine(p, "autostart"));

    private static string UnitDir => Path.Combine(LinuxCmd.ConfigHome, "systemd", "user");

    /// <summary>Serviços desligados nesta sessão do app: continuam na lista (desativados) para poder religar.</summary>
    private static readonly Dictionary<string, StartupEntry> DisabledServices = new(StringComparer.Ordinal);

    public static void List(List<StartupEntry> list)
    {
        ReadAutostart(list);
        ReadServices(list);
    }

    // ---------------------------------------------------------------- .desktop

    private static void ReadAutostart(List<StartupEntry> list)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dir in SystemDirs.Prepend(UserDir))
        {
            try
            {
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.desktop")) names.Add(Path.GetFileName(f));
            }
            catch { }
        }

        string[] desktops = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
                            .Split(':', StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names)
        {
            string? user = Path.Combine(UserDir, name);
            if (!File.Exists(user)) user = null;
            string? system = SystemDirs.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
            string path = user ?? system!;
            var d = DesktopFile.Read(path);
            if (d == null) continue;
            if (d.Get("Type") is { } type && type != "Application") continue;
            if (!ShownIn(d, desktops)) continue;
            // Componentes internos do sistema (NoDisplay=true, ex.: gsd-*, gnome-keyring): o GNOME também esconde.
            if (user == null && d.IsTrue("NoDisplay")) continue;

            bool enabled = !d.IsTrue("Hidden") && !d.IsFalse("X-GNOME-Autostart-enabled");
            string exec = d.Get("Exec") ?? "";
            string? tryExec = d.Get("TryExec");
            bool missing = tryExec != null ? LinuxCmd.Which(tryExec) == null : ExecMissing(exec);
            string source = system == null ? L.T("Pasta autostart · usuário")
                          : user == null ? L.T("Pasta autostart · sistema")
                          : L.T("Pasta autostart · sistema (cópia do usuário)");
            list.Add(new StartupEntry
            {
                Name = d.Localized("Name") ?? Path.GetFileNameWithoutExtension(name),
                Command = exec, Source = source, Enabled = enabled, Detail = d.Localized("Comment") ?? "",
                FileMissing = missing, Kind = "Desktop", FilePath = path, SystemPath = system,
                CanRemove = system == null,
            });
        }
    }

    /// <summary>OnlyShowIn / NotShowIn contra o $XDG_CURRENT_DESKTOP (ex.: "zorin:GNOME").</summary>
    private static bool ShownIn(DesktopFile d, string[] desktops)
    {
        static string[] Split(string? v) => (v ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Has(string[] l) => l.Any(x => desktops.Contains(x, StringComparer.OrdinalIgnoreCase));
        var only = Split(d.Get("OnlyShowIn"));
        if (only.Length > 0 && !Has(only)) return false;
        return !Has(Split(d.Get("NotShowIn")));
    }

    /// <summary>O programa do Exec não existe (caminho absoluto ausente ou nome fora do PATH).</summary>
    private static bool ExecMissing(string exec)
    {
        string first = exec.TrimStart();
        if (first.Length == 0) return false;
        string prog = first[0] == '"' ? first[1..].Split('"')[0] : first.Split(' ', '\t')[0];
        if (prog.Length == 0 || prog.Contains('=')) return false; // "env VAR=x prog" e afins: não dá para saber
        return LinuxCmd.Which(prog) == null;
    }

    public static void SetEnabled(StartupEntry e, bool enabled)
    {
        if (e.Kind == "Service") { SetService(e, enabled); return; }

        string user = Path.Combine(UserDir, Path.GetFileName(e.FilePath!));
        bool hasUser = File.Exists(user);
        if (enabled)
        {
            // Cópia feita pelo app para desligar um item do sistema: apagar devolve o item original (e suas atualizações).
            if (hasUser && e.SystemPath != null && DesktopFile.Read(user)?.IsTrue(OverrideKey) == true)
            {
                File.Delete(user);
                if (DesktopFile.Read(e.SystemPath) is { } sys && !sys.IsTrue("Hidden") && !sys.IsFalse("X-GNOME-Autostart-enabled"))
                {
                    e.Enabled = true;
                    return;
                }
                hasUser = false;
            }
        }
        if (!hasUser)
        {
            if (e.SystemPath == null) throw new FileNotFoundException(L.T("O arquivo de inicialização não existe mais."));
            Directory.CreateDirectory(UserDir);
            File.Copy(e.SystemPath, user, overwrite: false);
            DesktopFile.SetKeys(user, new() { [OverrideKey] = "true" });
        }
        // Hidden é o padrão XDG (KDE, XFCE...); o GNOME usa a sua própria chave. Grava as duas.
        DesktopFile.SetKeys(user, new()
        {
            ["Hidden"] = enabled ? "false" : "true",
            ["X-GNOME-Autostart-enabled"] = enabled ? "true" : "false",
        });
        e.Enabled = enabled;
    }

    // ---------------------------------------------------------------- systemd --user

    private static void ReadServices(List<StartupEntry> list)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (Directory.Exists(UnitDir))
            {
                foreach (var wants in Directory.GetDirectories(UnitDir, "*.wants"))
                {
                    foreach (var link in Directory.GetFiles(wants, "*.service"))
                    {
                        string unit = Path.GetFileName(link);
                        if (!seen.Add(unit)) continue;
                        string file = link;
                        try { if (File.ResolveLinkTarget(link, true) is { } t) file = t.FullName; } catch { }
                        var ini = DesktopFile.Read(file, group: null);
                        string desc = ini?.Get("Description") ?? "";
                        DisabledServices.Remove(unit);
                        list.Add(new StartupEntry
                        {
                            Name = desc.Length > 0 ? desc : unit, Command = ini?.Get("ExecStart") ?? "",
                            Detail = L.F("{0} · ligado por {1}", unit, Path.GetFileName(wants)[..^".wants".Length]),
                            Source = L.T("Serviço do systemd · usuário"), Enabled = true, Kind = "Service", FilePath = unit,
                            FileMissing = !File.Exists(file), CanRemove = false,
                        });
                    }
                }
            }
        }
        catch { }
        foreach (var (unit, e) in DisabledServices)
            if (!seen.Contains(unit)) list.Add(e);
    }

    private static void SetService(StartupEntry e, bool enabled)
    {
        string systemctl = LinuxCmd.Which("systemctl") ?? throw new InvalidOperationException(L.T("O systemctl não foi encontrado."));
        var (code, _, err) = LinuxCmd.Run(systemctl, new[] { "--user", enabled ? "enable" : "disable", e.FilePath! }, 15000);
        if (code != 0) throw new InvalidOperationException(code == -1 ? L.T("o systemctl não respondeu") : LinuxCmd.LastLine(err));
        e.Enabled = enabled;
        if (enabled) DisabledServices.Remove(e.FilePath!);
        else DisabledServices[e.FilePath!] = e;
    }
}

/// <summary>Leitura e edição mínima de arquivos .desktop (e unidades do systemd, que usam o mesmo formato).</summary>
internal sealed class DesktopFile
{
    private readonly Dictionary<string, string> _keys;
    private DesktopFile(Dictionary<string, string> keys) => _keys = keys;

    /// <summary>Lê as chaves do grupo indicado ([Desktop Entry]); group null = todos os grupos (a primeira ocorrência vale).</summary>
    public static DesktopFile? Read(string path, string? group = "Desktop Entry")
    {
        try
        {
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            bool inGroup = false;
            foreach (var raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] == '[') { inGroup = group == null || line == $"[{group}]"; continue; }
                if (!inGroup) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                keys.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim());
            }
            return new DesktopFile(keys);
        }
        catch { return null; }
    }

    public string? Get(string key) => _keys.TryGetValue(key, out var v) ? v : null;
    public bool IsTrue(string key) => string.Equals(Get(key), "true", StringComparison.OrdinalIgnoreCase);
    public bool IsFalse(string key) => string.Equals(Get(key), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Valor no idioma da interface (Name[pt_BR], Name[pt]) ou o padrão.</summary>
    public string? Localized(string key)
    {
        var c = CultureInfo.CurrentUICulture;
        foreach (var loc in new[] { c.Name.Replace('-', '_'), c.TwoLetterISOLanguageName })
            if (loc.Length > 0 && Get($"{key}[{loc}]") is { Length: > 0 } v) return v;
        return Get(key) is { Length: > 0 } d ? d : null;
    }

    /// <summary>
    /// Troca ou acrescenta chaves no grupo [Desktop Entry], mantendo o resto do arquivo (comentários, outros idiomas,
    /// ações) como está. Grava num arquivo temporário e troca no fim, para não deixar o arquivo pela metade.
    /// </summary>
    public static void SetKeys(string path, Dictionary<string, string> values)
    {
        var lines = File.ReadAllLines(path).ToList();
        int start = lines.FindIndex(l => l.Trim() == "[Desktop Entry]");
        if (start < 0) { lines.Insert(0, "[Desktop Entry]"); start = 0; }
        int end = lines.FindIndex(start + 1, l => l.TrimStart().StartsWith('['));
        if (end < 0) end = lines.Count;
        var pending = new Dictionary<string, string>(values, StringComparer.Ordinal);
        for (int i = start + 1; i < end; i++)
        {
            int eq = lines[i].IndexOf('=');
            if (eq <= 0 || lines[i].TrimStart().StartsWith('#')) continue;
            string k = lines[i][..eq].Trim();
            if (pending.Remove(k, out var v)) lines[i] = $"{k}={v}";
        }
        // Chaves novas logo depois da última linha com conteúdo do grupo.
        int at = end;
        while (at > start + 1 && lines[at - 1].Trim().Length == 0) at--;
        lines.InsertRange(at, pending.Select(p => $"{p.Key}={p.Value}"));

        string tmp = path + ".tmp";
        File.WriteAllText(tmp, string.Join("\n", lines).TrimEnd('\n') + "\n");
        File.Move(tmp, path, overwrite: true);
    }
}
