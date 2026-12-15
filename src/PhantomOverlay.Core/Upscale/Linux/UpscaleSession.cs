using System.Diagnostics;

namespace PhantomOverlay.Upscale.Linux;

/// <summary>
/// Uma sessão do motor do Linux: conexão X própria, janela de saída, contexto OpenGL, captura e o laço de apresentação.
/// Tudo é criado, usado e liberado na thread do motor.
///
/// Laço: lê os eventos do X (DamageNotify = quadro novo do jogo; mudanças da janela do jogo; janela ativa), captura o
/// quadro novo, monta a fila do que apresentar e apresenta um item por vsync (glXSwapBuffers com intervalo 1 seguido de
/// glFinish, que espera a troca). Sem geração de quadros a fila tem só o quadro real. Com ela (2x), cada quadro real novo
/// vira [intermediário entre o anterior e ele, ele mesmo]: o quadro real sai um vsync depois de chegar, que é a latência
/// adicionada (~1 quadro do monitor, mais o custo da interpolação).
/// </summary>
internal sealed unsafe class UpscaleSession : IDisposable
{
    private readonly UpscaleTarget _target;
    private readonly UpscaleRect? _requestedOutput;
    private UpscaleSettings _settings;
    private readonly Action<UpscaleStats> _publish;

    private IntPtr _d;
    private ulong _root, _win, _glxWin, _cmap;
    private IntPtr _ctx;
    private X11Capture? _cap;
    private Renderer? _r;
    private int _damageEvent;
    private ulong _atomActive;
    private bool _wmPresent, _paused, _mapped, _targetHidden;
    private readonly bool _noPause = Environment.GetEnvironmentVariable("PHANTOM_UPSCALE_NOPAUSE") == "1";
    private UpscaleRect _out;

    /// <summary>Configuração nova pedida pela outra thread (Update).</summary>
    public volatile UpscaleSettings? Pending;

    private enum Kind { Real, Interp }
    private readonly Queue<(Kind Kind, long Arrival, int Index)> _queue = new();

    // Medições (zeradas a cada segundo)
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _statsAt;
    private int _captured, _presented, _latencyN;
    private double _latencySum, _gpuSum;
    private int _gpuN;
    private readonly uint[] _queries = new uint[8];
    private readonly bool[] _queryBusy = new bool[8];
    private int _queryNext;
    private bool _queryOpen;
    private int _realIndex;
    private long _lastDamage = long.MinValue / 2;

    // Testes: PHANTOM_UPSCALE_DUMP=<pasta> grava os primeiros quadros apresentados (PPM) com o tipo no nome.
    private readonly string? _dumpDir = Environment.GetEnvironmentVariable("PHANTOM_UPSCALE_DUMP");
    private readonly int _dumpMax = int.TryParse(Environment.GetEnvironmentVariable("PHANTOM_UPSCALE_DUMP_MAX"), out int dm) ? dm : 40;
    private int _dumped;

    public UpscaleSession(UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output, Action<UpscaleStats> publish)
    {
        _target = target;
        _settings = settings.Clone();
        _requestedOutput = output;
        _publish = publish;
    }

    private ulong Target => (ulong)_target.Window;

    // ---------------- Início ----------------

    public void Init()
    {
        _d = Xn.XOpenDisplay(IntPtr.Zero);
        if (_d == IntPtr.Zero) throw new UpscaleException(L.T("Não foi possível abrir a conexão com o servidor X."));
        _root = Xn.XDefaultRootWindow(_d);
        string? missing = LinuxUpscaleEngine.MissingExtension(_d, out bool tfp);
        if (missing != null) throw new UpscaleException(missing);
        if (Environment.GetEnvironmentVariable("PHANTOM_UPSCALE_NO_TFP") == "1") tfp = false;
        Xn.XDamageQueryExtension(_d, out _damageEvent, out _);

        var viewable = Xn.Viewable(_d, Target);
        if (viewable == null) throw new UpscaleException(L.T("A janela do jogo não existe mais."));
        if (viewable == false) throw new UpscaleException(L.T("A janela do jogo não está visível (minimizada?). Volte para o jogo e tente de novo."));

        _out = _requestedOutput ?? PickMonitor();
        CreateWindowAndContext();

        _cap = new X11Capture(_d, Target, tfp);
        if (!_cap.Rebind(out bool gone))
            throw new UpscaleException(gone ? L.T("A janela do jogo não existe mais.") : L.T("A janela do jogo não está visível (minimizada?). Volte para o jogo e tente de novo."));
        _r = new Renderer();
        _r.ResizeOutput(_out.Width, _out.Height);
        _r.ResizeSource(_cap.Width, _cap.Height);
        fixed (uint* q = _queries) Gl.GenQueries(_queries.Length, q);

        // Janela ativa: o motor some enquanto outra janela está em primeiro plano (para não cobrir a área de trabalho).
        _atomActive = Xn.XInternAtom(_d, "_NET_ACTIVE_WINDOW", 0);
        Xn.XSelectInput(_d, _root, Xn.PropertyChangeMask);
        _wmPresent = Xn.ReadLongs(_d, _root, _atomActive) != null;
        UpdatePause();
        uint err = Gl.GetError();
        if (err != 0) throw new UpscaleException(L.F("Erro do OpenGL ao preparar o motor (0x{0:X}).", err));
    }

    /// <summary>Monitor da configuração (ordem do RandR) ou o que contém o centro da janela do jogo.</summary>
    private UpscaleRect PickMonitor()
    {
        var mons = Xn.Monitors(_d);
        if (mons.Count == 0)
        {
            var g = Xn.Geometry(_d, _root);
            return new UpscaleRect(0, 0, g?.W ?? 1920, g?.H ?? 1080);
        }
        if (_settings.Monitor >= 0 && _settings.Monitor < mons.Count) return mons[_settings.Monitor];
        var pos = Xn.RootPosition(_d, Target);
        var geo = Xn.Geometry(_d, Target);
        if (pos == null || geo == null) return mons[0];
        int i = X11.ScreenIndexFor(mons.Select(m => (m.X, m.Y, m.Width, m.Height)).ToList(), (pos.Value.X, pos.Value.Y, geo.Value.W, geo.Value.H));
        return mons[Math.Max(0, i)];
    }

    private void CreateWindowAndContext()
    {
        int screen = Xn.XDefaultScreen(_d);
        int* attrs = stackalloc int[]
        {
            Glx.GLX_X_RENDERABLE, 1, Glx.GLX_DRAWABLE_TYPE, Glx.GLX_WINDOW_BIT, Glx.GLX_RENDER_TYPE, Glx.GLX_RGBA_BIT,
            Glx.GLX_X_VISUAL_TYPE, Glx.GLX_TRUE_COLOR, Glx.GLX_RED_SIZE, 8, Glx.GLX_GREEN_SIZE, 8, Glx.GLX_BLUE_SIZE, 8,
            Glx.GLX_DOUBLEBUFFER, 1, 0,
        };
        IntPtr list = Glx.glXChooseFBConfig(_d, screen, attrs, out int n);
        if (list == IntPtr.Zero || n == 0) throw new UpscaleException(L.T("O driver de vídeo não ofereceu uma configuração OpenGL para a janela do motor."));
        IntPtr cfg = IntPtr.Zero, vi = IntPtr.Zero;
        try
        {
            // Prefere 24 bits (sem alfa na janela: o compositor não tenta misturar com o que está atrás).
            for (int pass = 0; pass < 2 && cfg == IntPtr.Zero; pass++)
                for (int i = 0; i < n; i++)
                {
                    IntPtr c = ((IntPtr*)list)[i];
                    IntPtr v = Glx.glXGetVisualFromFBConfig(_d, c);
                    if (v == IntPtr.Zero) continue;
                    int depth = *(int*)((byte*)v + Xn.XVisualInfoDepth);
                    if (pass == 1 || depth == 24) { cfg = c; vi = v; break; }
                    Xn.XFree(v);
                }
        }
        finally { Xn.XFree(list); }
        if (cfg == IntPtr.Zero) throw new UpscaleException(L.T("O driver de vídeo não ofereceu uma configuração OpenGL para a janela do motor."));

        IntPtr visual = *(IntPtr*)((byte*)vi + Xn.XVisualInfoVisual);
        int vdepth = *(int*)((byte*)vi + Xn.XVisualInfoDepth);
        Xn.XFree(vi);
        _cmap = Xn.XCreateColormap(_d, _root, visual, 0);
        byte* swa = stackalloc byte[Xn.XSetWindowAttributesSize];
        new Span<byte>(swa, Xn.XSetWindowAttributesSize).Clear();
        *(ulong*)(swa + Xn.SwaBackPixel) = 0;          // preto até o primeiro quadro
        *(ulong*)(swa + Xn.SwaBorderPixel) = 0;
        *(int*)(swa + Xn.SwaOverrideRedirect) = 1;     // fora do gerenciador de janelas: sem borda, por cima, sem foco
        *(long*)(swa + Xn.SwaEventMask) = Xn.ExposureMask | Xn.StructureNotifyMask;
        *(ulong*)(swa + Xn.SwaColormap) = _cmap;
        _win = Xn.XCreateWindow(_d, _root, _out.X, _out.Y, (uint)_out.Width, (uint)_out.Height, 0, vdepth, 1 /* InputOutput */, visual,
            Xn.CWBackPixel | Xn.CWBorderPixel | Xn.CWOverrideRedirect | Xn.CWEventMask | Xn.CWColormap, swa);
        if (_win == 0) throw new UpscaleException(L.T("Não foi possível criar a janela do motor."));
        // Cliques e teclado atravessam a janela (área de entrada vazia): vão para o jogo embaixo.
        Xn.XShapeCombineRectangles(_d, _win, Xn.ShapeInput, 0, 0, IntPtr.Zero, 0, Xn.ShapeSet, 0);
        Xn.SetString(_d, _win, "WM_NAME", "STRING", "PhantomOverlay Upscale");
        Xn.SetString(_d, _win, "_NET_WM_NAME", "UTF8_STRING", "PhantomOverlay Upscale");
        Xn.SetCardinal(_d, _win, "_NET_WM_PID", (ulong)Environment.ProcessId);
        Xn.SetCardinal(_d, _win, "_NET_WM_BYPASS_COMPOSITOR", 1); // o compositor pode deixar a janela em tela cheia direto

        _glxWin = Glx.glXCreateWindow(_d, cfg, _win, null);
        _ctx = Glx.glXCreateNewContext(_d, cfg, Glx.GLX_RGBA_TYPE, IntPtr.Zero, 1);
        if (_ctx == IntPtr.Zero) throw new UpscaleException(L.T("Não foi possível criar o contexto OpenGL do motor."));
        if (Glx.glXMakeContextCurrent(_d, _glxWin, _glxWin, _ctx) == 0)
            throw new UpscaleException(L.T("Não foi possível criar o contexto OpenGL do motor."));
        Glx.LoadExtensions();
        Gl.Load();
        if (!GlVersionOk(Gl.Str(Gl.VERSION)))
            throw new UpscaleException(L.F("O motor precisa de OpenGL 3.3 ou mais novo (o driver oferece {0}).", Gl.Str(Gl.VERSION)));
        // VSync: apresenta no ritmo do monitor.
        if (Glx.SwapIntervalEXT != null) Glx.SwapIntervalEXT(_d, _glxWin, 1);
        else if (Glx.SwapIntervalMESA != null) Glx.SwapIntervalMESA(1);
        else if (Glx.SwapIntervalSGI != null) Glx.SwapIntervalSGI(1);
    }

    private static bool GlVersionOk(string v)
    {
        var parts = v.Split(' ')[0].Split('.');
        return parts.Length >= 2 && int.TryParse(parts[0], out int a) && int.TryParse(parts[1], out int b) && (a > 3 || a == 3 && b >= 3);
    }

    // ---------------- Laço ----------------

    public void Run(Func<bool> stop)
    {
        var cap = _cap!;
        var r = _r!;
        bool dirty = true;        // apresenta um quadro logo ao ligar, mesmo sem dano novo
        long arrival = _clock.ElapsedTicks;
        bool needRebind = false;
        _statsAt = _clock.ElapsedTicks;
        byte* ev = stackalloc byte[Xn.AnyXEventSize];
        var pfd = new Xn.PollFd { fd = Xn.XConnectionNumber(_d), events = Xn.POLLIN };

        while (!stop())
        {
            // 1. Eventos do X
            bool activeChanged = false, expose = false;
            while (Xn.XPending(_d) > 0)
            {
                Xn.XNextEvent(_d, ev);
                int type = *(int*)ev & 0x7f;
                if (type == _damageEvent)
                {
                    cap.Subtract();
                    long t = _clock.ElapsedTicks;
                    if (!dirty) arrival = t;
                    dirty = true;
                    // Um quadro pode chegar em vários pedaços (ex.: XPutImage em faixas): danos a menos de 1,5 ms contam como um.
                    if (t - _lastDamage > Stopwatch.Frequency * 15 / 10000) _captured++;
                    _lastDamage = t;
                    continue;
                }
                ulong w = *(ulong*)(ev + 40); // XConfigureEvent/XMapEvent/XUnmapEvent/XDestroyWindowEvent.window
                switch (type)
                {
                    case Xn.DestroyNotify when w == Target:
                        throw new UpscaleException(L.T("A janela do jogo fechou."));
                    case Xn.UnmapNotify when w == Target:
                        _targetHidden = true;
                        break;
                    case Xn.MapNotify when w == Target:
                        _targetHidden = false;
                        needRebind = true;
                        break;
                    case Xn.ConfigureNotify when w == Target:
                        int cw = *(int*)(ev + 56), ch = *(int*)(ev + 60);
                        if (cw != cap.Width || ch != cap.Height) needRebind = true;
                        break;
                    case Xn.ReparentNotify when w == Target:
                        needRebind = true;
                        break;
                    case Xn.PropertyNotify when *(ulong*)(ev + 32) == _root && *(ulong*)(ev + 40) == _atomActive:
                        activeChanged = true;
                        break;
                    case Xn.Expose when *(ulong*)(ev + 32) == _win:
                        expose = true;
                        break;
                }
            }

            // 2. Configuração nova
            if (Pending is { } ns)
            {
                Pending = null;
                bool fgChanged = ns.FrameGen != _settings.FrameGen;
                _settings = ns;
                if (fgChanged)
                {
                    _queue.Clear();
                    if (_settings.FrameGen == FrameGenMode.X2) r.EnsurePrevLuma();
                }
                expose = true;
            }

            if (activeChanged) UpdatePause();
            bool show = !_paused && !_targetHidden;
            if (show != _mapped)
            {
                if (show) { Xn.XMapRaised(_d, _win); expose = true; }
                else Xn.XUnmapWindow(_d, _win);
                Xn.XFlush(_d);
                _mapped = show;
            }
            if (!show)
            {
                PublishStats();
                Wait(ref pfd, 100);
                continue;
            }

            // 3. Janela do jogo mudou de tamanho ou voltou: novo pixmap
            if (needRebind)
            {
                needRebind = false;
                if (!cap.Rebind(out bool gone))
                {
                    if (gone) throw new UpscaleException(L.T("A janela do jogo fechou."));
                    Wait(ref pfd, 50);
                    needRebind = true;
                    continue;
                }
                r.ResizeSource(cap.Width, cap.Height);
                _queue.Clear();
                dirty = true;
            }

            // 4. Quadro novo do jogo
            bool fg = _settings.FrameGen == FrameGenMode.X2;
            if (dirty)
            {
                dirty = false;
                BeginGpu();
                var (tex, flip) = cap.Acquire(r);
                if (tex != 0)
                {
                    r.CopyIn(tex, flip, fg);
                    cap.ReleaseFrame();
                    _realIndex++;
                    // Ainda havia algo na fila: o jogo chega mais rápido do que dá para apresentar real + intermediário
                    // (jogo acima da metade do monitor, ou GPU sem folga). Descarta o atrasado e mostra só o real,
                    // para a geração de quadros nunca atrasar os quadros de verdade.
                    bool behind = _queue.Count > 0;
                    _queue.Clear();
                    if (fg && r.HasPair && !behind)
                    {
                        r.ComputeFlow();
                        _queue.Enqueue((Kind.Interp, arrival, _realIndex));
                    }
                    _queue.Enqueue((Kind.Real, arrival, _realIndex));
                }
                else cap.ReleaseFrame();
            }
            else if (expose && _queue.Count == 0 && r.CurrentColor != 0)
                _queue.Enqueue((Kind.Real, -1, _realIndex));

            // 5. Apresenta um item por vsync
            if (_queue.Count > 0)
            {
                var item = _queue.Dequeue();
                BeginGpu();
                uint src = r.CurrentColor;
                if (item.Kind == Kind.Interp)
                {
                    r.RenderInterp(0.5f);
                    src = r.MidColor;
                }
                r.Present(src, _settings.Filter, (float)Math.Clamp(_settings.Sharpness, 0, 1));
                if (_settings.ShowStats) r.DrawText(_lastText);
                EndGpu();
                // Teste: lê o quadro antes da troca (depois dela, o buffer de trás fica indefinido, como no driver da NVIDIA).
                Dump(item.Kind == Kind.Interp ? "interp" : "real", item.Index);
                Glx.glXSwapBuffers(_d, _glxWin);
                Gl.Finish(); // espera a troca (vsync): o laço anda no ritmo do monitor e a latência fica medida
                _presented++;
                if (item.Kind == Kind.Real && item.Arrival >= 0)
                {
                    _latencySum += (_clock.ElapsedTicks - item.Arrival) * 1000.0 / Stopwatch.Frequency;
                    _latencyN++;
                }
            }
            else
            {
                EndGpu();
                Wait(ref pfd, 4);
            }
            CollectGpu();
            PublishStats();
        }
    }

    /// <summary>Espera dados do servidor X (quadro novo, evento) ou o tempo passar.</summary>
    private void Wait(ref Xn.PollFd pfd, int ms)
    {
        if (Xn.XEventsQueued(_d, Xn.QueuedAlready) > 0) return;
        Xn.XFlush(_d);
        pfd.revents = 0;
        Xn.poll(ref pfd, 1, ms);
    }

    /// <summary>Pausa enquanto outra janela está em primeiro plano (sem gerenciador de janelas, nunca pausa).</summary>
    private void UpdatePause()
    {
        if (_noPause || !_wmPresent) { _paused = false; return; }
        var a = Xn.ReadLongs(_d, _root, _atomActive);
        _paused = a is not [var active, ..] || active != Target;
    }

    // ---------------- Medições ----------------

    private string _lastText = "";

    private void BeginGpu()
    {
        if (_queryOpen) return;
        int i = _queryNext;
        if (_queryBusy[i]) return; // resultado ainda não lido: pula a medição deste quadro
        Gl.BeginQuery(Gl.TIME_ELAPSED, _queries[i]);
        _queryOpen = true;
    }

    private void EndGpu()
    {
        if (!_queryOpen) return;
        Gl.EndQuery(Gl.TIME_ELAPSED);
        _queryBusy[_queryNext] = true;
        _queryNext = (_queryNext + 1) % _queries.Length;
        _queryOpen = false;
    }

    private void CollectGpu()
    {
        for (int i = 0; i < _queries.Length; i++)
        {
            if (!_queryBusy[i]) continue;
            int avail;
            Gl.GetQueryObjectiv(_queries[i], Gl.QUERY_RESULT_AVAILABLE, &avail);
            if (avail == 0) continue;
            ulong ns;
            Gl.GetQueryObjectui64v(_queries[i], Gl.QUERY_RESULT, &ns);
            _queryBusy[i] = false;
            // A primeira medição de um contexto novo pode vir sem a marca de início (visto no Mesa): descarta absurdos.
            if (ns > 1_000_000_000UL) continue;
            _gpuSum += ns / 1e6;
            _gpuN++;
        }
    }

    private void PublishStats()
    {
        long now = _clock.ElapsedTicks;
        double secs = (now - _statsAt) / (double)Stopwatch.Frequency;
        if (secs < 1) return;
        var r = _r!;
        var cap = _cap!;
        double capFps = _captured / secs, outFps = _presented / secs;
        // GPU por quadro exibido: cada medição cobre uma volta do laço que apresentou um quadro (captura, fluxo e escala).
        double gpu = _gpuN > 0 ? _gpuSum / _gpuN : 0;
        double lat = _latencyN > 0 ? _latencySum / _latencyN : 0;
        var d = r.Dst;
        _publish(new UpscaleStats(cap.Width, cap.Height, d.Width, d.Height, Math.Round(capFps, 1), Math.Round(outFps, 1), Math.Round(gpu, 2), Math.Round(lat, 1)));
        string filter = _settings.Filter switch { UpscaleFilter.Fsr => "FSR", UpscaleFilter.Nis => "NIS", _ => "LIN" };
        _lastText = $"{filter} {cap.Width}X{cap.Height}>{d.Width}X{d.Height} {capFps:0}>{outFps:0} FPS GPU {gpu:0.0} MS LAT {lat:0} MS"
            .Replace(',', '.');
        _statsAt = now;
        _captured = _presented = _latencyN = _gpuN = 0;
        _latencySum = _gpuSum = 0;
    }

    private void Dump(string kind, int index)
    {
        if (string.IsNullOrEmpty(_dumpDir) || _dumped >= _dumpMax) return;
        try
        {
            var r = _r!;
            var rgb = r.ReadWindow();
            Directory.CreateDirectory(_dumpDir);
            string file = Path.Combine(_dumpDir, $"{_dumped:D4}_{kind}_{index:D4}.ppm");
            using var fs = File.Create(file);
            var header = System.Text.Encoding.ASCII.GetBytes($"P6\n{r.OutW} {r.OutH}\n255\n");
            fs.Write(header);
            fs.Write(rgb);
            _dumped++;
        }
        catch { }
    }

    // ---------------- Fim ----------------

    public void Dispose()
    {
        if (_d == IntPtr.Zero) return;
        try
        {
            if (_ctx != IntPtr.Zero)
            {
                Glx.glXMakeContextCurrent(_d, _glxWin, _glxWin, _ctx);
                if (_queries[0] != 0) fixed (uint* q = _queries) Gl.DeleteQueries(_queries.Length, q);
                _r?.Dispose();
                _cap?.Dispose();
                Glx.glXMakeContextCurrent(_d, 0, 0, IntPtr.Zero);
                Glx.glXDestroyContext(_d, _ctx);
            }
            else _cap?.Dispose();
        }
        catch { }
        try
        {
            if (_glxWin != 0) Glx.glXDestroyWindow(_d, _glxWin);
            if (_win != 0) Xn.XDestroyWindow(_d, _win);
            if (_cmap != 0) Xn.XFreeColormap(_d, _cmap);
            Xn.XSync(_d, 0);
        }
        catch { }
        Xn.XCloseDisplay(_d); // também desfaz o redirecionamento da janela do jogo
        _d = IntPtr.Zero;
    }
}
