using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PhantomOverlay;

/// <summary>
/// Aparência e conteúdo do overlay: posição, monitor, tamanho, fundo, disposição, fontes, cores, limites e itens.
/// O perfil "Padrão" fica em AppSettings.Overlay; os outros em AppSettings.OverlayProfiles.
/// </summary>
public sealed class OverlayStyle
{
    /// <summary>Posição livre: fração do espaço livre do monitor (0 = esquerda/topo, 1 = direita/base).</summary>
    public double? PosX { get; set; }
    public double? PosY { get; set; }
    /// <summary>Monitor: -1 = segue o monitor do jogo; 0.. = índice fixo.</summary>
    public int Monitor { get; set; } = -1;
    /// <summary>Tamanho fixo (1 = 100%), usado quando AutoScale = false.</summary>
    public double Scale { get; set; } = 1.0;
    /// <summary>Escala pela resolução do monitor (1080p = 100%, 1440p = 133%, 4K = 200%), multiplicada por Scale.</summary>
    public bool AutoScale { get; set; }
    /// <summary>Opacidade do fundo em % (0 = só o texto).</summary>
    public int Opacity { get; set; } = 78;
    /// <summary>Tudo numa faixa horizontal em vez de coluna.</summary>
    public bool Horizontal { get; set; }
    /// <summary>Colorir valores pelos limites (normal / atenção / crítico).</summary>
    public bool Colorize { get; set; } = true;
    public string LabelColor { get; set; } = "#8C8C8C";
    public string ValueColor { get; set; } = "#F5F5F5";
    public string WarnColor { get; set; } = "#FFC24B";
    public string CritColor { get; set; } = "#FF5A5A";
    /// <summary>Tamanho do texto (sensores, 1% low, frametime), em pontos a 100%.</summary>
    public double TextSize { get; set; } = 12;
    /// <summary>Tamanho do número de FPS, em pontos a 100%.</summary>
    public double FpsSize { get; set; } = 24;
    /// <summary>Distância entre o overlay e a borda da tela, em pixels de um monitor 1080p (0 = encostado).</summary>
    public double EdgeMargin { get; set; } = 12;
    /// <summary>Disco dos itens de disco (chave de DiskActivity.Disks: "C:", "D: E:"...). Null = todos (o mais ocupado e a soma).</summary>
    public string? Disk { get; set; }
    /// <summary>Cor de cada rótulo (chaves de OverlayStyle.Labels: "fps", "low1", "GPU"...). Ausente = LabelColor (o nome do jogo: cinza).</summary>
    public Dictionary<string, string> LabelColors { get; set; } = new();
    /// <summary>Por item (chave de OverlayMetrics): cor própria e limites. Ausente = padrão de OverlayMetrics.Rules.</summary>
    public Dictionary<string, OverlayColorRule> Rules { get; set; } = new();
    /// <summary>Itens escolhidos (chaves de OverlayMetrics); null = padrão.</summary>
    public List<string>? Items { get; set; }

    /// <summary>Rótulos que podem ter cor própria: chave e texto mostrado no overlay.</summary>
    public static readonly (string Key, string Text)[] Labels =
    {
        ("fps", "FPS"), ("low1", "1% low"), ("GPU", "GPU"), ("VRAM", "VRAM"), ("CPU", "CPU"), ("RAM", "RAM"), ("disk", "Disco"), ("game", "Nome do jogo"),
    };

    /// <summary>Cor padrão do nome do jogo (mais apagada que os outros rótulos).</summary>
    public const string GameLabelColor = "#6A6A6A";

    /// <summary>Cor de um rótulo: a própria, ou a geral dos rótulos.</summary>
    public string LabelColorOf(string key)
        => LabelColors.TryGetValue(key, out var c) && !string.IsNullOrEmpty(c) ? c : key == "game" ? GameLabelColor : LabelColor;

    public OverlayStyle Clone() => JsonSerializer.Deserialize<OverlayStyle>(JsonSerializer.Serialize(this)) ?? new OverlayStyle();

    /// <summary>Itens a mostrar (o padrão quando nada foi escolhido).</summary>
    public HashSet<string> Shown() => Items is { } l ? l.ToHashSet() : OverlayMetrics.Defaults();
}

/// <summary>Perfil de overlay com nome, que pode ser usado em todos os jogos ou em jogos escolhidos.</summary>
public sealed class OverlayProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public OverlayStyle Style { get; set; } = new();
}

/// <summary>
/// Descobre qual jogo da biblioteca (Steam, Epic, GOG, Ubisoft, manuais) é o processo que está desenhando quadros:
/// pelo caminho do executável, que fica dentro da pasta de instalação do jogo. Fora da biblioteca, usa "exe:nome".
/// </summary>
public static class GameMatcher
{
    private static List<LibGame> _games = new();
    private static readonly Dictionary<(int Pid, string Name), string> _cache = new();
    private static readonly object _lock = new();
    private static bool _scanning;

    /// <summary>A lista de jogos mudou (fim de uma busca).</summary>
    public static event Action? GamesChanged;

    public static IReadOnlyList<LibGame> Games { get { lock (_lock) return _games; } }
    public static bool Scanned { get; private set; }

    /// <summary>Procura os jogos instalados em segundo plano (uma busca por vez).</summary>
    public static void ScanInBackground(IEnumerable<CustomGame> custom)
    {
        lock (_lock) { if (_scanning) return; _scanning = true; }
        var list = custom.ToList();
        Task.Run(() =>
        {
            try { SetGames(GameLibrary.Scan(list)); }
            catch { }
            finally { lock (_lock) _scanning = false; }
        });
    }

    /// <summary>Atualiza a lista (também chamado pela tela de jogos depois de procurar).</summary>
    public static void SetGames(List<LibGame> games)
    {
        lock (_lock) { _games = games; _cache.Clear(); }
        Scanned = true;
        GamesChanged?.Invoke();
    }

    /// <summary>Chave do jogo do processo: LibGame.Key, ou "exe:nome" se ele não estiver na biblioteca.</summary>
    public static string KeyFor(int pid, string processName)
    {
        var id = (pid, processName);
        lock (_lock) if (_cache.TryGetValue(id, out var k)) return k;
        string key = Match(ProcessPath(pid)) ?? ExeKey(processName);
        lock (_lock)
        {
            if (_cache.Count > 256) _cache.Clear();
            _cache[id] = key;
        }
        return key;
    }

    public static string ExeKey(string processName)
        => "exe:" + Path.GetFileNameWithoutExtension(processName).ToLowerInvariant();

    /// <summary>Nome para mostrar: o do jogo na biblioteca, ou o do executável.</summary>
    public static string DisplayName(string key)
    {
        if (key.StartsWith("exe:")) return key[4..] + (OperatingSystem.IsWindows() ? ".exe" : "");
        lock (_lock) return _games.FirstOrDefault(g => g.Key == key)?.Name ?? key;
    }

    /// <summary>Jogo da Biblioteca cujo executável (ou pasta de instalação) contém este caminho, ou null.</summary>
    public static string? MatchPath(string? path) => Match(path);

    private static string? Match(string? exe)
    {
        if (string.IsNullOrEmpty(exe)) return null;
        List<LibGame> games;
        lock (_lock) games = _games;
        // O executável exato primeiro; depois a pasta de instalação mais específica que contém o executável.
        var exact = games.FirstOrDefault(g => g.ExePath != null && string.Equals(Path.GetFullPath(g.ExePath), exe, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.Key;
        LibGame? best = null;
        int bestLen = 0;
        foreach (var g in games)
        {
            if (string.IsNullOrEmpty(g.InstallDir)) continue;
            string dir = Path.TrimEndingDirectorySeparator(g.InstallDir) + Path.DirectorySeparatorChar;
            if (exe.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && dir.Length > bestLen) { best = g; bestLen = dir.Length; }
        }
        return best?.Key;
    }

    /// <summary>Caminho completo do executável, sem pedir acesso total ao processo (funciona com a maioria dos anti-cheats).</summary>
    private static string? ProcessPath(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == IntPtr.Zero) return null;
                try
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
                }
                finally { CloseHandle(h); }
            }
            return Process.GetProcessById(pid).MainModule?.FileName;
        }
        catch { return null; }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
