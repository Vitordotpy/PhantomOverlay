using System.Globalization;
using System.Text;

namespace PhantomOverlay;

/// <summary>
/// FPS no Linux pelo log do MangoHud: quando o jogo roda com o MangoHud gravando (output_folder + autostart_log em
/// MANGOHUD_CONFIG, lidos de /proc/PID/environ), o CSV mais recente da pasta é lido pelo fim a cada consulta.
/// O MangoHud 0.7+ grava e descarrega uma linha por amostra (com log_interval=0, uma por quadro). Formato:
///   os,cpu,gpu,ram,kernel,driver,cpuscheduler      (e uma linha com os valores)
///   fps,frametime,cpu_load,...,elapsed             (frametime em ms; elapsed em ns)
///   144.2,6.93,...
/// A leitura é tolerante: acha as colunas pelo cabeçalho (sem ele, fps e frametime são as duas primeiras), aceita
/// frametime em µs (versões antigas) e ignora linhas que não são números.
/// </summary>
public static class MangoHudLog
{
    public sealed record Stats(double Fps, double FrameTimeMs, double Low1Fps, IReadOnlyList<double> RecentFrameTimes);

    /// <summary>
    /// Pasta sugerida para o log (a mesma do app: ~/.local/share/PhantomOverlay/mangohud). Pelo XDG_DATA_HOME direto:
    /// o GetFolderPath devolve "" quando a pasta ainda não existe.
    /// </summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x && Path.IsPathRooted(x) ? x
                     : Path.Combine(Home(), ".local", "share"), "PhantomOverlay", "mangohud");

    /// <summary>Opções de inicialização da Steam que ligam o log do MangoHud na pasta sugerida (caminho completo, sem "~").</summary>
    public static string SteamLaunchOptions =>
        $"MANGOHUD_CONFIG=output_folder={DefaultFolder},autostart_log=1,log_interval=0 mangohud %command%";

    /// <summary>Valor da variável MANGOHUD_CONFIG para lançadores com campo de variáveis de ambiente (Heroic, Lutris, Bottles).</summary>
    public static string ConfigValue => $"output_folder={DefaultFolder},autostart_log=1,log_interval=0";

    /// <summary>Log mais velho que isto (sem linha nova) não vale: o jogo fechou ou parou de gravar.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2.5);
    private const int TailBytes = 256 * 1024, HeadBytes = 8 * 1024;
    private const double HistoryMs = 10_000;

    private static readonly object _lock = new();
    private static (int Pid, string? Folder, long At) _folder;
    private static (int Pid, Stats? Stats, long At) _last;
    private static (string Path, DateTime Created, int Fps, int FrameTime) _header;
    private static bool _cleaned;

    /// <summary>Estatísticas do jogo (pelo log do MangoHud dele), ou null se ele não estiver gravando.</summary>
    public static Stats? ForProcess(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0) return null;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (_last.Pid == pid && now - _last.At < 250) return _last.Stats;
            if (_folder.Pid != pid || now - _folder.At > 5000)
            {
                // A pasta pessoal e a de configurações são as do jogo (o "~" do output_folder é o HOME dele).
                var env = LinuxGames.Environ(pid);
                string home = env.TryGetValue("HOME", out var h) && h.Length > 0 ? h : Home();
                string config = env.TryGetValue("XDG_CONFIG_HOME", out var c) && c.Length > 0 ? c : Path.Combine(home, ".config");
                _folder = (pid, FolderFor(env, home, config), now);
            }
            Stats? s = null;
            if (_folder.Folder != null)
            {
                CleanOldLogs();
                try { s = ReadLatest(_folder.Folder, Fresh); } catch { }
            }
            _last = (pid, s, now);
            return s;
        }
    }

    /// <summary>
    /// Pasta onde o MangoHud do processo grava o log, pelo ambiente dele: output_folder de MANGOHUD_CONFIG, do arquivo
    /// de MANGOHUD_CONFIGFILE ou do MangoHud.conf do usuário; sem output_folder, a pasta pessoal (padrão do MangoHud).
    /// null quando o processo não usa o MangoHud.
    /// </summary>
    public static string? FolderFor(IReadOnlyDictionary<string, string> env, string home, string configHome)
    {
        Dictionary<string, string>? opts = null;
        if (env.TryGetValue("MANGOHUD_CONFIG", out var cfg) && cfg.Length > 0)
            opts = ParseOptions(cfg.Split(','));
        else if (env.TryGetValue("MANGOHUD_CONFIGFILE", out var file) && file.Length > 0)
            opts = ParseOptions(ReadLines(Expand(file, home)));
        else if (env.TryGetValue("MANGOHUD", out var on) && on == "1"
                 || env.TryGetValue("LD_PRELOAD", out var pre) && pre.Contains("mangohud", StringComparison.OrdinalIgnoreCase)
                 || env.TryGetValue("MANGOHUD_DLSYM", out _))
            opts = ParseOptions(ReadLines(Path.Combine(configHome, "MangoHud", "MangoHud.conf")));
        if (opts == null) return null;
        return opts.TryGetValue("output_folder", out var folder) && folder.Length > 0 ? Expand(folder, home) : home;
    }

    /// <summary>Lê o CSV mais recente da pasta (fora os "_summary.csv"), se ele foi escrito há menos de maxAge.</summary>
    public static Stats? ReadLatest(string folder, TimeSpan maxAge)
    {
        if (!Directory.Exists(folder)) return null;
        FileInfo? newest = null;
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*.csv"))
            if (!f.Name.EndsWith("_summary.csv", StringComparison.OrdinalIgnoreCase) && (newest == null || f.LastWriteTimeUtc > newest.LastWriteTimeUtc))
                newest = f;
        if (newest == null || DateTime.UtcNow - newest.LastWriteTimeUtc > maxAge) return null;

        using var fs = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // Colunas pelo cabeçalho, lido uma vez por arquivo.
        if (_header.Path != newest.FullName || _header.Created != newest.CreationTimeUtc)
        {
            var head = new byte[(int)Math.Min(HeadBytes, fs.Length)];
            fs.ReadExactly(head);
            var (fpsCol, ftCol) = Columns(Encoding.UTF8.GetString(head));
            _header = (newest.FullName, newest.CreationTimeUtc, fpsCol, ftCol);
        }
        long start = Math.Max(0, fs.Length - TailBytes);
        fs.Seek(start, SeekOrigin.Begin);
        var tail = new byte[fs.Length - start];
        fs.ReadExactly(tail);
        string text = Encoding.UTF8.GetString(tail);
        if (start > 0 && text.IndexOf('\n') is int nl and >= 0) text = text[(nl + 1)..]; // primeira linha cortada pela metade
        return Parse(text, _header.Fps, _header.FrameTime);
    }

    /// <summary>Índices das colunas fps e frametime pelo cabeçalho do MangoHud; sem cabeçalho, 0 e 1.</summary>
    public static (int Fps, int FrameTime) Columns(string headText)
    {
        foreach (var raw in headText.Split('\n'))
        {
            var cols = raw.Trim().Split(',').Select(c => c.Trim().ToLowerInvariant()).ToList();
            int fps = cols.IndexOf("fps"), ft = cols.IndexOf("frametime");
            if (fps >= 0 || ft >= 0) return (fps, ft);
        }
        return (0, 1);
    }

    /// <summary>Calcula FPS, frametime, 1% low e o gráfico pelas últimas linhas do log (no máximo os últimos 10 s).</summary>
    public static Stats? Parse(string text, int fpsCol, int ftCol)
    {
        var fpsVals = new List<double>();
        var frameTimes = new List<double>();
        var lines = text.Split('\n');
        // A última linha sem "\n" ainda está sendo escrita ("144.2" pode estar como "14"): fica de fora.
        foreach (var raw in lines.Take(text.EndsWith('\n') ? lines.Length : lines.Length - 1))
        {
            var f = raw.Trim().Split(',');
            double fps = Num(f, fpsCol), ft = Num(f, ftCol);
            if (double.IsNaN(fps) && double.IsNaN(ft)) continue; // cabeçalho, informações do sistema, linha incompleta
            fpsVals.Add(double.IsNaN(fps) ? 0 : fps);
            frameTimes.Add(double.IsNaN(ft) ? 0 : ft);
        }
        if (frameTimes.Count < 3) return null;

        // Frametime em µs (MangoHud antigo): fps × frametime dá ~1.000.000 em vez de ~1000.
        var valid = frameTimes.Where(x => x > 0).OrderBy(x => x).ToList();
        double lastFps = fpsVals[^1];
        if (valid.Count > 0)
        {
            double median = valid[valid.Count / 2];
            if (lastFps > 0 ? median * lastFps > 20_000 : median > 1000)
                for (int i = 0; i < frameTimes.Count; i++) frameTimes[i] /= 1000;
        }

        // Só os últimos 10 s (pela soma dos frametimes, de trás para frente).
        int from = frameTimes.Count;
        double sum = 0;
        while (from > 0 && sum < HistoryMs) sum += frameTimes[--from];
        var window = frameTimes.Skip(from).Where(x => x > 0).ToList();

        // FPS do último segundo = 1000 / frametime médio (vale com uma linha por quadro ou por amostra).
        double fpsNow = 0;
        if (window.Count > 0)
        {
            double s = 0; int n = 0;
            for (int i = window.Count - 1; i >= 0 && (s < 1000 || n < 3); i--) { s += window[i]; n++; }
            fpsNow = s > 0 ? n * 1000 / s : 0;
        }
        if (fpsNow <= 0) fpsNow = lastFps;
        if (fpsNow <= 0) return null;

        double low1 = 0;
        if (window.Count > 0)
        {
            var sorted = window.OrderBy(x => x).ToArray();
            double p99 = sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(sorted.Length * 0.99))];
            low1 = p99 > 0 ? 1000 / p99 : 0;
        }
        var recent = window.Skip(Math.Max(0, window.Count - 120)).ToList();
        return new Stats(fpsNow, 1000 / fpsNow, low1, recent);
    }

    /// <summary>
    /// Os logs da pasta sugerida (só dela, que é do PhantomOverlay) crescem dezenas de MB por hora de jogo com uma linha
    /// por quadro: os de mais de 3 dias são apagados, uma vez por execução do app.
    /// </summary>
    private static void CleanOldLogs()
    {
        if (_cleaned) return;
        _cleaned = true;
        try
        {
            if (!Directory.Exists(DefaultFolder)) return;
            foreach (var f in new DirectoryInfo(DefaultFolder).EnumerateFiles("*.csv"))
                if (DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(3))
                    try { f.Delete(); } catch { }
        }
        catch { }
    }

    private static double Num(string[] f, int col)
        => col >= 0 && col < f.Length && double.TryParse(f[col], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> items)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in items)
        {
            string item = raw.Trim();
            if (item.Length == 0 || item.StartsWith('#')) continue;
            int i = item.IndexOf('=');
            if (i < 0) d[item] = "";
            else d[item[..i].Trim()] = item[(i + 1)..].Trim();
        }
        return d;
    }

    private static IEnumerable<string> ReadLines(string path)
    {
        try { return File.Exists(path) ? File.ReadAllLines(path) : Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    private static string Expand(string path, string home)
        => path == "~" ? home : path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(home, path[2..]) : path;

    private static string Home() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
