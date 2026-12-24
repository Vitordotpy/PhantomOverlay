using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhantomOverlay.Wallpaper;

/// <summary>Uma janela de papel de parede: o retângulo dela, os monitores que cobre e o que mostra.</summary>
public sealed record WallpaperSurfaceSpec(string Key, string Name, WallpaperMonitor Area, IReadOnlyList<WallpaperMonitor> Monitors,
    string? Path, WallpaperKind Kind, string Fit, string Effect);

/// <summary>Tudo o que o motor precisa (montado pela tela a partir das configurações e dos monitores).</summary>
public sealed record WallpaperConfig(IReadOnlyList<WallpaperSurfaceSpec> Surfaces, int FpsLimit, bool Hardware, bool Sound, int Volume,
    bool PauseOnFullscreen, bool PauseOnBattery, bool PauseOnLock);

public sealed record WallpaperSurfaceStatus(string Name, string File, WallpaperKind Kind, string State, bool Paused, string? Error, string Info, double Fps);

/// <summary>Retrato do motor para a tela (atualizado a cada segundo pela thread de desenho).</summary>
public sealed record WallpaperStatus(bool Running, string? Error, string? Note, string Gl, IReadOnlyList<WallpaperSurfaceStatus> Surfaces,
    double? CpuTotal, double? CpuCore, IReadOnlyList<string> HwDecoders)
{
    public static readonly WallpaperStatus Stopped = new(false, null, null, "", Array.Empty<WallpaperSurfaceStatus>(), null, null, Array.Empty<string>());
}

/// <summary>
/// Motor do papel de parede animado: uma thread de desenho com um contexto OpenGL ES (EGL) e uma janela por superfície
/// (um monitor, ou todos juntos no modo estendido). Desenha só quando o conteúdo muda e nunca acima do limite de FPS;
/// para sozinho com jogo em tela cheia ou janela maximizada no monitor, na bateria e com a tela bloqueada.
/// Parar (ou o app fechar) destrói as janelas: o fundo original da área de trabalho volta (no Windows, reaplicado).
/// </summary>
public static class WallpaperEngine
{
    private static readonly object _lock = new();
    private static Thread? _thread;
    private static WallpaperConfig? _pending;
    private static bool _hasPending;
    private static readonly AutoResetEvent _wake = new(false);
    private static WallpaperStatus _status = WallpaperStatus.Stopped;

    /// <summary>O retrato mudou (chamado na thread do motor).</summary>
    public static event Action? StatusChanged;

    public static WallpaperStatus Status { get { lock (_lock) return _status; } }

    public static bool Running { get { lock (_lock) return _thread != null; } }

    /// <summary>
    /// Por que o papel de parede não funciona nesta sessão (null = funciona). <paramref name="blocking"/> = nem tenta.
    /// </summary>
    public static string? Unsupported(out bool blocking)
    {
        blocking = false;
        if (OperatingSystem.IsWindows()) return null;
        if (!OperatingSystem.IsLinux()) { blocking = true; return L.T("O papel de parede animado funciona no Windows e no Linux (X11)."); }
        bool wayland = string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
                       || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        bool x = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
        if (!x)
        {
            blocking = true;
            return wayland
                ? L.T("Sessão Wayland sem XWayland: o papel de parede animado precisa do X11. Na tela de login, escolha a sessão \"X11\" (ou \"Xorg\") pela engrenagem.")
                : L.T("Sem servidor gráfico X11 (variável DISPLAY vazia).");
        }
        if (wayland)
            return L.T("Sessão Wayland: o compositor não deixa um programa comum ficar no lugar do fundo da área de trabalho. A janela vai pelo XWayland e pode aparecer por cima das outras ou não aparecer. Para funcionar direito, entre na sessão \"X11\" (ou \"Xorg\") pela engrenagem da tela de login.");
        return null;
    }

    /// <summary>Liga com esta configuração, troca a configuração em uso, ou para (null).</summary>
    public static void Apply(WallpaperConfig? config)
    {
        lock (_lock)
        {
            if (config == null || config.Surfaces.Count == 0)
            {
                if (_thread == null) return;
                _pending = null;
                _hasPending = true;
                _wake.Set();
                return;
            }
            _pending = config;
            _hasPending = true;
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "Wallpaper-render" };
                _thread.Start();
            }
            _wake.Set();
        }
    }

    /// <summary>Para e espera as janelas saírem (ao fechar o app: o fundo original precisa voltar antes).</summary>
    public static void Stop(int waitMs = 4000)
    {
        Thread? t;
        lock (_lock) t = _thread;
        if (t == null) return;
        Apply(null);
        t.Join(waitMs);
    }

    private static void Publish(WallpaperStatus s)
    {
        lock (_lock) _status = s;
        try { StatusChanged?.Invoke(); } catch { }
    }

    // ======================= Thread de desenho =======================

    private sealed class Surface
    {
        public required WallpaperSurfaceSpec Spec;
        public nint Window, EglSurface;
        public WallSource? Source;
        public string? SourceKey;
        public bool Shown, Dirty = true, Paused;
        public string State = "";
        public double LastDraw = -1;
        public int Frames, FramesInWindow;
        public double Fps;
        public double Px, Py; // parallax suavizado
    }

    private sealed class SourceRef
    {
        public required WallSource Source;
        public int Users;
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private static void Run()
    {
        IDesktopHost? host = null;
        EglContext? egl = null;
        WallpaperGl? gl = null;
        var surfaces = new List<Surface>();
        var sources = new Dictionary<string, SourceRef>();
        var options = new SourceOptions();
        WallpaperConfig? config = null;
        string glInfo = "";
        string? fatal = null;
        var sw = Stopwatch.StartNew();
        if (OperatingSystem.IsWindows()) try { timeBeginPeriod(1); } catch { }
        // Tela bloqueada: no Linux é um processo curto (loginctl), então fica numa thread de fundo.
        bool locked = false;
        using var lockCts = new CancellationTokenSource();
        Task? lockTask = null;

        try
        {
            AppLog.Info("Wallpaper", "Ligando o papel de parede animado");
            host = OperatingSystem.IsWindows() ? new WindowsDesktopHost() : new LinuxDesktopHost();
            egl = new EglContext(host.NativeDisplay, window: true);
            gl = new WallpaperGl();
            glInfo = egl.Description;
            AppLog.Info("Wallpaper", "Desenho: " + glInfo);
            WallpaperCpu.Reset();

            lockTask = Task.Run(async () =>
            {
                while (!lockCts.IsCancellationRequested)
                {
                    try
                    {
                        bool want = Volatile.Read(ref config)?.PauseOnLock == true;
                        locked = want && (OperatingSystem.IsWindows() ? WallpaperPause.WindowsLocked() : WallpaperPause.LinuxLocked());
                    }
                    catch { }
                    try { await Task.Delay(OperatingSystem.IsWindows() ? 1000 : 3000, lockCts.Token); } catch { break; }
                }
            });

            double nextPauseCheck = 0, nextMaintain = 0, nextStatus = 0, nextBattery = 0;
            bool onBattery = false;
            bool?[] covered = Array.Empty<bool?>();
            var exposed = new List<nint>();
            var updated = new Dictionary<WallSource, bool>();
            int frame = 0;

            while (true)
            {
                // ---- Configuração nova ----
                bool has;
                WallpaperConfig? next;
                lock (_lock) { has = _hasPending; next = _pending; _hasPending = false; }
                if (has)
                {
                    if (next == null) break;
                    config = next;
                    Reconfigure(next, host, egl, surfaces, sources, options);
                    nextPauseCheck = 0;
                    nextStatus = 0;
                }
                if (config == null) break;

                double now = sw.Elapsed.TotalSeconds;

                // ---- Eventos das janelas ----
                exposed.Clear();
                host.Pump(exposed);
                foreach (var s in surfaces) if (exposed.Contains(s.Window)) s.Dirty = true;

                // ---- Pausas ----
                if (now >= nextBattery)
                {
                    nextBattery = now + 5;
                    onBattery = config.PauseOnBattery && DiskMark.DiskMarkRunner.OnBattery();
                }
                if (now >= nextPauseCheck)
                {
                    nextPauseCheck = now + 1.5;
                    var monitors = surfaces.SelectMany(s => s.Spec.Monitors).Distinct().ToList();
                    covered = config.PauseOnFullscreen ? WallpaperPause.Covered(monitors) : new bool?[monitors.Count];
                    foreach (var s in surfaces)
                    {
                        string state;
                        bool paused = true;
                        var mine = s.Spec.Monitors.Select(m => covered[monitors.IndexOf(m)]).ToList();
                        if (Volatile.Read(ref locked)) state = L.T("Pausado: tela bloqueada");
                        else if (onBattery) state = L.T("Pausado: notebook na bateria");
                        else if (mine.Count > 0 && mine.All(c => c != null))
                            state = mine.Any(c => c == true) ? L.T("Pausado: jogo ou programa em tela cheia") : L.T("Pausado: janela maximizada");
                        else { state = L.T("Rodando"); paused = false; }
                        if (paused != s.Paused) AppLog.Info("Wallpaper", $"{s.Spec.Name}: {(paused ? state : "voltou a rodar")}");
                        s.Paused = paused;
                        s.State = state;
                    }
                    foreach (var (_, r) in sources)
                        r.Source.SetPaused(surfaces.Where(s => s.Source == r.Source).All(s => s.Paused));
                }
                if (now >= nextMaintain)
                {
                    nextMaintain = now + 3;
                    host.Maintain(surfaces.Where(s => s.Shown).Select(s => s.Window).ToList());
                    // Windows: o Explorer reiniciado leva as nossas janelas junto; recria tudo.
                    if (surfaces.Any(s => s.Window != 0 && !host.Alive(s.Window)))
                    {
                        AppLog.Warn("Wallpaper", "As janelas do papel de parede sumiram (a área de trabalho foi recriada); recriando");
                        var cfg = config;
                        Reconfigure(cfg with { Surfaces = Array.Empty<WallpaperSurfaceSpec>() }, host, egl, surfaces, sources, options);
                        if (host is WindowsDesktopHost) { host.Dispose(); host = new WindowsDesktopHost(); }
                        Reconfigure(cfg, host, egl, surfaces, sources, options);
                    }
                }

                // ---- Desenho ----
                (int X, int Y)? cursor = null;
                if (surfaces.Any(s => !s.Paused && (s.Spec.Effect == WallpaperEffect.Parallax || s.Spec.Kind == WallpaperKind.Shader)))
                    cursor = host.Cursor();
                updated.Clear();
                double wake = now + 0.25;
                double minInterval = config.FpsLimit > 0 ? 1.0 / config.FpsLimit : 0;
                frame++;
                foreach (var s in surfaces)
                {
                    var src = s.Source;
                    if (src == null || s.EglSurface == 0) continue;
                    bool wantsDraw = s.Dirty;
                    if (s.Paused && !wantsDraw) continue;
                    double interval = minInterval;
                    bool zoom = s.Spec.Effect == WallpaperEffect.Zoom && s.Spec.Kind == WallpaperKind.Image;
                    bool parallax = s.Spec.Effect == WallpaperEffect.Parallax && s.Spec.Kind == WallpaperKind.Image;
                    if (zoom) interval = Math.Max(interval, 1 / 30.0);
                    if (!wantsDraw && s.LastDraw >= 0 && now - s.LastDraw < interval - 0.0005)
                    {
                        wake = Math.Min(wake, s.LastDraw + interval);
                        continue;
                    }
                    egl.MakeCurrent(s.EglSurface);
                    if (!updated.TryGetValue(src, out bool changed))
                    {
                        try { changed = src.Update(gl); }
                        catch (Exception ex) { src.Error = ex.Message; AppLog.Warn("Wallpaper", $"{s.Spec.Name}: {ex.Message}"); changed = false; }
                        updated[src] = changed;
                    }
                    if (!src.Ready) { wake = Math.Min(wake, now + 0.01); continue; }
                    if (src.Error != null && !s.Shown) { wake = Math.Min(wake, now + 0.25); continue; } // não cobre o fundo com preto

                    double zoomF = 1, px = 0, py = 0;
                    float mx = 0, my = 0;
                    var a = s.Spec.Area;
                    if (cursor is { } c)
                    {
                        mx = c.X - a.X;
                        my = a.H - (c.Y - a.Y); // origem embaixo, como no GLSL
                    }
                    if (parallax)
                    {
                        zoomF = 1.06;
                        double tx = 0, ty = 0;
                        if (cursor is { } cc)
                        {
                            tx = Math.Clamp((cc.X - (a.X + a.W / 2.0)) / (a.W / 2.0), -1, 1);
                            ty = Math.Clamp((cc.Y - (a.Y + a.H / 2.0)) / (a.H / 2.0), -1, 1);
                        }
                        double dt = s.LastDraw < 0 ? 1 : Math.Min(0.25, now - s.LastDraw);
                        double k = Math.Min(1, dt * 5);
                        double nx = s.Px + (-tx - s.Px) * k, ny = s.Py + (-ty - s.Py) * k;
                        if (Math.Abs(nx - s.Px) > 0.0005 || Math.Abs(ny - s.Py) > 0.0005) changed = true;
                        s.Px = nx; s.Py = ny;
                        px = s.Px; py = s.Py;
                    }
                    if (zoom)
                    {
                        double t = src.Clock.Now;
                        zoomF = 1 + 0.08 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * t / 60));
                        changed |= !s.Paused;
                    }
                    if (changed || wantsDraw || !s.Shown)
                    {
                        gl.Begin(a.W, a.H);
                        src.Draw(gl, new DrawContext(a.W, a.H, s.Spec.Fit, zoomF, px, py, mx, my, s.Frames));
                        egl.Swap(s.EglSurface);
                        s.Frames++;
                        s.FramesInWindow++;
                        s.LastDraw = now;
                        s.Dirty = false;
                        if (!s.Shown)
                        {
                            host.Show(s.Window);
                            s.Shown = true;
                            s.Dirty = true; // de novo depois de aparecer
                            AppLog.Info("Wallpaper", $"{s.Spec.Name}: mostrando {System.IO.Path.GetFileName(s.Spec.Path)} ({src.Info})");
                        }
                    }
                    if (s.Paused) continue;
                    double nc = src.NextChange();
                    if (parallax && (Math.Abs(s.Px) > 0.0005 || Math.Abs(s.Py) > 0.0005 || cursor != null)) nc = Math.Min(nc, interval);
                    if (zoom) nc = 0;
                    if (!double.IsPositiveInfinity(nc)) wake = Math.Min(wake, now + Math.Max(nc, interval > 0 && s.LastDraw >= 0 ? s.LastDraw + interval - now : 0));
                }

                // ---- Retrato para a tela ----
                if (now >= nextStatus)
                {
                    double span = nextStatus == 0 ? 1 : now - (nextStatus - 1);
                    nextStatus = now + 1;
                    var cpu = WallpaperCpu.Sample();
                    var list = new List<WallpaperSurfaceStatus>();
                    foreach (var s in surfaces)
                    {
                        s.Fps = s.FramesInWindow / Math.Max(0.2, span);
                        s.FramesInWindow = 0;
                        var src = s.Source;
                        string state = src?.Error != null ? L.T("Erro") : src != null && !src.Ready ? L.T("Carregando…") : s.State;
                        list.Add(new WallpaperSurfaceStatus(s.Spec.Name, System.IO.Path.GetFileName(s.Spec.Path ?? ""), s.Spec.Kind, state,
                            s.Paused, src?.Error, src?.Info ?? "", s.Paused ? 0 : s.Fps));
                    }
                    var hw = sources.Values.Select(r => r.Source.HwDecoder).Where(h => h != null).Distinct().ToList();
                    Publish(new WallpaperStatus(true, null, host.Note, glInfo, list, cpu?.Total, cpu?.OneCore, hw!));
                }

                double waitS = Math.Clamp(wake - sw.Elapsed.TotalSeconds, 0.001, 0.25);
                _wake.WaitOne(TimeSpan.FromSeconds(waitS));
            }
        }
        catch (Exception ex)
        {
            fatal = ex.Message;
            AppLog.Error("Wallpaper", "O papel de parede parou", ex);
        }
        finally
        {
            lockCts.Cancel();
            try
            {
                if (egl != null)
                {
                    egl.MakeCurrent(0);
                    foreach (var r in sources.Values) try { r.Source.Dispose(); } catch { }
                    sources.Clear();
                    foreach (var s in surfaces) egl.DestroySurface(s.EglSurface);
                    gl?.Dispose();
                }
                foreach (var s in surfaces) host?.Destroy(s.Window);
                surfaces.Clear();
                egl?.Dispose();
                host?.Dispose();
            }
            catch (Exception ex) { AppLog.Warn("Wallpaper", "Ao desligar: " + ex.Message); }
            if (OperatingSystem.IsWindows()) try { timeEndPeriod(1); } catch { }
            AppLog.Info("Wallpaper", "Papel de parede desligado; o fundo original da área de trabalho voltou");
            lock (_lock)
            {
                _thread = null;
                // Pedido para ligar de novo enquanto desligava: começa outra thread.
                if (_hasPending && _pending != null)
                {
                    _thread = new Thread(Run) { IsBackground = true, Name = "Wallpaper-render" };
                    _thread.Start();
                }
            }
            Publish(fatal != null
                ? WallpaperStatus.Stopped with { Error = L.F("O papel de parede parou: {0}", fatal) }
                : WallpaperStatus.Stopped);
        }
    }

    private static string SourceKey(WallpaperSurfaceSpec s, WallpaperConfig c) =>
        s.Kind == WallpaperKind.Video ? $"{s.Path}|{s.Kind}|{c.Hardware}|{c.Sound}" : $"{s.Path}|{s.Kind}";

    /// <summary>Ajusta janelas e fontes para a configuração nova, mantendo o que não mudou (sem piscar).</summary>
    private static unsafe void Reconfigure(WallpaperConfig c, IDesktopHost host, EglContext egl, List<Surface> surfaces,
        Dictionary<string, SourceRef> sources, SourceOptions options)
    {
        options.FpsLimit = c.FpsLimit;
        options.Hardware = c.Hardware;
        options.Sound = c.Sound;
        options.Volume = c.Volume;

        void Release(Surface s)
        {
            if (s.SourceKey == null) return;
            if (sources.TryGetValue(s.SourceKey, out var r) && --r.Users <= 0)
            {
                egl.MakeCurrent(0);
                try { r.Source.Dispose(); } catch (Exception ex) { AppLog.Warn("Wallpaper", ex.Message); }
                sources.Remove(s.SourceKey);
            }
            s.Source = null;
            s.SourceKey = null;
        }

        // Janelas que saem (monitor removido, modo trocado) ou mudaram de lugar.
        foreach (var s in surfaces.ToList())
        {
            var spec = c.Surfaces.FirstOrDefault(x => x.Key == s.Spec.Key);
            if (spec != null && spec.Area with { Name = "" } == s.Spec.Area with { Name = "" } && spec.Path != null) continue;
            Release(s);
            egl.DestroySurface(s.EglSurface);
            host.Destroy(s.Window);
            surfaces.Remove(s);
        }
        foreach (var spec in c.Surfaces)
        {
            if (spec.Path == null) continue;
            var s = surfaces.FirstOrDefault(x => x.Spec.Key == spec.Key);
            if (s == null)
            {
                s = new Surface { Spec = spec };
                try
                {
                    s.Window = host.Create(spec.Area.X, spec.Area.Y, spec.Area.W, spec.Area.H, egl.NativeVisualId);
                    s.EglSurface = egl.CreateWindowSurface(s.Window);
                    egl.MakeCurrent(s.EglSurface);
                    Egl.SwapInterval(egl.Display, 0); // o ritmo é nosso (limite de FPS); sem esperar o retraço
                }
                catch (Exception ex)
                {
                    AppLog.Error("Wallpaper", $"{spec.Name}: a janela não pôde ser criada", ex);
                    if (s.Window != 0) host.Destroy(s.Window);
                    throw;
                }
                surfaces.Add(s);
            }
            bool effectChanged = s.Spec.Fit != spec.Fit || s.Spec.Effect != spec.Effect;
            s.Spec = spec;
            if (effectChanged) s.Dirty = true;
            string key = SourceKey(spec, c);
            if (s.SourceKey == key) continue;
            Release(s);
            if (!sources.TryGetValue(key, out var r))
            {
                WallSource src = !File.Exists(spec.Path)
                    ? new ErrorSource(spec.Path, spec.Kind, options, L.T("O arquivo não existe mais (foi movido ou apagado)."))
                    : WallSource.Create(spec.Path, spec.Kind, options);
                try { src.Start(); }
                catch (Exception ex) { src.Error = ex.Message; }
                r = new SourceRef { Source = src };
                sources[key] = r;
            }
            r.Users++;
            s.Source = r.Source;
            s.SourceKey = key;
            s.Dirty = true;
            s.LastDraw = -1;
        }
    }
}
