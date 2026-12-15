using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace PhantomOverlay;

/// <summary>Jogo instalado (de qualquer loja) ou adicionado à mão.</summary>
public sealed class LibGame
{
    public string Store { get; init; } = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string InstallDir { get; init; } = "";
    public string? ExePath { get; set; }
    public string? LaunchUri { get; init; }
    public string Args { get; init; } = "";
    public string Key => Store + ":" + Id;
    public string Subtitle => Store;
    public bool IsSteam => Store == "Steam";
}

/// <summary>Procura jogos instalados: Steam, Epic Games, GOG, Ubisoft Connect e os adicionados manualmente. Só lê arquivos e registro.</summary>
public static class GameLibrary
{
    public static List<LibGame> Scan(IEnumerable<CustomGame> custom)
    {
        var all = new List<LibGame>();
        try { all.AddRange(Steam()); } catch { }
        try { all.AddRange(Epic()); } catch { }
        try { all.AddRange(Gog()); } catch { }
        try { all.AddRange(Ubisoft()); } catch { }
        foreach (var c in custom)
        {
            if (!File.Exists(c.Exe)) continue;
            all.Add(new LibGame
            {
                Store = "Manual", Id = c.Exe, Name = string.IsNullOrWhiteSpace(c.Name) ? Path.GetFileNameWithoutExtension(c.Exe) : c.Name,
                InstallDir = Path.GetDirectoryName(c.Exe) ?? "", ExePath = c.Exe, Args = c.Args,
            });
        }
        return all.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // ---------------- Steam ----------------

    private static IEnumerable<LibGame> Steam()
    {
        string? steam = SteamInfo.SteamPath();
        if (steam == null) yield break;
        foreach (var lib in SteamInfo.LibraryFolders(steam))
        {
            string apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                LibGame? g = null;
                try
                {
                    var st = Vdf.Parse(File.ReadAllText(acf)).Child("AppState");
                    if (st == null) continue;
                    string? id = st.Get("appid"), name = st.Get("name"), dir = st.Get("installdir");
                    if (id == null || name == null || dir == null) continue;
                    if (long.TryParse(st.Get("StateFlags"), out long flags) && (flags & 4) == 0) continue; // 4 = instalado por completo
                    if (id == "228980" || name.StartsWith("Steamworks Common", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase)) continue;
                    string full = Path.Combine(apps, "common", dir);
                    if (!Directory.Exists(full)) continue;
                    g = new LibGame { Store = "Steam", Id = id, Name = name, InstallDir = full };
                }
                catch { }
                if (g != null) yield return g;
            }
        }
    }

    // ---------------- Epic ----------------

    private static IEnumerable<LibGame> Epic()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "*.item"))
        {
            LibGame? g = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                string? S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                string? name = S("DisplayName"), loc = S("InstallLocation"), app = S("AppName"), ns = S("CatalogNamespace"), cat = S("CatalogItemId"), exe = S("LaunchExecutable");
                if (name == null || loc == null || app == null || !Directory.Exists(loc)) continue;
                string? exePath = !string.IsNullOrEmpty(exe) ? Path.Combine(loc, exe) : null;
                g = new LibGame
                {
                    Store = "Epic Games", Id = app, Name = name, InstallDir = loc,
                    ExePath = exePath != null && File.Exists(exePath) ? exePath : null,
                    LaunchUri = ns != null && cat != null ? $"com.epicgames.launcher://apps/{ns}%3A{cat}%3A{app}?action=launch&silent=true" : null,
                };
            }
            catch { }
            if (g != null) yield return g;
        }
    }

    // ---------------- GOG ----------------

    private static IEnumerable<LibGame> Gog()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (root == null) yield break;
        foreach (var sub in root.GetSubKeyNames())
        {
            LibGame? g = null;
            try
            {
                using var k = root.OpenSubKey(sub);
                string? name = k?.GetValue("gameName") as string, path = k?.GetValue("path") as string, exe = k?.GetValue("exe") as string;
                if (name == null || path == null || !Directory.Exists(path)) continue;
                g = new LibGame
                {
                    Store = "GOG", Id = sub, Name = name, InstallDir = path,
                    ExePath = exe != null && File.Exists(exe) ? exe : null,
                    Args = k?.GetValue("launchParam") as string ?? "",
                };
            }
            catch { }
            if (g != null) yield return g;
        }
    }

    // ---------------- Ubisoft Connect ----------------

    private static IEnumerable<LibGame> Ubisoft()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
        if (root == null) yield break;
        foreach (var sub in root.GetSubKeyNames())
        {
            LibGame? g = null;
            try
            {
                using var k = root.OpenSubKey(sub);
                string? dir = (k?.GetValue("InstallDir") as string)?.Replace('/', '\\').TrimEnd('\\');
                if (dir == null || !Directory.Exists(dir)) continue;
                g = new LibGame { Store = "Ubisoft Connect", Id = sub, Name = Path.GetFileName(dir), InstallDir = dir, LaunchUri = $"uplay://launch/{sub}/0" };
            }
            catch { }
            if (g != null) yield return g;
        }
    }
}

/// <summary>Informações da instalação da Steam e edição das "Opções de inicialização" (localconfig.vdf).</summary>
public static class SteamInfo
{
    /// <summary>
    /// Pasta da Steam usada no lugar da detectada (testes e capturas de desenvolvimento, para nunca ler nem gravar o
    /// localconfig.vdf de verdade). Também pela variável PHANTOM_SHOT_STEAM, só no modo --screenshot (AppSettings.ReadOnly).
    /// </summary>
    public static string? PathOverride { get; set; }

    public static string? SteamPath()
    {
        if (PathOverride is { Length: > 0 } forced) return Directory.Exists(forced) ? forced : null;
        if (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_STEAM") is { Length: > 0 } shot)
            return Directory.Exists(shot) ? shot : null;
        if (!OperatingSystem.IsWindows())
        {
            // Linux: instalação nativa (~/.steam/steam aponta para ela), pacote Debian/Ubuntu ou Flatpak.
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var c in new[] { ".steam/steam", ".local/share/Steam", ".steam/debian-installation", ".var/app/com.valvesoftware.Steam/.local/share/Steam" })
            {
                string p = Path.Combine(home, c);
                if (File.Exists(Path.Combine(p, "steamapps", "libraryfolders.vdf"))) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(new DirectoryInfo(p).ResolveLinkTarget(true)?.FullName ?? p));
            }
            return null;
        }
        try
        {
            string? p = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string;
            p ??= Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")?.GetValue("InstallPath") as string;
            if (p != null) p = Path.GetFullPath(p.Replace('/', '\\'));
            if (p != null && Directory.Exists(p)) return p;
        }
        catch { }
        string def = @"C:\Program Files (x86)\Steam";
        return Directory.Exists(def) ? def : null;
    }

    public static List<string> LibraryFolders(string steam)
    {
        var list = new List<string> { steam };
        try
        {
            string f = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(f))
            {
                var root = Vdf.Parse(File.ReadAllText(f)).Child("libraryfolders");
                if (root != null)
                    foreach (var (_, c) in root.Children)
                    {
                        string? p = c.Get("path");
                        if (p != null && OperatingSystem.IsWindows()) p = p.Replace('/', '\\');
                        if (p != null && Directory.Exists(p) && !list.Contains(p, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) list.Add(p);
                    }
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// A Steam está aberta. Windows: processo steam.exe. Linux: processo "steam" (o binário em steamrt64/ubuntu12_32, também no
    /// Flatpak) ou o PID gravado em ~/.steam/steam.pid ainda vivo e sendo a Steam.
    /// </summary>
    public static bool IsRunning
    {
        get
        {
            if (Running("steam")) return true;
            if (!OperatingSystem.IsLinux()) return false;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var f in new[] { Path.Combine(home, ".steam", "steam.pid"), Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".steam", "steam.pid") })
            {
                try
                {
                    if (!File.Exists(f) || !int.TryParse(File.ReadAllText(f).Trim(), out int pid) || pid <= 0) continue;
                    string comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
                    if (comm.StartsWith("steam", StringComparison.Ordinal) && comm != "steamwebhelper") return true;
                }
                catch { }
            }
            return false;
        }
    }

    private static bool Running(string name)
    {
        var list = Process.GetProcessesByName(name);
        foreach (var p in list) p.Dispose();
        return list.Length > 0;
    }

    /// <summary>Linux: Steam do Flatpak (a pasta de dados fica em ~/.var/app/com.valvesoftware.Steam).</summary>
    private static bool IsFlatpakSteam(string steamPath) => steamPath.Contains("/.var/app/com.valvesoftware.Steam/", StringComparison.Ordinal);

    /// <summary>Linux: a Steam deste PC é a do Flatpak (os jogos rodam dentro do sandbox dela).</summary>
    public static bool IsFlatpak => OperatingSystem.IsLinux() && SteamPath() is string p && IsFlatpakSteam(p + "/");

    /// <summary>localconfig.vdf mais recente (a conta que usou a Steam por último).</summary>
    private static string? LocalConfig()
    {
        string? steam = SteamPath();
        if (steam == null) return null;
        string ud = Path.Combine(steam, "userdata");
        if (!Directory.Exists(ud)) return null;
        return Directory.GetDirectories(ud).Select(d => Path.Combine(d, "config", "localconfig.vdf")).Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    private static VdfNode? AppsNode(VdfNode root, bool create)
    {
        VdfNode? n = root.Child("UserLocalConfigStore");
        foreach (var key in new[] { "Software", "Valve", "Steam", "apps" })
        {
            if (n == null) return null;
            n = create ? n.GetOrAddChild(key) : n.Child(key);
        }
        return n;
    }

    public static string? GetLaunchOptions(string appId)
    {
        string? f;
        try { f = LocalConfig(); }
        catch { return null; }
        return f == null ? null : GetLaunchOptionsIn(f, appId);
    }

    /// <summary>Opções de inicialização do jogo num localconfig.vdf dado.</summary>
    public static string? GetLaunchOptionsIn(string localConfig, string appId)
    {
        try { return AppsNode(Vdf.Parse(File.ReadAllText(localConfig)), false)?.Child(appId)?.Get("LaunchOptions"); }
        catch { return null; }
    }

    /// <summary>Grava as opções de inicialização do jogo. A Steam precisa estar fechada (senão ela sobrescreve ao sair). Devolve null se deu certo, ou o erro.</summary>
    public static string? SetLaunchOptions(string appId, string options)
    {
        if (IsRunning) return L.T("A Steam está aberta. Feche-a para gravar as opções (ela sobrescreve o arquivo ao sair).");
        string? f = LocalConfig();
        if (f == null) return L.T("Não achei o localconfig.vdf da Steam (entre na Steam ao menos uma vez neste PC).");
        return SetLaunchOptionsIn(f, appId, options);
    }

    /// <summary>Grava as opções num localconfig.vdf dado (com cópia de segurança). Não confere se a Steam está aberta.</summary>
    public static string? SetLaunchOptionsIn(string f, string appId, string options)
    {
        try
        {
            var root = Vdf.Parse(File.ReadAllText(f));
            var apps = AppsNode(root, true)!;
            var app = apps.GetOrAddChild(appId);
            if (string.IsNullOrWhiteSpace(options)) app.Remove("LaunchOptions"); else app.Set("LaunchOptions", options.Trim());
            File.Copy(f, f + ".resetexplode.bak", true); // cópia de segurança do arquivo original
            File.WriteAllText(f, Vdf.Serialize(root), new System.Text.UTF8Encoding(false));
            return null;
        }
        catch (Exception ex) { return L.F("Não consegui gravar: {0}", ex.Message); }
    }

    /// <summary>Pede à Steam para fechar (Windows: steam.exe -shutdown; Linux: steam -shutdown) e espera até 25 s.</summary>
    public static async Task<bool> ShutdownAsync()
    {
        string? steam = SteamPath();
        if (steam == null) return false;
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(Path.Combine(steam, "steam.exe"), "-shutdown") { UseShellExecute = true });
            else
                Process.Start(LinuxShutdownCommand(steam))?.Dispose();
        }
        catch { }
        for (int i = 0; i < 50 && IsRunning; i++) await Task.Delay(500);
        return !IsRunning;
    }

    /// <summary>
    /// Linux: "steam -shutdown" fala com a Steam aberta pelo pipe dela e sai. Flatpak: "flatpak run com.valvesoftware.Steam -shutdown".
    /// Nativa: o "steam" do PATH (pacote da distro), senão o steam.sh da própria instalação.
    /// </summary>
    private static ProcessStartInfo LinuxShutdownCommand(string steamPath)
    {
        ProcessStartInfo psi;
        if (IsFlatpakSteam(steamPath))
            psi = new ProcessStartInfo("flatpak", "run com.valvesoftware.Steam -shutdown");
        else
        {
            string? inPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
                .Select(d => Path.Combine(d, "steam")).FirstOrDefault(File.Exists);
            string sh = Path.Combine(steamPath, "steam.sh");
            psi = new ProcessStartInfo(inPath ?? (File.Exists(sh) ? sh : "steam"), "-shutdown");
        }
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = psi.RedirectStandardError = false;
        return psi;
    }
}
