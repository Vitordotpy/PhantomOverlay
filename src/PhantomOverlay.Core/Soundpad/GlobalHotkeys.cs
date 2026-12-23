using System.Runtime.InteropServices;

namespace PhantomOverlay.Soundpad;

/// <summary>
/// Conjunto de atalhos globais numa thread própria, para o som não esperar a interface. No Windows usa RegisterHotKey
/// (sem hook de teclado, que antivírus e anti-cheat podem estranhar): enquanto registrada, a tecla não chega aos outros
/// programas. No Linux, um X11Hotkey por tecla.
/// </summary>
public sealed class GlobalHotkeys : IDisposable
{
    private readonly List<X11Hotkey> _x11 = new();
    private Thread? _thread;
    private uint _threadId;

    /// <summary>Teclas que não deu para registrar (outro programa já usa, ou o sistema não permite).</summary>
    public HashSet<KeyCombo> Failed { get; } = new();

    /// <summary>Registra as teclas; as ações rodam fora da thread da interface, uma vez por pressionamento.</summary>
    public static GlobalHotkeys Start(IReadOnlyList<(KeyCombo Combo, Action OnPress)> keys)
    {
        var g = new GlobalHotkeys();
        if (keys.Count == 0) return g;
        if (OperatingSystem.IsWindows()) g.StartWindows(keys);
        else if (OperatingSystem.IsLinux())
        {
            foreach (var (c, act) in keys)
            {
                uint mods = (c.Ctrl ? X11Hotkey.ControlMask : 0) | (c.Alt ? X11Hotkey.Mod1Mask : 0) | (c.Shift ? X11Hotkey.ShiftMask : 0);
                if (X11Hotkey.Start(c.Keysym, mods, act, out _) is { } hk) g._x11.Add(hk);
                else g.Failed.Add(c);
            }
        }
        return g;
    }

    private void StartWindows(IReadOnlyList<(KeyCombo Combo, Action OnPress)> keys)
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            var ok = new List<int>();
            for (int i = 0; i < keys.Count; i++)
            {
                var c = keys[i].Combo;
                uint mods = MOD_NOREPEAT | (c.Ctrl ? MOD_CONTROL : 0) | (c.Alt ? MOD_ALT : 0) | (c.Shift ? MOD_SHIFT : 0);
                if (RegisterHotKey(IntPtr.Zero, i + 1, mods, c.VirtualKey)) ok.Add(i + 1);
                else Failed.Add(c);
            }
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // garante a fila de mensagens antes do pedido de parar
            ready.Set();
            while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0)
            {
                if (m.message != WM_HOTKEY) continue;
                int i = (int)m.wParam - 1;
                if (i < 0 || i >= keys.Count) continue;
                try { keys[i].OnPress(); } catch { }
            }
            foreach (int id in ok) UnregisterHotKey(IntPtr.Zero, id);
        }) { IsBackground = true, Name = "Atalhos do soundpad" };
        _thread.Start();
        ready.Wait();
    }

    public void Dispose()
    {
        foreach (var h in _x11) h.Dispose();
        foreach (var h in _x11) h.WaitClosed();
        _x11.Clear();
        if (_thread == null) return;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != _thread) _thread.Join(1000);
        _thread = null;
    }

    private const uint WM_HOTKEY = 0x0312, WM_QUIT = 0x0012;
    private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out MSG m, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] private static extern bool PeekMessage(out MSG m, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
