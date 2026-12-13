using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace PhantomOverlay.Views;

/// <summary>
/// OSD sobre o jogo (estilo RTSS/Afterburner): janela transparente, sempre no topo, que ignora cliques
/// e nunca rouba o foco. Aparece sobre jogos em tela cheia "sem bordas" e na maioria dos DX11/12 em
/// tela cheia (que o Windows apresenta via flip); não aparece em tela cheia exclusiva legada.
/// No Windows os cliques atravessam a janela (WS_EX_TRANSPARENT | WS_EX_LAYERED) e ela segue o monitor do jogo.
/// </summary>
public partial class OverlayWindow : Window
{
    public string Corner { get; set; } = "TL"; // TL, TR, BL, BR

    private IntPtr _hwnd, _hook;
    private IntPtr _monitor;                       // monitor do jogo (o da última janela ativa de outro programa)
    private readonly WinEventProc? _onForeground;  // guardado num campo para o GC não coletar o callback

    // Cores do OSD (sempre escuro). Separadas para que uma fase futura possa deixá-las configuráveis.
    private static readonly IBrush GraphBase = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush GraphLine = Brushes.White;

    public OverlayWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            _onForeground = (_, _, hwnd, _, _, _, _) => { TrackGame(hwnd); KeepOnTop(); };
            // Mantém os estilos de "clique atravessa / não ativa" mesmo se o Avalonia recalcular os estilos da janela.
            Win32Properties.AddWindowStylesCallback(this, (style, exStyle) => (style, exStyle | OverlayExStyles));
            Opened += (_, _) => ApplyClickThrough();
        }
        SizeChanged += (_, _) => Reposition();
        // Só escuta a troca de janela ativa enquanto o overlay está na tela.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) OnShownOnScreen();
            else Unhook();
        };
        Closed += (_, _) => Unhook();
    }

    public void SetScale(double s) => ScaleHost.LayoutTransform = new ScaleTransform(s, s);

    public void Reposition() => KeepOnTop();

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
    /// Posição (pixels físicos) no monitor dado: canto escolhido com margem. Ponto único de cálculo, para que um
    /// posicionamento livre possa substituir os cantos sem mexer no resto.
    /// </summary>
    private PixelPoint ComputePosition(PixelRect monitor, PixelSize size)
    {
        int m = (int)Math.Round(12 * RenderScaling);
        int x = Corner.EndsWith('R') ? monitor.Right - size.Width - m : monitor.X + m;
        int y = Corner.StartsWith('B') ? monitor.Bottom - size.Height - m : monitor.Y + m;
        return new PixelPoint(x, y);
    }

    /// <summary>
    /// Cola no canto escolhido do monitor do jogo (área total, para ficar sobre jogos em tela cheia) e volta para o topo.
    /// Jogos em janela sem borda (GTA V, Cyberpunk 2077...) também se marcam como "sempre no topo" e, ao serem ativados,
    /// passam na frente; por isso isto roda a cada troca de janela ativa e a cada atualização do overlay.
    /// </summary>
    public void KeepOnTop()
    {
        if (!IsVisible) return;
        if (!OperatingSystem.IsWindows())
        {
            // Fora do Windows: canto do monitor principal (sem acompanhar o jogo nem atravessar cliques).
            var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen == null) return;
            var sz = PixelSize.FromSize(Bounds.Size, RenderScaling);
            Position = ComputePosition(screen.Bounds, sz);
            return;
        }

        if (_hwnd == IntPtr.Zero) _hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (_hwnd == IntPtr.Zero) return;
        if (_monitor == IntPtr.Zero) _monitor = MonitorFromPoint(new POINT(), MONITOR_DEFAULTTOPRIMARY);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(_monitor, ref mi) || !GetWindowRect(_hwnd, out var wr)) return;

        // Tudo em pixels do mesmo sistema de coordenadas (GetMonitorInfo e GetWindowRect), sem conversão de DPI.
        var r = mi.rcMonitor;
        var p = ComputePosition(new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top),
                                new PixelSize(wr.Right - wr.Left, wr.Bottom - wr.Top));
        SetWindowPos(_hwnd, HWND_TOPMOST, p.X, p.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    /// <summary>Cliques atravessam a janela, ela não aparece no Alt+Tab e nunca recebe o foco.</summary>
    private void ApplyClickThrough()
    {
        if (!OperatingSystem.IsWindows()) return;
        _hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (_hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        if ((ex & (int)OverlayExStyles) != (int)OverlayExStyles)
            SetWindowLong(_hwnd, GWL_EXSTYLE, ex | (int)OverlayExStyles);
        // Janela "layered" sem atributos não é desenhada: opacidade total, o fundo transparente do Avalonia continua valendo.
        SetLayeredWindowAttributes(_hwnd, 0, 255, LWA_ALPHA);
    }

    /// <summary>Segue o monitor da janela ativa, a não ser que seja do próprio PhantomOverlay.</summary>
    private void TrackGame(IntPtr fg)
    {
        if (fg == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) return;
        _monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
    }

    private void Unhook()
    {
        if (_hook == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    /// <summary>Atualiza o overlay. <paramref name="show"/> = itens escolhidos (chaves de OverlayMetrics).</summary>
    public void Update(FrameStats? f, IReadOnlyList<OverlayLine> lines, IReadOnlySet<string> show, string? extra)
    {
        bool fps = show.Contains("fps"), ft = show.Contains("frametime");
        OFpsRow.IsVisible = fps || ft;
        OFps.IsVisible = OFpsUnit.IsVisible = fps;
        OFrameTime.IsVisible = ft;
        OFrameTime.Margin = new Thickness(fps ? 12 : 0, 0, 0, fps ? 4 : 0);
        OLow.IsVisible = show.Contains("low1");
        OGraph.IsVisible = show.Contains("graph");

        if (f != null)
        {
            OFps.Text = $"{f.Fps:0}";
            OFrameTime.Text = $"{f.FrameTimeMs:0.0} ms";
            OLow.Text = $"1% low {f.Low1Fps:0}";
        }
        else
        {
            OFps.Text = "—";
            OFrameTime.Text = fps ? "" : "— ms";
            OLow.Text = "aguardando jogo";
        }
        // Rodapé: nome do jogo e/ou hora.
        var foot = new List<string>();
        if (show.Contains("game") && f != null) foot.Add(f.ProcessName);
        if (extra != null) foot.Add(extra);
        OGame.Text = string.Join("  ·  ", foot);
        OGame.IsVisible = foot.Count > 0;

        ORows.ItemsSource = lines;
        ORows.IsVisible = lines.Count > 0;
        if (OGraph.IsVisible) DrawGraph(f?.RecentFrameTimes);
    }

    /// <summary>Frametimes recentes: picos para cima = engasgos.</summary>
    private void DrawGraph(IReadOnlyList<double>? ft)
    {
        OGraph.Children.Clear();
        double w = OGraph.Width, h = OGraph.Height;
        OGraph.Children.Add(new Line { StartPoint = new Point(0, h - 0.5), EndPoint = new Point(w, h - 0.5), Stroke = GraphBase, StrokeThickness = 1 });
        if (ft == null || ft.Count < 2) return;

        double max = Math.Max(ft.Max(), ft.Average() * 2); // escala que mostra picos sem achatar o normal
        double step = w / (ft.Count - 1);
        var pts = new List<Point>(ft.Count);
        for (int i = 0; i < ft.Count; i++)
            pts.Add(new Point(i * step, h - 1 - (h - 2) * Math.Min(1, ft[i] / max)));
        OGraph.Children.Add(new Polyline { Stroke = GraphLine, StrokeThickness = 1, Points = pts });
    }

    // ------------------------------------------------------------------ Win32 (só Windows)

    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;
    private const uint OverlayExStyles = WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
    private const uint LWA_ALPHA = 0x2;
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;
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
