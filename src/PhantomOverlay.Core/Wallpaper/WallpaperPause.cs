using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// Quando o papel de parede não aparece e pode parar: monitor coberto por um jogo em tela cheia ou janela maximizada,
/// notebook na bateria, tela bloqueada.
/// </summary>
internal static unsafe class WallpaperPause
{
    /// <summary>Para cada monitor, se está coberto (e por quê: true = tela cheia, false = maximizada); null = livre.</summary>
    public static bool?[] Covered(IReadOnlyList<WallpaperMonitor> monitors)
    {
        var result = new bool?[monitors.Count];
        // Kind: 2 = tela cheia, 1 = maximizada, 0 = janela comum (só conta se ocupar o monitor todo: jogo sem bordas).
        List<(int X, int Y, int W, int H, int Kind)> rects;
        try
        {
            rects = OperatingSystem.IsWindows() ? WindowsWindows()
                : X11.CoveringWindows().Select(r => (r.X, r.Y, r.W, r.H, r.Fullscreen ? 2 : 1)).ToList();
        }
        catch { return result; }
        foreach (var r in rects)
        {
            // O monitor que contém o centro da janela.
            long cx = r.X + r.W / 2, cy = r.Y + r.H / 2;
            for (int i = 0; i < monitors.Count; i++)
            {
                var m = monitors[i];
                if (cx < m.X || cy < m.Y || cx >= m.X + m.W || cy >= m.Y + m.H) continue;
                bool whole = r.X <= m.X && r.Y <= m.Y && r.X + r.W >= m.X + m.W && r.Y + r.H >= m.Y + m.H;
                if (r.Kind == 0 && !whole) continue;
                bool full = r.Kind == 2 || (r.Kind == 0 && whole);
                result[i] = result[i] == true || full;
            }
        }
        return result;
    }

    // ---------------- Windows ----------------

    [DllImport("user32.dll")] private static extern int EnumWindows(delegate* unmanaged<nint, nint, int> cb, nint l);
    [DllImport("user32.dll")] private static extern int IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern int IsIconic(nint h);
    [DllImport("user32.dll")] private static extern int IsZoomed(nint h);
    [DllImport("user32.dll")] private static extern int GetWindowRect(nint h, int* r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint h, char* buf, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint h, int attr, void* value, int size);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, int inherit, uint access);
    [DllImport("user32.dll")] private static extern int CloseDesktop(nint h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetUserObjectInformationW(nint h, int index, char* buf, int len, out int needed);

    [ThreadStatic] private static List<(int, int, int, int, int)>? _enum;

    [UnmanagedCallersOnly]
    private static int EnumProc(nint h, nint l)
    {
        if (IsWindowVisible(h) == 0 || IsIconic(h) != 0) return 1;
        int cloaked = 0;
        if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, &cloaked, 4) == 0 && cloaked != 0) return 1;
        char* cls = stackalloc char[64];
        int n = GetClassNameW(h, cls, 64);
        string name = new(cls, 0, n);
        if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow") return 1;
        int* r = stackalloc int[4];
        if (GetWindowRect(h, r) == 0) return 1;
        int w = r[2] - r[0], hh = r[3] - r[1];
        if (w <= 0 || hh <= 0) return 1;
        _enum!.Add((r[0], r[1], w, hh, IsZoomed(h) != 0 ? 1 : 0));
        return 1;
    }

    /// <summary>Janelas visíveis de topo (maximizadas = 1; as outras = 0, que só contam se cobrirem o monitor).</summary>
    private static List<(int, int, int, int, int)> WindowsWindows()
    {
        _enum = new();
        EnumWindows(&EnumProc, 0);
        var all = _enum;
        _enum = null;
        return all;
    }

    /// <summary>Windows: a área de trabalho de entrada não é a "Default" (tela de bloqueio, UAC, Ctrl+Alt+Del).</summary>
    public static bool WindowsLocked()
    {
        nint d = OpenInputDesktop(0, 0, 0x0001 /* DESKTOP_READOBJECTS */);
        if (d == 0) return true;
        try
        {
            char* buf = stackalloc char[64];
            if (GetUserObjectInformationW(d, 2 /* UOI_NAME */, buf, 128, out _) == 0) return false;
            return !string.Equals(new string(buf).TrimEnd('\0'), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(d); }
    }

    // ---------------- Linux ----------------

    /// <summary>
    /// Linux: sessão bloqueada? Pelo LockedHint do systemd-logind (GNOME, KDE e outros avisam ao bloquear); sem ele, pelo
    /// protetor de tela do GNOME por D-Bus. Roda um processo curto: chamar de uma thread de fundo, a cada poucos segundos.
    /// </summary>
    public static bool LinuxLocked()
    {
        string session = Environment.GetEnvironmentVariable("XDG_SESSION_ID") is { Length: > 0 } s ? s : "auto";
        string? hint = Run("loginctl", "show-session", session, "-p", "LockedHint", "--value");
        if (hint is "yes") return true;
        if (hint is "no") return false;
        string? gnome = Run("gdbus", "call", "--session", "--dest", "org.gnome.ScreenSaver", "--object-path", "/org/gnome/ScreenSaver",
            "--method", "org.gnome.ScreenSaver.GetActive");
        return gnome?.Contains("true") == true;
    }

    private static string? Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            string o = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(2000)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? o.Trim() : null;
        }
        catch { return null; }
    }
}
