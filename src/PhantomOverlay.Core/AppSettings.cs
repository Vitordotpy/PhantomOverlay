using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhantomOverlay.Upscale;

namespace PhantomOverlay;

public sealed record BenchRun(DateTime Date, double? Multi, double? Single, bool Sustained, string Cpu);

/// <summary>Resultado dos benchmarks de jogo (Test = "gpu", "sim" ou "mem"). Score é usado para a barra do histórico.</summary>
public sealed record BenchRecord(DateTime Date, string Test, double Score, string Summary);

/// <summary>Programa extra que abre antes do jogo (ex.: ferramenta de comando/monitoramento) e pode fechar junto com ele.</summary>
public sealed class HelperProgram
{
    public string Path { get; set; } = "";
    public string Args { get; set; } = "";
    public bool CloseWithGame { get; set; } = true;
    public string Display => System.IO.Path.GetFileName(Path) + (string.IsNullOrWhiteSpace(Args) ? "" : " " + Args);
}

/// <summary>Perfil de um jogo na aba JOGOS: desempenho, argumentos de gráficos e programas auxiliares.</summary>
public sealed class GameProfile
{
    public string Priority { get; set; } = "normal";   // normal | above | high
    public bool HighPerfPlan { get; set; }
    public bool GpuHigh { get; set; }
    public bool DisableFso { get; set; }
    public string? ExePath { get; set; }
    public string WinMode { get; set; } = "default";   // default | full | borderless | window
    public string Res { get; set; } = "default";       // default | 1280x720 | 1920x1080 | 2560x1440 | 3840x2160
    public int Hz { get; set; }                        // 0 = não definir
    public string Style { get; set; } = "source";      // source | unity | unreal
    public string Extra { get; set; } = "";
    public List<HelperProgram> Helpers { get; set; } = new();
    /// <summary>Linux: upscaling pelo gamescope (opções da Steam ou, fora da Steam, o JOGAR embrulha o executável).</summary>
    public GamescopeOptions Gamescope { get; set; } = new();
}

/// <summary>Jogo adicionado à mão (qualquer .exe).</summary>
public sealed class CustomGame
{
    public string Name { get; set; } = "";
    public string Exe { get; set; } = "";
    public string Args { get; set; } = "";
}

/// <summary>
/// Configurações em %AppData%\PhantomOverlay (Linux: ~/.config/PhantomOverlay). A chave da API do HowManyFPS nunca vai em
/// texto puro para o settings.json: no Windows é cifrada com DPAPI (só este usuário a lê); no Linux, onde não há DPAPI,
/// fica num arquivo à parte (howmanyfps.key) com permissão 600, só do dono.
/// </summary>
public sealed class AppSettings
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhantomOverlay");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    private static string KeyFile => Path.Combine(Folder, "howmanyfps.key");

    public string? HowManyFpsKeyProtected { get; set; }

    // PHANTOM BENCH: últimos resultados (mais recente primeiro)
    public List<BenchRun> BenchRuns { get; set; } = new();
    public List<BenchRecord> BenchRecords { get; set; } = new();

    // OTIMIZAÇÃO: valores originais dos ajustes do Windows antes da primeira alteração ("<ausente>" = não existia)
    public Dictionary<string, string?> TweakBackup { get; set; } = new();
    /// <summary>ComDB original (reservas de números COM) antes da primeira "liberação".</summary>
    public byte[]? ComDbBackup { get; set; }
    /// <summary>Programas de inicialização removidos, para "Restaurar removidos".</summary>
    public List<StartupBackup> StartupRemoved { get; set; } = new();

    // JOGOS
    public Dictionary<string, GameProfile> GameProfiles { get; set; } = new();
    public List<CustomGame> CustomGames { get; set; } = new();

    // Aparência
    public bool LightTheme { get; set; }

    // Janela e bandeja
    /// <summary>Fechar a janela esconde o app na bandeja em vez de encerrar.</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>Ao iniciar com o sistema, abrir só na bandeja.</summary>
    public bool StartMinimized { get; set; } = true;
    /// <summary>Posição e tamanho da janela (pixels de tela); null = centralizada no tamanho padrão.</summary>
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    /// <summary>Última tela aberta (reabre nela).</summary>
    public string? LastPage { get; set; }
    /// <summary>Categorias do menu abertas.</summary>
    public List<string> OpenNavGroups { get; set; } = new();
    /// <summary>Estado dos controles de cada tela (interruptores, chips, sliders, caixas de texto): "Tela.Controle" → valor.</summary>
    public Dictionary<string, string> UiState { get; set; } = new();

    // Idioma e unidades
    /// <summary>Idioma da interface ("pt", "en", "es"); vazio = do sistema.</summary>
    public string Language { get; set; } = "";
    /// <summary>Mostrar temperaturas em °F.</summary>
    public bool Fahrenheit { get; set; }

    // Atualizações
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>Baixar e instalar sozinho quando houver versão nova (senão só avisa).</summary>
    public bool AutoInstallUpdates { get; set; }
    public DateTime? LastUpdateCheck { get; set; }
    /// <summary>Versão que o usuário mandou ignorar.</summary>
    public string? SkippedVersion { get; set; }

    // Leituras fixas na bandeja (um ícone com o número por item)
    /// <summary>Chaves de TrayMetrics (ex.: "cpu.temp", "gpu.load").</summary>
    public List<string> TrayReadouts { get; set; } = new();
    /// <summary>Cor do texto dos ícones da bandeja (#RRGGBB).</summary>
    public string TrayReadoutColor { get; set; } = "#FFFFFF";
    /// <summary>Onde mostrar as leituras: "taskbar" = texto na barra de tarefas (Windows) ou no painel ao lado do ícone (Linux); "icons" = um ícone por item na bandeja.</summary>
    public string TrayReadoutsMode { get; set; } = "taskbar";
    /// <summary>Cor por item (sobrepõe TrayReadoutColor).</summary>
    public Dictionary<string, string> TrayReadoutColors { get; set; } = new();
    /// <summary>Disco das leituras de disco na barra/bandeja (chave de DiskActivity.Disks). Null = todos.</summary>
    public string? TrayDisk { get; set; }

    // Overlay
    /// <summary>"Mostrar overlay" ligado: lembrado entre aberturas (o app pode iniciar só na bandeja).</summary>
    public bool OverlayOn { get; set; }
    /// <summary>"always" = sempre; "nodesktop" = esconde com a área de trabalho em primeiro plano; "games" = só com jogo rodando.</summary>
    public string OverlayShowMode { get; set; } = "always";
    /// <summary>Perfil "Padrão": usado fora de jogos e nos jogos sem outro perfil.</summary>
    public OverlayStyle Overlay { get; set; } = new();
    /// <summary>Perfis criados pelo usuário.</summary>
    public List<OverlayProfile> OverlayProfiles { get; set; } = new();
    /// <summary>Perfil de todos os jogos ("" = Padrão).</summary>
    public string OverlayAllGamesProfile { get; set; } = "";
    /// <summary>Perfil por jogo (LibGame.Key ou "exe:nome" → Id do perfil; "" = Padrão). Jogo ausente = o de todos os jogos.</summary>
    public Dictionary<string, string> OverlayGameProfiles { get; set; } = new();

    // FPS no Linux (MangoHud)
    /// <summary>Mostrar o HUD do próprio MangoHud no jogo (padrão: escondido, só o overlay do app; o log continua).</summary>
    public bool MangoHudShowHud { get; set; }
    /// <summary>Jogos (chave de GameMatcher) que já receberam o aviso "ativar FPS neste jogo": ele aparece uma vez por jogo.</summary>
    public List<string> FpsOfferShown { get; set; } = new();

    /// <summary>Estilo do perfil ("" = Padrão); null se o perfil não existe mais.</summary>
    public OverlayStyle? OverlayStyleOf(string id)
        => id == "" ? Overlay : OverlayProfiles.FirstOrDefault(p => p.Id == id)?.Style;

    /// <summary>Id do perfil que vale agora: fora de jogo, o Padrão; num jogo, o dele ou o de todos os jogos.</summary>
    public string OverlayProfileFor(string? gameKey)
    {
        if (gameKey == null) return "";
        if (OverlayGameProfiles.TryGetValue(gameKey, out var id) && OverlayStyleOf(id) != null) return id;
        return OverlayStyleOf(OverlayAllGamesProfile) != null ? OverlayAllGamesProfile : "";
    }

    // Upscaling por captura (tela Upscaling)
    /// <summary>Perfil padrão do upscaling: vale nos jogos sem perfil próprio.</summary>
    public UpscaleSettings UpscaleDefault { get; set; } = new();
    /// <summary>Perfil próprio por jogo (chave de GameMatcher / FrameStats.GameKey).</summary>
    public Dictionary<string, UpscaleSettings> UpscaleByGame { get; set; } = new();
    /// <summary>Jogos (mesma chave) em que o upscaling liga sozinho quando o jogo está em primeiro plano.</summary>
    public List<string> UpscaleAutoStart { get; set; } = new();

    /// <summary>Compartilhar tela: TURN de reserva e repasse (Configurações).</summary>
    public global::PhantomOverlay.Share.ShareSettings ScreenShare { get; set; } = new();

    /// <summary>Soundpad: sons, teclas, volumes e dispositivos.</summary>
    public Soundpad.SoundpadSettings Soundpad { get; set; } = new();

    /// <summary>Papel de parede animado: biblioteca, o que vai em cada monitor, pausas, FPS e som.</summary>
    public Wallpaper.WallpaperSettings Wallpaper { get; set; } = new();

    /// <summary>Perfil de upscaling que vale para o jogo (o dele ou o padrão).</summary>
    public UpscaleSettings UpscaleFor(string? gameKey)
        => gameKey != null && UpscaleByGame.TryGetValue(gameKey, out var s) ? s : UpscaleDefault;

    /// <summary>Campos de versões antigas (ex.: OverlayPosX), lidos uma vez por MigrateLegacy.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Legacy { get; set; }

    /// <summary>Até a v0.20 o overlay era um conjunto de campos soltos ("OverlayPosX", "OverlayRules"...): vira o perfil Padrão.</summary>
    private void MigrateLegacy()
    {
        if (Legacy == null) return;
        var old = Legacy.Where(kv => kv.Key.StartsWith("Overlay", StringComparison.Ordinal)).ToList();
        if (old.Count == 0) return;
        try
        {
            var obj = new System.Text.Json.Nodes.JsonObject();
            foreach (var (k, v) in old)
                obj[k["Overlay".Length..]] = System.Text.Json.Nodes.JsonNode.Parse(v.GetRawText());
            var style = obj.Deserialize<OverlayStyle>() ?? new OverlayStyle();
            // Antes da posição livre havia só o canto (TL/TR/BL/BR).
            if (style.PosX == null && obj["Corner"]?.GetValue<string>() is string corner)
            {
                style.PosX = corner.EndsWith('R') ? 1 : 0;
                style.PosY = corner.StartsWith('B') ? 1 : 0;
            }
            Overlay = style;
        }
        catch { }
        foreach (var (k, _) in old) Legacy.Remove(k);
    }

    // Linux: chave lida do howmanyfps.key na primeira consulta; gravada (ou apagada) no Save() quando mudou.
    private string? _plainKey;
    private bool _plainKeyLoaded, _plainKeyDirty;

    [System.Text.Json.Serialization.JsonIgnore] // nunca gravar a chave em texto puro
    public string? HowManyFpsKey
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                if (!_plainKeyLoaded)
                {
                    _plainKeyLoaded = true;
                    try { if (File.Exists(KeyFile)) _plainKey = File.ReadAllText(KeyFile).Trim(); } catch { }
                }
                return string.IsNullOrEmpty(_plainKey) ? null : _plainKey;
            }
            if (string.IsNullOrEmpty(HowManyFpsKeyProtected)) return null;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(HowManyFpsKeyProtected), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return null; }
        }
        set
        {
            if (!OperatingSystem.IsWindows())
            {
                _plainKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                _plainKeyLoaded = _plainKeyDirty = true;
                return;
            }
            HowManyFpsKeyProtected = string.IsNullOrWhiteSpace(value)
                ? null
                : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), null, DataProtectionScope.CurrentUser));
        }
    }

    /// <summary>Pasta usada antes da troca de nome; o conteúdo é copiado uma vez para a pasta nova.</summary>
    private static string LegacyFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ResetExplode");

    private static void MigrateLegacyFolder()
    {
        try
        {
            if (Directory.Exists(Folder) || !Directory.Exists(LegacyFolder)) return;
            foreach (var src in Directory.EnumerateFiles(LegacyFolder, "*", SearchOption.AllDirectories))
            {
                var dst = Path.Combine(Folder, Path.GetRelativePath(LegacyFolder, src));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: false);
            }
        }
        catch { }
    }

    public static AppSettings Load()
    {
        MigrateLegacyFolder();
        try
        {
            // Captura de desenvolvimento (só leitura): PHANTOM_SHOT_SETTINGS=<arquivo> usa outro settings.json.
            string file = ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_SETTINGS") is { Length: > 0 } alt ? alt : FilePath;
            if (File.Exists(file))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file)) ?? new AppSettings();
                s.MigrateLegacy();
                return s;
            }
        }
        catch { }
        return new AppSettings();
    }

    /// <summary>Não grava nada em disco (modo --screenshot de desenvolvimento, para não mexer nas configurações reais).</summary>
    public static bool ReadOnly { get; set; }

    public void Save()
    {
        if (ReadOnly) return;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        if (_plainKeyDirty && !OperatingSystem.IsWindows())
        {
            // Uma falha aparece só para quem salvou a chave (GamesPage); os outros Save() não tentam de novo.
            try { SaveKeyFile(_plainKey); }
            finally { _plainKeyDirty = false; }
        }
    }

    /// <summary>
    /// Linux: grava a chave num arquivo só do dono (600). Escreve num temporário criado já com 600 e troca de nome,
    /// para a chave nunca ficar legível por outros nem pela metade. Chave vazia apaga o arquivo.
    /// </summary>
    private static void SaveKeyFile(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            File.Delete(KeyFile);
            return;
        }
        string tmp = KeyFile + ".tmp";
        File.Delete(tmp);
        var opts = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using (var fs = new FileStream(tmp, opts))
            fs.Write(new UTF8Encoding(false).GetBytes(key + "\n"));
        File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // independe do umask
        File.Move(tmp, KeyFile, overwrite: true);
    }
}
