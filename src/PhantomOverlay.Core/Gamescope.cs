using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PhantomOverlay;

/// <summary>
/// Upscaling do gamescope num jogo (Linux), guardado no perfil do jogo. A resolução de saída é a do monitor (ou uma fixa);
/// o jogo roda na resolução interna e o gamescope aumenta a imagem com o filtro escolhido.
/// </summary>
public sealed class GamescopeOptions
{
    /// <summary>Jogos fora da Steam: o JOGAR do app abre o executável dentro do gamescope. (Na Steam vale o que está nas opções dela.)</summary>
    public bool Enabled { get; set; }
    /// <summary>Escala interna: quality (77%) | balanced (67%) | performance (59%) | ultra (50%) | custom.</summary>
    public string Scale { get; set; } = "quality";
    /// <summary>Resolução interna quando <see cref="Scale"/> = custom.</summary>
    public int CustomWidth { get; set; }
    public int CustomHeight { get; set; }
    /// <summary>fsr | nis | linear | pixel.</summary>
    public string Filter { get; set; } = "fsr";
    /// <summary>Nitidez na escala do gamescope: 0 = máxima, 20 = mínima (padrão dele: 2). Só FSR e NIS.</summary>
    public int Sharpness { get; set; } = 2;
    /// <summary>Limite de FPS do jogo (-r); 0 = sem limite.</summary>
    public int FpsLimit { get; set; }
    /// <summary>Janela do gamescope em tela cheia (-f).</summary>
    public bool Fullscreen { get; set; } = true;
    /// <summary>Resolução de saída: "" = a do monitor; senão "LxA".</summary>
    public string Output { get; set; } = "";

    public GamescopeOptions Clone() => (GamescopeOptions)MemberwiseClone();
}

/// <summary>O que foi achado do gamescope nesta máquina.</summary>
/// <param name="NativePath">Caminho do gamescope do sistema (PATH), ou null.</param>
/// <param name="Version">Versão lida de "gamescope --version", se deu para ler.</param>
/// <param name="ModernFlags">Aceita -F/--filter e --sharpness (3.12 ou mais novo). Na dúvida, true.</param>
/// <param name="FlatpakExtension">A extensão com.valvesoftware.Steam.Utility.gamescope (para a Steam do Flatpak) está instalada.</param>
public sealed record GamescopeInfo(string? NativePath, Version? Version, bool ModernFlags, bool FlatpakExtension)
{
    public bool Native => NativePath != null;
}

/// <summary>
/// gamescope (compositor da Valve) como upscaler por jogo no Linux: detectar, montar o prefixo "gamescope ... --" e
/// mesclar com as opções de inicialização da Steam que já existem.
///
/// Opções usadas (gamescope 3.12 ou mais novo):
///   -W/-H  resolução de saída (o monitor)          -w/-h  resolução interna do jogo
///   -F fsr|nis|linear|pixel  filtro de escala      --sharpness N  nitidez de 0 (máxima) a 20 (mínima), só FSR/NIS
///   -r N   taxa do jogo (limite de FPS)            -f     tela cheia
/// Versões antigas (antes da 3.12) não têm -F/--sharpness: FSR era -U, NIS era -Y, o vizinho mais próximo era -n e a
/// nitidez era --fsr-sharpness (que as novas ainda aceitam como sinônimo). Para elas o app gera essas opções; "pixel" vira
/// -n (o mais parecido que existia) e linear não precisa de opção (era o padrão).
///
/// MangoHud: o que o usuário já tinha antes do %command% (ex.: "mangohud") fica DEPOIS do "--", dentro do gamescope
/// ("gamescope ... -- mangohud %command%"). Não troca por --mangoapp porque (1) o log de FPS que o app lê é o do MangoHud
/// carregado no jogo (MANGOHUD_CONFIG do processo do jogo), (2) --mangoapp exige o programa mangoapp e um gamescope
/// recente e (3) não mexe no que o usuário configurou. O custo: o HUD é desenhado na resolução interna e aumentado junto.
/// </summary>
public static class Gamescope
{
    public const string FlatpakExtensionId = "com.valvesoftware.Steam.Utility.gamescope";

    /// <summary>Primeira versão com -F/--filter e --sharpness.</summary>
    public static readonly Version ModernSince = new(3, 12);

    /// <summary>Escalas internas (os modos do FSR 1): Qualidade 77%, Equilibrado 67%, Desempenho 59%, Ultra desempenho 50%.</summary>
    public static readonly (string Key, double Factor)[] Scales =
    {
        ("quality", 0.77),
        ("balanced", 0.67),
        ("performance", 0.59),
        ("ultra", 0.50),
    };

    public static readonly string[] Filters = { "fsr", "nis", "linear", "pixel" };

    /// <summary>O filtro usa nitidez (FSR e NIS).</summary>
    public static bool FilterHasSharpness(string? filter) => filter is "fsr" or "nis";

    // ---------------- Detecção ----------------

    private static readonly string[] ExtraDirs = { "/usr/local/bin", "/usr/bin", "/bin", "/usr/games" };

    /// <summary>
    /// Procura o gamescope (PATH; <paramref name="pathEnv"/> substitui o PATH, e então só ele é olhado) e a extensão do Flatpak
    /// (pastas de runtime do Flatpak do usuário e do sistema, ou <paramref name="flatpakRoots"/>). Roda "gamescope --version"
    /// (e, se não der para ler, "--help") com tempo limite; não abre janela. Chamar fora da thread da interface.
    /// </summary>
    public static GamescopeInfo Detect(string? pathEnv = null, IEnumerable<string>? flatpakRoots = null)
    {
        string? path = FindInPath("gamescope", pathEnv);
        Version? ver = null;
        bool modern = true;
        if (path != null)
        {
            try
            {
                var (_, o, e) = LinuxCmd.Run(path, new[] { "--version" }, 3000);
                ver = ParseVersion(o + "\n" + e);
                if (ver != null) modern = ver >= ModernSince;
                else
                {
                    var (_, ho, he) = LinuxCmd.Run(path, new[] { "--help" }, 3000);
                    modern = HelpIsModern(ho + "\n" + he) ?? true;
                }
            }
            catch { }
        }
        return new GamescopeInfo(path, ver, modern, HasFlatpakExtension(flatpakRoots));
    }

    private static string? FindInPath(string name, string? pathEnv)
    {
        var dirs = (pathEnv ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).AsEnumerable();
        if (pathEnv == null) dirs = dirs.Concat(ExtraDirs);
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

    private static bool HasFlatpakExtension(IEnumerable<string>? roots)
    {
        roots ??= new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "flatpak", "runtime"),
            "/var/lib/flatpak/runtime",
        };
        foreach (var r in roots)
        {
            try { if (Directory.Exists(Path.Combine(r, FlatpakExtensionId))) return true; }
            catch { }
        }
        return false;
    }

    /// <summary>Versão em textos como "gamescope version 3.14.2 (gcc 13.2.1)" ou "[gamescope] [Info] console: gamescope version 3.16.1-1".</summary>
    public static Version? ParseVersion(string text)
    {
        var m = Regex.Match(text ?? "", @"version\s+v?(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
        if (!m.Success) m = Regex.Match(text ?? "", @"gamescope[^\d\n]{0,20}v?(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
        return m.Groups[3].Success ? new Version(a, b, int.Parse(m.Groups[3].Value)) : new Version(a, b);
    }

    /// <summary>Pela ajuda: true se lista -F/--filter, false se só tem as opções antigas (-U/--fsr-upscaling), null se não deu para saber.</summary>
    public static bool? HelpIsModern(string help)
    {
        if (string.IsNullOrWhiteSpace(help)) return null;
        if (help.Contains("--filter", StringComparison.Ordinal)) return true;
        if (help.Contains("--fsr-upscaling", StringComparison.Ordinal) || help.Contains("--nis-upscaling", StringComparison.Ordinal)) return false;
        return null;
    }

    // ---------------- Resoluções ----------------

    private static (int W, int H)? ParseSize(string? s)
    {
        var m = Regex.Match(s ?? "", @"^\s*(\d+)\s*[xX×]\s*(\d+)\s*$");
        if (!m.Success) return null;
        int w = int.Parse(m.Groups[1].Value), h = int.Parse(m.Groups[2].Value);
        return w > 0 && h > 0 ? (w, h) : null;
    }

    /// <summary>Resolução de saída: a fixa do perfil ou a do monitor.</summary>
    public static (int W, int H) OutputSize(GamescopeOptions o, int monitorW, int monitorH)
        => ParseSize(o.Output) ?? (Math.Max(1, monitorW), Math.Max(1, monitorH));

    /// <summary>Fator da escala (custom e desconhecida = null).</summary>
    public static double? ScaleFactor(string? key) => Scales.Where(s => s.Key == key).Select(s => (double?)s.Factor).FirstOrDefault();

    /// <summary>Resolução interna do jogo: a personalizada, ou a de saída vezes o fator (arredondada).</summary>
    public static (int W, int H) InternalSize(GamescopeOptions o, int outW, int outH)
    {
        if (o.Scale == "custom" && o.CustomWidth > 0 && o.CustomHeight > 0) return (o.CustomWidth, o.CustomHeight);
        double f = ScaleFactor(o.Scale) ?? Scales[0].Factor;
        return (Math.Max(1, (int)Math.Round(outW * f, MidpointRounding.AwayFromZero)),
                Math.Max(1, (int)Math.Round(outH * f, MidpointRounding.AwayFromZero)));
    }

    // ---------------- Linha de comando ----------------

    /// <summary>Opções do gamescope (sem o nome do programa e sem o "--"). <paramref name="modern"/> = gamescope 3.12 ou mais novo.</summary>
    public static List<string> BuildArgs(GamescopeOptions o, int monitorW, int monitorH, bool modern = true)
    {
        var inv = CultureInfo.InvariantCulture;
        var (ow, oh) = OutputSize(o, monitorW, monitorH);
        var (iw, ih) = InternalSize(o, ow, oh);
        var a = new List<string> { "-W", ow.ToString(inv), "-H", oh.ToString(inv), "-w", iw.ToString(inv), "-h", ih.ToString(inv) };
        string filter = Filters.Contains(o.Filter) ? o.Filter : "fsr";
        string sharp = Math.Clamp(o.Sharpness, 0, 20).ToString(inv);
        if (modern)
        {
            a.Add("-F"); a.Add(filter);
            if (FilterHasSharpness(filter)) { a.Add("--sharpness"); a.Add(sharp); }
        }
        else
        {
            switch (filter)
            {
                case "fsr": a.Add("-U"); break;
                case "nis": a.Add("-Y"); break;
                case "pixel": a.Add("-n"); break; // não havia "pixel": o vizinho mais próximo é o mais parecido
            }
            if (FilterHasSharpness(filter)) { a.Add("--fsr-sharpness"); a.Add(sharp); }
        }
        if (o.FpsLimit > 0) { a.Add("-r"); a.Add(Math.Clamp(o.FpsLimit, 1, 1000).ToString(inv)); }
        if (o.Fullscreen) a.Add("-f");
        return a;
    }

    /// <summary>Prefixo para as opções da Steam: "gamescope -W 1920 ... --".</summary>
    public static string Prefix(GamescopeOptions o, int monitorW, int monitorH, bool modern = true)
        => "gamescope " + string.Join(" ", BuildArgs(o, monitorW, monitorH, modern)) + " --";

    // ---------------- Opções da Steam ----------------

    private const string Command = "%command%";
    private static readonly Regex EnvAssign = new(@"^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.Compiled);

    /// <summary>
    /// Divide em palavras como o shell: espaços separam, aspas simples e duplas agrupam, "\" escapa. Cada palavra volta
    /// como foi escrita (com as aspas), para remontar a linha sem mudar o sentido.
    /// </summary>
    public static List<string> Tokenize(string? s)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(s)) return list;
        var cur = new StringBuilder();
        bool inWord = false;
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                cur.Append(c);
                if (c == '\\' && quote == '"' && i + 1 < s.Length) cur.Append(s[++i]);
                else if (c == quote) quote = '\0';
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (inWord) { list.Add(cur.ToString()); cur.Clear(); inWord = false; }
                continue;
            }
            inWord = true;
            cur.Append(c);
            if (c == '\\' && i + 1 < s.Length) cur.Append(s[++i]);
            else if (c is '"' or '\'') quote = c;
        }
        if (inWord) list.Add(cur.ToString());
        return list;
    }

    /// <summary>O valor de uma palavra sem as aspas e escapes (para comparar e para passar a um processo).</summary>
    public static string Unquote(string token)
    {
        var sb = new StringBuilder();
        char quote = '\0';
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; else sb.Append(c); continue; }
            if (quote == '"')
            {
                if (c == '"') quote = '\0';
                else if (c == '\\' && i + 1 < token.Length && token[i + 1] is '"' or '\\' or '$' or '`') sb.Append(token[++i]);
                else sb.Append(c);
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '\\' && i + 1 < token.Length) sb.Append(token[++i]);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsGamescope(string token)
    {
        string v = Unquote(token);
        return v == "gamescope" || v.EndsWith("/gamescope", StringComparison.Ordinal);
    }

    /// <summary>Onde está o gamescope numa lista de palavras com %command%: (início, fim exclusivo, incluindo o "--"), ou null.</summary>
    private static (int Start, int End)? FindGamescope(List<string> toks, int cmd)
    {
        int gs = toks.FindIndex(0, cmd, IsGamescope);
        if (gs < 0) return null;
        int dd = toks.FindIndex(gs + 1, cmd - gs - 1, t => t == "--");
        return (gs, dd >= 0 ? dd + 1 : cmd);
    }

    /// <summary>
    /// Põe o gamescope nas opções de inicialização da Steam, sem perder o que já estava lá:
    ///   ""                              → "gamescope ... -- %command%"
    ///   "-novid -high"                  → "gamescope ... -- %command% -novid -high"  (sem %command%, tudo é argumento do jogo)
    ///   "VAR=1 mangohud %command% -x"   → "VAR=1 gamescope ... -- mangohud %command% -x"
    ///   "gamescope -U -- %command%"     → o gamescope antigo é trocado pelo novo (no mesmo lugar)
    /// <paramref name="prefix"/> é o resultado de <see cref="Prefix"/>.
    /// </summary>
    public static string MergeSteamOptions(string? existing, string prefix)
    {
        var toks = Tokenize(existing);
        var pre = Tokenize(prefix);
        int cmd = toks.FindIndex(t => Unquote(t) == Command);
        var result = new List<string>();
        if (cmd < 0)
        {
            result.AddRange(pre);
            result.Add(Command);
            result.AddRange(toks);
        }
        else if (FindGamescope(toks, cmd) is { } gs)
        {
            result.AddRange(toks.Take(gs.Start));
            result.AddRange(pre);
            result.AddRange(toks.Skip(gs.End));
        }
        else
        {
            int env = 0;
            while (env < cmd && EnvAssign.IsMatch(toks[env])) env++;
            result.AddRange(toks.Take(env));
            result.AddRange(pre);
            result.AddRange(toks.Skip(env));
        }
        return string.Join(" ", result);
    }

    /// <summary>
    /// Tira o gamescope das opções da Steam e mantém o resto. Se sobrar só "%command% args", devolve só "args" (dá no mesmo
    /// na Steam); se sobrar só "%command%", devolve "". Sem gamescope, devolve as opções como estavam.
    /// </summary>
    public static string RemoveFromSteamOptions(string? existing)
    {
        string orig = existing?.Trim() ?? "";
        var toks = Tokenize(existing);
        int cmd = toks.FindIndex(t => Unquote(t) == Command);
        if (cmd < 0 || FindGamescope(toks, cmd) is not { } gs) return orig;
        var rest = toks.Take(gs.Start).Concat(toks.Skip(gs.End)).ToList();
        int c = rest.FindIndex(t => Unquote(t) == Command);
        if (c == 0) rest.RemoveAt(0); // nada antes do %command%: basta deixar os argumentos
        return string.Join(" ", rest);
    }

    /// <summary>O trecho "gamescope ... --" que está nas opções da Steam, ou null.</summary>
    public static string? ExtractPrefix(string? existing)
    {
        var toks = Tokenize(existing);
        int cmd = toks.FindIndex(t => Unquote(t) == Command);
        if (cmd < 0 || FindGamescope(toks, cmd) is not { } gs) return null;
        var part = toks.Skip(gs.Start).Take(gs.End - gs.Start).ToList();
        if (part[^1] != "--") part.Add("--");
        return string.Join(" ", part);
    }

    /// <summary>As opções da Steam já usam o gamescope.</summary>
    public static bool HasGamescope(string? existing) => ExtractPrefix(existing) != null;

    // ---------------- Jogos fora da Steam ----------------

    /// <summary>
    /// Processo que abre <paramref name="exe"/> dentro do gamescope: "gamescope &lt;opções&gt; -- exe args". Os argumentos do jogo
    /// são divididos como no shell e passados um a um (sem shell no meio).
    /// </summary>
    public static ProcessStartInfo WrapLaunch(string gamescopePath, IEnumerable<string> gamescopeArgs, string exe, string? gameArgs)
    {
        var psi = new ProcessStartInfo(gamescopePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" };
        foreach (var a in gamescopeArgs) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(exe);
        foreach (var t in Tokenize(gameArgs)) psi.ArgumentList.Add(Unquote(t));
        return psi;
    }

    // ---------------- Instalação ----------------

    /// <summary>Como instalar (texto já traduzido). <paramref name="flatpakSteam"/>: a Steam deste PC é a do Flatpak.</summary>
    public static string InstallHelp(bool flatpakSteam)
    {
        var sb = new StringBuilder();
        if (flatpakSteam)
        {
            sb.AppendLine(L.T("A sua Steam é a do Flatpak: ela usa a extensão do gamescope do Flathub. Instale com:"));
            sb.AppendLine("flatpak install flathub " + FlatpakExtensionId);
            sb.AppendLine();
        }
        sb.AppendLine(L.T("Ubuntu 22.04/24.04, Zorin OS e Mint: não há pacote oficial; instale por um PPA do gamescope (o Ubuntu 26.04 ou mais novo já tem: sudo apt install gamescope)."));
        sb.AppendLine(L.T("Fedora: sudo dnf install gamescope"));
        sb.AppendLine(L.T("Arch / Manjaro: sudo pacman -S gamescope"));
        sb.Append(L.T("Depois de instalar, clique em PROCURAR DE NOVO."));
        return sb.ToString();
    }
}
