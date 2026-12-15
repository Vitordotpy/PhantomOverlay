using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views;

/// <summary>
/// OSD sobre o jogo (estilo RTSS/Afterburner): janela transparente, sempre no topo, que ignora cliques
/// e nunca rouba o foco. Aparece sobre jogos em tela cheia "sem bordas" e na maioria dos DX11/12 em
/// tela cheia (que o Windows apresenta via flip); não aparece em tela cheia exclusiva legada.
/// No Windows os cliques atravessam a janela (WS_EX_TRANSPARENT | WS_EX_LAYERED); no Linux (X11) ela fica fora do
/// gerenciador de janelas com a área de clique vazia (XShape). Nos dois ela segue o monitor do jogo.
///
/// Posição livre: OverlayStyle.PosX/Y (do perfil em uso) são frações do espaço livre do monitor (0 = encosta à esquerda/topo,
/// 1 = à direita/base), então a posição vale em qualquer resolução. No modo de posicionar (SetEditMode) a janela
/// deixa de ser atravessada pelos cliques e pode ser arrastada; ao soltar, PositionPicked devolve as frações.
/// </summary>
public partial class OverlayWindow : Window
{
    /// <summary>Frações X/Y escolhidas arrastando, e o índice do monitor (em Screens.All) onde a janela ficou.</summary>
    public event Action<double, double, int>? PositionPicked;
    /// <summary>Clique duplo no modo de posicionar.</summary>
    public event Action? EditFinished;

    public bool Editing { get; private set; }

    /// <summary>Captura de desenvolvimento: a janela existe e tem tamanho, mas fica 100% transparente (não aparece sobre o jogo).</summary>
    public static bool DevInvisible { get; set; }

    private IntPtr _hwnd, _hook;
    private IntPtr _monitor;                       // monitor do jogo (o da última janela ativa de outro programa)
    private readonly WinEventProc? _onForeground;  // guardado num campo para o GC não coletar o callback
    private double _appliedScale = -1;
    private bool _x11Unmanaged;                    // Linux: janela override-redirect (fora do gerenciador de janelas)
    private PixelRect? _linuxMonitor;              // Linux: monitor do jogo (o da última janela ativa de outro programa)

    /// <summary>Perfil em uso (o do jogo em primeiro plano, ou o que está sendo posicionado).</summary>
    public OverlayStyle Style { get; private set; } = Hub.Settings.Overlay;
    private OverlayStyle S => Style;

    public OverlayWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            _onForeground = (_, _, hwnd, _, _, _, _) => { TrackGame(hwnd); KeepOnTop(); };
            // Mantém os estilos de "clique atravessa / não ativa" mesmo se o Avalonia recalcular os estilos da janela.
            Win32Properties.AddWindowStylesCallback(this, (style, exStyle) => (style, ExStyleFor(exStyle)));
            Opened += (_, _) => ApplyClickThrough();
        }
        else if (OperatingSystem.IsLinux()) Opened += (_, _) => ApplyClickThrough();
        SizeChanged += (_, _) => Reposition();
        // Só escuta a troca de janela ativa enquanto o overlay está na tela.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) OnShownOnScreen();
            else Unhook();
        };
        Closed += (_, _) => Unhook();

        // Modo de posicionar: arrastar com o botão esquerdo; clique duplo conclui.
        PointerPressed += (_, e) =>
        {
            if (!Editing || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount >= 2) { EditFinished?.Invoke(); return; }
            BeginMoveDrag(e);
            PickFromPosition();
        };
        PositionChanged += (_, _) => { if (Editing) PickFromPosition(); };
    }

    /// <summary>Troca o perfil em uso e reaplica tudo.</summary>
    public void SetStyle(OverlayStyle style)
    {
        Style = style;
        ApplySettings();
    }

    /// <summary>Reaplica cores, fundo, disposição e tamanho do perfil em uso.</summary>
    public void ApplySettings()
    {
        View.ApplyStyle(S);
        _appliedScale = -1;
        Reposition();
    }

    public void Update(FrameStats? f, IReadOnlyList<OverlayLine> lines, IReadOnlySet<string> show, string? extra)
    {
        View.Update(f, lines, show, extra);
        FitToContent();
    }

    /// <summary>Captura de desenvolvimento: estica a janela por fora (como o Windows faz ao trocar a resolução).</summary>
    public void DevStretch(int extra)
    {
        if (!OperatingSystem.IsWindows() || _hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var r)) return;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, r.Right - r.Left + extra, r.Bottom - r.Top, SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// A janela tem que ter o tamanho exato do conteúdo (a posição nas bordas depende disso). O Avalonia desliga o
    /// "ajustar ao conteúdo" quando a janela é redimensionada por fora (ex.: o jogo troca a resolução da tela); aqui ele volta.
    /// </summary>
    private void FitToContent()
    {
        if (Editing) return;
        var want = ScaleHost.DesiredSize;
        bool off = want.Width > 0 && (Math.Abs(ClientSize.Width - want.Width) > 1 || Math.Abs(ClientSize.Height - want.Height) > 1);
        if (SizeToContent == SizeToContent.WidthAndHeight && !off) return;
        SizeToContent = SizeToContent.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
    }

    public void Reposition() => KeepOnTop();

    // ---------------- Modo de posicionar ----------------

    public void SetEditMode(bool on)
    {
        Editing = on;
        View.SetEditMode(on);
        Cursor = on ? new Cursor(StandardCursorType.SizeAll) : Cursor.Default;
        ApplyClickThrough();
        if (!on) Reposition();
    }

    private void PickFromPosition()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null) return;
        var mon = screen.Bounds;
        var size = PixelSize.FromSize(Bounds.Size, RenderScaling);
        int m = EdgeMargin(mon);
        double fx = Math.Clamp((Position.X - mon.X - m) / (double)Math.Max(1, mon.Width - size.Width - 2 * m), 0, 1);
        double fy = Math.Clamp((Position.Y - mon.Y - m) / (double)Math.Max(1, mon.Height - size.Height - 2 * m), 0, 1);
        int index = Screens.All.ToList().IndexOf(screen);
        PositionPicked?.Invoke(fx, fy, index);
    }

    // ---------------- Posição, monitor e tamanho ----------------

    /// <summary>Frações salvas; sem elas, o canto antigo.</summary>
    public static (double X, double Y) Fractions(OverlayStyle s) => (s.PosX ?? 0, s.PosY ?? 0);

    /// <summary>
    /// Escala do conteúdo. Com "ajustar à resolução", o overlay ocupa a mesma fração da tela em qualquer monitor:
    /// 100% em 1080p, 133% em 1440p, 200% em 4K (descontando a escala de DPI do Windows, que já amplia a janela).
    /// </summary>
    public static double EffectiveScale(OverlayStyle s, int monitorPixelHeight, double dpiScaling)
    {
        double scale = s.Scale <= 0 ? 1 : s.Scale;
        if (s.AutoScale && monitorPixelHeight > 0)
            scale *= monitorPixelHeight / 1080.0 / Math.Max(0.5, dpiScaling);
        return Math.Clamp(scale, 0.3, 5);
    }

    /// <summary>Distância da borda como fração da altura do monitor (a configuração é em pixels de 1080p).</summary>
    public static double EdgeFraction(OverlayStyle s) => Math.Clamp(s.EdgeMargin, 0, 100) / 1080.0;

    private int EdgeMargin(PixelRect mon) => (int)Math.Round(mon.Height * EdgeFraction(S));

    /// <summary>Posição (pixels físicos) no monitor dado pelas frações salvas, sempre dentro da tela.</summary>
    private PixelPoint ComputePosition(PixelRect monitor, PixelSize size)
    {
        var (fx, fy) = Fractions(S);
        int m = EdgeMargin(monitor);
        int x = monitor.X + m + (int)Math.Round(Math.Clamp(fx, 0, 1) * Math.Max(0, monitor.Width - size.Width - 2 * m));
        int y = monitor.Y + m + (int)Math.Round(Math.Clamp(fy, 0, 1) * Math.Max(0, monitor.Height - size.Height - 2 * m));
        return new PixelPoint(x, y);
    }

    /// <summary>Monitor onde o overlay fica: o escolhido, ou o do jogo, ou o principal.</summary>
    private PixelRect? TargetMonitor()
    {
        var all = Screens.All;
        if (S.Monitor >= 0 && S.Monitor < all.Count) return all[S.Monitor].Bounds;
        if (OperatingSystem.IsLinux())
        {
            TrackGameLinux(all);
            if (_linuxMonitor is PixelRect r && all.Any(sc => sc.Bounds == r)) return r;
        }
        if (OperatingSystem.IsWindows())
        {
            if (_monitor == IntPtr.Zero) _monitor = MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(_monitor, ref mi))
            {
                var r = mi.rcMonitor;
                return new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
        }
        return (Screens.Primary ?? all.FirstOrDefault())?.Bounds;
    }

    private void ApplyScale(PixelRect mon)
    {
        double s = EffectiveScale(S, mon.Height, RenderScaling);
        if (Math.Abs(s - _appliedScale) < 0.005) return;
        _appliedScale = s;
        ScaleHost.LayoutTransform = new ScaleTransform(s, s);
    }

    private void OnShownOnScreen()
    {
        if (OperatingSystem.IsWindows())
        {
            ApplyClickThrough();
            if (_hook == IntPtr.Zero && _onForeground != null)
                _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _onForeground, 0, 0, WINEVENT_OUTOFCONTEXT);
            TrackGame(GetForegroundWindow());
        }
        KeepOnTop();
    }

    /// <summary>
    /// Coloca na posição escolhida do monitor (área total, para ficar sobre jogos em tela cheia) e volta para o topo.
    /// Jogos em janela sem borda também se marcam como "sempre no topo" e, ao serem ativados, passam na frente;
    /// por isso isto roda a cada troca de janela ativa e a cada atualização do overlay.
    /// </summary>
    public void KeepOnTop()
    {
        if (!IsVisible) return;
        var mon = TargetMonitor();
        if (mon is not PixelRect monitor) return;
        ApplyScale(monitor);

        if (!OperatingSystem.IsWindows())
        {
            if (!Editing) Position = ComputePosition(monitor, PixelSize.FromSize(Bounds.Size, RenderScaling));
            if (_x11Unmanaged) X11.Raise(_hwnd); // fora do gerenciador de janelas ninguém reordena por ele: um jogo aberto depois passaria na frente
            return;
        }

        if (_hwnd == IntPtr.Zero) _hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var wr)) return;
        if (Editing)
        {
            // Enquanto o usuário arrasta, só garante o topo; não puxa de volta.
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            return;
        }
        // Tudo em pixels do mesmo sistema de coordenadas (monitor e GetWindowRect), sem conversão de DPI.
        var p = ComputePosition(monitor, new PixelSize(wr.Right - wr.Left, wr.Bottom - wr.Top));
        SetWindowPos(_hwnd, HWND_TOPMOST, p.X, p.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    private uint ExStyleFor(uint ex) => Editing
        ? (ex | WS_EX_LAYERED | WS_EX_TOOLWINDOW) & ~(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)
        : ex | OverlayExStyles;

    /// <summary>Cliques atravessam a janela (exceto no modo de posicionar), ela não aparece no Alt+Tab e nunca recebe o foco.</summary>
    private void ApplyClickThrough()
    {
        if (OperatingSystem.IsLinux())
        {
            // X11: fora do gerenciador de janelas (acima de jogos em tela cheia, fora do Alt+Tab) e cliques atravessando.
            // No modo de posicionar volta a ser janela comum, para poder ser arrastada.
            _hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (_hwnd == IntPtr.Zero || !X11.Available) return;
            bool unmanaged = !Editing;
            if (unmanaged != _x11Unmanaged) { X11.SetOverrideRedirect(_hwnd, unmanaged); _x11Unmanaged = unmanaged; }
            X11.SetClickThrough(_hwnd, !Editing);
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        _hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (_hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int want = (int)ExStyleFor((uint)ex);
        if (ex != want) SetWindowLong(_hwnd, GWL_EXSTYLE, want);
        // Janela "layered" sem atributos não é desenhada: opacidade total, o fundo transparente do Avalonia continua valendo.
        SetLayeredWindowAttributes(_hwnd, 0, (byte)(DevInvisible ? 0 : 255), LWA_ALPHA);
    }

    /// <summary>Segue o monitor da janela ativa, a não ser que seja do próprio PhantomOverlay.</summary>
    private void TrackGame(IntPtr fg)
    {
        if (fg == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) return;
        _monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
    }

    /// <summary>
    /// Linux: como o TrackGame, mas consultando a janela ativa (_NET_ACTIVE_WINDOW) a cada atualização, já que no X11 não
    /// há aviso de troca de janela para quem não é o gerenciador. O monitor é o que contém o centro dela; janelas do
    /// próprio PhantomOverlay, a área de trabalho e painéis não mudam o monitor.
    /// </summary>
    private void TrackGameLinux(IReadOnlyList<Avalonia.Platform.Screen> screens)
    {
        if (!X11.Available || screens.Count == 0) return;
        ulong w = X11.ActiveWindow();
        if (w == 0 || X11.WindowPid(w) == Environment.ProcessId || X11.IsDesktopOrDock(w)) return;
        if (X11.WindowRect(w) is not { } rect) return;
        int i = X11.ScreenIndexFor(screens.Select(sc => (sc.Bounds.X, sc.Bounds.Y, sc.Bounds.Width, sc.Bounds.Height)).ToList(), rect);
        if (i >= 0) _linuxMonitor = screens[i].Bounds;
    }

    private void Unhook()
    {
        if (_hook == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    /// <summary>A área de trabalho (ou a barra de tarefas) está em primeiro plano? Só no Windows; nos outros sistemas, false.</summary>
    public static bool IsDesktopForeground()
    {
        if (OperatingSystem.IsLinux()) return LinuxGames.DesktopForeground();
        if (!OperatingSystem.IsWindows()) return false;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return true;
        var sb = new StringBuilder(64);
        GetClassName(fg, sb, sb.Capacity);
        return sb.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    // ------------------------------------------------------------------ Win32 (só Windows)

    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;
    private const uint OverlayExStyles = WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
    private const uint LWA_ALPHA = 0x2;
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder name, int max);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003, WINEVENT_OUTOFCONTEXT = 0;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1, MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
}
