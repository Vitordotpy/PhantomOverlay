using System.Runtime.InteropServices;
using System.Text;

namespace PhantomOverlay.Wallpaper;

/// <summary>As janelas do papel de parede, que ficam no lugar do fundo da área de trabalho.</summary>
internal interface IDesktopHost : IDisposable
{
    /// <summary>Display* do X11 (Linux) ou 0 (Windows: o ANGLE não precisa).</summary>
    nint NativeDisplay { get; }
    /// <summary>Cria uma janela no retângulo (pixels físicos, coordenadas da área de trabalho inteira).</summary>
    nint Create(int x, int y, int w, int h, int visualId);
    /// <summary>Mostra a janela (depois de a superfície EGL existir e ter o primeiro quadro, para não piscar).</summary>
    void Show(nint window);
    void Destroy(nint window);
    /// <summary>Trata os eventos pendentes; devolve as janelas que precisam ser redesenhadas (expostas).</summary>
    void Pump(List<nint> exposed);
    /// <summary>Posição do mouse na área de trabalho, se der para saber.</summary>
    (int X, int Y)? Cursor();
    /// <summary>A janela ainda está no lugar (no Windows, o Explorer pode ter sido reiniciado e levado ela junto).</summary>
    bool Alive(nint window);
    /// <summary>Manutenção periódica (manter abaixo dos ícones da área de trabalho).</summary>
    void Maintain(IReadOnlyCollection<nint> windows);
    /// <summary>Observação sobre a área de trabalho para a tela (ícones, compositor), já traduzida, ou null.</summary>
    string? Note { get; }
}

/// <summary>
/// Linux X11: uma janela por superfície, do tipo _NET_WM_WINDOW_TYPE_DESKTOP, em todas as áreas de trabalho, fora da
/// barra de tarefas e do Alt+Tab, sem receber cliques (área de entrada vazia, XShape) e abaixo de tudo. O gerenciador de
/// janelas (Mutter/GNOME, KWin, Xfwm, Openbox...) a põe na camada da área de trabalho, embaixo das outras janelas.
/// Com ícones na área de trabalho (no GNOME, a extensão Desktop Icons NG/DING ou os ícones do Zorin), a janela de ícones
/// também é do tipo DESKTOP: a nossa é baixada para ficar embaixo dela, e os ícones continuam por cima do vídeo.
/// Fechar a janela (ou o app cair) devolve na hora o fundo que o sistema desenha: nada no papel de parede real é mudado.
/// </summary>
internal sealed unsafe class LinuxDesktopHost : IDesktopHost
{
    private const string X11 = "libX11.so.6", Xext = "libXext.so.6";
    private nint _d;
    private ulong _root;
    private readonly HashSet<ulong> _mine = new();
    private readonly Dictionary<ulong, ulong> _colormaps = new();
    private ulong _aType, _aDesktop, _aState, _aBelow, _aSkipTaskbar, _aSkipPager, _aSticky, _aWmDesktop, _aStacking, _aRestack, _aClientList,
        _aName, _aUtf8, _aMotif, _aPid;
    private int _foreignDesktops = -1;

    public nint NativeDisplay => _d;

    public string? Note => _foreignDesktops > 0
        ? L.T("Ícones da área de trabalho detectados: o papel de parede fica embaixo deles.")
        : null;

    [DllImport(X11)] private static extern nint XOpenDisplay(nint name);
    [DllImport(X11)] private static extern int XCloseDisplay(nint d);
    [DllImport(X11)] private static extern ulong XDefaultRootWindow(nint d);
    [DllImport(X11)] private static extern int XDefaultScreen(nint d);
    [DllImport(X11)] private static extern ulong XInternAtom(nint d, string name, int onlyIfExists);
    [DllImport(X11)]
    private static extern ulong XCreateWindow(nint d, ulong parent, int x, int y, uint w, uint h, uint border, int depth, uint cls,
        nint visual, ulong valueMask, byte* attrs);
    [DllImport(X11)] private static extern ulong XCreateColormap(nint d, ulong w, nint visual, int alloc);
    [DllImport(X11)] private static extern int XFreeColormap(nint d, ulong cmap);
    [DllImport(X11)] private static extern int XMapWindow(nint d, ulong w);
    [DllImport(X11)] private static extern int XLowerWindow(nint d, ulong w);
    [DllImport(X11)] private static extern int XDestroyWindow(nint d, ulong w);
    [DllImport(X11)] private static extern int XFlush(nint d);
    [DllImport(X11)] private static extern int XSync(nint d, int discard);
    [DllImport(X11)] private static extern int XPending(nint d);
    [DllImport(X11)] private static extern int XNextEvent(nint d, byte* ev);
    [DllImport(X11)] private static extern int XFree(nint p);
    [DllImport(X11)] private static extern nint XGetVisualInfo(nint d, long mask, byte* template, out int n);
    [DllImport(X11)] private static extern int XChangeProperty(nint d, ulong w, ulong prop, ulong type, int format, int mode, byte* data, int n);
    [DllImport(X11)]
    private static extern int XGetWindowProperty(nint d, ulong w, ulong prop, long offset, long length, int delete, ulong reqType,
        out ulong actualType, out int actualFormat, out nuint nItems, out nuint bytesAfter, out nint data);
    [DllImport(X11)] private static extern int XSetWMNormalHints(nint d, ulong w, byte* hints);
    [DllImport(X11)] private static extern int XSendEvent(nint d, ulong w, int propagate, long mask, byte* ev);
    [DllImport(X11)]
    private static extern int XQueryPointer(nint d, ulong w, out ulong root, out ulong child, out int rx, out int ry, out int wx, out int wy, out uint mask);
    [DllImport(Xext)]
    private static extern void XShapeCombineRectangles(nint d, ulong w, int kind, int x, int y, nint rects, int n, int op, int ordering);

    private const ulong XA_ATOM = 4, XA_CARDINAL = 6, XA_STRING = 31, XA_WINDOW = 33;
    private const ulong CWBackPixel = 1 << 1, CWBorderPixel = 1 << 3, CWEventMask = 1 << 11, CWColormap = 1 << 13;
    private const long ExposureMask = 1L << 15, StructureNotifyMask = 1L << 17;
    private const long SubstructureRedirectMask = 1L << 20, SubstructureNotifyMask = 1L << 19;
    private const int Expose = 12, ClientMessage = 33;

    public LinuxDesktopHost()
    {
        _d = XOpenDisplay(0);
        if (_d == 0) throw new InvalidOperationException(L.T("Não foi possível conectar ao servidor gráfico (X11)."));
        _root = XDefaultRootWindow(_d);
        ulong A(string n) => XInternAtom(_d, n, 0);
        _aType = A("_NET_WM_WINDOW_TYPE"); _aDesktop = A("_NET_WM_WINDOW_TYPE_DESKTOP"); _aState = A("_NET_WM_STATE");
        _aBelow = A("_NET_WM_STATE_BELOW"); _aSkipTaskbar = A("_NET_WM_STATE_SKIP_TASKBAR"); _aSkipPager = A("_NET_WM_STATE_SKIP_PAGER");
        _aSticky = A("_NET_WM_STATE_STICKY"); _aWmDesktop = A("_NET_WM_DESKTOP"); _aStacking = A("_NET_CLIENT_LIST_STACKING");
        _aRestack = A("_NET_RESTACK_WINDOW"); _aClientList = A("_NET_CLIENT_LIST"); _aName = A("_NET_WM_NAME"); _aUtf8 = A("UTF8_STRING");
        _aMotif = A("_MOTIF_WM_HINTS"); _aPid = A("_NET_WM_PID");
    }

    public nint Create(int x, int y, int w, int h, int visualId)
    {
        // Visual pedido pela configuração da EGL (senão, o padrão da tela).
        nint visual = 0;
        int depth = 24;
        if (visualId != 0)
        {
            byte* tmpl = stackalloc byte[64];
            new Span<byte>(tmpl, 64).Clear();
            *(ulong*)(tmpl + 8) = (ulong)visualId; // XVisualInfo.visualid
            nint vi = XGetVisualInfo(_d, 1 /* VisualIDMask */, tmpl, out int n);
            if (vi != 0 && n > 0) { visual = *(nint*)vi; depth = *(int*)((byte*)vi + 20); }
            if (vi != 0) XFree(vi);
        }
        byte* attrs = stackalloc byte[112]; // XSetWindowAttributes
        new Span<byte>(attrs, 112).Clear();
        ulong mask = CWBackPixel | CWBorderPixel | CWEventMask;
        *(long*)(attrs + 72) = ExposureMask | StructureNotifyMask; // event_mask
        ulong cmap = 0;
        if (visual != 0)
        {
            cmap = XCreateColormap(_d, _root, visual, 0);
            *(ulong*)(attrs + 96) = cmap;
            mask |= CWColormap;
        }
        ulong win = XCreateWindow(_d, _root, x, y, (uint)Math.Max(1, w), (uint)Math.Max(1, h), 0, visual != 0 ? depth : 0, 1 /* InputOutput */,
            visual, mask, attrs);
        if (win == 0) throw new InvalidOperationException("XCreateWindow");
        if (cmap != 0) _colormaps[win] = cmap;
        _mine.Add(win);

        Atoms(win, _aType, _aDesktop);
        Atoms(win, _aState, _aBelow, _aSkipTaskbar, _aSkipPager, _aSticky);
        Cardinal(win, _aWmDesktop, 0xFFFFFFFF);
        Cardinal(win, _aPid, (ulong)Environment.ProcessId);
        Text(win, _aName, _aUtf8, "PhantomOverlay - " + L.T("Papel de parede"));
        Text(win, XInternAtom(_d, "WM_NAME", 0), XA_STRING, "PhantomOverlay wallpaper");
        Text(win, XInternAtom(_d, "WM_CLASS", 0), XA_STRING, "phantomoverlay-wallpaper\0PhantomOverlay\0");
        // Sem bordas para gerenciadores que não conhecem o tipo DESKTOP.
        long* motif = stackalloc long[5] { 2, 0, 0, 0, 0 };
        XChangeProperty(_d, win, _aMotif, _aMotif, 32, 0, (byte*)motif, 5);
        // Posição e tamanho fixos, pedidos pelo programa.
        byte* hints = stackalloc byte[80]; // XSizeHints
        new Span<byte>(hints, 80).Clear();
        *(long*)hints = 1 | 2 | 4 | 8 | 16 | 32; // USPosition | USSize | PPosition | PSize | PMinSize | PMaxSize
        int* hi = (int*)(hints + 8);
        hi[0] = x; hi[1] = y; hi[2] = w; hi[3] = h; hi[4] = w; hi[5] = h; hi[6] = w; hi[7] = h;
        XSetWMNormalHints(_d, win, hints);
        // Cliques atravessam (vão para a área de trabalho e para os ícones).
        try { XShapeCombineRectangles(_d, win, 2 /* ShapeInput */, 0, 0, 0, 0, 0 /* ShapeSet */, 0); } catch { }
        XFlush(_d);
        return (nint)win;
    }

    public void Show(nint window)
    {
        XMapWindow(_d, (ulong)window);
        XLowerWindow(_d, (ulong)window);
        XFlush(_d);
        _foreignDesktops = -1;
    }

    public void Destroy(nint window)
    {
        ulong w = (ulong)window;
        if (!_mine.Remove(w)) return;
        XDestroyWindow(_d, w);
        if (_colormaps.Remove(w, out var c)) XFreeColormap(_d, c);
        XFlush(_d);
    }

    public void Pump(List<nint> exposed)
    {
        byte* ev = stackalloc byte[192];
        while (XPending(_d) > 0)
        {
            XNextEvent(_d, ev);
            int type = *(int*)ev;
            if (type == Expose && *(int*)(ev + 56) == 0) // XExposeEvent.count == 0: último pedaço exposto
            {
                ulong w = *(ulong*)(ev + 32);
                if (_mine.Contains(w)) exposed.Add((nint)w);
            }
        }
    }

    public (int X, int Y)? Cursor() =>
        XQueryPointer(_d, _root, out _, out _, out int x, out int y, out _, out _, out _) != 0 ? (x, y) : null;

    public bool Alive(nint window) => _mine.Contains((ulong)window);

    /// <summary>Mantém as nossas janelas abaixo das outras janelas DESKTOP (ícones). Barato: uma leitura da pilha.</summary>
    public void Maintain(IReadOnlyCollection<nint> windows)
    {
        var stack = ReadLongs(_root, _aStacking) ?? ReadLongs(_root, _aClientList);
        if (stack == null) return;
        int foreign = 0;
        int lowestForeign = int.MaxValue;
        for (int i = 0; i < stack.Length; i++)
        {
            ulong w = stack[i];
            if (_mine.Contains(w)) continue;
            var types = ReadLongs(w, _aType);
            if (types != null && types.Contains(_aDesktop)) { foreign++; lowestForeign = Math.Min(lowestForeign, i); }
        }
        if (foreign != _foreignDesktops)
        {
            if (foreign > 0) AppLog.Info("Wallpaper", $"Outras janelas da área de trabalho (ícones): {foreign}; o papel de parede fica embaixo delas");
            _foreignDesktops = foreign;
        }
        if (foreign == 0) return;
        byte* e = stackalloc byte[192];
        foreach (var win in windows)
        {
            int idx = Array.IndexOf(stack, (ulong)win);
            if (idx < 0 || idx < lowestForeign) continue;
            // Acima dos ícones: pede ao gerenciador para descer (como um "pager" faria) e baixa também pelo jeito antigo.
            new Span<byte>(e, 192).Clear();
            *(int*)e = ClientMessage;
            *(ulong*)(e + 32) = (ulong)win;          // window
            *(ulong*)(e + 40) = _aRestack;           // message_type
            *(int*)(e + 48) = 32;                    // format
            long* l = (long*)(e + 56);
            l[0] = 2;                                // fonte: pager
            l[1] = (long)stack[lowestForeign];       // irmã: a janela de ícones mais baixa
            l[2] = 1;                                // Below
            XSendEvent(_d, _root, 0, SubstructureRedirectMask | SubstructureNotifyMask, e);
            XLowerWindow(_d, (ulong)win);
        }
        XFlush(_d);
    }

    private ulong[]? ReadLongs(ulong w, ulong prop)
    {
        if (XGetWindowProperty(_d, w, prop, 0, 4096, 0, 0, out _, out int format, out nuint n, out _, out nint data) != 0 || data == 0) return null;
        try
        {
            if (format != 32 || n == 0) return null;
            var r = new ulong[(int)n];
            for (int i = 0; i < r.Length; i++) r[i] = (ulong)Marshal.ReadInt64(data, i * 8);
            return r;
        }
        finally { XFree(data); }
    }

    private void Atoms(ulong w, ulong prop, params ulong[] values)
    {
        long* v = stackalloc long[values.Length];
        for (int i = 0; i < values.Length; i++) v[i] = (long)values[i];
        XChangeProperty(_d, w, prop, XA_ATOM, 32, 0, (byte*)v, values.Length);
    }

    private void Cardinal(ulong w, ulong prop, ulong value)
    {
        long v = (long)value;
        XChangeProperty(_d, w, prop, XA_CARDINAL, 32, 0, (byte*)&v, 1);
    }

    private void Text(ulong w, ulong prop, ulong type, string value)
    {
        var b = Encoding.UTF8.GetBytes(value);
        fixed (byte* p = b) XChangeProperty(_d, w, prop, type, 8, 0, p, b.Length);
    }

    public void Dispose()
    {
        foreach (var w in _mine.ToList()) Destroy((nint)w);
        if (_d != 0) { XSync(_d, 0); XCloseDisplay(_d); }
        _d = 0;
    }
}
