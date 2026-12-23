using System.Runtime.InteropServices;
using PhantomOverlay.Share.Codec;
using PhantomOverlay.Upscale;
using PhantomOverlay.Upscale.Linux;

namespace PhantomOverlay.Share.Capture;

/// <summary>
/// Captura do X11 pela memória compartilhada (MIT-SHM, pelo XCB: os erros voltam para quem pediu, sem passar pelo
/// tratador de erros do Xlib, que é do Avalonia). Tela: lê o retângulo do monitor na janela raiz. Janela: redireciona pelo
/// XComposite (como o motor de upscaling) e lê o pixmap dela, então a janela pode estar coberta por outras (inclusive pela
/// janela de quem assiste no mesmo PC). ~1-2 ms por quadro 1080p.
///
/// Wayland: só pelo XWayland (a raiz mostra só as janelas X11; uma janela X11 funciona). Wayland puro: sem suporte.
/// O cursor não aparece (o X não o desenha na imagem; fica para a fase 4).
/// </summary>
internal sealed unsafe class X11ShmCapture : IShareCapture
{
    private const string Xcb = "libxcb.so.1", XcbShm = "libxcb-shm.so.0";
    [DllImport(Xcb)] private static extern uint xcb_generate_id(IntPtr c);
    [DllImport(Xcb)] private static extern IntPtr xcb_request_check(IntPtr c, uint cookie);
    [DllImport(XcbShm)] private static extern uint xcb_shm_attach_checked(IntPtr c, uint shmseg, uint shmid, byte readOnly);
    [DllImport(XcbShm)] private static extern uint xcb_shm_detach(IntPtr c, uint shmseg);
    [DllImport(XcbShm)]
    private static extern uint xcb_shm_get_image(IntPtr c, uint drawable, short x, short y, ushort w, ushort h, uint planeMask, byte format, uint shmseg, uint offset);
    [DllImport(XcbShm)] private static extern IntPtr xcb_shm_get_image_reply(IntPtr c, uint cookie, out IntPtr err);
    [DllImport("libc", SetLastError = true)] private static extern int shmget(int key, nuint size, int flags);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr shmat(int id, IntPtr addr, int flags);
    [DllImport("libc")] private static extern int shmdt(IntPtr addr);
    [DllImport("libc")] private static extern int shmctl(int id, int cmd, IntPtr buf);
    private const int IPC_PRIVATE = 0, IPC_CREAT = 0x200, IPC_RMID = 0;

    private readonly IntPtr _d, _c;
    private readonly ShareSource _src;
    private readonly ulong _root;
    private int _shmId = -1;
    private IntPtr _shmAddr;
    private uint _seg;
    private nuint _shmSize;
    private ulong _pixmap;
    private int _w, _h, _x, _y;
    private long _checkAt;
    private bool _redirected;

    public X11ShmCapture(ShareSource src)
    {
        _src = src;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            throw new InvalidOperationException(L.T("Compartilhar tela no Linux precisa do X11 (ou do XWayland): não há DISPLAY."));
        _d = Xn.XOpenDisplay(IntPtr.Zero);
        if (_d == IntPtr.Zero) throw new InvalidOperationException(L.T("Não foi possível abrir a conexão com o servidor X."));
        _c = Xn.XGetXCBConnection(_d);
        _root = Xn.XDefaultRootWindow(_d);
        if (Xn.XQueryExtension(_d, "MIT-SHM", out _, out _, out _) == 0)
        {
            Xn.XCloseDisplay(_d);
            throw new InvalidOperationException(L.T("O servidor X não tem a extensão MIT-SHM (captura rápida da tela)."));
        }
        if (src.Kind == ShareSourceKind.Window)
        {
            if (Xn.XCompositeQueryExtension(_d, out _, out _) == 0)
            {
                Xn.XCloseDisplay(_d);
                throw new InvalidOperationException(L.T("O servidor X não tem a extensão Composite 0.2 (captura de janelas)."));
            }
            if (Xn.Viewable(_d, (ulong)src.Window) == null)
            {
                Xn.XCloseDisplay(_d);
                throw new ShareCaptureGone(L.T("A janela escolhida não existe mais."));
            }
            Xn.XCompositeRedirectWindow(_d, (ulong)src.Window, Xn.CompositeRedirectAutomatic);
            _redirected = true;
            Xn.XSync(_d, 0);
        }
        Refresh(force: true);
    }

    /// <summary>Monitores na ordem do RandR (a mesma da lista da tela). Vazio = a raiz inteira.</summary>
    public static List<UpscaleRect> Monitors()
    {
        IntPtr d = Xn.XOpenDisplay(IntPtr.Zero);
        if (d == IntPtr.Zero) return new();
        try
        {
            var m = Xn.Monitors(d);
            if (m.Count == 0 && Xn.Geometry(d, Xn.XDefaultRootWindow(d)) is { } g) m.Add(new UpscaleRect(0, 0, g.W, g.H));
            return m;
        }
        finally { Xn.XCloseDisplay(d); }
    }

    /// <summary>Confere tamanho/posição (a cada 0,5 s) e refaz o segmento e o pixmap se mudou.</summary>
    private bool Refresh(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now < _checkAt) return _w > 0;
        _checkAt = now + 500;
        int w, h, x = 0, y = 0;
        if (_src.Kind == ShareSourceKind.Window)
        {
            var win = (ulong)_src.Window;
            var vis = Xn.Viewable(_d, win);
            if (vis == null) throw new ShareCaptureGone(L.T("A janela compartilhada foi fechada."));
            if (vis == false) { FreePixmap(); _w = _h = 0; return false; }
            var g = Xn.Geometry(_d, win);
            if (g == null) throw new ShareCaptureGone(L.T("A janela compartilhada foi fechada."));
            (w, h) = (g.Value.W, g.Value.H);
            if (w <= 0 || h <= 0) return false;
            if (w != _w || h != _h || _pixmap == 0 || force)
            {
                FreePixmap();
                _pixmap = Xn.XCompositeNameWindowPixmap(_d, win);
                Xn.XSync(_d, 0);
                if (_pixmap == 0) return false;
            }
        }
        else
        {
            var mons = Xn.Monitors(_d);
            UpscaleRect r;
            if (mons.Count == 0)
            {
                var g = Xn.Geometry(_d, _root);
                r = new UpscaleRect(0, 0, g?.W ?? 0, g?.H ?? 0);
            }
            else r = mons[Math.Clamp(_src.Monitor, 0, mons.Count - 1)];
            (x, y, w, h) = (r.X, r.Y, r.Width, r.Height);
        }
        if (w != _w || h != _h) Alloc(w, h);
        (_x, _y) = (x, y);
        return true;
    }

    private void Alloc(int w, int h)
    {
        FreeShm();
        _shmSize = (nuint)((long)w * h * 4);
        _shmId = shmget(IPC_PRIVATE, _shmSize, IPC_CREAT | 0x180);
        if (_shmId < 0) throw new InvalidOperationException($"shmget: {Marshal.GetLastPInvokeError()}");
        _shmAddr = shmat(_shmId, IntPtr.Zero, 0);
        if (_shmAddr == (IntPtr)(-1)) { _shmAddr = IntPtr.Zero; throw new InvalidOperationException($"shmat: {Marshal.GetLastPInvokeError()}"); }
        _seg = xcb_generate_id(_c);
        IntPtr err = xcb_request_check(_c, xcb_shm_attach_checked(_c, _seg, (uint)_shmId, 0));
        // O segmento some sozinho quando os dois lados soltarem (o app e o servidor X), mesmo se o app fechar à força.
        shmctl(_shmId, IPC_RMID, IntPtr.Zero);
        if (err != IntPtr.Zero)
        {
            Xn.free(err);
            _seg = 0;
            throw new InvalidOperationException(L.T("O servidor X recusou a memória compartilhada (captura remota pela rede não é suportada)."));
        }
        _w = w; _h = h;
    }

    public bool Grab(out BgraFrame frame)
    {
        frame = default;
        if (!Refresh(force: false) || _seg == 0) return false;
        uint drawable = _src.Kind == ShareSourceKind.Window ? (uint)_pixmap : (uint)_root;
        if (drawable == 0) return false;
        long t = ShareCaptures.NowUs();
        IntPtr reply = xcb_shm_get_image_reply(_c, xcb_shm_get_image(_c, drawable, (short)_x, (short)_y, (ushort)_w, (ushort)_h,
            0xFFFFFFFF, 2 /* ZPixmap */, _seg, 0), out IntPtr err);
        if (err != IntPtr.Zero)
        {
            Xn.free(err);
            // A janela mudou de tamanho ou sumiu entre a conferência e a leitura: refaz na próxima.
            _checkAt = 0;
            if (reply != IntPtr.Zero) Xn.free(reply);
            return false;
        }
        if (reply == IntPtr.Zero) return false;
        int depth = *(byte*)(reply + 1);
        Xn.free(reply);
        if (depth != 24 && depth != 32) return false;
        // Janela de 32 bits (com alfa): o alfa pode vir zerado; o codificador ignora o canal, então não precisa mexer.
        frame = new BgraFrame((byte*)_shmAddr, _w * 4, _w, _h, t);
        return true;
    }

    private void FreePixmap()
    {
        if (_pixmap != 0) { Xn.XFreePixmap(_d, _pixmap); _pixmap = 0; }
    }

    private void FreeShm()
    {
        if (_seg != 0) { xcb_shm_detach(_c, _seg); _seg = 0; Xn.XSync(_d, 0); }
        if (_shmAddr != IntPtr.Zero) { shmdt(_shmAddr); _shmAddr = IntPtr.Zero; }
        _shmId = -1;
        _w = _h = 0;
    }

    public void Dispose()
    {
        try { FreePixmap(); } catch { }
        try { FreeShm(); } catch { }
        // O redirecionamento do Composite é desfeito pelo servidor ao fechar a conexão.
        _ = _redirected;
        try { Xn.XCloseDisplay(_d); } catch { }
    }
}
