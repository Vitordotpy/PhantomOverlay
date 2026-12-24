using System.Runtime.InteropServices;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// Windows: janelas filhas da WorkerW, a janela que o Explorer cria atrás dos ícones da área de trabalho quando o Progman
/// recebe a mensagem 0x052C (a mesma usada na animação de troca de papel de parede). No Windows 11 24H2 a WorkerW passou
/// a ser filha do Progman: a nossa janela entra no Progman, entre os ícones (SHELLDLL_DefView) e a WorkerW.
/// Ao parar, as janelas são destruídas e o papel de parede atual do Windows é aplicado de novo (só na sessão, sem mudar
/// a escolha salva), para a área de trabalho não ficar com o último quadro nem preta.
/// Roda inteiro na thread de desenho (que cria as janelas e trata as mensagens delas).
/// </summary>
internal sealed unsafe class WindowsDesktopHost : IDesktopHost
{
    private const string User = "user32.dll";
    private nint _parent, _defView, _instance;
    private bool _childOfProgman;
    private readonly HashSet<nint> _mine = new();
    private static ushort _class;

    public nint NativeDisplay => 0;
    public string? Note => _childOfProgman ? L.T("Windows 11 24H2 ou mais novo: modo de área de trabalho novo do Explorer.") : null;

    [DllImport(User, CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string? cls, string? title);
    [DllImport(User, CharSet = CharSet.Unicode)] private static extern nint FindWindowExW(nint parent, nint after, string? cls, string? title);
    [DllImport(User)] private static extern nint SendMessageTimeoutW(nint h, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport(User)] private static extern int EnumWindows(delegate* unmanaged<nint, nint, int> cb, nint l);
    [DllImport(User, CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(WNDCLASSEX* wc);
    [DllImport(User, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint ex, nint cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport(User)] private static extern int DestroyWindow(nint h);
    [DllImport(User)] private static extern nint SetParent(nint child, nint parent);
    [DllImport(User)] private static extern nint GetParent(nint h);
    [DllImport(User)] private static extern int IsWindow(nint h);
    [DllImport(User)] private static extern int ShowWindow(nint h, int cmd);
    [DllImport(User)] private static extern int SetWindowPos(nint h, nint after, int x, int y, int w, int hh, uint flags);
    [DllImport(User)] private static extern int MapWindowPoints(nint from, nint to, POINT* pts, uint n);
    [DllImport(User)] private static extern int PeekMessageW(MSG* m, nint h, uint min, uint max, uint remove);
    [DllImport(User)] private static extern int TranslateMessage(MSG* m);
    [DllImport(User)] private static extern nint DispatchMessageW(MSG* m);
    [DllImport(User)] private static extern nint DefWindowProcW(nint h, uint msg, nint w, nint l);
    [DllImport(User)] private static extern int GetCursorPos(POINT* p);
    [DllImport(User)] private static extern int RedrawWindow(nint h, nint rect, nint rgn, uint flags);
    [DllImport(User, CharSet = CharSet.Unicode)] private static extern int SystemParametersInfoW(uint action, uint param, char* pv, uint winIni);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint h, int index, nint value);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public POINT Pt; public uint Private; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEX
    {
        public uint Size, Style; public nint WndProc; public int ClsExtra, WndExtra; public nint Instance, Icon, Cursor, Background, MenuName, ClassName, IconSm;
    }

    private const uint WS_POPUP = 0x80000000, WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TRANSPARENT = 0x20;
    private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOMOVE = 2, SWP_NOSIZE = 1;
    private const int GWL_STYLE = -16;
    private const uint SPI_GETDESKWALLPAPER = 0x0073, SPI_SETDESKWALLPAPER = 0x0014;

    public WindowsDesktopHost()
    {
        _instance = GetModuleHandleW(0);
        if (_class == 0)
        {
            fixed (char* name = "PhantomOverlayWallpaper")
            {
                var wc = new WNDCLASSEX
                {
                    Size = (uint)sizeof(WNDCLASSEX), WndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc,
                    Instance = _instance, ClassName = (nint)name,
                };
                _class = RegisterClassExW(&wc);
            }
            if (_class == 0) throw new InvalidOperationException("RegisterClassEx: " + Marshal.GetLastPInvokeError());
        }
        FindParent();
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint h, uint msg, nint w, nint l)
    {
        if (msg == 0x0014) return 1; // WM_ERASEBKGND: quem pinta é o GL
        if (msg == 0x0021) return 3; // WM_MOUSEACTIVATE: MA_NOACTIVATE
        return DefWindowProcW(h, msg, w, l);
    }

    private static nint _foundTop;

    [UnmanagedCallersOnly]
    private static int EnumProc(nint top, nint l)
    {
        if (FindWindowExW(top, 0, "SHELLDLL_DefView", null) != 0) { _foundTop = top; return 0; }
        return 1;
    }

    /// <summary>Acha (ou faz o Explorer criar) a janela atrás dos ícones.</summary>
    private void FindParent()
    {
        nint progman = FindWindowW("Progman", null);
        if (progman == 0) throw new InvalidOperationException(L.T("A área de trabalho do Windows (Explorer) não foi encontrada."));
        // Pede ao Progman a WorkerW atrás dos ícones.
        SendMessageTimeoutW(progman, 0x052C, 0xD, 0x1, 0 /* SMTO_NORMAL */, 1000, out _);
        SendMessageTimeoutW(progman, 0x052C, 0, 0, 0, 1000, out _);
        // Windows 11 24H2+: ícones e WorkerW são filhos do Progman.
        nint defInProgman = FindWindowExW(progman, 0, "SHELLDLL_DefView", null);
        nint workerInProgman = FindWindowExW(progman, 0, "WorkerW", null);
        if (defInProgman != 0 && workerInProgman != 0)
        {
            _parent = progman;
            _defView = defInProgman;
            _childOfProgman = true;
            AppLog.Info("Wallpaper", "Área de trabalho do Windows: WorkerW dentro do Progman (24H2+)");
            return;
        }
        // Até o 23H2: a WorkerW é a janela de topo logo depois da que tem os ícones.
        _foundTop = 0;
        EnumWindows(&EnumProc, 0);
        nint worker = _foundTop != 0 ? FindWindowExW(0, _foundTop, "WorkerW", null) : 0;
        if (worker == 0)
            throw new InvalidOperationException(L.T("O Windows não criou a janela atrás dos ícones (WorkerW). Reinicie o Explorer e tente de novo."));
        _parent = worker;
        _childOfProgman = false;
        AppLog.Info("Wallpaper", "Área de trabalho do Windows: WorkerW atrás dos ícones");
    }

    public nint Create(int x, int y, int w, int h, int visualId)
    {
        if (IsWindow(_parent) == 0) FindParent();
        nint hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT, _class, "PhantomOverlay wallpaper",
            WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN, x, y, w, h, 0, 0, _instance, 0);
        if (hwnd == 0) throw new InvalidOperationException("CreateWindowEx: " + Marshal.GetLastPInvokeError());
        SetWindowLongPtrW(hwnd, GWL_STYLE, unchecked((nint)(WS_CHILD | WS_CLIPSIBLINGS | WS_CLIPCHILDREN)));
        SetParent(hwnd, _parent);
        // Coordenadas da tela → coordenadas dentro da janela mãe (que cobre a área de trabalho inteira).
        var p = new POINT { X = x, Y = y };
        MapWindowPoints(0, _parent, &p, 1);
        // No Progman (24H2+), logo abaixo dos ícones; na WorkerW antiga, no topo dela.
        SetWindowPos(hwnd, _childOfProgman ? _defView : 0, p.X, p.Y, w, h, SWP_NOACTIVATE);
        _mine.Add(hwnd);
        return hwnd;
    }

    public void Show(nint window)
    {
        ShowWindow(window, 4 /* SW_SHOWNOACTIVATE */);
        if (_childOfProgman) SetWindowPos(window, _defView, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void Destroy(nint window)
    {
        if (!_mine.Remove(window)) return;
        DestroyWindow(window);
    }

    public void Pump(List<nint> exposed)
    {
        MSG m;
        while (PeekMessageW(&m, 0, 0, 0, 1 /* PM_REMOVE */) != 0)
        {
            if (m.Message == 0x000F && _mine.Contains(m.Hwnd)) exposed.Add(m.Hwnd); // WM_PAINT
            TranslateMessage(&m);
            DispatchMessageW(&m);
        }
    }

    public (int X, int Y)? Cursor()
    {
        POINT p;
        return GetCursorPos(&p) != 0 ? (p.X, p.Y) : null;
    }

    public bool Alive(nint window) => IsWindow(window) != 0 && GetParent(window) == _parent;

    public void Maintain(IReadOnlyCollection<nint> windows) { }

    /// <summary>Aplica de novo o papel de parede atual do Windows (só nesta sessão), para redesenhar a área de trabalho.</summary>
    public static void RestoreWallpaper()
    {
        try
        {
            char* buf = stackalloc char[1024];
            string path = SystemParametersInfoW(SPI_GETDESKWALLPAPER, 1024, buf, 0) != 0 ? new string(buf).TrimEnd('\0') : "";
            if (path.Length > 0 && File.Exists(path))
            {
                fixed (char* p = path) SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, p, 0);
                AppLog.Info("Wallpaper", "Papel de parede do Windows reaplicado");
            }
            else
            {
                // Cor sólida (ou sem arquivo): só manda a área de trabalho se redesenhar.
                nint progman = FindWindowW("Progman", null);
                RedrawWindow(progman, 0, 0, 0x0001 | 0x0004 | 0x0080 | 0x0100); // INVALIDATE | ERASE | ALLCHILDREN | UPDATENOW
                AppLog.Info("Wallpaper", "Área de trabalho do Windows redesenhada");
            }
        }
        catch (Exception ex) { AppLog.Warn("Wallpaper", "Não deu para redesenhar a área de trabalho: " + ex.Message); }
    }

    public void Dispose()
    {
        bool had = _mine.Count > 0;
        foreach (var w in _mine.ToList()) Destroy(w);
        if (had) RestoreWallpaper();
    }
}
