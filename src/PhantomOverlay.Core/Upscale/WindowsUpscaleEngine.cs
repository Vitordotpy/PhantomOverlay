using System.Diagnostics;
using PhantomOverlay.Upscale.WinGpu;

namespace PhantomOverlay.Upscale;

/// <summary>
/// Motor de upscaling do Windows: captura a janela do jogo com Windows.Graphics.Capture, escala em compute shaders do
/// Direct3D 11 (FSR 1 EASU+RCAS e NIS, ambos MIT, ou bilinear), opcionalmente gera um quadro intermediário (2x) por fluxo
/// óptico próprio, e mostra numa janela sem borda por cima do jogo, com os cliques atravessando.
///
/// Tudo roda numa thread própria (<see cref="UpscaleSession"/>); esta classe só cuida do ciclo de vida. Nenhum erro sai
/// daqui sem tratamento: Start lança com mensagem traduzida, e o que acontecer depois chega por <see cref="Failed"/>.
/// EXPERIMENTAL: escrito e compilado no Linux; os shaders foram compilados com o d3dcompiler_47 da Microsoft, mas o motor
/// ainda não foi executado num Windows.
/// </summary>
public sealed class WindowsUpscaleEngine : IUpscaleEngine
{
    private const int MinBuild = 18362; // Windows 10 1903: CreateForWindow e o pool "free threaded"

    private static readonly object SupportLock = new();
    private static bool? _supported;
    private static string? _supportReason;

    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _running;
    private volatile UpscaleSettings _settings = new();
    private volatile UpscaleStats? _stats;

    public string Name => "Windows.Graphics.Capture + Direct3D 11";
    public bool Running => _running;
    public UpscaleStats? Stats => _running ? _stats : null;
    public event Action<string>? Failed;

    /// <summary>Capturar também o cursor do jogo (desligado: o cursor real já aparece por cima da janela de saída). Vale no próximo Start.</summary>
    public bool CaptureCursor { get; set; }

    /// <summary>Tirar a janela de saída de capturas de tela/gravação (WDA_EXCLUDEFROMCAPTURE, Windows 10 2004+). Vale no próximo Start.</summary>
    public bool ExcludeFromCapture { get; set; } = true;

    /// <summary>Apresentar sem vsync (tearing) quando a GPU e o Windows permitirem. Vale no próximo Start.</summary>
    public bool AllowTearing { get; set; }

    internal UpscaleSettings CurrentSettings => _settings;
    internal void PublishStats(UpscaleStats stats) => _stats = stats;

    public bool IsSupported(out string? reason)
    {
        lock (SupportLock)
        {
            if (_supported == null) (_supported, _supportReason) = CheckSupport();
            reason = _supported == true ? null : _supportReason;
            return _supported == true;
        }
    }

    private static (bool, string?) CheckSupport()
    {
        if (!OperatingSystem.IsWindows()) return (false, L.T("O upscaling por captura deste motor só funciona no Windows."));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinBuild))
            return (false, L.T("O upscaling precisa do Windows 10 versão 1903 ou mais recente."));
        // A pergunta ao WinRT vai numa thread MTA própria (a thread da interface é STA e pode nem ter o WinRT iniciado).
        bool ok = false;
        string? error = null;
        var t = new Thread(() =>
        {
            int ro = Native.RoInitialize(1);
            try { ok = WgcCapture.ApiSupported(); }
            catch (Exception ex) { error = ex.Message; }
            finally { if (ro >= 0) Native.RoUninitialize(); }
        }) { IsBackground = true, Name = "Upscale WGC check" };
        t.Start();
        if (!t.Join(5000)) return (false, L.F("Não foi possível verificar a captura de janelas: {0}", "timeout"));
        if (error != null) return (false, L.F("Não foi possível verificar a captura de janelas: {0}", error));
        return ok ? (true, null) : (false, L.T("Este Windows não oferece a captura de janelas (Windows.Graphics.Capture)."));
    }

    public void Start(UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsSupported(out var why)) throw new NotSupportedException(why);
        lock (_gate)
        {
            if (_thread != null) throw new InvalidOperationException(L.T("O motor de upscaling já está ligado."));
            _settings = settings.Clone();
            _stats = null;
            _stop = false;

            var ready = new ManualResetEventSlim(false);
            string? startError = null;
            var thread = new Thread(() => ThreadMain(target, output, ready, e => startError = e))
            {
                IsBackground = true,
                Name = "Upscale WGC + D3D11",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread = thread;
            thread.Start();
            // Compilar os shaders na primeira vez leva alguns segundos (depois fica em cache).
            if (!ready.Wait(TimeSpan.FromSeconds(20)))
            {
                _stop = true;
                _thread = null;
                throw new TimeoutException(L.T("O motor de upscaling demorou demais para iniciar."));
            }
            if (startError != null)
            {
                thread.Join(2000);
                _thread = null;
                throw new InvalidOperationException(startError);
            }
        }
    }

    private void ThreadMain(UpscaleTarget target, UpscaleRect? output, ManualResetEventSlim ready, Action<string> setStartError)
    {
        string? failure = null;
        int ro = -1;
        UpscaleSession? session = null;
        try
        {
            ro = Native.RoInitialize(1);
            try { Native.SetThreadDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
            try
            {
                session = new UpscaleSession(this, target, _settings, output);
            }
            catch (Exception ex)
            {
                setStartError(ex is UpscaleFailure ? ex.Message : L.F("O motor de upscaling parou por um erro: {0}", ex.Message));
                AppLog.Error("Upscale", "Falha ao iniciar", ex);
                return;
            }
            _running = true;
            ready.Set();
            session.Run(() => _stop);
        }
        catch (UpscaleFailure f)
        {
            failure = f.Message;
        }
        catch (System.Runtime.InteropServices.COMException ex) when (IsDeviceLost(ex.HResult))
        {
            failure = L.T("A GPU parou de responder (driver reiniciado ou placa removida). Ligue o upscaling de novo.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Upscale", "O motor parou", ex);
            failure = L.F("O motor de upscaling parou por um erro: {0}", ex.Message);
        }
        finally
        {
            try { session?.Dispose(); } catch (Exception ex) { AppLog.Warn("Upscale", "Erro ao encerrar", ex); }
            _running = false;
            _stats = null;
            if (ro >= 0) { try { Native.RoUninitialize(); } catch { } }
            ready.Set();
            lock (_gate) { if (_thread == Thread.CurrentThread) _thread = null; }
        }
        if (failure != null && !_stop)
        {
            try { Failed?.Invoke(failure); } catch (Exception ex) { AppLog.Warn("Upscale", "Erro ao avisar a falha", ex); }
        }
    }

    private static bool IsDeviceLost(int hr) =>
        hr == unchecked((int)0x887A0005) || hr == unchecked((int)0x887A0007) || hr == unchecked((int)0x887A0020);

    public void Update(UpscaleSettings settings)
    {
        if (settings != null) _settings = settings.Clone();
    }

    public void Stop()
    {
        Thread? t;
        lock (_gate)
        {
            t = _thread;
            _stop = true;
        }
        if (t == null || t == Thread.CurrentThread) return; // Stop dentro do Failed: a thread já está saindo
        if (!t.Join(5000)) AppLog.Warn("Upscale", "A thread do motor não terminou em 5 s.");
        lock (_gate) { if (_thread == t) _thread = null; }
    }

    public void Dispose() => Stop();
}
