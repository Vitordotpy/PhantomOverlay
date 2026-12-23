using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PhantomOverlay;

/// <summary>
/// Pastas e programas usados para instalar e configurar o MangoHud. Tudo vem daqui (e não direto do ambiente) para os
/// testes rodarem com HOME/XDG falsos e um "flatpak" falso, sem tocar nos arquivos de verdade.
/// </summary>
/// <param name="Home">Pasta pessoal.</param>
/// <param name="ConfigHome">$XDG_CONFIG_HOME (ou ~/.config): onde fica MangoHud/MangoHud.conf.</param>
/// <param name="DataHome">$XDG_DATA_HOME (ou ~/.local/share): log, camada própria e vulkan/implicit_layer.d do usuário.</param>
/// <param name="Flatpak">Programa flatpak (caminho completo ou nome no PATH).</param>
/// <param name="PathEnv">PATH onde procurar o "mangohud" do sistema; null = o do processo mais as pastas padrão.</param>
/// <param name="SystemLayerDirs">Pastas de camadas Vulkan implícitas do sistema.</param>
/// <param name="ProcRoot">/proc (para saber se o Heroic está aberto).</param>
public sealed record MangoHudPaths(string Home, string ConfigHome, string DataHome, string Flatpak, string? PathEnv,
                                   IReadOnlyList<string> SystemLayerDirs, string ProcRoot = "/proc")
{
    /// <summary>As pastas deste usuário (as de verdade).</summary>
    public static MangoHudPaths Current()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x && Path.IsPathRooted(x) ? x : Path.Combine(home, ".local", "share");
        return new MangoHudPaths(home, LinuxCmd.ConfigHome, data, LinuxCmd.Which("flatpak") ?? "flatpak", null,
            new[] { "/etc/vulkan/implicit_layer.d", "/usr/local/share/vulkan/implicit_layer.d", "/usr/share/vulkan/implicit_layer.d" });
    }

    /// <summary>Pasta do log (output_folder): a mesma que o MangoHudLog lê (~/.local/share/PhantomOverlay/mangohud).</summary>
    public string LogFolder => Path.Combine(DataHome, "PhantomOverlay", "mangohud");
    /// <summary>Onde a camada própria (MangoHud baixado pelo app) fica, uma subpasta por versão.</summary>
    public string LayerRoot => Path.Combine(DataHome, "PhantomOverlay", "mangohud-layer");
    /// <summary>Camadas Vulkan implícitas do usuário (o carregador Vulkan procura aqui antes de /usr/share).</summary>
    public string UserLayerDir => Path.Combine(DataHome, "vulkan", "implicit_layer.d");
    public string ConfigFile => Path.Combine(ConfigHome, "MangoHud", "MangoHud.conf");
}

/// <summary>MangoHud do sistema (pacote da distribuição ou instalado à mão).</summary>
/// <param name="BinPath">O script "mangohud" no PATH, ou null.</param>
/// <param name="Version">Versão de "mangohud --version", se deu para ler.</param>
/// <param name="LayerFiles">JSONs da camada Vulkan do MangoHud nas pastas do sistema.</param>
public sealed record SystemMangoHud(string? BinPath, Version? Version, IReadOnlyList<string> LayerFiles)
{
    /// <summary>Grava o log durante o jogo (0.7 ou mais novo) e tem o "mangohud" para pôr antes do %command%.</summary>
    public bool Usable => BinPath != null && Version != null && Version >= MangoHudSetup.MinVersion;
    /// <summary>Há um MangoHud antigo (ou de versão desconhecida) que também liga com MANGOHUD=1.</summary>
    public bool OldPresent => !Usable && (BinPath != null || LayerFiles.Count > 0);
}

/// <summary>Um lançador em Flatpak e a extensão do MangoHud dele.</summary>
/// <param name="Branch">Ramo da extensão org.freedesktop.Platform.VulkanLayer que o runtime dele aceita (ex.: 26.08).</param>
public sealed record FlatpakLauncher(string AppId, string? Runtime, string? Branch, bool ExtensionInstalled);

/// <summary>
/// Instalação e configuração automáticas do MangoHud no Linux, de onde vem o FPS (ver MangoHudLog). Sem senha:
///  - lançadores em Flatpak (Heroic, Steam, Lutris, Bottles): a extensão org.freedesktop.Platform.VulkanLayer.MangoHud do
///    Flathub, no ramo do runtime do lançador, instalada com "flatpak install --user";
///  - jogos nativos e a Steam nativa: se não houver MangoHud 0.7+ no sistema, o pacote oficial do MangoHud (GitHub,
///    licença MIT, versão e SHA-256 fixos abaixo) é baixado, conferido e só as bibliotecas e os JSON da camada vão para
///    ~/.local/share/PhantomOverlay/mangohud-layer/&lt;versão&gt;; a camada é registrada como implícita do usuário em
///    ~/.local/share/vulkan/implicit_layer.d com caminho absoluto. Ela liga com MANGOHUD=1, como a original.
///  - configuração por arquivo (~/.config/MangoHud/MangoHud.conf), num bloco delimitado que o app refaz sem tocar no resto:
///    output_folder, autostart_log=1, log_interval=0 e, se o HUD do MangoHud estiver escondido, alpha=0 e background_alpha=0.
///    Não usa no_display: com ele o MangoHud 0.8 não grava o log (testado; ver PR).
/// </summary>
public static class MangoHudSetup
{
    /// <summary>O log CSV durante o jogo só existe a partir da 0.7.</summary>
    public static readonly Version MinVersion = new(0, 7);

    /// <summary>
    /// Versão baixada quando falta MangoHud 0.7+ no sistema. A 0.8.1 é a mais nova cujas bibliotecas pedem só a glibc 2.29:
    /// da 0.8.2 em diante o pacote oficial pede a glibc 2.38, que não existe no Ubuntu 22.04 / Zorin 17 / Mint 21 (2.35)
    /// nem no Steam Linux Runtime 3.0 "sniper" (2.31).
    /// </summary>
    public const string LayerVersion = "0.8.1";
    public const string LayerUrl = "https://github.com/flightlessmango/MangoHud/releases/download/v0.8.1/MangoHud-0.8.1.r0.gfea4292.tar.gz";
    public const string LayerSha256 = "47af9ad333de77452a68f57b1e540f95957a070648ebe2fcca313d320336924e";

    public const string FlatpakExtension = "org.freedesktop.Platform.VulkanLayer.MangoHud";
    public const string FlathubUrl = "https://dl.flathub.org/repo/flathub.flatpakrepo";

    public const string HeroicFlatpak = "com.heroicgameslauncher.hgl", SteamFlatpak = "com.valvesoftware.Steam",
                        LutrisFlatpak = "net.lutris.Lutris", BottlesFlatpak = "com.usebottles.bottles";
    /// <summary>Lançadores em Flatpak que o app conhece.</summary>
    public static readonly string[] FlatpakLaunchers = { HeroicFlatpak, SteamFlatpak, LutrisFlatpak, BottlesFlatpak };

    /// <summary>Nomes dos JSON da camada própria em ~/.local/share/vulkan/implicit_layer.d.</summary>
    public const string LayerJson64 = "PhantomOverlay_MangoHud.x86_64.json", LayerJson32 = "PhantomOverlay_MangoHud.x86.json";

    public const string BlockStart = "# PhantomOverlay: início", BlockEnd = "# PhantomOverlay: fim";

    private static readonly string[] ExtraBinDirs = { "/usr/local/bin", "/usr/bin", "/bin", "/usr/games" };

    // ---------------- Detecção ----------------

    /// <summary>MangoHud do sistema: o "mangohud" do PATH (com a versão) e os JSON da camada nas pastas do sistema.</summary>
    public static SystemMangoHud DetectSystem(MangoHudPaths p)
    {
        string? bin = FindInPath("mangohud", p.PathEnv);
        Version? ver = null;
        if (bin != null)
        {
            try
            {
                var (_, o, e) = LinuxCmd.Run(bin, new[] { "--version" }, 3000);
                ver = ParseVersion(o + "\n" + e);
            }
            catch { }
        }
        var layers = new List<string>();
        foreach (var dir in p.SystemLayerDirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                layers.AddRange(Directory.EnumerateFiles(dir, "*.json").Where(f => Path.GetFileName(f).Contains("mangohud", StringComparison.OrdinalIgnoreCase)));
            }
            catch { }
        }
        return new SystemMangoHud(bin, ver, layers);
    }

    /// <summary>"v0.8.4", "0.6.8" ou "MangoHud 0.7.2-1" viram a versão; null se não houver número.</summary>
    public static Version? ParseVersion(string text)
    {
        var m = Regex.Match(text ?? "", @"v?(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
        return m.Groups[3].Success ? new Version(a, b, int.Parse(m.Groups[3].Value)) : new Version(a, b);
    }

    private static string? FindInPath(string name, string? pathEnv)
    {
        var dirs = (pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).AsEnumerable();
        if (pathEnv == null) dirs = dirs.Concat(ExtraBinDirs);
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

    /// <summary>Pasta da camada própria desta versão.</summary>
    public static string LayerDir(MangoHudPaths p) => Path.Combine(p.LayerRoot, LayerVersion);

    /// <summary>O script "mangohud" da camada própria (para lançadores que pedem um programa, como o Heroic nativo).</summary>
    public static string OwnWrapper(MangoHudPaths p) => Path.Combine(LayerDir(p), "bin", "mangohud");

    /// <summary>A camada própria está instalada e registrada (JSON de 64 bits apontando para uma biblioteca que existe).</summary>
    public static bool OwnLayerInstalled(MangoHudPaths p)
    {
        try
        {
            string json = Path.Combine(p.UserLayerDir, LayerJson64);
            if (!File.Exists(json)) return false;
            string? lib = JsonNode.Parse(File.ReadAllText(json))?["layer"]?["library_path"]?.GetValue<string>();
            return lib != null && File.Exists(lib) && File.Exists(OwnWrapper(p));
        }
        catch { return false; }
    }

    // ---------------- Flatpak ----------------

    /// <summary>Lançadores em Flatpak instalados, com o ramo da extensão e se ela já está instalada. Vazio sem flatpak.</summary>
    public static List<FlatpakLauncher> DetectFlatpak(MangoHudPaths p)
    {
        var list = new List<FlatpakLauncher>();
        var apps = FlatpakLines(p, "list", "--app", "--columns=application");
        if (apps == null) return list;
        var refs = FlatpakLines(p, "list", "--runtime", "--columns=ref") ?? new List<string>();
        foreach (var app in FlatpakLaunchers.Where(apps.Contains))
        {
            string? runtime = FlatpakLines(p, "info", "--show-runtime", app)?.FirstOrDefault();
            string? branch = runtime == null ? null : VulkanLayerBranch(p, runtime);
            list.Add(new FlatpakLauncher(app, runtime, branch, branch != null && HasExtension(refs, branch)));
        }
        return list;
    }

    /// <summary>O lançador em Flatpak, se instalado.</summary>
    public static FlatpakLauncher? DetectFlatpak(MangoHudPaths p, string appId) => DetectFlatpak(p).FirstOrDefault(l => l.AppId == appId);

    /// <summary>A lista de refs ("org.freedesktop.Platform.VulkanLayer.MangoHud/x86_64/26.08") tem a extensão nesse ramo.</summary>
    public static bool HasExtension(IEnumerable<string> refs, string branch)
        => refs.Any(r => r.StartsWith(FlatpakExtension + "/", StringComparison.Ordinal) && r.EndsWith("/" + branch, StringComparison.Ordinal));

    /// <summary>
    /// Ramo da extensão VulkanLayer aceito pelo runtime: o "version" de [Extension org.freedesktop.Platform.VulkanLayer] nos
    /// metadados dele (o GNOME 50, por exemplo, usa a 25.08 do freedesktop). Sem isso, o ramo do org.freedesktop.Platform.
    /// </summary>
    private static string? VulkanLayerBranch(MangoHudPaths p, string runtimeRef)
    {
        var meta = FlatpakLines(p, "info", "--show-metadata", runtimeRef);
        if (meta != null && ParseVulkanLayerBranch(string.Join("\n", meta)) is string b) return b;
        var parts = runtimeRef.Split('/');
        return parts.Length == 3 && parts[0] == "org.freedesktop.Platform" ? parts[2] : null;
    }

    /// <summary>"version = 26.08" (ou o primeiro de "versions = 25.08;24.08") da seção da extensão VulkanLayer.</summary>
    public static string? ParseVulkanLayerBranch(string metadata)
    {
        bool inSection = false;
        foreach (var raw in metadata.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[')) { inSection = line == "[Extension org.freedesktop.Platform.VulkanLayer]"; continue; }
            if (!inSection) continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            string key = line[..eq].Trim(), val = line[(eq + 1)..].Trim();
            if (key is "version" or "versions")
            {
                string first = val.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
                if (first.Length > 0) return first;
            }
        }
        return null;
    }

    /// <summary>Linhas da saída de um comando do flatpak (código 0), ou null se ele não existe ou falhou.</summary>
    private static List<string>? FlatpakLines(MangoHudPaths p, params string[] args)
    {
        try
        {
            var (code, o, _) = LinuxCmd.Run(p.Flatpak, args, 15000);
            if (code != 0) return null;
            return o.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList();
        }
        catch { return null; }
    }

    /// <summary>Instala a extensão do MangoHud no ramo dado, só para este usuário (sem senha). null = deu certo; senão o erro.</summary>
    public static async Task<string?> InstallFlatpakExtensionAsync(MangoHudPaths p, string branch, CancellationToken ct = default)
    {
        try
        {
            var (c1, _, e1) = await LinuxCmd.RunAsync(p.Flatpak, new[] { "remote-add", "--user", "--if-not-exists", "flathub", FlathubUrl }, ct);
            if (c1 != 0) return L.F("O Flatpak não aceitou o Flathub: {0}", LinuxCmd.LastLine(e1));
            var (c2, o2, e2) = await LinuxCmd.RunAsync(p.Flatpak, new[] { "install", "--user", "-y", "--noninteractive", "flathub", $"{FlatpakExtension}//{branch}" }, ct);
            if (c2 != 0) return L.F("A instalação da extensão do MangoHud falhou: {0}", LinuxCmd.LastLine(e2.Length > 0 ? e2 : o2));
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { var msg = L.F("A instalação da extensão do MangoHud falhou: {0}", ex.Message); AppLog.Warn("MangoHud", msg, ex); return msg; }
    }

    /// <summary>
    /// Pelas permissões do Flatpak (saída de "flatpak info --show-permissions"): o lançador enxerga ~/.config/MangoHud
    /// (xdg-config/MangoHud, que o Flatpak também liga na pasta de configurações própria do app, onde o MangoHud procura) e
    /// pode gravar na pasta do log (home, host, xdg-data ou a própria pasta)?
    /// </summary>
    public static (bool Config, bool Data) ParseFlatpakAccess(string permissions)
    {
        var fs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in permissions.Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith("filesystems=", StringComparison.Ordinal)) continue;
            foreach (var item in line["filesystems=".Length..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                bool neg = item.StartsWith('!');
                string v = (neg ? item[1..] : item).Split(':')[0].TrimEnd('/');
                if (neg) fs.Remove(v); else fs.Add(v);
            }
        }
        bool config = fs.Contains("xdg-config/MangoHud") || fs.Contains("xdg-config");
        bool data = new[] { "host", "home", "xdg-data", "xdg-data/PhantomOverlay", "xdg-data/PhantomOverlay/mangohud",
                            "~/.local/share", "~/.local/share/PhantomOverlay", "~/.local/share/PhantomOverlay/mangohud" }.Any(fs.Contains);
        return (config, data);
    }

    /// <summary>
    /// Dá ao lançador em Flatpak o que falta para o FPS (só para este usuário, "flatpak override --user"): ler
    /// ~/.config/MangoHud e gravar na pasta do log. Nada muda se ele já tem acesso. null = ok; senão o erro.
    /// </summary>
    public static async Task<string?> EnsureFlatpakAccessAsync(MangoHudPaths p, string appId, CancellationToken ct = default)
    {
        try
        {
            var (code, o, _) = await LinuxCmd.RunAsync(p.Flatpak, new[] { "info", "--show-permissions", appId }, ct);
            if (code != 0) return null; // sem como saber: segue (o Heroic, por exemplo, já vem com as duas)
            var (config, data) = ParseFlatpakAccess(o);
            if (config && data) return null;
            var args = new List<string> { "override", "--user" };
            if (!config) args.Add("--filesystem=xdg-config/MangoHud:ro");
            if (!data) args.Add("--filesystem=xdg-data/PhantomOverlay/mangohud:create");
            args.Add(appId);
            var (c2, _, e2) = await LinuxCmd.RunAsync(p.Flatpak, args, ct);
            return c2 == 0 ? null : L.F("Não consegui dar acesso ao MangoHud no Flatpak: {0}", LinuxCmd.LastLine(e2));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { var msg = L.F("Não consegui dar acesso ao MangoHud no Flatpak: {0}", ex.Message); AppLog.Warn("MangoHud", msg, ex); return msg; }
    }

    // ---------------- Camada própria (pacote oficial do MangoHud) ----------------

    /// <summary>SHA-256 de um arquivo, em hexadecimal minúsculo.</summary>
    public static string Sha256Of(string file)
    {
        using var fs = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    /// <summary>Baixa o pacote oficial, confere o SHA-256 e instala a camada. progress: 0 a 1 (download). null = ok; senão o erro.</summary>
    public static async Task<string?> DownloadAndInstallLayerAsync(MangoHudPaths p, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string tmp = Path.Combine(p.LayerRoot, $".download-{LayerVersion}.tar.gz");
        try
        {
            Directory.CreateDirectory(p.LayerRoot);
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("PhantomOverlay");
                using var resp = await http.GetAsync(LayerUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(tmp);
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0) progress?.Report(Math.Min(1, (double)done / total));
                }
            }
            return InstallLayerFromArchive(tmp, LayerSha256, p);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { var msg = L.F("Não consegui baixar o MangoHud: {0}", ex.Message); AppLog.Warn("MangoHud", msg, ex); return msg; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Arquivos aproveitados do pacote (caminho dentro do MangoHud-package.tar → caminho na pasta da camada).</summary>
    private static readonly (string From, string To)[] Wanted =
    {
        ("usr/lib/mangohud/lib64/libMangoHud.so", "lib64/libMangoHud.so"),
        ("usr/lib/mangohud/lib64/libMangoHud_opengl.so", "lib64/libMangoHud_opengl.so"),
        ("usr/lib/mangohud/lib64/libMangoHud_shim.so", "lib64/libMangoHud_shim.so"),
        ("usr/lib/mangohud/lib64/libMangoHud_dlsym.so", "lib64/libMangoHud_dlsym.so"),
        ("usr/lib/mangohud/lib32/libMangoHud.so", "lib32/libMangoHud.so"),
        ("usr/lib/mangohud/lib32/libMangoHud_opengl.so", "lib32/libMangoHud_opengl.so"),
        ("usr/lib/mangohud/lib32/libMangoHud_shim.so", "lib32/libMangoHud_shim.so"),
        ("usr/lib/mangohud/lib32/libMangoHud_dlsym.so", "lib32/libMangoHud_dlsym.so"),
        ("usr/share/vulkan/implicit_layer.d/MangoHud.x86_64.json", "MangoHud.x86_64.json"),
        ("usr/share/vulkan/implicit_layer.d/MangoHud.x86.json", "MangoHud.x86.json"),
    };

    /// <summary>
    /// Instala a camada a partir do pacote baixado (MangoHud-x.y.z.tar.gz, com MangoHud/MangoHud-package.tar dentro). O
    /// SHA-256 é conferido ANTES de abrir o pacote; se não bater, nada é extraído. Só os arquivos de <see cref="Wanted"/>
    /// saem (nomes fixos, sem risco de "../"). null = ok; senão o erro.
    /// </summary>
    public static string? InstallLayerFromArchive(string archive, string expectedSha256, MangoHudPaths p)
    {
        string actual;
        try { actual = Sha256Of(archive); }
        catch (Exception ex) { var msg = L.F("Não consegui ler o pacote do MangoHud: {0}", ex.Message); AppLog.Warn("MangoHud", msg, ex); return msg; }
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            return L.F("O pacote do MangoHud baixado não confere (SHA-256 {0}). Nada foi instalado.", actual);

        string dir = LayerDir(p), staging = Path.Combine(p.LayerRoot, $".staging-{LayerVersion}");
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            var got = new HashSet<string>();
            using (var fs = File.OpenRead(archive))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                var outer = new TarReader(gz);
                TarEntry? e;
                while ((e = outer.GetNextEntry()) != null)
                {
                    if (!e.Name.EndsWith("MangoHud-package.tar", StringComparison.Ordinal) || e.DataStream == null) continue;
                    var inner = new TarReader(e.DataStream);
                    TarEntry? f;
                    while ((f = inner.GetNextEntry()) != null)
                    {
                        string name = f.Name.StartsWith("./", StringComparison.Ordinal) ? f.Name[2..] : f.Name;
                        var w = Wanted.FirstOrDefault(x => x.From == name);
                        if (w.From == null || f.DataStream == null || f.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                        string to = Path.Combine(staging, w.To);
                        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                        using (var o = File.Create(to)) f.DataStream.CopyTo(o);
                        got.Add(w.To);
                    }
                    break;
                }
            }
            if (!got.Contains("lib64/libMangoHud.so") || !got.Contains("MangoHud.x86_64.json"))
                return L.T("O pacote do MangoHud não tem a camada Vulkan esperada. Nada foi instalado.");

            File.WriteAllText(Path.Combine(staging, "LICENSE-MangoHud.txt"), LicenseText);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(staging, dir);

            // O script "mangohud" (o mesmo do pacote, com o caminho desta pasta): liga a camada e a parte OpenGL.
            string bin = Path.Combine(dir, "bin");
            Directory.CreateDirectory(bin);
            string wrapper = Path.Combine(bin, "mangohud");
            File.WriteAllText(wrapper, WrapperScript(dir));
            File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                          | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            // Registro da camada implícita do usuário, com caminho absoluto (o resto do JSON original fica igual).
            Directory.CreateDirectory(p.UserLayerDir);
            RegisterLayer(Path.Combine(dir, "MangoHud.x86_64.json"), Path.Combine(dir, "lib64", "libMangoHud.so"), Path.Combine(p.UserLayerDir, LayerJson64));
            if (got.Contains("MangoHud.x86.json") && got.Contains("lib32/libMangoHud.so"))
                RegisterLayer(Path.Combine(dir, "MangoHud.x86.json"), Path.Combine(dir, "lib32", "libMangoHud.so"), Path.Combine(p.UserLayerDir, LayerJson32));
            return null;
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            AppLog.Warn("MangoHud", "Instalação da camada falhou", ex);
            return L.F("Não consegui instalar a camada do MangoHud: {0}", ex.Message);
        }
    }

    private static void RegisterLayer(string originalJson, string library, string target)
    {
        var root = JsonNode.Parse(File.ReadAllText(originalJson))!;
        root["layer"]!["library_path"] = library;
        WriteAtomic(target, root.ToJsonString(JsonOut) + "\n");
    }

    /// <summary>Tira a camada própria (JSON do registro e a pasta). Não mexe em nada do sistema.</summary>
    public static void UninstallLayer(MangoHudPaths p)
    {
        foreach (var j in new[] { LayerJson64, LayerJson32 })
            try { File.Delete(Path.Combine(p.UserLayerDir, j)); } catch { }
        try { if (Directory.Exists(p.LayerRoot)) Directory.Delete(p.LayerRoot, true); } catch { }
    }

    private static string WrapperScript(string dir) => $$"""
        #!/bin/sh
        # mangohud do PhantomOverlay: o script do MangoHud {{LayerVersion}} (licença MIT, ver ../LICENSE-MangoHud.txt) com o caminho
        # da camada baixada pelo app. A camada Vulkan liga com MANGOHUD=1; a parte OpenGL entra pelo LD_PRELOAD (64 bits).
        if [ "$#" -eq 0 ]; then
            echo "Uso: $(basename "$0") <programa>"
            exit 1
        fi
        if [ "$1" = "--version" ]; then
            echo v{{LayerVersion}}
            exit 0
        fi
        if [ "$1" = "--dlsym" ]; then
            shift
        fi
        LIB="{{dir}}/lib64/libMangoHud_shim.so"
        case ":${LD_PRELOAD-}:" in
            (*:"$LIB":*) ;;
            (*) LD_PRELOAD="${LD_PRELOAD:+$LD_PRELOAD:}$LIB" ;;
        esac
        exec env MANGOHUD=1 LD_PRELOAD="$LD_PRELOAD" "$@"

        """;

    /// <summary>Licença do MangoHud (MIT), gravada junto da camada baixada.</summary>
    public const string LicenseText = """
        MangoHud — https://github.com/flightlessmango/MangoHud
        Baixado pelo PhantomOverlay do pacote oficial de release (sem modificações nas bibliotecas).

        MIT License

        Copyright (c) 2020 flightlessmango

        Permission is hereby granted, free of charge, to any person obtaining a copy
        of this software and associated documentation files (the "Software"), to deal
        in the Software without restriction, including without limitation the rights
        to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
        copies of the Software, and to permit persons to whom the Software is
        furnished to do so, subject to the following conditions:

        The above copyright notice and this permission notice shall be included in all
        copies or substantial portions of the Software.

        THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
        IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
        FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
        AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
        LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
        OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
        SOFTWARE.

        """;

    // ---------------- MangoHud.conf ----------------

    /// <summary>O bloco do app no MangoHud.conf. showHud=false esconde o HUD do MangoHud (transparente) e deixa o log.</summary>
    public static string BuildBlock(string logFolder, bool showHud, IEnumerable<string>? userBlacklist = null)
    {
        var sb = new StringBuilder();
        sb.Append(BlockStart).Append(" (feito pelo PhantomOverlay: o que fica entre estas duas linhas é refeito por ele)\n");
        sb.Append("output_folder=").Append(logFolder).Append('\n');
        sb.Append("autostart_log=1\n");
        sb.Append("log_interval=0\n");
        // Com no_display o MangoHud não grava o log: o HUD fica invisível (texto e fundo transparentes) em vez de desligado.
        sb.Append("no_display=0\n");
        if (!showHud) sb.Append("alpha=0\nbackground_alpha=0\n");
        // Launchers (navegadores embutidos, muitos de 32 bits) travam ou quebram com o MangoHud dentro, e o Heroic/Steam
        // ligam o MangoHud em tudo o que o jogo abre. A lista do MangoHud não pega estes. Os do usuário (fora do bloco)
        // entram junto: no MangoHud a última linha "blacklist=" vence.
        var bl = LauncherBlacklist.Concat(userBlacklist ?? Enumerable.Empty<string>())
                                  .Distinct(StringComparer.OrdinalIgnoreCase);
        sb.Append("blacklist=").Append(string.Join(",", bl)).Append('\n');
        sb.Append(BlockEnd).Append('\n');
        return sb.ToString();
    }

    /// <summary>Processos em que o MangoHud não entra: launchers e auxiliares, não o jogo (o FPS é do jogo).</summary>
    public static readonly string[] LauncherBlacklist =
    {
        // Black Desert (Pearl Abyss): o launcher é um CEF de 32 bits e fica travado no carregamento com o MangoHud.
        "BlackDesertLauncher.exe", "BlackDesertPatcher32.pae", "BlackDesertPatcher.exe",
        // Ubisoft, Rockstar, Battle.net, GOG, EA, Riot, Epic (auxiliares que a lista do MangoHud não tem)
        "UbisoftConnect.exe", "UplayWebCore.exe", "upc.exe", "UplayService.exe",
        "Launcher.exe", "LauncherPatcher.exe", "SocialClubHelper.exe", "RockstarService.exe", "PlayGTAV.exe", "GTAVLauncher.exe",
        "Battle.net.exe", "Agent.exe", "GalaxyClient.exe", "GalaxyClient Helper.exe", "GalaxyCommunication.exe",
        "EABackgroundService.exe", "EAConnect_microsoft.exe", "RiotClientServices.exe", "RiotClientUx.exe", "RiotClientUxRender.exe",
        "EpicWebHelper.exe", "UnrealCEFSubProcess.exe",
        // Navegadores embutidos genéricos e verificadores de pré-requisitos
        "CefSharp.BrowserSubprocess.exe", "QtWebEngineProcess.exe", "QtWebEngineProcess", "msedgewebview2.exe",
        "CrashReportClient.exe", "crashpad_handler.exe", "UnityCrashHandler64.exe", "UnityCrashHandler32.exe",
    };

    /// <summary>Os itens de "blacklist=" do usuário (fora do bloco do app), para não perdê-los: a linha do bloco vence.</summary>
    public static List<string> UserBlacklist(string? text) =>
        RemoveBlock(text ?? "").Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith("blacklist", StringComparison.Ordinal) && l.Contains('='))
            .Where(l => l[..l.IndexOf('=')].Trim() == "blacklist")
            .SelectMany(l => l[(l.IndexOf('=') + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();

    /// <summary>
    /// Tira o bloco do app (se houver) e põe o novo no FIM do arquivo: no MangoHud a última linha de cada opção vale, então
    /// o bloco vence o que o usuário tiver antes sem apagar nada dele.
    /// </summary>
    public static string ApplyBlock(string? existing, string block)
    {
        string rest = RemoveBlock(existing ?? "").TrimEnd('\n', '\r', ' ', '\t');
        return rest.Length == 0 ? block : rest + "\n\n" + block;
    }

    /// <summary>O arquivo sem o bloco do app (linhas do início ao fim, inclusive). Sem a linha de fim, só a de início sai.</summary>
    public static string RemoveBlock(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        while (true)
        {
            int s = lines.FindIndex(l => l.TrimStart().StartsWith(BlockStart, StringComparison.Ordinal));
            if (s < 0) break;
            int e = lines.FindIndex(s + 1, l => l.TrimStart().StartsWith(BlockEnd, StringComparison.Ordinal));
            lines.RemoveRange(s, (e < 0 ? s : e) - s + 1);
        }
        return string.Join("\n", lines);
    }

    /// <summary>O bloco do app está no MangoHud.conf (com esta pasta de log e o HUD como pedido)?</summary>
    public static bool ConfigReady(MangoHudPaths p, bool showHud)
    {
        try { return File.Exists(p.ConfigFile) && File.ReadAllText(p.ConfigFile).Replace("\r\n", "\n") is var t && t.Contains(BuildBlock(p.LogFolder, showHud, UserBlacklist(t))); }
        catch { return false; }
    }

    /// <summary>
    /// Grava (ou atualiza) o bloco no MangoHud.conf e cria a pasta do log. Na primeira alteração de um arquivo que já existia,
    /// guarda uma cópia (MangoHud.conf.phantomoverlay.bak). Sem mudança, não regrava. null = ok; senão o erro.
    /// </summary>
    public static string? WriteConfig(MangoHudPaths p, bool showHud)
    {
        try
        {
            Directory.CreateDirectory(p.LogFolder); // o MangoHud não cria a pasta do log
            string file = p.ConfigFile;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string? old = File.Exists(file) ? File.ReadAllText(file) : null;
            string next = ApplyBlock(old, BuildBlock(p.LogFolder, showHud, UserBlacklist(old?.Replace("\r\n", "\n"))));
            if (old == next) return null;
            string bak = file + ".phantomoverlay.bak";
            if (old != null && old.Trim().Length > 0 && !File.Exists(bak)) File.Copy(file, bak);
            WriteAtomic(file, next);
            return null;
        }
        catch (Exception ex) { var msg = L.F("Não consegui gravar a configuração do MangoHud: {0}", ex.Message); AppLog.Warn("MangoHud", msg, ex); return msg; }
    }

    // ---------------- Comum ----------------

    internal static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Grava num temporário ao lado e troca de nome (o arquivo nunca fica pela metade). Se o arquivo é um link (ex.: um
    /// MangoHud.conf que aponta para uma pasta de dotfiles), grava no destino dele e o link continua.
    /// </summary>
    internal static void WriteAtomic(string file, string text)
    {
        try { if (new FileInfo(file).ResolveLinkTarget(true) is { } target) file = target.FullName; } catch { }
        string tmp = file + ".phantomoverlay.tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, file, true);
    }
}
