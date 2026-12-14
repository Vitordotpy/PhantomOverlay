using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PhantomOverlay.Services;

/// <summary>
/// Faixa de texto dentro da barra de tarefas do Windows, logo à esquerda da área de notificação (seta ^, microfone,
/// rede, relógio), como no TrafficMonitor. É uma janela filha da barra (Shell_TrayWnd), então acompanha a barra,
/// some junto em tela cheia e com ocultar automaticamente, e não fica por cima de jogos.
///
/// A imagem (BGRA pré-multiplicado, desenhada pelo Avalonia na thread de interface) é aplicada com
/// UpdateLayeredWindow para ter transparência real. A janela vive numa thread própria com seu laço de mensagens:
/// janela filha de outro processo divide a fila de entrada com o Explorer, e assim a interface do app nunca trava a barra.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class TaskbarBand : IDisposable
{
    private const int WM_APP_FRAME = 0x8001, WM_APP_CLOSE = 0x8002;
    private const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_MOUSEMOVE = 0x0200, WM_MOUSELEAVE = 0x02A3,
                      WM_NCHITTEST = 0x0084, WM_DESTROY = 0x0002, WM_SETCURSOR = 0x0020;
    private const int HTCLIENT = 1;
    private const uint WS_POPUP = 0x80000000, WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_EX_LAYERED = 0x00080000, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly WndProc _proc; // mantém o delegate vivo enquanto a janela existir
    private readonly object _lock = new();
    private IntPtr _hwnd, _taskbar;
    private byte[]? _pixels;
    private int _w, _h;
    private bool _tracking;

    /// <summary>Clique esquerdo na faixa (chamado na thread da faixa: repasse para a interface).</summary>
    public event Action? Clicked;
    /// <summary>Mouse entrou (true) ou saiu (false) da faixa.</summary>
    public event Action<bool>? Hover;

    public bool Alive => _hwnd != IntPtr.Zero && IsWindow(_hwnd) && _taskbar != IntPtr.Zero && IsWindow(_taskbar)
                         && GetParent(_hwnd) == _taskbar && FindWindow("Shell_TrayWnd", null) == _taskbar;

    private TaskbarBand()
    {
        _proc = Proc;
        _thread = new Thread(Run) { IsBackground = true, Name = "PhantomOverlay taskbar" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>Cria a faixa. null se a barra de tarefas não for encontrada.</summary>
    public static TaskbarBand? Create()
    {
        if (FindWindow("Shell_TrayWnd", null) == IntPtr.Zero) return null;
        var b = new TaskbarBand();
        b._thread.Start();
        b._ready.Wait(3000);
        if (b._hwnd == IntPtr.Zero) { b.Dispose(); return null; }
        return b;
    }

    /// <summary>Altura da barra em pixels físicos e a escala (DPI/96), para desenhar no tamanho certo.</summary>
    public static (int Height, double Scale, bool Horizontal) Measure()
    {
        IntPtr tb = FindWindow("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero || !GetWindowRect(tb, out var r)) return (48, 1, true);
        uint dpi = GetDpiForWindow(tb);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        return (Math.Min(w, h), dpi == 0 ? 1 : dpi / 96.0, w >= h);
    }

    /// <summary>Barra de tarefas clara (texto escuro) ou escura (texto claro).</summary>
    public static bool LightTaskbar()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    /// <summary>Troca a imagem (BGRA pré-multiplicado, w×h pixels físicos). Pode ser chamado de qualquer thread.</summary>
    public void SetFrame(byte[] bgra, int w, int h)
    {
        lock (_lock) { _pixels = bgra; _w = w; _h = h; }
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_APP_FRAME, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Reposiciona sem trocar a imagem (a barra mudou de tamanho, ícones da bandeja entraram ou saíram).</summary>
    public void Reposition()
    {
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_APP_FRAME, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd)) PostMessage(_hwnd, WM_APP_CLOSE, IntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != _thread) _thread.Join(2000);
        _ready.Dispose();
    }

    // ---------------- Thread da janela ----------------

    private void Run()
    {
        try
        {
            _taskbar = FindWindow("Shell_TrayWnd", null);
            IntPtr hInst = GetModuleHandle(null);
            string cls = "PhantomOverlayTaskbarBand";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = hInst,
                lpszClassName = cls,
                hCursor = LoadCursor(IntPtr.Zero, 32512), // IDC_ARROW
            };
            ushort atom = RegisterClassEx(ref wc); // 0 sem problema se já registrada numa criação anterior
            if (atom == 0) Log($"RegisterClassEx: erro {Marshal.GetLastWin32Error()}");

            // Cria solta (popup em camadas) e depois coloca dentro da barra: criar já como filha de outro processo
            // falha em alguns Windows 11.
            _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, cls, "PhantomOverlay",
                WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) Log($"CreateWindowEx (popup): erro {Marshal.GetLastWin32Error()}");
            else
            {
                SetWindowLong(_hwnd, -16 /*GWL_STYLE*/, unchecked((int)(WS_CHILD | WS_CLIPSIBLINGS)));
                if (SetParent(_hwnd, _taskbar) == IntPtr.Zero) Log($"SetParent: erro {Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex) { Log("criar: " + ex); }
        finally { _ready.Set(); }
        if (_hwnd == IntPtr.Zero) Log($"CreateWindowEx falhou: erro {Marshal.GetLastWin32Error()}, barra {_taskbar}");
        if (_hwnd == IntPtr.Zero) return;

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        _hwnd = IntPtr.Zero;
    }

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp)
    {
        switch (msg)
        {
            case WM_APP_FRAME:
                Present(hwnd);
                return IntPtr.Zero;
            case WM_APP_CLOSE:
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
            case WM_NCHITTEST:
                return HTCLIENT;
            case WM_MOUSEMOVE:
                if (!_tracking)
                {
                    _tracking = true;
                    var tme = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2 /*TME_LEAVE*/, hwndTrack = hwnd };
                    TrackMouseEvent(ref tme);
                    Hover?.Invoke(true);
                }
                break;
            case WM_MOUSELEAVE:
                _tracking = false;
                Hover?.Invoke(false);
                break;
            case WM_LBUTTONUP:
                Clicked?.Invoke();
                return IntPtr.Zero;
            case WM_RBUTTONUP:
                Clicked?.Invoke();
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wp, lp);
    }

    /// <summary>Calcula o lugar (à esquerda da área de notificação) e aplica a imagem atual.</summary>
    private void Present(IntPtr hwnd)
    {
        byte[]? px; int w, h;
        lock (_lock) { px = _pixels; w = _w; h = _h; }
        if (px == null || w <= 0 || h <= 0) { ShowWindow(hwnd, 0); return; }

        if (!GetWindowRect(_taskbar, out var tb)) return;
        int tbW = tb.Right - tb.Left, tbH = tb.Bottom - tb.Top;
        IntPtr notify = FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        int x, y;
        if (tbW >= tbH)
        {
            // Barra horizontal: encosta à esquerda da área de notificação, centralizado na altura.
            int right = notify != IntPtr.Zero && GetWindowRect(notify, out var nr) ? nr.Left - tb.Left : tbW - 300;
            x = Math.Max(0, right - w - 4);
            y = Math.Max(0, (tbH - h) / 2);
        }
        else
        {
            // Barra vertical (Windows 10): acima da área de notificação.
            int bottom = notify != IntPtr.Zero && GetWindowRect(notify, out var nr) ? nr.Top - tb.Top : tbH - 300;
            x = Math.Max(0, (tbW - w) / 2);
            y = Math.Max(0, bottom - h - 4);
        }

        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0010 /*NOACTIVATE*/ | 0x0004 /*NOZORDER*/ | 0x0040 /*SHOWWINDOW*/);

        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);
        var bi = new BITMAPINFO
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFO>(),
            biWidth = w,
            biHeight = -h, // de cima para baixo
            biPlanes = 1,
            biBitCount = 32,
        };
        IntPtr dib = CreateDIBSection(screen, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (dib != IntPtr.Zero)
        {
            Marshal.Copy(px, 0, bits, Math.Min(px.Length, w * h * 4));
            IntPtr old = SelectObject(mem, dib);
            var size = new SIZE { cx = w, cy = h };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /*AC_SRC_ALPHA*/ };
            if (!UpdateLayeredWindow(hwnd, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref blend, 2 /*ULW_ALPHA*/))
                Log($"UpdateLayeredWindow falhou: erro {Marshal.GetLastWin32Error()}");
            SelectObject(mem, old);
            DeleteObject(dib);
        }
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
    }

    /// <summary>Registro de diagnóstico (só quando PHANTOM_BAND_LOG aponta para um arquivo).</summary>
    internal static void Log(string s)
    {
        System.Diagnostics.Trace.WriteLine("Faixa da barra: " + s);
        if (Environment.GetEnvironmentVariable("PHANTOM_BAND_LOG") is { Length: > 0 } f)
            try { File.AppendAllText(f, $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}"); } catch { }
    }

    // ---------------- Win32 ----------------

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
        public uint bmiColors;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
                                                IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr inst, int id);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, IntPtr ptDst, ref SIZE size, IntPtr src, ref POINT ptSrc,
                                                   uint key, ref BLENDFUNCTION blend, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
