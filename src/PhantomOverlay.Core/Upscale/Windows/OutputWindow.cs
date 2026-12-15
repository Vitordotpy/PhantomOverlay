using System.Runtime.InteropServices;

namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>
/// Janela de saída do motor: popup sem borda do tamanho do monitor (ou do retângulo pedido), sempre por cima,
/// transparente a cliques (WS_EX_LAYERED | WS_EX_TRANSPARENT, alfa 255) e sem foco (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW).
/// Vive na thread do motor, que também trata as mensagens dela.
///
/// Ordem das janelas: o overlay do app usa HWND_TOPMOST e se reafirma sozinho a cada atualização. Esta janela também é
/// topmost, mas em <see cref="KeepBelowOwnOverlays"/> ela se encaixa logo ABAIXO da janela topmost visível mais baixa do
/// próprio processo (o overlay, avisos), com SetWindowPos(hwnd, essaJanela, ...). Assim só a janela do motor é movida
/// (nada de SetWindowPos entre threads nas janelas da interface, que poderia travar) e o overlay continua por cima.
/// Sem janela do app visível, vai para HWND_TOPMOST.
/// </summary>
internal sealed unsafe class OutputWindow : IDisposable
{
    private const string ClassName = "PhantomOverlay.UpscaleOutput";
    private static bool _registered;
    private static readonly object RegisterLock = new();

    public nint Handle { get; private set; }
    public Native.RECT Rect { get; private set; }
    /// <summary>SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) deu certo (Windows 10 2004+).</summary>
    public bool ExcludedFromCapture { get; }
    public bool Visible { get; private set; }

    public OutputWindow(Native.RECT rect, bool excludeFromCapture)
    {
        nint hInst = Native.GetModuleHandleW(null);
        lock (RegisterLock)
        {
            if (!_registered)
            {
                var wc = new Native.WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(Native.WNDCLASSEXW),
                    lpfnWndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc,
                    hInstance = hInst,
                    lpszClassName = Marshal.StringToHGlobalUni(ClassName), // fica alocado enquanto a classe existir (o processo todo)
                };
                if (Native.RegisterClassExW(ref wc) == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 1410 /* ERROR_CLASS_ALREADY_EXISTS */) throw new System.ComponentModel.Win32Exception(err);
                }
                _registered = true;
            }
        }

        const uint exStyle = Native.WS_EX_TOPMOST | Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        Handle = Native.CreateWindowExW(exStyle, ClassName, "PhantomOverlay Upscaling", Native.WS_POPUP,
                                        rect.Left, rect.Top, rect.Width, rect.Height, 0, 0, hInst, 0);
        if (Handle == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        Rect = rect;
        // Janela "layered" precisa de atributos para aparecer; alfa 255 = opaca, só os cliques atravessam (WS_EX_TRANSPARENT).
        Native.SetLayeredWindowAttributes(Handle, 0, 255, Native.LWA_ALPHA);
        if (excludeFromCapture) ExcludedFromCapture = Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
    }

    /// <summary>Mostra sem roubar o foco do jogo.</summary>
    public void Show()
    {
        if (Visible || Handle == 0) return;
        Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
        Visible = true;
        KeepBelowOwnOverlays();
    }

    /// <summary>Esconde (jogo minimizado ou fora do primeiro plano); <see cref="Show"/> traz de volta.</summary>
    public void Hide()
    {
        if (!Visible || Handle == 0) return;
        Native.ShowWindow(Handle, Native.SW_HIDE);
        Visible = false;
    }

    public void Move(Native.RECT rect)
    {
        Rect = rect;
        Native.SetWindowPos(Handle, 0, rect.Left, rect.Top, rect.Width, rect.Height, Native.SWP_NOACTIVATE | 0x0004 /*NOZORDER*/);
    }

    /// <summary>Recoloca a janela no topo, logo abaixo das janelas topmost do próprio app (ver o resumo da classe).</summary>
    public void KeepBelowOwnOverlays()
    {
        if (Handle == 0) return;
        uint me = (uint)Environment.ProcessId;
        nint lowestOwn = 0;
        nint h = Native.GetTopWindow(0);
        for (int guard = 0; h != 0 && guard < 4096; guard++, h = Native.GetWindow(h, Native.GW_HWNDNEXT))
        {
            long ex = Native.GetWindowLongPtrW(h, Native.GWL_EXSTYLE);
            if ((ex & Native.WS_EX_TOPMOST) == 0) break; // acabou a faixa das topmost
            if (h == Handle || !Native.IsWindowVisible(h)) continue;
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (pid == me) lowestOwn = h;
        }
        Native.SetWindowPos(Handle, lowestOwn != 0 ? lowestOwn : Native.HWND_TOPMOST, 0, 0, 0, 0,
                            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    /// <summary>Trata as mensagens pendentes da thread do motor.</summary>
    public static void Pump()
    {
        for (int i = 0; i < 64 && Native.PeekMessageW(out var msg, 0, 0, 0, Native.PM_REMOVE); i++)
        {
            Native.TranslateMessage(in msg);
            Native.DispatchMessageW(in msg);
        }
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        Native.ShowWindow(Handle, Native.SW_HIDE);
        Native.DestroyWindow(Handle);
        Handle = 0;
        Visible = false;
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint w, nint l)
    {
        switch (msg)
        {
            case Native.WM_NCHITTEST: return Native.HTTRANSPARENT;
            case Native.WM_MOUSEACTIVATE: return Native.MA_NOACTIVATE;
            case Native.WM_ERASEBKGND: return 1;
        }
        return Native.DefWindowProcW(hwnd, msg, w, l);
    }
}
