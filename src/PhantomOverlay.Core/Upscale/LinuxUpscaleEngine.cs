using PhantomOverlay.Upscale.Linux;

namespace PhantomOverlay.Upscale;

/// <summary>
/// Motor de upscaling do Linux (X11 + OpenGL), issues #20 e #21. Captura a janela do jogo pelo XComposite
/// (GLX_EXT_texture_from_pixmap, sem cópia pela CPU), detecta quadros novos pelo XDamage, aumenta na GPU com FSR 1 (EASU +
/// RCAS), NIS ou linear e mostra numa janela própria sem borda (override-redirect) por cima do jogo, com os cliques
/// atravessando para ele (XShape). Opcional: geração de quadros 2x por fluxo óptico (experimental).
///
/// Tudo roda numa thread própria com conexão X e contexto OpenGL só dela (Linux/UpscaleSession). Falhas viram o evento
/// Failed com mensagem traduzida; nada aqui derruba o app.
///
/// Wayland: só funciona pelo XWayland (o jogo precisa ser uma janela X11: Proton/Wine e a maioria dos nativos); a janela
/// do motor é do XWayland e pode não ficar por cima de janelas Wayland nativas. Wayland puro (sem DISPLAY): sem suporte.
///
/// Variáveis para testes: PHANTOM_UPSCALE_NO_TFP=1 (força a cópia pela CPU), PHANTOM_UPSCALE_NOPAUSE=1 (não esconde
/// quando o jogo perde o foco), PHANTOM_UPSCALE_DUMP=&lt;pasta&gt; e PHANTOM_UPSCALE_DUMP_MAX=&lt;n&gt; (grava os quadros apresentados).
/// </summary>
public sealed class LinuxUpscaleEngine : IUpscaleEngine
{
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _running;
    private volatile UpscaleSession? _session;
    private volatile UpscaleStats? _stats;

    public string Name => "X11 + OpenGL";
    public bool Running => _running;
    public UpscaleStats? Stats => _running ? _stats : null;
    public event Action<string>? Failed;

    // ---------------- Suporte ----------------

    private static (bool Ok, string? Reason)? _probe;

    public bool IsSupported(out string? reason)
    {
        var p = _probe ??= Probe();
        reason = p.Reason;
        return p.Ok;
    }

    private static (bool, string?) Probe()
    {
        if (!OperatingSystem.IsLinux()) return (false, L.T("O motor de upscaling do Linux só funciona no Linux."));
        bool wayland = string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
                       || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return (false, wayland
                ? L.T("Sessão Wayland sem XWayland: o motor precisa do X11 para capturar a janela do jogo.")
                : L.T("Não há servidor X (DISPLAY vazio)."));
        IntPtr d = IntPtr.Zero;
        try
        {
            d = Xn.XOpenDisplay(IntPtr.Zero);
            if (d == IntPtr.Zero) return (false, L.T("Não foi possível abrir a conexão com o servidor X."));
            string? missing = MissingExtension(d, out bool tfp);
            if (missing != null) return (false, missing);
            var notes = new List<string>();
            if (wayland)
                notes.Add(L.T("Sessão Wayland: funciona com jogos que rodam pelo XWayland (Proton/Wine e a maioria dos nativos), mas a janela do motor pode não ficar por cima de janelas Wayland nativas."));
            if (!tfp)
                notes.Add(L.T("O driver não tem GLX_EXT_texture_from_pixmap: a captura copia cada quadro pela CPU (mais lenta)."));
            return (true, notes.Count > 0 ? string.Join(" ", notes) : null);
        }
        catch (DllNotFoundException ex) { return (false, L.F("Falta uma biblioteca do sistema: {0}", ex.Message)); }
        catch (Exception ex) { return (false, ex.Message); }
        finally { if (d != IntPtr.Zero) try { Xn.XCloseDisplay(d); } catch { } }
    }

    /// <summary>Extensões do X necessárias; devolve o motivo (traduzido) da primeira que faltar, ou null.</summary>
    internal static string? MissingExtension(IntPtr d, out bool tfp)
    {
        tfp = false;
        int major = 0, minor = 2;
        if (Xn.XCompositeQueryExtension(d, out _, out _) == 0 || Xn.XCompositeQueryVersion(d, ref major, ref minor) == 0
            || (major == 0 && minor < 2))
            return L.T("O servidor X não tem a extensão Composite 0.2 (captura de janelas).");
        if (Xn.XDamageQueryExtension(d, out _, out _) == 0)
            return L.T("O servidor X não tem a extensão DAMAGE (aviso de quadro novo).");
        if (Xn.XShapeQueryExtension(d, out _, out _) == 0)
            return L.T("O servidor X não tem a extensão SHAPE (cliques atravessando a janela).");
        if (Glx.glXQueryExtension(d, out _, out _) == 0 || Glx.glXQueryVersion(d, out int gma, out int gmi) == 0 || gma < 1 || (gma == 1 && gmi < 3))
            return L.T("O servidor X não tem GLX 1.3 (OpenGL nas janelas).");
        tfp = Glx.Extensions(d).Split(' ').Contains("GLX_EXT_texture_from_pixmap");
        return null;
    }

    // ---------------- Ligar e desligar ----------------

    public void Start(UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output = null)
    {
        if (!IsSupported(out var why)) throw new InvalidOperationException(why ?? L.T("O motor de upscaling não é suportado nesta sessão."));
        if (target.Window == 0) throw new InvalidOperationException(L.T("Nenhuma janela de jogo escolhida."));
        lock (_lock)
        {
            Stop();
            _stop = false;
            var ready = new ManualResetEventSlim(false);
            Exception? initError = null;
            var cfg = settings.Clone();
            var thread = new Thread(() => ThreadMain(target, cfg, output, ready, e => initError = e))
            {
                IsBackground = true,
                Name = "Upscaling X11",
            };
            _thread = thread;
            thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(15)))
            {
                _stop = true;
                throw new InvalidOperationException(L.T("O motor de upscaling não respondeu ao iniciar."));
            }
            if (initError != null)
            {
                thread.Join(TimeSpan.FromSeconds(3));
                _thread = null;
                throw new InvalidOperationException(Message(initError), initError);
            }
        }
    }

    private void ThreadMain(UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output, ManualResetEventSlim ready, Action<Exception> setInitError)
    {
        UpscaleSession? s = null;
        bool started = false;
        string? failure = null;
        try
        {
            s = new UpscaleSession(target, settings, output, st => _stats = st);
            s.Init();
            _session = s;
            _running = true;
            started = true;
            ready.Set();
            s.Run(() => _stop);
        }
        catch (Exception ex)
        {
            if (!started) setInitError(ex);
            else if (!_stop) failure = Message(ex);
        }
        finally
        {
            _session = null;
            try { s?.Dispose(); } catch { }
            _running = false;
            _stats = null;
            ready.Set();
            if (failure != null)
            {
                try { Failed?.Invoke(failure); } catch { }
            }
        }
    }

    private static string Message(Exception ex) => ex is UpscaleException ? ex.Message
        : ex is DllNotFoundException ? L.F("Falta uma biblioteca do sistema: {0}", ex.Message)
        : L.F("Erro no motor de upscaling: {0}", ex.Message);

    public void Update(UpscaleSettings settings)
    {
        var s = _session;
        if (s != null) s.Pending = settings.Clone();
    }

    public void Stop()
    {
        _stop = true;
        var t = _thread;
        if (t == null) return;
        if (t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(5));
        _thread = null;
    }

    public void Dispose() => Stop();
}
