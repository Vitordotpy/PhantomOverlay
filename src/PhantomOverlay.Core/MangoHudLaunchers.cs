using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhantomOverlay;

/// <summary>Por onde o jogo foi aberto (decide onde ligar o MangoHud).</summary>
public enum FpsLauncher { Other, SteamNative, SteamFlatpak, HeroicNative, HeroicFlatpak, Lutris, Bottles }

/// <summary>Jogo em que o FPS vai ser ligado: o lançador e o que identifica o jogo nele.</summary>
/// <param name="Name">Nome para mostrar (o da Biblioteca ou o do executável).</param>
/// <param name="HeroicAppName">Heroic: o appName (HEROIC_APP_NAME do jogo), se o ambiente tinha.</param>
/// <param name="WinePrefix">WINEPREFIX do processo (Heroic: para achar o jogo pelo prefixo).</param>
/// <param name="Path">Caminho do jogo (executável ou pasta) visto pela detecção.</param>
public sealed record FpsGame(FpsLauncher Launcher, string Name, string? SteamAppId, string? HeroicAppName, string? WinePrefix, string? Path)
{
    public bool IsSteam => Launcher is FpsLauncher.SteamNative or FpsLauncher.SteamFlatpak;
    public bool IsHeroic => Launcher is FpsLauncher.HeroicNative or FpsLauncher.HeroicFlatpak;
    /// <summary>O app sabe ligar o FPS sozinho neste lançador.</summary>
    public bool Supported => IsSteam || IsHeroic;
    /// <summary>O lançador roda em Flatpak (o MangoHud vem da extensão do Flathub).</summary>
    public bool Flatpak => Launcher is FpsLauncher.SteamFlatpak or FpsLauncher.HeroicFlatpak or FpsLauncher.Bottles
                           || (Launcher == FpsLauncher.Lutris && FlatpakId == MangoHudSetup.LutrisFlatpak);
    /// <summary>Id do Flatpak do lançador (ou null se nativo).</summary>
    public string? FlatpakId { get; init; }
}

/// <summary>Ligar e desligar o MangoHud em cada lançador: Steam (opções de inicialização) e Heroic (JSON do jogo).</summary>
public static class MangoHudLaunchers
{
    // ---------------- Qual lançador ----------------

    /// <summary>Descobre o lançador pelo ambiente do processo do jogo (/proc/PID/environ) e pela detecção.</summary>
    public static FpsGame Identify(LinuxGames.Game g, IReadOnlyDictionary<string, string> env, string? displayName = null)
    {
        string name = displayName ?? g.Name;
        env.TryGetValue("FLATPAK_ID", out var fid);
        env.TryGetValue("WINEPREFIX", out var prefix);
        env.TryGetValue("HEROIC_APP_NAME", out var heroicApp);
        if (fid == MangoHudSetup.HeroicFlatpak || heroicApp is { Length: > 0 } || env.ContainsKey("HEROIC_APP_RUNNER"))
            return new FpsGame(fid == MangoHudSetup.HeroicFlatpak ? FpsLauncher.HeroicFlatpak : FpsLauncher.HeroicNative, name, null,
                heroicApp is { Length: > 0 } ? heroicApp : null, prefix, g.Path) { FlatpakId = fid == MangoHudSetup.HeroicFlatpak ? fid : null };
        if (g.SteamAppId != null && !env.ContainsKey("UMU_ID"))
            return new FpsGame(fid == MangoHudSetup.SteamFlatpak ? FpsLauncher.SteamFlatpak : FpsLauncher.SteamNative, name, g.SteamAppId, null, prefix, g.Path)
                { FlatpakId = fid == MangoHudSetup.SteamFlatpak ? fid : null };
        if (env.ContainsKey("LUTRIS_GAME_UUID") || fid == MangoHudSetup.LutrisFlatpak)
            return new FpsGame(FpsLauncher.Lutris, name, null, null, prefix, g.Path) { FlatpakId = fid == MangoHudSetup.LutrisFlatpak ? fid : null };
        if (fid == MangoHudSetup.BottlesFlatpak || env.ContainsKey("BOTTLE_NAME"))
            return new FpsGame(FpsLauncher.Bottles, name, null, null, prefix, g.Path) { FlatpakId = MangoHudSetup.BottlesFlatpak };
        return new FpsGame(FpsLauncher.Other, name, null, null, prefix, g.Path);
    }

    // ---------------- Steam: opções de inicialização ----------------

    private const string Command = "%command%";
    private static readonly System.Text.RegularExpressions.Regex EnvAssign = new(@"^[A-Za-z_][A-Za-z0-9_]*=");

    private static bool IsWrapper(string token)
    {
        string v = Gamescope.Unquote(token);
        return v == "mangohud" || v.EndsWith("/mangohud", StringComparison.Ordinal);
    }

    private static bool IsEnv(string token, string name) => Gamescope.Unquote(token).StartsWith(name + "=", StringComparison.Ordinal);

    /// <summary>MANGOHUD_CONFIG antigo do próprio app (a linha que a tela Overlay mandava copiar): sai, o arquivo vale.</summary>
    private static bool IsOurOldConfig(string token, string logFolder)
        => IsEnv(token, "MANGOHUD_CONFIG") && Gamescope.Unquote(token).Contains("output_folder=" + logFolder, StringComparison.Ordinal);

    /// <summary>
    /// Tira o que liga o MangoHud antes do %command%: o "mangohud" (e um "--dlsym" logo depois), MANGOHUD=... e o
    /// MANGOHUD_CONFIG antigo do app. Devolve as palavras e a posição do %command% (sem %command%, ele é posto no início).
    /// </summary>
    private static (List<string> Toks, int Cmd) Strip(string? existing, string logFolder)
    {
        var toks = Gamescope.Tokenize(existing);
        int cmd = toks.FindIndex(t => Gamescope.Unquote(t) == Command);
        if (cmd < 0) { toks.Insert(0, Command); cmd = 0; } // sem %command%, tudo era argumento do jogo
        var outList = new List<string>();
        for (int i = 0; i < toks.Count; i++)
        {
            if (i < cmd)
            {
                if (IsWrapper(toks[i]))
                {
                    if (i + 1 < cmd && Gamescope.Unquote(toks[i + 1]) == "--dlsym") i++;
                    continue;
                }
                if (IsEnv(toks[i], "MANGOHUD") || IsOurOldConfig(toks[i], logFolder)) continue;
            }
            outList.Add(toks[i]);
        }
        return (outList, outList.FindIndex(t => Gamescope.Unquote(t) == Command));
    }

    /// <summary>
    /// Liga o MangoHud nas opções da Steam sem perder o resto (gamescope, variáveis, argumentos) e sem duplicar:
    ///   wrapper=false (camada implícita: a própria do app ou a extensão do Flatpak) → "MANGOHUD=1" depois das variáveis do começo;
    ///   wrapper=true  (MangoHud 0.7+ do sistema) → "mangohud" logo antes do %command% (dentro do gamescope, depois do "--").
    ///   ""                                         → "MANGOHUD=1 %command%"
    ///   "-novid"                                   → "MANGOHUD=1 %command% -novid"
    ///   "gamescope -f -- mangohud %command%"       → "MANGOHUD=1 gamescope -f -- %command%"   (o gamescope está na lista de exclusão do MangoHud)
    /// </summary>
    public static string MergeSteamOptions(string? existing, bool wrapper, string logFolder)
    {
        var (toks, cmd) = Strip(existing, logFolder);
        if (wrapper) toks.Insert(cmd, "mangohud");
        else
        {
            int env = 0;
            while (env < cmd && EnvAssign.IsMatch(toks[env])) env++;
            toks.Insert(env, "MANGOHUD=1");
        }
        return string.Join(" ", toks);
    }

    /// <summary>Tira o MangoHud das opções da Steam. Se sobrar só "%command% args", devolve "args"; só "%command%", devolve "".</summary>
    public static string RemoveFromSteamOptions(string? existing, string logFolder)
    {
        if (!SteamOptionsHaveMangoHud(existing, logFolder)) return existing?.Trim() ?? "";
        var (toks, cmd) = Strip(existing, logFolder);
        if (cmd == 0) toks.RemoveAt(0);
        return string.Join(" ", toks);
    }

    /// <summary>As opções da Steam já ligam o MangoHud ("mangohud" ou MANGOHUD=1 antes do %command%).</summary>
    public static bool SteamOptionsHaveMangoHud(string? existing, string logFolder)
    {
        var toks = Gamescope.Tokenize(existing);
        int cmd = toks.FindIndex(t => Gamescope.Unquote(t) == Command);
        if (cmd < 0) return false;
        return toks.Take(cmd).Any(t => IsWrapper(t) || Gamescope.Unquote(t) == "MANGOHUD=1" || IsOurOldConfig(t, logFolder));
    }

    // ---------------- Heroic: GamesConfig/<appName>.json ----------------

    /// <summary>Pasta de dados do Heroic: Flatpak (~/.var/app/com.heroicgameslauncher.hgl/config/heroic) ou nativo (~/.config/heroic).</summary>
    public static string HeroicDir(MangoHudPaths p, bool flatpak)
        => flatpak ? Path.Combine(p.Home, ".var", "app", MangoHudSetup.HeroicFlatpak, "config", "heroic") : Path.Combine(p.ConfigHome, "heroic");

    /// <summary>O Heroic está aberto (algum processo "heroic" em /proc)? Ele guarda as configurações na memória e pode regravar o arquivo.</summary>
    public static bool HeroicRunning(MangoHudPaths p)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(p.ProcRoot))
            {
                if (!int.TryParse(Path.GetFileName(dir), out _)) continue;
                try { if (File.ReadAllText(Path.Combine(dir, "comm")).Trim() == "heroic") return true; } catch { }
            }
        }
        catch { }
        return false;
    }

    /// <summary>Prefixo do Wine comparável: sem "/" no fim e sem o "/pfx" que o Proton acrescenta; "~" vira a pasta pessoal.</summary>
    public static string NormalizePrefix(string prefix, string home)
    {
        string s = prefix.Trim();
        if (s == "~" || s.StartsWith("~/", StringComparison.Ordinal)) s = home + s[1..];
        s = s.TrimEnd('/');
        if (s.EndsWith("/pfx", StringComparison.Ordinal)) s = s[..^4];
        return s;
    }

    /// <summary>Jogos que o Heroic tem instalados: appName → (título, pasta de instalação), de todas as lojas que deu para ler.</summary>
    public static Dictionary<string, (string? Title, string? Folder)> HeroicLibrary(string heroicDir)
    {
        var d = new Dictionary<string, (string?, string?)>();
        static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        void Add(string? app, string? title, string? folder) { if (app is { Length: > 0 } && !d.ContainsKey(app)) d[app] = (title, folder); }
        JsonNode? Read(params string[] rel)
        {
            try { string f = Path.Combine(new[] { heroicDir }.Concat(rel).ToArray()); return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) : null; }
            catch { return null; }
        }
        // Programas e jogos adicionados à mão (sideload): { "games": [ { app_name, title, folder_name, install: { executable } } ] }
        if (Read("sideload_apps", "library.json")?["games"] is JsonArray side)
            foreach (var g in side)
                Add(S(g?["app_name"]), S(g?["title"]), S(g?["folder_name"]) ?? (S(g?["install"]?["executable"]) is string exe ? Path.GetDirectoryName(exe) : null));
        // Epic (legendary): { appName: { title, install_path } }
        if (Read("legendaryConfig", "legendary", "installed.json") is JsonObject epic)
            foreach (var (k, v) in epic) Add(k, S(v?["title"]), S(v?["install_path"]));
        // GOG: { "installed": [ { appName, install_path } ] }
        if (Read("gog_store", "installed.json")?["installed"] is JsonArray gog)
            foreach (var g in gog) Add(S(g?["appName"]), null, S(g?["install_path"]));
        // Amazon (nile): { "installed": [ { id, path } ] }
        if (Read("nile_store", "installed.json")?["installed"] is JsonArray nile)
            foreach (var g in nile) Add(S(g?["id"]), null, S(g?["path"]));
        return d;
    }

    /// <summary>
    /// appName do jogo no Heroic: o HEROIC_APP_NAME (se veio no ambiente e há configuração para ele); senão o GamesConfig cujo
    /// "winePrefix" é o WINEPREFIX do processo (sem o "/pfx" do Proton). Vários com o mesmo prefixo: o que está na
    /// biblioteca do Heroic (de preferência o da pasta do jogo), depois o mais recente. Sem prefixo que bata: o jogo da
    /// biblioteca cuja pasta contém o caminho do jogo. null = não achou.
    /// </summary>
    public static string? FindHeroicApp(string heroicDir, string home, string? appNameEnv, string? winePrefix, string? gamePath)
    {
        string cfgDir = Path.Combine(heroicDir, "GamesConfig");
        if (appNameEnv is { Length: > 0 } && File.Exists(Path.Combine(cfgDir, appNameEnv + ".json"))) return appNameEnv;
        var lib = HeroicLibrary(heroicDir);
        bool InFolder(string app) => gamePath != null && lib.TryGetValue(app, out var e) && e.Folder is { Length: > 0 } f
                                     && (gamePath + "/").StartsWith(f.TrimEnd('/') + "/", StringComparison.Ordinal);
        var cands = new List<(string App, DateTime At)>();
        if (winePrefix is { Length: > 0 } && Directory.Exists(cfgDir))
        {
            string want = NormalizePrefix(winePrefix, home);
            foreach (var f in Directory.EnumerateFiles(cfgDir, "*.json"))
            {
                string app = Path.GetFileNameWithoutExtension(f);
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(f))?[app]?["winePrefix"] is JsonValue v && v.TryGetValue<string>(out var pre)
                        && NormalizePrefix(pre, home) == want)
                        cands.Add((app, File.GetLastWriteTimeUtc(f)));
                }
                catch { }
            }
        }
        if (cands.Count > 0)
            return cands.OrderByDescending(c => InFolder(c.App)).ThenByDescending(c => lib.ContainsKey(c.App)).ThenByDescending(c => c.At).First().App;
        return lib.Keys.FirstOrDefault(InFolder) ?? (appNameEnv is { Length: > 0 } && lib.ContainsKey(appNameEnv) ? appNameEnv : null);
    }

    /// <summary>Título do jogo na biblioteca do Heroic (ou null).</summary>
    public static string? HeroicTitle(string heroicDir, string appName)
        => HeroicLibrary(heroicDir).TryGetValue(appName, out var e) ? e.Title : null;

    private static bool IsOurWrapper(JsonNode? w, string? wrapperExe)
        => w?["exe"] is JsonValue v && v.TryGetValue<string>(out var exe)
           && (exe == wrapperExe || exe.Contains("/PhantomOverlay/mangohud-layer/", StringComparison.Ordinal));

    /// <summary>
    /// O MangoHud está ligado no jogo do Heroic pelo jeito do app (variável MANGOHUD=1)? null = sem configuração.
    /// "showMangohud" sozinho não conta: é o jeito que trava launchers (ver SetHeroicMangoHud), e o botão troca.
    /// </summary>
    public static bool? HeroicMangoHudOn(string heroicDir, string appName)
    {
        try
        {
            string f = Path.Combine(heroicDir, "GamesConfig", appName + ".json");
            if (!File.Exists(f)) return null;
            var game = JsonNode.Parse(File.ReadAllText(f))?[appName];
            if (game == null) return null;
            bool show = game["showMangohud"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            return !show && game["enviromentOptions"] is JsonArray env && env.Any(IsOurEnv);
        }
        catch { return null; }
    }

    private static bool IsOurEnv(JsonNode? e)
        => e?["key"] is JsonValue k && k.TryGetValue<string>(out var key) && key == "MANGOHUD";

    /// <summary>
    /// Liga ou desliga o MangoHud no GamesConfig/&lt;appName&gt;.json do Heroic, mexendo só nisso e preservando o resto do JSON.
    /// Liga pela variável MANGOHUD=1 ("enviromentOptions", com o erro de grafia do próprio Heroic), que acende só a camada
    /// Vulkan (extensão do Flatpak, MangoHud do sistema ou a camada própria) e respeita a "blacklist" do MangoHud.conf.
    /// NÃO usa "showMangohud": com ele o Heroic roda "mangohud --dlsym", que injeta a parte OpenGL em tudo o que o jogo abre;
    /// o launcher do Black Desert (CEF de 32 bits) fica travado para sempre no ícone de carregamento.
    /// Também tira o "showMangohud" e o "mangohud" nos wrappers que a v0.27.0 punha. Antes da primeira alteração, guarda uma
    /// cópia (.phantomoverlay.bak). null = ok; senão o erro.
    /// </summary>
    public static string? SetHeroicMangoHud(string heroicDir, string appName, bool on)
    {
        string f = Path.Combine(heroicDir, "GamesConfig", appName + ".json");
        try
        {
            if (!File.Exists(f)) return L.T("O Heroic ainda não tem configurações para este jogo: abra as configurações do jogo no Heroic uma vez e tente de novo.");
            string text = File.ReadAllText(f);
            if (JsonNode.Parse(text) is not JsonObject root) return L.T("O arquivo de configurações do jogo no Heroic não é um JSON válido. Nada foi alterado.");
            if (root[appName] is not JsonObject game) root[appName] = game = new JsonObject();

            if (game["wrapperOptions"] is JsonArray wrappers)
                for (int i = wrappers.Count - 1; i >= 0; i--)
                    if (IsOurWrapper(wrappers[i], null)) wrappers.RemoveAt(i);
            if (game.ContainsKey("showMangohud")) game["showMangohud"] = false;

            var env = game["enviromentOptions"] as JsonArray;
            if (env != null)
                for (int i = env.Count - 1; i >= 0; i--)
                    if (IsOurEnv(env[i])) env.RemoveAt(i);
            if (on)
            {
                if (env == null) game["enviromentOptions"] = env = new JsonArray();
                env.Add(new JsonObject { ["key"] = "MANGOHUD", ["value"] = "1" });
            }

            string next = root.ToJsonString(new JsonSerializerOptions(MangoHudSetup.JsonOut) { IndentSize = 2 }) + "\n";
            if (next == text) return null;
            string bak = f + ".phantomoverlay.bak";
            if (!File.Exists(bak)) File.Copy(f, bak);
            MangoHudSetup.WriteAtomic(f, next);
            return null;
        }
        catch (Exception ex) { return L.F("Não consegui gravar a configuração do Heroic: {0}", ex.Message); }
    }
}

/// <summary>Como está o FPS para um jogo: o MangoHud que ele vai usar, o arquivo de configuração e se o lançador já liga.</summary>
/// <param name="Ready">O MangoHud que este jogo usa está instalado (extensão do Flatpak, MangoHud 0.7+ do sistema ou a camada própria).</param>
/// <param name="GameOn">O lançador já liga o MangoHud neste jogo (null = não deu para saber).</param>
public sealed record FpsStatus(SystemMangoHud System, bool OwnLayer, FlatpakLauncher? Flatpak, bool Ready, bool ConfigOk, bool? GameOn, string? HeroicApp);

/// <summary>"ATIVAR FPS NESTE JOGO" de ponta a ponta: instala o que faltar, configura e liga no lançador.</summary>
public static class FpsSetup
{
    /// <summary>Estado atual (roda programas: chamar fora da thread da interface).</summary>
    public static FpsStatus Status(MangoHudPaths p, FpsGame? g, bool showHud)
    {
        var sys = MangoHudSetup.DetectSystem(p);
        bool own = MangoHudSetup.OwnLayerInstalled(p);
        FlatpakLauncher? fl = g?.FlatpakId is string id ? MangoHudSetup.DetectFlatpak(p, id) : null;
        bool ready = g?.Flatpak == true ? fl?.ExtensionInstalled == true : sys.Usable || own;
        bool? on = null;
        string? heroicApp = null;
        if (g != null)
        {
            if (g.IsSteam && g.SteamAppId != null)
                on = MangoHudLaunchers.SteamOptionsHaveMangoHud(SteamInfo.GetLaunchOptions(g.SteamAppId), p.LogFolder);
            else if (g.IsHeroic)
            {
                string dir = MangoHudLaunchers.HeroicDir(p, g.Launcher == FpsLauncher.HeroicFlatpak);
                heroicApp = MangoHudLaunchers.FindHeroicApp(dir, p.Home, g.HeroicAppName, g.WinePrefix, g.Path);
                if (heroicApp != null) on = MangoHudLaunchers.HeroicMangoHudOn(dir, heroicApp);
            }
        }
        return new FpsStatus(sys, own, fl, ready, MangoHudSetup.ConfigReady(p, showHud), on, heroicApp);
    }

    /// <summary>
    /// Instala o que faltar, grava o MangoHud.conf e liga o MangoHud no lançador. A Steam e o Heroic precisam estar fechados
    /// (quem chama pergunta e fecha antes). status recebe cada etapa já traduzida. null = deu certo; senão o erro.
    /// </summary>
    public static async Task<string?> EnableAsync(MangoHudPaths p, FpsGame g, bool showHud, IProgress<string>? status = null, CancellationToken ct = default)
    {
        if (!g.Supported) return L.T("O app ainda não sabe ligar o FPS neste lançador sozinho. Veja Avançado, mais abaixo.");
        var sys = MangoHudSetup.DetectSystem(p);

        // 1. O MangoHud que o jogo vai carregar.
        if (g.Flatpak)
        {
            status?.Report(L.T("Procurando o runtime do lançador no Flatpak…"));
            var fl = await Task.Run(() => MangoHudSetup.DetectFlatpak(p, g.FlatpakId!), ct);
            if (fl?.Branch == null) return L.F("Não achei o {0} no Flatpak deste usuário.", g.FlatpakId!);
            if (!fl.ExtensionInstalled)
            {
                status?.Report(L.F("Instalando a extensão do MangoHud do Flathub (ramo {0})…", fl.Branch));
                if (await MangoHudSetup.InstallFlatpakExtensionAsync(p, fl.Branch, ct) is string err) return err;
            }
            status?.Report(L.T("Conferindo as permissões do lançador…"));
            if (await MangoHudSetup.EnsureFlatpakAccessAsync(p, g.FlatpakId!, ct) is string err2) return err2;
        }
        else if (!sys.Usable)
        {
            if (!MangoHudSetup.OwnLayerInstalled(p))
            {
                status?.Report(L.F("Baixando o MangoHud {0} (GitHub, ~9 MB)…", MangoHudSetup.LayerVersion));
                if (await MangoHudSetup.DownloadAndInstallLayerAsync(p, null, ct) is string err) return err;
            }
        }

        // 2. Configuração por arquivo (log na pasta do app, HUD do MangoHud escondido ou não).
        status?.Report(L.T("Gravando a configuração do MangoHud…"));
        if (MangoHudSetup.WriteConfig(p, showHud) is string cfgErr) return cfgErr;

        // 3. O lançador.
        if (g.IsSteam)
        {
            status?.Report(L.T("Gravando as opções de inicialização na Steam…"));
            string? cur = SteamInfo.GetLaunchOptions(g.SteamAppId!);
            string opts = MangoHudLaunchers.MergeSteamOptions(cur, false, p.LogFolder); // MANGOHUD=1: só a camada Vulkan (o "mangohud" injeta OpenGL em launchers)
            return SteamInfo.SetLaunchOptions(g.SteamAppId!, opts);
        }
        status?.Report(L.T("Ligando o MangoHud no Heroic…"));
        string dir = MangoHudLaunchers.HeroicDir(p, g.Launcher == FpsLauncher.HeroicFlatpak);
        string? app = MangoHudLaunchers.FindHeroicApp(dir, p.Home, g.HeroicAppName, g.WinePrefix, g.Path);
        if (app == null) return L.T("Não achei este jogo nas configurações do Heroic. Abra as configurações do jogo no Heroic uma vez e tente de novo.");
        return MangoHudLaunchers.SetHeroicMangoHud(dir, app, true);
    }

    /// <summary>Desliga o MangoHud no lançador deste jogo (o que foi instalado e o MangoHud.conf ficam). null = ok; senão o erro.</summary>
    public static string? Disable(MangoHudPaths p, FpsGame g)
    {
        if (g.IsSteam)
        {
            string? cur = SteamInfo.GetLaunchOptions(g.SteamAppId!);
            if (!MangoHudLaunchers.SteamOptionsHaveMangoHud(cur, p.LogFolder)) return null;
            return SteamInfo.SetLaunchOptions(g.SteamAppId!, MangoHudLaunchers.RemoveFromSteamOptions(cur, p.LogFolder));
        }
        if (g.IsHeroic)
        {
            string dir = MangoHudLaunchers.HeroicDir(p, g.Launcher == FpsLauncher.HeroicFlatpak);
            string? app = MangoHudLaunchers.FindHeroicApp(dir, p.Home, g.HeroicAppName, g.WinePrefix, g.Path);
            return app == null ? L.T("Não achei este jogo nas configurações do Heroic.") : MangoHudLaunchers.SetHeroicMangoHud(dir, app, false);
        }
        return L.T("O app ainda não sabe ligar o FPS neste lançador sozinho. Veja Avançado, mais abaixo.");
    }
}
