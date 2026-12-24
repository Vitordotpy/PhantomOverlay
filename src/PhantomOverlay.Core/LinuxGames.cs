using System.Runtime.InteropServices;
using System.Text;

namespace PhantomOverlay;

/// <summary>
/// Acesso mínimo ao X11 (libX11), com uma conexão própria: janela ativa, PID, classe e tipo de uma janela,
/// e as propriedades de janela que o overlay usa (sem gerenciador de janelas e cliques atravessando).
/// Em sessões Wayland só enxerga janelas do XWayland (o caso dos jogos pela Steam/Proton).
/// </summary>
public static class X11
{
    private static readonly object _lock = new();
    private static IntPtr _display;
    private static bool _tried;

    /// <summary>A conexão com o servidor X, ou zero se não houver (Windows, Wayland puro, sem DISPLAY).</summary>
    private static IntPtr Display
    {
        get
        {
            if (_tried) return _display;
            _tried = true;
            if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return IntPtr.Zero;
            try { _display = XOpenDisplay(IntPtr.Zero); } catch { _display = IntPtr.Zero; }
            return _display;
        }
    }

    public static bool Available { get { lock (_lock) return Display != IntPtr.Zero; } }

    /// <summary>A janela em primeiro plano (_NET_ACTIVE_WINDOW), ou 0.</summary>
    public static ulong ActiveWindow()
    {
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return 0;
            return ReadLongs(d, XDefaultRootWindow(d), "_NET_ACTIVE_WINDOW", XA_WINDOW) is [var w, ..] ? w : 0;
        }
    }

    /// <summary>PID do dono da janela (_NET_WM_PID), ou 0.</summary>
    public static int WindowPid(ulong window)
    {
        if (window == 0) return 0;
        int raw;
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return 0;
            raw = ReadLongs(d, window, "_NET_WM_PID", XA_CARDINAL) is [var p, ..] ? (int)p : 0;
        }
        return raw > 0 ? HostPid.Resolve(raw) : 0;
    }

    /// <summary>WM_CLASS (instância e classe), ex.: "steam_app_1422450".</summary>
    public static string[] WindowClass(ulong window)
    {
        if (window == 0) return Array.Empty<string>();
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return Array.Empty<string>();
            var bytes = ReadBytes(d, window, XInternAtom(d, "WM_CLASS", false), XA_STRING);
            return bytes == null ? Array.Empty<string>()
                : Encoding.UTF8.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    /// <summary>A janela é a área de trabalho (_NET_WM_WINDOW_TYPE_DESKTOP) ou um painel/dock?</summary>
    public static bool IsDesktopOrDock(ulong window)
    {
        if (window == 0) return true;
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return false;
            var types = ReadLongs(d, window, "_NET_WM_WINDOW_TYPE", XA_ATOM);
            if (types == null) return false;
            ulong desk = XInternAtom(d, "_NET_WM_WINDOW_TYPE_DESKTOP", false), dock = XInternAtom(d, "_NET_WM_WINDOW_TYPE_DOCK", false);
            return types.Any(t => t == desk || t == dock);
        }
    }

    /// <summary>Título da janela (_NET_WM_NAME em UTF-8, ou WM_NAME), ou "".</summary>
    public static string WindowTitle(ulong window)
    {
        if (window == 0) return "";
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return "";
            var bytes = ReadBytes(d, window, XInternAtom(d, "_NET_WM_NAME", false), XInternAtom(d, "UTF8_STRING", false))
                        ?? ReadBytes(d, window, XInternAtom(d, "WM_NAME", false), XA_STRING);
            return bytes == null ? "" : Encoding.UTF8.GetString(bytes).TrimEnd('\0');
        }
    }

    /// <summary>
    /// Janelas de aplicativo abertas (_NET_CLIENT_LIST do gerenciador de janelas), fora as do próprio PhantomOverlay,
    /// áreas de trabalho, painéis e as sem título. Vazio sem gerenciador de janelas.
    /// </summary>
    public static List<(ulong Window, int Pid, string Title)> ClientWindows()
    {
        var list = new List<(ulong, int, string)>();
        ulong[]? wins;
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return list;
            wins = ReadLongs(d, XDefaultRootWindow(d), "_NET_CLIENT_LIST", XA_WINDOW, 4096);
        }
        foreach (var w in wins ?? Array.Empty<ulong>())
        {
            int pid = WindowPid(w);
            if (pid == Environment.ProcessId || IsDesktopOrDock(w)) continue;
            string title = WindowTitle(w);
            if (title.Length > 0) list.Add((w, pid, title));
        }
        return list;
    }

    /// <summary>
    /// Janelas que cobrem um monitor inteiro na área de trabalho atual: em tela cheia (_NET_WM_STATE_FULLSCREEN) ou
    /// maximizadas nos dois sentidos, sem estar minimizadas. Para pausar o papel de parede, que fica escondido atrás delas.
    /// Vazio sem gerenciador de janelas.
    /// </summary>
    public static List<(int X, int Y, int W, int H, bool Fullscreen)> CoveringWindows()
    {
        var list = new List<(int, int, int, int, bool)>();
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return list;
            ulong root = XDefaultRootWindow(d);
            var wins = ReadLongs(d, root, "_NET_CLIENT_LIST", XA_WINDOW, 4096);
            if (wins == null) return list;
            ulong current = ReadLongs(d, root, "_NET_CURRENT_DESKTOP", XA_CARDINAL) is [var c, ..] ? c : 0;
            ulong fs = XInternAtom(d, "_NET_WM_STATE_FULLSCREEN", false), mv = XInternAtom(d, "_NET_WM_STATE_MAXIMIZED_VERT", false),
                mh = XInternAtom(d, "_NET_WM_STATE_MAXIMIZED_HORZ", false), hidden = XInternAtom(d, "_NET_WM_STATE_HIDDEN", false);
            foreach (var w in wins)
            {
                var state = ReadLongs(d, w, "_NET_WM_STATE", XA_ATOM);
                if (state == null || state.Contains(hidden)) continue;
                bool full = state.Contains(fs), max = state.Contains(mv) && state.Contains(mh);
                if (!full && !max) continue;
                if (ReadLongs(d, w, "_NET_WM_DESKTOP", XA_CARDINAL) is [var desk, ..] && desk != 0xFFFFFFFF && desk != current) continue;
                if (IsDesktopOrDock(w)) continue;
                if (WindowRect(w) is { } r) list.Add((r.X, r.Y, r.W, r.H, full));
            }
        }
        return list;
    }

    /// <summary>
    /// Retângulo da janela na tela (coordenadas da raiz, em pixels), ou null se ela não existir mais.
    /// A borda do gerenciador de janelas fica de fora; para achar o monitor (pelo centro) não faz diferença.
    /// </summary>
    public static (int X, int Y, int W, int H)? WindowRect(ulong window)
    {
        if (window == 0) return null;
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero) return null;
            var buf = new byte[XWindowAttributesSize];
            if (XGetWindowAttributes(d, (IntPtr)(long)window, buf) == 0) return null;
            int w = BitConverter.ToInt32(buf, 8), h = BitConverter.ToInt32(buf, 12);
            if (!XTranslateCoordinates(d, window, XDefaultRootWindow(d), 0, 0, out int x, out int y, out _)) return null;
            return (x, y, w, h);
        }
    }

    /// <summary>
    /// Índice do monitor que contém o centro da janela; com o centro fora de todos (janela meio fora da tela),
    /// o monitor mais próximo dele. -1 sem monitores.
    /// </summary>
    public static int ScreenIndexFor(IReadOnlyList<(int X, int Y, int W, int H)> screens, (int X, int Y, int W, int H) window)
    {
        long cx = window.X + window.W / 2, cy = window.Y + window.H / 2;
        int best = -1;
        long bestDist = long.MaxValue;
        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            long dx = cx < s.X ? s.X - cx : cx >= s.X + s.W ? cx - (s.X + s.W - 1) : 0;
            long dy = cy < s.Y ? s.Y - cy : cy >= s.Y + s.H ? cy - (s.Y + s.H - 1) : 0;
            long dist = dx * dx + dy * dy;
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        return best;
    }

    /// <summary>
    /// Tira a janela do gerenciador de janelas (override-redirect): ela fica acima de tudo, inclusive de jogos em tela
    /// cheia, e não aparece no Alt+Tab. Desligado, volta a ser uma janela comum (para poder ser arrastada).
    /// Se a janela estiver na tela, ela é escondida e mostrada de novo para o gerenciador perceber.
    /// </summary>
    public static void SetOverrideRedirect(IntPtr window, bool on)
    {
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero || window == IntPtr.Zero) return;
            bool mapped = IsMapped(d, window);
            if (mapped) { XUnmapWindow(d, window); XSync(d, false); }
            var attrs = new byte[XSetWindowAttributesSize];
            BitConverter.GetBytes(on ? 1 : 0).CopyTo(attrs, OverrideRedirectOffset);
            XChangeWindowAttributes(d, window, CWOverrideRedirect, attrs);
            if (mapped) XMapRaised(d, window);
            XFlush(d);
        }
    }

    /// <summary>Põe a janela no topo da pilha (para janelas override-redirect, que o gerenciador não reordena).</summary>
    public static void Raise(IntPtr window)
    {
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero || window == IntPtr.Zero) return;
            XRaiseWindow(d, window);
            XFlush(d);
        }
    }

    /// <summary>Cliques atravessam a janela (área de entrada vazia, extensão XShape) ou voltam ao normal.</summary>
    public static void SetClickThrough(IntPtr window, bool on)
    {
        lock (_lock)
        {
            var d = Display;
            if (d == IntPtr.Zero || window == IntPtr.Zero) return;
            try
            {
                if (on) XShapeCombineRectangles(d, window, ShapeInput, 0, 0, IntPtr.Zero, 0, ShapeSet, 0);
                else XShapeCombineMask(d, window, ShapeInput, 0, 0, IntPtr.Zero, ShapeSet);
                XFlush(d);
            }
            catch { } // sem libXext: os cliques continuam batendo no overlay, que é pequeno e fica no canto
        }
    }

    private static bool IsMapped(IntPtr d, IntPtr w)
    {
        var buf = new byte[XWindowAttributesSize];
        return XGetWindowAttributes(d, w, buf) != 0 && BitConverter.ToInt32(buf, MapStateOffset) == IsViewable;
    }

    private static ulong[]? ReadLongs(IntPtr d, ulong w, string prop, ulong type, long max = 64)
    {
        if (XGetWindowProperty(d, w, XInternAtom(d, prop, false), 0, max, false, AnyPropertyType, // tolerante: há quem grave com outro tipo
                out _, out int format, out nuint n, out _, out IntPtr data) != 0 || data == IntPtr.Zero) return null;
        try
        {
            if (format != 32 || n == 0) return null;
            var r = new ulong[(int)n];
            for (int i = 0; i < r.Length; i++) r[i] = (ulong)Marshal.ReadInt64(data, i * 8); // formato 32 = long de 64 bits
            return r;
        }
        finally { XFree(data); }
    }

    private static byte[]? ReadBytes(IntPtr d, ulong w, ulong prop, ulong type)
    {
        if (XGetWindowProperty(d, w, prop, 0, 256, false, type, out _, out int format, out nuint n, out _, out IntPtr data) != 0
            || data == IntPtr.Zero) return null;
        try
        {
            if (format != 8 || n == 0) return null;
            var r = new byte[(int)n];
            Marshal.Copy(data, r, 0, r.Length);
            return r;
        }
        finally { XFree(data); }
    }

    private const ulong AnyPropertyType = 0, XA_ATOM = 4, XA_CARDINAL = 6, XA_STRING = 31, XA_WINDOW = 33;
    private const ulong CWOverrideRedirect = 1 << 9;
    // XSetWindowAttributes / XWindowAttributes no Linux 64 bits.
    private const int XSetWindowAttributesSize = 112, OverrideRedirectOffset = 88;
    private const int XWindowAttributesSize = 136, MapStateOffset = 92, IsViewable = 2;
    private const int ShapeInput = 2, ShapeSet = 0;

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern ulong XDefaultRootWindow(IntPtr d);
    [DllImport("libX11.so.6")] private static extern ulong XInternAtom(IntPtr d, string name, bool onlyIfExists);
    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(IntPtr d, ulong w, ulong prop, long offset, long length, bool delete, ulong reqType,
        out ulong actualType, out int actualFormat, out nuint nItems, out nuint bytesAfter, out IntPtr data);
    [DllImport("libX11.so.6")] private static extern int XFree(IntPtr data);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr d);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr d, bool discard);
    [DllImport("libX11.so.6")] private static extern int XUnmapWindow(IntPtr d, IntPtr w);
    [DllImport("libX11.so.6")] private static extern int XMapRaised(IntPtr d, IntPtr w);
    [DllImport("libX11.so.6")] private static extern int XRaiseWindow(IntPtr d, IntPtr w);
    [DllImport("libX11.so.6")] private static extern int XChangeWindowAttributes(IntPtr d, IntPtr w, ulong mask, byte[] attrs);
    [DllImport("libX11.so.6")] private static extern int XGetWindowAttributes(IntPtr d, IntPtr w, byte[] attrs);
    [DllImport("libX11.so.6")]
    private static extern bool XTranslateCoordinates(IntPtr d, ulong src, ulong dest, int srcX, int srcY, out int destX, out int destY, out ulong child);
    [DllImport("libXext.so.6")]
    private static extern void XShapeCombineRectangles(IntPtr d, IntPtr w, int kind, int x, int y, IntPtr rects, int n, int op, int ordering);
    [DllImport("libXext.so.6")] private static extern void XShapeCombineMask(IntPtr d, IntPtr w, int kind, int x, int y, IntPtr mask, int op);
}

/// <summary>
/// Detecção de jogo em primeiro plano no Linux (no Windows quem faz isso é o FrameMonitor, pelos quadros via ETW).
/// O processo da janela ativa é um jogo quando: a janela é da Steam (WM_CLASS "steam_app_N", caso do Proton), o processo
/// foi aberto pela Steam ou pelo Lutris (variáveis de ambiente), ou ele roda de dentro da pasta de um jogo da Biblioteca
/// (Steam, manuais) ou de "steamapps/common". O FPS não é medido daqui: no Linux não há como ler os quadros de outro
/// processo sem injetar código nele; quando o jogo roda com o MangoHud gravando log, ele vem do log (MangoHudLog).
/// </summary>
public static class LinuxGames
{
    public sealed record Game(int Pid, string Name, string? SteamAppId, string? Path);

    private static readonly object _lock = new();
    private static (ulong Window, int Pid, Game? Game) _last;
    private static long _lastAt;

    /// <summary>O jogo em primeiro plano, ou null. Consulta o X no máximo a cada 250 ms.</summary>
    public static Game? Foreground()
    {
        if (!OperatingSystem.IsLinux()) return null;
        lock (_lock)
        {
            if (Environment.TickCount64 - _lastAt < 250) return _last.Game;
            _lastAt = Environment.TickCount64;
            ulong w = X11.ActiveWindow();
            int pid = X11.WindowPid(w);
            if (w == _last.Window && pid == _last.Pid && (pid == 0 || Directory.Exists($"/proc/{pid}"))) return _last.Game;
            Game? g = null;
            try { g = pid > 0 && pid != Environment.ProcessId ? Classify(pid, X11.WindowClass(w)) : null; } catch { }
            _last = (w, pid, g);
            return g;
        }
    }

    /// <summary>A área de trabalho (ou nada) está em primeiro plano?</summary>
    public static bool DesktopForeground()
    {
        if (!X11.Available) return false;
        ulong w = X11.ActiveWindow();
        return w == 0 || X11.IsDesktopOrDock(w);
    }

    /// <summary>Decide se o processo é um jogo e descreve ele.</summary>
    public static Game? Classify(int pid, IReadOnlyList<string> wmClass)
    {
        string comm = ReadText($"/proc/{pid}/comm").Trim();
        if (comm is "steam" or "steamwebhelper" or "PhantomOverlay") return null;

        var env = Environ(pid);
        // Só números: o umu (Heroic, Lutris) usa "steam_app_default" para todos os jogos dele.
        string? appId = wmClass.Select(c => c.StartsWith("steam_app_") ? c["steam_app_".Length..] : null).FirstOrDefault(c => c is { Length: > 0 } && c.All(char.IsDigit));
        appId ??= new[] { "SteamAppId", "SteamGameId", "STEAM_COMPAT_APP_ID" }
            .Select(k => env.TryGetValue(k, out var v) ? v : null).FirstOrDefault(v => v is { Length: > 0 } && v != "0" && v.All(char.IsDigit));

        string? exe = Readlink($"/proc/{pid}/exe"), cwd = Readlink($"/proc/{pid}/cwd");
        string[] args = ReadText($"/proc/{pid}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        string? winExe = args.FirstOrDefault(a => a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !a.Contains(@":\windows\", StringComparison.OrdinalIgnoreCase));

        // Caminho para achar o jogo na Biblioteca: o executável; no Wine/Proton (o executável é o do Wine), a pasta de trabalho.
        bool wine = exe != null && (exe.Contains("/wine") || exe.Contains("/proton", StringComparison.OrdinalIgnoreCase) || winExe != null);
        string? path = wine ? (cwd != null && winExe != null ? System.IO.Path.Combine(cwd, WinFileName(winExe)) : cwd) : exe;

        bool steamDir = new[] { exe, cwd }.Any(p => p != null && p.Contains("/steamapps/common/", StringComparison.OrdinalIgnoreCase)
                                                         && !p.Contains("/steamapps/common/Proton", StringComparison.OrdinalIgnoreCase)
                                                         && !p.Contains("/steamapps/common/SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase));
        // Lutris; umu-launcher (Heroic, Lutris, Faugus); lançadores de jogos em Flatpak.
        bool lutris = env.ContainsKey("LUTRIS_GAME_UUID") || env.ContainsKey("UMU_ID") || env.ContainsKey("GAMEID")
                      || (env.TryGetValue("FLATPAK_ID", out var fid) && fid is "com.heroicgameslauncher.hgl" or "net.lutris.Lutris" or "com.usebottles.bottles");
        bool library = GameMatcher.MatchPath(path) != null || (cwd != null && GameMatcher.MatchPath(cwd + "/") != null);
        if (appId == null && !steamDir && !lutris && !library) return null;
        // Programas do próprio Wine (explorer.exe, services.exe...) rodam de dentro de drive_c/windows: não são jogos.
        if (wine && path != null && path.Contains("/drive_c/windows/", StringComparison.OrdinalIgnoreCase)) return null;

        string name = winExe != null ? System.IO.Path.GetFileName(WinFileName(winExe))
            : exe != null && !wine ? System.IO.Path.GetFileName(exe) : comm;
        return new Game(pid, name, appId, path);
    }

    /// <summary>Processo de um programa do Windows rodando no Wine/Proton (argv[0] é o .exe), fora os do próprio Wine (C:\windows\...).</summary>
    public static bool IsWineGameProcess(int pid)
    {
        string a0 = ReadText($"/proc/{pid}/cmdline").Split('\0')[0];
        return a0.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !a0.Contains(@":\windows\", StringComparison.OrdinalIgnoreCase);
    }

    private static string WinFileName(string winPath) => winPath[(winPath.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];

    /// <summary>Variáveis de ambiente do processo (/proc/PID/environ; vazio se não puder ler).</summary>
    internal static Dictionary<string, string> Environ(int pid)
    {
        var d = new Dictionary<string, string>();
        foreach (var kv in ReadText($"/proc/{pid}/environ").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int i = kv.IndexOf('=');
            if (i > 0) d[kv[..i]] = kv[(i + 1)..];
        }
        return d;
    }

    private static string ReadText(string path)
    {
        try { return File.ReadAllText(path); } catch { return ""; }
    }

    private static string? Readlink(string path)
    {
        try { return new FileInfo(path).LinkTarget; } catch { return null; }
    }
}

/// <summary>
/// Programas em Flatpak (Heroic, Bottles, Steam Flatpak) rodam num namespace de PID próprio: o _NET_WM_PID da janela
/// é o número de dentro da caixa (ex.: 589), que fora dela não existe ou é outro processo. Aqui ele vira o PID real,
/// pela última coluna do "NSpid:" em /proc/&lt;pid&gt;/status.
/// </summary>
internal static class HostPid
{
    private static readonly object _lock = new();
    private static Dictionary<int, List<int>> _map = new(); // PID dentro do namespace → PIDs reais
    private static long _builtAt = -1; // -1 = ainda não montado

    public static int Resolve(int raw)
    {
        // Processo do mesmo usuário com esse PID aqui fora: é ele mesmo (o caso comum, sem Flatpak).
        if (OwnedByUs(raw)) return raw;
        List<int>? cands;
        lock (_lock)
        {
            if (_builtAt < 0 || Environment.TickCount64 - _builtAt > 2000) { _map = Build(); _builtAt = Environment.TickCount64; }
            _map.TryGetValue(raw, out cands);
        }
        if (cands == null || cands.Count == 0) return raw;
        // Vários Flatpaks podem ter o mesmo número: prefere um programa do Windows (jogo no Wine/Proton), depois o mais novo.
        return cands.OrderByDescending(p => Argv0(p).EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ThenByDescending(p => p).First();
    }

    private static bool OwnedByUs(int pid)
    {
        try
        {
            if (!Directory.Exists($"/proc/{pid}")) return false;
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (line.StartsWith("NSpid:") && line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 2) return false;
                if (line.StartsWith("Uid:")) return line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1] == geteuid().ToString();
            }
        }
        catch { }
        return false;
    }

    private static Dictionary<int, List<int>> Build()
    {
        var map = new Dictionary<int, List<int>>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
                try
                {
                    foreach (var line in File.ReadLines(dir + "/status"))
                    {
                        if (!line.StartsWith("NSpid:")) continue;
                        var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (f.Length > 2 && int.TryParse(f[^1], out int inner))
                        {
                            if (!map.TryGetValue(inner, out var l)) map[inner] = l = new List<int>();
                            l.Add(pid);
                        }
                        break;
                    }
                }
                catch { }
            }
        }
        catch { }
        return map;
    }

    private static string Argv0(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline").Split('\0')[0]; } catch { return ""; }
    }

    [System.Runtime.InteropServices.DllImport("libc")] private static extern uint geteuid();
}

