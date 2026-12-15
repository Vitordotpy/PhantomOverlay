using System.Runtime.InteropServices;

namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>Chamadas Win32 do motor (user32, kernel32, dwmapi, combase, d3d11). Só são usadas no Windows.</summary>
internal static unsafe class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; public uint lPrivate; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public nint lpszMenuName, lpszClassName, hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    public const uint WS_POPUP = 0x80000000;
    public const uint WS_EX_TOPMOST = 0x00000008, WS_EX_TRANSPARENT = 0x00000020, WS_EX_TOOLWINDOW = 0x00000080,
                      WS_EX_LAYERED = 0x00080000, WS_EX_NOACTIVATE = 0x08000000;
    public const int GWL_EXSTYLE = -20;
    public const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_NOOWNERZORDER = 0x0200;
    public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    public const uint GW_HWNDNEXT = 2, GW_HWNDFIRST = 0;
    public const uint WM_NCHITTEST = 0x0084, WM_MOUSEACTIVATE = 0x0021, WM_ERASEBKGND = 0x0014;
    public const nint HTTRANSPARENT = -1, MA_NOACTIVATE = 3;
    public const uint LWA_ALPHA = 0x2;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const uint PM_REMOVE = 1;
    public const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public static readonly nint HWND_TOPMOST = -1;
    public static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    [DllImport("user32.dll", SetLastError = true)] public static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int w, int h,
                                              nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool PeekMessageW(out MSG msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] public static extern bool TranslateMessage(in MSG msg);
    [DllImport("user32.dll")] public static extern nint DispatchMessageW(in MSG msg);
    [DllImport("user32.dll")] public static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] public static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] public static extern bool GetClientRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(nint hwnd, ref POINT p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] public static extern nint GetTopWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll")] public static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO mi);
    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(nint hdc, nint clip, delegate* unmanaged<nint, nint, RECT*, nint, int> proc, nint data);
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll")] public static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool UnregisterClassW(string className, nint instance);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? name);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObjectEx(nint handle, uint ms, bool alertable);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(nint handle);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);

    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out RECT value, int size);

    [DllImport("combase.dll")] public static extern int RoInitialize(int type);
    [DllImport("combase.dll")] public static extern void RoUninitialize();
    [DllImport("combase.dll")] public static extern int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] public static extern int WindowsCreateString(string s, int length, out nint hstring);
    [DllImport("combase.dll")] public static extern int WindowsDeleteString(nint hstring);

    [DllImport("d3d11.dll")] public static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    /// <summary>Retângulo de um monitor (pixels físicos).</summary>
    public static RECT MonitorRect(nint monitor)
    {
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        return GetMonitorInfoW(monitor, ref mi) ? mi.rcMonitor : default;
    }

    [ThreadStatic] private static List<nint>? _monitors;

    /// <summary>Monitores na ordem do EnumDisplayMonitors (a mesma que o Avalonia usa em Screens.All no Windows).</summary>
    public static List<nint> Monitors()
    {
        _monitors = new List<nint>();
        EnumDisplayMonitors(0, 0, &OnMonitor, 0);
        var list = _monitors;
        _monitors = null;
        return list;
    }

    [UnmanagedCallersOnly]
    private static int OnMonitor(nint monitor, nint hdc, RECT* rect, nint data)
    {
        _monitors?.Add(monitor);
        return 1;
    }

    /// <summary>Área do conteúdo (cliente) da janela, em pixels de tela.</summary>
    public static bool ClientScreenRect(nint hwnd, out RECT r)
    {
        r = default;
        if (!GetClientRect(hwnd, out var c)) return false;
        var p = new POINT();
        if (!ClientToScreen(hwnd, ref p)) return false;
        r = new RECT { Left = p.X, Top = p.Y, Right = p.X + c.Width, Bottom = p.Y + c.Height };
        return true;
    }

    /// <summary>Limites visíveis da janela (o que o Windows.Graphics.Capture entrega), sem a sombra invisível do DWM.</summary>
    public static bool FrameBounds(nint hwnd, out RECT r) =>
        DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, sizeof(RECT)) == 0;
}

/// <summary>Chamadas por vtable em objetos COM/WinRT crus (sem CsWinRT: o Core continua net10.0 puro).</summary>
internal static unsafe class Com
{
    private static void** V(nint p) => *(void***)p;

    public static int QueryInterface(nint p, in Guid iid, out nint result)
    {
        fixed (Guid* g = &iid)
        {
            nint r;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(p)[0])(p, g, &r);
            result = hr >= 0 ? r : 0;
            return hr;
        }
    }

    public static void Release(ref nint p)
    {
        if (p == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)V(p)[2])(p);
        p = 0;
    }

    /// <summary>Método sem argumentos que devolve HRESULT (ex.: StartCapture, Close).</summary>
    public static int Call(nint p, int slot) => ((delegate* unmanaged[Stdcall]<nint, int>)V(p)[slot])(p);

    public static int CallOut(nint p, int slot, out nint result)
    {
        nint r;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)V(p)[slot])(p, &r);
        result = hr >= 0 ? r : 0;
        return hr;
    }

    public static int CallByte(nint p, int slot, byte value) => ((delegate* unmanaged[Stdcall]<nint, byte, int>)V(p)[slot])(p, value);

    public static int GetByte(nint p, int slot, out byte value)
    {
        byte v;
        int hr = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)V(p)[slot])(p, &v);
        value = v;
        return hr;
    }

    public static int CallPtrGuidOut(nint p, int slot, nint arg, in Guid iid, out nint result)
    {
        fixed (Guid* g = &iid)
        {
            nint r;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)V(p)[slot])(p, arg, g, &r);
            result = hr >= 0 ? r : 0;
            return hr;
        }
    }

    public static int CallGuidOut(nint p, int slot, in Guid iid, out nint result)
    {
        fixed (Guid* g = &iid)
        {
            nint r;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(p)[slot])(p, g, &r);
            result = hr >= 0 ? r : 0;
            return hr;
        }
    }

    public static int GetSize(nint p, int slot, out SizeInt32 size)
    {
        SizeInt32 s;
        int hr = ((delegate* unmanaged[Stdcall]<nint, SizeInt32*, int>)V(p)[slot])(p, &s);
        size = s;
        return hr;
    }

    public static int GetInt64(nint p, int slot, out long value)
    {
        long v;
        int hr = ((delegate* unmanaged[Stdcall]<nint, long*, int>)V(p)[slot])(p, &v);
        value = v;
        return hr;
    }

    /// <summary>Create/CreateFreeThreaded(device, pixelFormat, buffers, size, out pool).</summary>
    public static int CreatePool(nint statics, int slot, nint device, int format, int buffers, SizeInt32 size, out nint pool)
    {
        nint r;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int, int, SizeInt32, nint*, int>)V(statics)[slot])(statics, device, format, buffers, size, &r);
        pool = hr >= 0 ? r : 0;
        return hr;
    }

    /// <summary>Recreate(device, pixelFormat, buffers, size).</summary>
    public static int RecreatePool(nint pool, int slot, nint device, int format, int buffers, SizeInt32 size) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, SizeInt32, int>)V(pool)[slot])(pool, device, format, buffers, size);

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} (0x{hr:X8})", hr);
    }
}

/// <summary>Windows.Graphics.SizeInt32.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SizeInt32
{
    public int Width, Height;
    public SizeInt32(int w, int h) { Width = w; Height = h; }
}
