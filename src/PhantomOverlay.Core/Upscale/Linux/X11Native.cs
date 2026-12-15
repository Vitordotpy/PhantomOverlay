using System.Runtime.InteropServices;

namespace PhantomOverlay.Upscale.Linux;

/// <summary>
/// Chamadas ao X11 usadas pelo motor de upscaling (libX11, Composite, Damage, XShape, RandR e XCB).
/// Tudo aqui roda na thread do motor, numa conexão X só dela. O tratador de erros do Xlib é do Avalonia (o processo todo
/// usa um só): por isso o que pode falhar com uma janela que sumiu (geometria, atributos, imagem) vai pelo XCB, que devolve
/// o erro para quem pediu em vez de chamar o tratador.
/// </summary>
internal static unsafe class Xn
{
    private const string X11 = "libX11.so.6", Xcomp = "libXcomposite.so.1", Xdmg = "libXdamage.so.1", Xext = "libXext.so.6",
        Xrr = "libXrandr.so.2", Xcb = "libxcb.so.1", X11Xcb = "libX11-xcb.so.1";

    // Máscaras de eventos e tipos (X.h)
    public const long StructureNotifyMask = 1L << 17, PropertyChangeMask = 1L << 22, ExposureMask = 1L << 15;
    public const int Expose = 12, DestroyNotify = 17, UnmapNotify = 18, MapNotify = 19, ReparentNotify = 21, ConfigureNotify = 22, PropertyNotify = 28;
    // Atributos de XCreateWindow
    public const ulong CWBackPixel = 1 << 1, CWBorderPixel = 1 << 3, CWOverrideRedirect = 1 << 9, CWEventMask = 1 << 11, CWColormap = 1 << 13;
    public const int XSetWindowAttributesSize = 112;
    public const int SwaBackPixel = 8, SwaBorderPixel = 24, SwaEventMask = 72, SwaOverrideRedirect = 88, SwaColormap = 96;
    public const int XVisualInfoVisual = 0, XVisualInfoDepth = 20;
    public const int AnyXEventSize = 192;
    public const int CompositeRedirectAutomatic = 0;
    public const int XDamageReportNonEmpty = 3;
    public const int ShapeInput = 2, ShapeSet = 0;
    public const ulong XA_CARDINAL = 6, XA_STRING = 31, XA_WINDOW = 33, AnyPropertyType = 0;
    public const int PropModeReplace = 0;
    public const int QueuedAlready = 0;

    [DllImport(X11)] public static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X11)] public static extern int XCloseDisplay(IntPtr d);
    [DllImport(X11)] public static extern ulong XDefaultRootWindow(IntPtr d);
    [DllImport(X11)] public static extern int XDefaultScreen(IntPtr d);
    [DllImport(X11)] public static extern int XConnectionNumber(IntPtr d);
    [DllImport(X11)] public static extern int XPending(IntPtr d);
    [DllImport(X11)] public static extern int XEventsQueued(IntPtr d, int mode);
    [DllImport(X11)] public static extern int XNextEvent(IntPtr d, byte* ev);
    [DllImport(X11)] public static extern int XFlush(IntPtr d);
    [DllImport(X11)] public static extern int XSync(IntPtr d, int discard);
    [DllImport(X11)] public static extern ulong XInternAtom(IntPtr d, string name, int onlyIfExists);
    [DllImport(X11)] public static extern int XSelectInput(IntPtr d, ulong w, long mask);
    [DllImport(X11)]
    public static extern ulong XCreateWindow(IntPtr d, ulong parent, int x, int y, uint w, uint h, uint border, int depth, uint cls,
        IntPtr visual, ulong valueMask, byte* attrs);
    [DllImport(X11)] public static extern ulong XCreateColormap(IntPtr d, ulong w, IntPtr visual, int alloc);
    [DllImport(X11)] public static extern int XFreeColormap(IntPtr d, ulong cmap);
    [DllImport(X11)] public static extern int XMapRaised(IntPtr d, ulong w);
    [DllImport(X11)] public static extern int XUnmapWindow(IntPtr d, ulong w);
    [DllImport(X11)] public static extern int XDestroyWindow(IntPtr d, ulong w);
    [DllImport(X11)] public static extern int XRaiseWindow(IntPtr d, ulong w);
    [DllImport(X11)] public static extern int XFreePixmap(IntPtr d, ulong p);
    [DllImport(X11)] public static extern int XFree(IntPtr p);
    [DllImport(X11)]
    public static extern int XChangeProperty(IntPtr d, ulong w, ulong prop, ulong type, int format, int mode, byte* data, int n);
    [DllImport(X11)]
    public static extern int XGetWindowProperty(IntPtr d, ulong w, ulong prop, long offset, long length, int delete, ulong reqType,
        out ulong actualType, out int actualFormat, out nuint nItems, out nuint bytesAfter, out IntPtr data);
    [DllImport(X11)] public static extern int XQueryExtension(IntPtr d, string name, out int opcode, out int ev, out int err);

    [DllImport(Xcomp)] public static extern int XCompositeQueryExtension(IntPtr d, out int ev, out int err);
    [DllImport(Xcomp)] public static extern int XCompositeQueryVersion(IntPtr d, ref int major, ref int minor);
    [DllImport(Xcomp)] public static extern void XCompositeRedirectWindow(IntPtr d, ulong w, int update);
    [DllImport(Xcomp)] public static extern ulong XCompositeNameWindowPixmap(IntPtr d, ulong w);

    [DllImport(Xdmg)] public static extern int XDamageQueryExtension(IntPtr d, out int ev, out int err);
    [DllImport(Xdmg)] public static extern ulong XDamageCreate(IntPtr d, ulong drawable, int level);
    [DllImport(Xdmg)] public static extern void XDamageDestroy(IntPtr d, ulong damage);
    [DllImport(Xdmg)] public static extern void XDamageSubtract(IntPtr d, ulong damage, ulong repair, ulong parts);

    [DllImport(Xext)] public static extern int XShapeQueryExtension(IntPtr d, out int ev, out int err);
    [DllImport(Xext)]
    public static extern void XShapeCombineRectangles(IntPtr d, ulong w, int kind, int x, int y, IntPtr rects, int n, int op, int ordering);

    [DllImport(Xrr)] public static extern IntPtr XRRGetMonitors(IntPtr d, ulong w, int getActive, out int n);
    [DllImport(Xrr)] public static extern void XRRFreeMonitors(IntPtr m);

    [DllImport(X11Xcb)] public static extern IntPtr XGetXCBConnection(IntPtr d);
    [DllImport(Xcb)] public static extern uint xcb_get_geometry(IntPtr c, uint drawable);
    [DllImport(Xcb)] public static extern IntPtr xcb_get_geometry_reply(IntPtr c, uint cookie, out IntPtr err);
    [DllImport(Xcb)] public static extern uint xcb_get_window_attributes(IntPtr c, uint w);
    [DllImport(Xcb)] public static extern IntPtr xcb_get_window_attributes_reply(IntPtr c, uint cookie, out IntPtr err);
    [DllImport(Xcb)] public static extern uint xcb_translate_coordinates(IntPtr c, uint src, uint dst, short x, short y);
    [DllImport(Xcb)] public static extern IntPtr xcb_translate_coordinates_reply(IntPtr c, uint cookie, out IntPtr err);
    [DllImport(Xcb)]
    public static extern uint xcb_get_image(IntPtr c, byte format, uint drawable, short x, short y, ushort w, ushort h, uint planeMask);
    [DllImport(Xcb)] public static extern IntPtr xcb_get_image_reply(IntPtr c, uint cookie, out IntPtr err);
    [DllImport(Xcb)] public static extern IntPtr xcb_get_image_data(IntPtr reply);
    [DllImport(Xcb)] public static extern int xcb_get_image_data_length(IntPtr reply);
    [DllImport("libc")] public static extern void free(IntPtr p);
    [DllImport("libc")] public static extern int poll(ref PollFd fds, nuint n, int timeoutMs);

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd { public int fd; public short events; public short revents; }
    public const short POLLIN = 1;

    /// <summary>Geometria da janela pelo XCB (null se ela não existe mais). Não passa pelo tratador de erros do Xlib.</summary>
    public static (int W, int H, int Depth)? Geometry(IntPtr d, ulong w)
    {
        var c = XGetXCBConnection(d);
        XFlush(d);
        IntPtr r = xcb_get_geometry_reply(c, xcb_get_geometry(c, (uint)w), out IntPtr err);
        if (err != IntPtr.Zero) free(err);
        if (r == IntPtr.Zero) return null;
        try { return (*(ushort*)(r + 16), *(ushort*)(r + 18), *(byte*)(r + 1)); }
        finally { free(r); }
    }

    /// <summary>A janela existe e está visível (map_state = IsViewable)? null se ela não existe mais.</summary>
    public static bool? Viewable(IntPtr d, ulong w)
    {
        var c = XGetXCBConnection(d);
        XFlush(d);
        IntPtr r = xcb_get_window_attributes_reply(c, xcb_get_window_attributes(c, (uint)w), out IntPtr err);
        if (err != IntPtr.Zero) free(err);
        if (r == IntPtr.Zero) return null;
        try { return *(byte*)(r + 26) == 2; }
        finally { free(r); }
    }

    /// <summary>Posição da janela na raiz (null se ela não existe mais).</summary>
    public static (int X, int Y)? RootPosition(IntPtr d, ulong w)
    {
        var c = XGetXCBConnection(d);
        XFlush(d);
        IntPtr r = xcb_translate_coordinates_reply(c, xcb_translate_coordinates(c, (uint)w, (uint)XDefaultRootWindow(d), 0, 0), out IntPtr err);
        if (err != IntPtr.Zero) free(err);
        if (r == IntPtr.Zero) return null;
        try { return (*(short*)(r + 12), *(short*)(r + 14)); }
        finally { free(r); }
    }

    /// <summary>Monitores (RandR 1.5), na ordem do servidor. Vazio se não houver RandR.</summary>
    public static List<UpscaleRect> Monitors(IntPtr d)
    {
        var list = new List<UpscaleRect>();
        try
        {
            IntPtr m = XRRGetMonitors(d, XDefaultRootWindow(d), 1, out int n);
            if (m == IntPtr.Zero) return list;
            try
            {
                for (int i = 0; i < n; i++)
                {
                    byte* p = (byte*)m + i * 56; // XRRMonitorInfo: x 20, y 24, width 28, height 32
                    list.Add(new UpscaleRect(*(int*)(p + 20), *(int*)(p + 24), *(int*)(p + 28), *(int*)(p + 32)));
                }
            }
            finally { XRRFreeMonitors(m); }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return list;
    }

    /// <summary>Lê uma propriedade de formato 32 (longs) da janela; null se não houver.</summary>
    public static ulong[]? ReadLongs(IntPtr d, ulong w, ulong prop)
    {
        if (XGetWindowProperty(d, w, prop, 0, 1024, 0, AnyPropertyType, out _, out int format, out nuint n, out _, out IntPtr data) != 0
            || data == IntPtr.Zero) return null;
        try
        {
            if (format != 32 || n == 0) return null;
            var r = new ulong[(int)n];
            for (int i = 0; i < r.Length; i++) r[i] = (ulong)Marshal.ReadInt64(data, i * 8);
            return r;
        }
        finally { XFree(data); }
    }

    public static void SetCardinal(IntPtr d, ulong w, string prop, ulong value)
    {
        long v = (long)value;
        XChangeProperty(d, w, XInternAtom(d, prop, 0), XA_CARDINAL, 32, PropModeReplace, (byte*)&v, 1);
    }

    public static void SetString(IntPtr d, ulong w, string prop, string type, string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        fixed (byte* b = bytes)
            XChangeProperty(d, w, XInternAtom(d, prop, 0), type == "STRING" ? XA_STRING : XInternAtom(d, type, 0), 8, PropModeReplace, b, bytes.Length);
    }
}
