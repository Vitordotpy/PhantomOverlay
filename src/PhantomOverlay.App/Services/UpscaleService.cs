using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using PhantomOverlay.Upscale;

namespace PhantomOverlay.Services;

/// <summary>Janela que o motor pode capturar: handle nativo (XID no Linux, HWND no Windows), processo, nome e chave do jogo.</summary>
public sealed record UpscaleWindow(nint Window, int Pid, string Title, string? GameKey)
{
    public override string ToString() => Title;
}

/// <summary>
/// Dono do motor de upscaling do sistema (IUpscaleEngine): liga e desliga, acompanha o jogo em primeiro plano, aplica o
/// perfil (padrão ou do jogo, em AppSettings), o atalho global Ctrl+Shift+U e o "ligar sozinho neste jogo".
/// Tudo aqui roda na thread da interface; a falha do motor (que vem da thread dele) é repassada para cá.
/// </summary>
public static class UpscaleService
{
    private const int HotkeyId = 0x5550; // "UP"
    private const uint WM_HOTKEY = 0x0312;

    public static IUpscaleEngine? Engine { get; private set; }
    public static bool Running => Engine?.Running == true;
    public static UpscaleStats? Stats => Engine?.Stats;
    /// <summary>Janela sendo ampliada agora (null parado).</summary>
    public static UpscaleWindow? Current { get; private set; }
    /// <summary>Último jogo visto em primeiro plano (continua valendo depois de trocar para o app).</summary>
    public static UpscaleWindow? LastGame { get; private set; }
    /// <summary>Último erro ao ligar ou do motor (traduzido); null depois de ligar com sucesso.</summary>
    public static string? LastError { get; private set; }
    /// <summary>O atalho não pôde ser registrado (outro programa usa a combinação).</summary>
    public static bool HotkeyTaken { get; private set; }

    /// <summary>Ligou, desligou, falhou ou o jogo em primeiro plano mudou (thread da interface).</summary>
    public static event Action? StateChanged;

    private static bool _init;
    private static X11Hotkey? _x11Hotkey;
    private static IntPtr _hotkeyHwnd;
    private static nint _autoBlocked; // janela em que o motor foi desligado à mão (ou falhou): não religa sozinho nela

    private static AppSettings S => Hub.Settings;

    public static void Init()
    {
        if (_init) return;
        _init = true;
        try { Engine = UpscaleEngines.Create(); }
        catch (Exception ex) { Engine = null; AppLog.Warn("Upscale", "Motor indisponível", ex); }
        if (Engine != null) Engine.Failed += msg => Dispatcher.UIThread.Post(() => OnFailed(msg));
        Hub.Tick += OnTick;
        if (OperatingSystem.IsWindows())
        {
            Hub.WndProc += HotkeyHook;
            Dispatcher.UIThread.Post(RegisterHotkey);
            if (Hub.MainWindow != null) Hub.MainWindow.Opened += (_, _) => RegisterHotkey();
        }
        else if (OperatingSystem.IsLinux()) Dispatcher.UIThread.Post(RegisterHotkey);
    }

    public static bool IsSupported(out string? reason)
    {
        if (Engine == null) { reason = L.T("Não há motor de upscaling para este sistema."); return false; }
        return Engine.IsSupported(out reason);
    }

    // ---------------- Ligar e desligar ----------------

    /// <summary>Liga o motor na janela com o perfil do jogo. Devolve false e a mensagem (traduzida) se não deu.</summary>
    public static bool Start(UpscaleWindow target, out string? error)
    {
        error = null;
        if (Engine == null) { error = L.T("Não há motor de upscaling para este sistema."); return false; }
        if (!Engine.IsSupported(out var why)) { error = why; return false; }
        var settings = S.UpscaleFor(target.GameKey).Clone();
        try
        {
            Engine.Start(new UpscaleTarget(target.Pid, target.Window, target.Title), settings, OutputFor(settings.Monitor));
            Current = target;
            LastError = null;
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            error = LastError = ex.Message;
            AppLog.Warn("Upscale", "Não iniciou", ex);
            Current = null;
            StateChanged?.Invoke();
            return false;
        }
    }

    public static void Stop()
    {
        if (Current != null) _autoBlocked = Current.Window;
        try { Engine?.Stop(); } catch { }
        Current = null;
        StateChanged?.Invoke();
    }

    /// <summary>Atalho e botão: desliga se estiver ligado; senão liga na janela em primeiro plano (ou no último jogo).</summary>
    public static void Toggle()
    {
        if (Running) { Stop(); return; }
        var target = ForegroundWindow() ?? LastGame;
        if (target == null)
        {
            Hub.Toast(L.T("Upscaling"), L.T("Nenhum jogo em primeiro plano para ampliar."), "ArrowExpandAll");
            return;
        }
        if (!Start(target, out var err))
            Hub.Toast(L.T("Upscaling não ligou"), err ?? "", "AlertCircleOutline");
    }

    /// <summary>O perfil de um jogo (ou o padrão) mudou na tela: aplica no motor se for o que está valendo.</summary>
    public static void ProfileChanged()
    {
        if (!Running || Engine == null || Current == null) return;
        var settings = S.UpscaleFor(Current.GameKey).Clone();
        if (settings.Monitor != _startedMonitor) { Restart(); return; }
        Engine.Update(settings);
    }

    private static int _startedMonitor = -1;

    private static void Restart()
    {
        var target = Current;
        if (target == null) return;
        try { Engine?.Stop(); } catch { }
        if (!Start(target, out var err)) Hub.Toast(L.T("Upscaling não ligou"), err ?? "", "AlertCircleOutline");
    }

    /// <summary>Retângulo do monitor escolhido (pixels físicos), ou null = o monitor da janela do jogo.</summary>
    private static UpscaleRect? OutputFor(int monitor)
    {
        _startedMonitor = monitor;
        var all = Hub.MainWindow?.Screens.All;
        if (monitor < 0 || all == null || monitor >= all.Count) return null;
        var b = all[monitor].Bounds;
        return new UpscaleRect(b.X, b.Y, b.Width, b.Height);
    }

    private static void OnFailed(string msg)
    {
        LastError = msg;
        if (Current != null) _autoBlocked = Current.Window;
        Current = null;
        Hub.Toast(L.T("Upscaling parou"), msg, "AlertCircleOutline");
        StateChanged?.Invoke();
    }

    public static void Shutdown()
    {
        try { Engine?.Dispose(); } catch { }
        _x11Hotkey?.Dispose();
        _x11Hotkey = null;
        if (OperatingSystem.IsWindows())
        {
            Hub.WndProc -= HotkeyHook;
            if (_hotkeyHwnd != IntPtr.Zero) UnregisterHotKey(_hotkeyHwnd, HotkeyId);
            _hotkeyHwnd = IntPtr.Zero;
        }
    }

    // ---------------- Jogo em primeiro plano e ligar sozinho ----------------

    private static void OnTick()
    {
        var fg = ForegroundGame();
        if (fg != null && (LastGame == null || LastGame.Window != fg.Window || LastGame.GameKey != fg.GameKey))
        {
            LastGame = fg;
            StateChanged?.Invoke();
        }
        // Ligar sozinho: jogo marcado em primeiro plano, motor parado e não desligado à mão nesta janela (jogo reaberto =
        // janela nova, liga de novo).
        if (fg?.GameKey is { } key && !Running && fg.Window != _autoBlocked && S.UpscaleAutoStart.Contains(key) && !AppSettings.ReadOnly)
        {
            if (!Start(fg, out var err))
            {
                _autoBlocked = fg.Window;
                Hub.Toast(L.T("Upscaling não ligou"), err ?? "", "AlertCircleOutline");
            }
        }
    }

    /// <summary>O jogo detectado em primeiro plano agora, com a janela dele; null se não houver.</summary>
    private static UpscaleWindow? ForegroundGame()
    {
        FrameStats? f;
        try { f = Hub.Frames.GetForegroundStats(); } catch { return null; }
        if (f == null) return null;
        nint win = OperatingSystem.IsLinux() ? (nint)X11.ActiveWindow() : OperatingSystem.IsWindows() ? GetForegroundWindow() : 0;
        if (win == 0) return null;
        string key = f.GameKey ?? (f.ProcessId == 0 ? GameMatcher.ExeKey(f.ProcessName) : GameMatcher.KeyFor(f.ProcessId, f.ProcessName));
        return new UpscaleWindow(win, f.ProcessId, f.ProcessName, key);
    }

    /// <summary>A janela em primeiro plano, seja jogo ou não (emuladores, jogos fora da biblioteca); null se for o app.</summary>
    private static UpscaleWindow? ForegroundWindow()
    {
        if (ForegroundGame() is { } g) return g;
        if (OperatingSystem.IsLinux())
        {
            ulong w = X11.ActiveWindow();
            int pid = X11.WindowPid(w);
            if (w == 0 || pid == Environment.ProcessId || X11.IsDesktopOrDock(w)) return null;
            return Describe((nint)w, pid, X11.WindowTitle(w));
        }
        if (OperatingSystem.IsWindows())
        {
            nint h = GetForegroundWindow();
            if (h == 0) return null;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return null;
            return Describe(h, (int)pid, WindowText(h));
        }
        return null;
    }

    /// <summary>Janelas visíveis que dá para escolher na tela (alternativa ao jogo detectado).</summary>
    public static List<UpscaleWindow> VisibleWindows()
    {
        var list = new List<UpscaleWindow>();
        try
        {
            if (OperatingSystem.IsLinux())
                foreach (var (w, pid, title) in X11.ClientWindows())
                    list.Add(Describe((nint)w, pid, title));
            else if (OperatingSystem.IsWindows())
                foreach (var (h, pid, title) in WindowsTopLevel())
                    list.Add(Describe(h, pid, title));
        }
        catch { }
        return list.OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Monta a descrição da janela com a chave do jogo (a mesma do overlay e da detecção).</summary>
    private static UpscaleWindow Describe(nint window, int pid, string title)
    {
        string? key = null;
        if (pid > 0)
        {
            try
            {
                if (OperatingSystem.IsLinux() && LinuxGames.Classify(pid, X11.WindowClass((ulong)window)) is { } g)
                    key = FrameStats.ForLinuxGame(g).GameKey;
                else
                {
                    string name = ProcessName(pid);
                    key = GameMatcher.KeyFor(pid, name);
                }
            }
            catch { }
        }
        if (title.Length > 70) title = title[..67] + "…";
        return new UpscaleWindow(window, pid, title, key);
    }

    private static string ProcessName(int pid)
    {
        try { return System.Diagnostics.Process.GetProcessById(pid).ProcessName; }
        catch { return $"PID {pid}"; }
    }

    // ---------------- Atalho global (Ctrl + Shift + U) ----------------

    private static void RegisterHotkey()
    {
        if (AppSettings.ReadOnly) return; // captura de desenvolvimento: a instância aberta já tem o atalho
        if (OperatingSystem.IsLinux())
        {
            if (_x11Hotkey != null || !X11.Available) return;
            _x11Hotkey = X11Hotkey.Start(0x75 /* XK_u */, X11Hotkey.ControlMask | X11Hotkey.ShiftMask,
                () => Dispatcher.UIThread.Post(Toggle), out var status);
            HotkeyTaken = status == X11Hotkey.Status.Taken;
            if (HotkeyTaken) StateChanged?.Invoke();
            return;
        }
        if (!OperatingSystem.IsWindows() || _hotkeyHwnd != IntPtr.Zero) return;
        var hwnd = Hub.MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        if (RegisterHotKey(hwnd, HotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, 0x55 /* U */)) _hotkeyHwnd = hwnd;
        else { HotkeyTaken = true; StateChanged?.Invoke(); }
    }

    private static IntPtr HotkeyHook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            Toggle();
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ---------------- Windows: janelas de nível superior ----------------

    private static List<(nint, int, string)> WindowsTopLevel()
    {
        var list = new List<(nint, int, string)>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            string title = WindowText(h);
            if (title.Length == 0) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return true;
            list.Add((h, (int)pid, title));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static string WindowText(nint h)
    {
        var sb = new StringBuilder(256);
        return GetWindowTextW(h, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private const uint MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80;
    private delegate bool EnumWindowsProc(nint hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern long GetWindowLongPtr(nint hWnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hWnd, StringBuilder text, int max);
}
