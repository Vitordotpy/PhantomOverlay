using System.Runtime.InteropServices;

namespace PhantomOverlay;

/// <summary>
/// Atalho de teclado global no X11 (o RegisterHotKey do Windows): XGrabKey na janela raiz, com as variações de
/// NumLock e CapsLock ligados, numa conexão X própria lida por uma thread só dela (nada desta conexão é usado em outra
/// thread depois do Start). Para saber se outro programa já tem a tecla (BadAccess) sem trocar o tratador de erros do
/// Xlib (que é do Avalonia, para o processo todo), o pedido é feito pelo XCB com verificação (xcb_grab_key_checked).
/// Em Wayland a tecla só chega enquanto uma janela do XWayland está em foco (o caso dos jogos pelo Proton).
/// </summary>
public sealed class X11Hotkey : IDisposable
{
    public enum Status { Ok, Taken, Unavailable }

    public const uint ShiftMask = 1, LockMask = 2, ControlMask = 4, Mod1Mask = 8;
    public const uint XK_o = 0x6f;

    private readonly IntPtr _display;
    private readonly ulong _root;
    private readonly byte _keycode;
    private readonly uint[] _mods;
    private readonly Action _onPress;
    private volatile bool _stop;
    private Thread? _thread;

    private X11Hotkey(IntPtr display, ulong root, byte keycode, uint[] mods, Action onPress)
    {
        _display = display; _root = root; _keycode = keycode; _mods = mods; _onPress = onPress;
    }

    /// <summary>
    /// Registra a tecla (keysym) com os modificadores dados. onPress roda na thread do atalho, uma vez por
    /// pressionamento (segurar não repete). Devolve null quando não deu (status diz por quê).
    /// </summary>
    public static X11Hotkey? Start(uint keysym, uint modifiers, Action onPress, out Status status)
    {
        status = Status.Unavailable;
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        IntPtr d;
        try { d = XOpenDisplay(IntPtr.Zero); } catch { return null; }
        if (d == IntPtr.Zero) return null;
        try
        {
            ulong root = XDefaultRootWindow(d);
            byte keycode = XKeysymToKeycode(d, keysym);
            if (keycode == 0) { XCloseDisplay(d); return null; }
            uint num = NumLockMask(d);
            var mods = new[] { 0u, LockMask, num, LockMask | num }.Distinct().Select(m => modifiers | m).ToArray();

            if (!Grab(d, root, keycode, mods))
            {
                foreach (var m in mods) XUngrabKey(d, keycode, m, root);
                XCloseDisplay(d);
                status = Status.Taken;
                return null;
            }
            // Segurar a tecla gera só KeyPress repetidos, sem KeyRelease no meio: dá para ignorar a repetição.
            try { XkbSetDetectableAutoRepeat(d, true, out _); } catch { }
            XFlush(d);
            var hk = new X11Hotkey(d, root, keycode, mods, onPress);
            hk._thread = new Thread(hk.Loop) { IsBackground = true, Name = "Atalho X11" };
            hk._thread.Start();
            status = Status.Ok;
            return hk;
        }
        catch
        {
            try { XCloseDisplay(d); } catch { }
            return null;
        }
    }

    /// <summary>Pega a tecla em todas as variações; false se alguma já for de outro programa (BadAccess).</summary>
    private static bool Grab(IntPtr d, ulong root, byte keycode, uint[] mods)
    {
        IntPtr c = IntPtr.Zero;
        try { c = XGetXCBConnection(d); } catch { } // sem libX11-xcb: pega sem verificar
        if (c == IntPtr.Zero)
        {
            foreach (var m in mods) XGrabKey(d, keycode, m, root, false, GrabModeAsync, GrabModeAsync);
            XSync(d, false);
            return true;
        }
        XFlush(d); // o que o Xlib tiver no buffer vai antes dos pedidos do XCB
        bool ok = true;
        foreach (var m in mods)
        {
            uint cookie = xcb_grab_key_checked(c, 0, (uint)root, (ushort)m, keycode, GrabModeAsync, GrabModeAsync);
            IntPtr err = xcb_request_check(c, cookie);
            if (err != IntPtr.Zero)
            {
                ok = false;
                free(err);
            }
        }
        return ok;
    }

    /// <summary>Modificador onde está o NumLock (quase sempre Mod2), ou 0.</summary>
    private static uint NumLockMask(IntPtr d)
    {
        byte numKey = XKeysymToKeycode(d, 0xff7f); // XK_Num_Lock
        if (numKey == 0) return 0;
        IntPtr map = XGetModifierMapping(d);
        if (map == IntPtr.Zero) return 0;
        try
        {
            int per = Marshal.ReadInt32(map);
            IntPtr keys = Marshal.ReadIntPtr(map, 8);
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < per; j++)
                    if (Marshal.ReadByte(keys, i * per + j) == numKey) return 1u << i;
            return 0;
        }
        finally { XFreeModifiermap(map); }
    }

    private void Loop()
    {
        var ev = new byte[192]; // XEvent: 24 longs
        var pfd = new PollFd { fd = XConnectionNumber(_display), events = POLLIN };
        bool down = false;
        try
        {
            while (!_stop)
            {
                while (!_stop && XPending(_display) > 0)
                {
                    XNextEvent(_display, ev);
                    int type = BitConverter.ToInt32(ev, 0);
                    uint keycode = BitConverter.ToUInt32(ev, 84); // XKeyEvent.keycode
                    if (keycode != _keycode) continue;
                    if (type == KeyRelease) down = false;
                    else if (type == KeyPress && !down)
                    {
                        down = true;
                        try { _onPress(); } catch { }
                    }
                }
                // Espera dados do servidor X ou o tempo passar (para ver o pedido de parar).
                pfd.revents = 0;
                poll(ref pfd, 1, 300);
            }
        }
        catch { }
        finally
        {
            try
            {
                foreach (var m in _mods) XUngrabKey(_display, _keycode, m, _root);
                XCloseDisplay(_display);
            }
            catch { }
        }
    }

    /// <summary>Solta a tecla e fecha a conexão (na própria thread do atalho, em até ~0,3 s).</summary>
    public void Dispose() => _stop = true;

    /// <summary>Espera a tecla ser solta de verdade (para poder registrá-la de novo em seguida).</summary>
    public void WaitClosed() => _thread?.Join(1000);

    private const int KeyPress = 2, KeyRelease = 3;
    private const byte GrabModeAsync = 1;
    private const short POLLIN = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int fd; public short events; public short revents; }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr d);
    [DllImport("libX11.so.6")] private static extern ulong XDefaultRootWindow(IntPtr d);
    [DllImport("libX11.so.6")] private static extern byte XKeysymToKeycode(IntPtr d, ulong keysym);
    [DllImport("libX11.so.6")] private static extern int XGrabKey(IntPtr d, int keycode, uint modifiers, ulong window, bool ownerEvents, int pointerMode, int keyboardMode);
    [DllImport("libX11.so.6")] private static extern int XUngrabKey(IntPtr d, int keycode, uint modifiers, ulong window);
    [DllImport("libX11.so.6")] private static extern IntPtr XGetModifierMapping(IntPtr d);
    [DllImport("libX11.so.6")] private static extern int XFreeModifiermap(IntPtr map);
    [DllImport("libX11.so.6")] private static extern bool XkbSetDetectableAutoRepeat(IntPtr d, bool detectable, out bool supported);
    [DllImport("libX11.so.6")] private static extern int XPending(IntPtr d);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(IntPtr d, byte[] ev);
    [DllImport("libX11.so.6")] private static extern int XConnectionNumber(IntPtr d);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr d);
    [DllImport("libX11.so.6")] private static extern int XSync(IntPtr d, bool discard);
    [DllImport("libX11-xcb.so.1")] private static extern IntPtr XGetXCBConnection(IntPtr d);
    [DllImport("libxcb.so.1")]
    private static extern uint xcb_grab_key_checked(IntPtr c, byte ownerEvents, uint window, ushort modifiers, byte key, byte pointerMode, byte keyboardMode);
    [DllImport("libxcb.so.1")] private static extern IntPtr xcb_request_check(IntPtr c, uint cookie);
    [DllImport("libc")] private static extern void free(IntPtr p);
    [DllImport("libc")] private static extern int poll(ref PollFd fds, nuint n, int timeoutMs);
}
