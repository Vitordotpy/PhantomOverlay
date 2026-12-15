using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>Falha com mensagem já traduzida, para mostrar como está.</summary>
internal sealed class UpscaleFailure : Exception
{
    public UpscaleFailure(string message) : base(message) { }
}

/// <summary>
/// Uma sessão do motor do Windows, inteira na thread do motor: captura (Windows.Graphics.Capture), escala e geração de
/// quadros (Direct3D 11) e a janela de saída. Criada por <see cref="WindowsUpscaleEngine"/>; <see cref="Run"/> roda até
/// pedirem para parar ou até um erro (lança <see cref="UpscaleFailure"/>).
///
/// Ritmo: com vsync, cada volta espera o "frame latency waitable" da swap chain (latência máxima 1), então o laço gira uma
/// vez por atualização do monitor e sempre apresenta algo: o próximo quadro da fila ou, sem quadro novo, o último de novo.
/// Com geração de quadros 2x, um quadro real novo vira a fila [intermediário, real]: o intermediário sai na próxima
/// atualização e o real na seguinte. Por isso o quadro real chega à tela ~1 atualização depois do que chegaria sem a
/// interpolação (a latência adicionada é de ~meio quadro do jogo a 2x e é medida em LatencyMs). A interpolação só liga
/// quando o jogo roda a no máximo ~60% da taxa do monitor (senão não há atualização livre para o quadro extra).
/// </summary>
internal sealed class UpscaleSession : IDisposable
{
    private sealed record Entry(UpscaleRenderer.Tex Tex, bool Real, long SourceHns, long DueTicks);

    private readonly WindowsUpscaleEngine _owner;
    private readonly nint _game;
    private readonly uint _gamePid;
    private readonly UpscaleRect? _fixedOutput;
    private readonly bool _vsync;
    private UpscaleRenderer? _renderer;
    private WgcCapture? _capture;
    private OutputWindow? _window;
    private bool _timerPeriod;

    private readonly Queue<Entry> _queue = new();
    private UpscaleRenderer.Tex? _lastShown;
    private Native.RECT _client, _frame;
    private bool _geometryOk;
    private UpscaleRect _dst;
    private string _statsText = "";

    // Medições (zeradas a cada segundo).
    private long _statsStart;
    private int _captured, _shown, _latencyCount;
    private double _latencySum, _gpuMs;
    private long _lastCaptureTicks;
    private double _captureIntervalS = 1 / 30.0, _vsyncIntervalS = 1 / 60.0;
    private long _lastPresentTicks;
    private bool _fgActive;

    private static long Now => Stopwatch.GetTimestamp();
    private static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;
    private static long Ticks(double seconds) => (long)(seconds * Stopwatch.Frequency);
    private static long NowHns() => (long)(Now * (10_000_000.0 / Stopwatch.Frequency));

    public UpscaleSession(WindowsUpscaleEngine owner, UpscaleTarget target, UpscaleSettings settings, UpscaleRect? output)
    {
        _owner = owner;
        _game = target.Window;
        _fixedOutput = output;
        if (_game == 0 || !Native.IsWindow(_game)) throw new UpscaleFailure(L.T("A janela do jogo não existe mais."));
        Native.GetWindowThreadProcessId(_game, out _gamePid);

        try
        {
            var outRect = OutputRect(settings);
            nint monitor = Native.MonitorFromWindow(_game, Native.MONITOR_DEFAULTTONEAREST);

            try { _renderer = new UpscaleRenderer(monitor); }
            catch (Exception ex) when (ex is not UpscaleFailure)
            {
                throw new UpscaleFailure(ex.Message.Contains("cs_5_0") || ex.Message.Contains(".hlsl")
                    ? L.F("Não foi possível compilar os shaders do upscaling: {0}", ex.Message)
                    : L.F("Não foi possível iniciar o Direct3D 11: {0}", ex.Message));
            }

            try { _capture = new WgcCapture(_renderer.Device, _game, owner.CaptureCursor); }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80070005))
            {
                throw new UpscaleFailure(L.T("O Windows negou a captura da janela do jogo. Se o jogo roda como administrador, abra o PhantomOverlay como administrador também."));
            }
            catch (Exception ex) when (ex is not UpscaleFailure)
            {
                throw new UpscaleFailure(L.F("Não foi possível capturar a janela do jogo: {0}", ex.Message));
            }

            try
            {
                _window = new OutputWindow(outRect, owner.ExcludeFromCapture);
                _renderer.CreateSwapChain(_window.Handle, outRect.Width, outRect.Height, owner.AllowTearing);
            }
            catch (Exception ex) when (ex is not UpscaleFailure)
            {
                throw new UpscaleFailure(L.F("Não foi possível criar a janela de saída: {0}", ex.Message));
            }
            _vsync = !_renderer.Tearing;
            // Sem vsync o laço dorme 1 ms entre as voltas; sem isto o Sleep(1) do Windows pode virar 15 ms.
            _timerPeriod = Native.timeBeginPeriod(1) == 0;
            Trace.WriteLine($"Upscaling: GPU {_renderer.AdapterName}, saída {outRect.Width}x{outRect.Height}, " +
                            $"borda {(_capture.BorderDisabled ? "desligada" : "do Windows")}, tearing {_renderer.Tearing}, " +
                            $"fora da captura {_window.ExcludedFromCapture}");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Run(Func<bool> stopRequested)
    {
        var r = _renderer!;
        _statsStart = Now;
        long lastGeometry = 0, lastZOrder = 0;
        while (!stopRequested())
        {
            bool shown = _window!.Visible;
            if (_vsync && shown && r.Waitable != 0) Native.WaitForSingleObjectEx(r.Waitable, 100, true);
            else Thread.Sleep(shown ? 1 : 5);
            OutputWindow.Pump();

            long now = Now;
            if (!Native.IsWindow(_game)) throw new UpscaleFailure(L.T("A janela do jogo foi fechada."));
            var settings = _owner.CurrentSettings;
            if (now - lastGeometry > Stopwatch.Frequency / 4) { UpdateGeometry(settings); lastGeometry = now; }

            // Só cobre a tela enquanto o jogo está em primeiro plano: com outra janela na frente (alt+tab, o próprio app)
            // ou o jogo minimizado, a janela de saída some para não esconder o que o usuário foi ver.
            bool want = _geometryOk && !Native.IsIconic(_game) && ForegroundIsGame();
            if (!want && shown) { _window.Hide(); _queue.Clear(); _lastShown = null; r.ResetHistory(); }

            PollCapture(settings, now, want);

            // Sem nada para apresentar o "waitable" fica sinalizado e o laço giraria sem parar: cochila 1 ms.
            if (!want || !PresentNext(now)) Thread.Sleep(1);
            if (_window.Visible && now - lastZOrder > Stopwatch.Frequency) { _window.KeepBelowOwnOverlays(); lastZOrder = now; }

            r.CollectTimings(ref _gpuMs);
            if (now - _statsStart >= Stopwatch.Frequency) PublishStats(now);
        }
    }

    private bool ForegroundIsGame()
    {
        nint fg = Native.GetForegroundWindow();
        if (fg == 0) return false;
        Native.GetWindowThreadProcessId(fg, out uint pid);
        return pid == _gamePid;
    }

    private void UpdateGeometry(UpscaleSettings settings)
    {
        _geometryOk = Native.ClientScreenRect(_game, out _client) && _client.Width > 0 && _client.Height > 0;
        if (!Native.FrameBounds(_game, out _frame) || _frame.Width <= 0)
            _geometryOk = _geometryOk && Native.ClientScreenRect(_game, out _frame); // sem DWM: usa o próprio cliente

        var outRect = OutputRect(settings);
        if (outRect.Width > 0 && outRect.Height > 0 &&
            (outRect.Left != _window!.Rect.Left || outRect.Top != _window.Rect.Top || outRect.Width != _window.Rect.Width || outRect.Height != _window.Rect.Height))
        {
            _window.Move(outRect);
            _renderer!.ResizeOutput(outRect.Width, outRect.Height);
            _queue.Clear();
            _lastShown = null;
        }
    }

    /// <summary>Retângulo da janela de saída: o pedido no Start, o monitor escolhido no perfil ou o monitor da janela do jogo.</summary>
    private Native.RECT OutputRect(UpscaleSettings settings)
    {
        if (_fixedOutput is { } o && o.Width > 0 && o.Height > 0)
            return new Native.RECT { Left = o.X, Top = o.Y, Right = o.X + o.Width, Bottom = o.Y + o.Height };
        nint monitor = 0;
        if (settings.Monitor >= 0)
        {
            var all = Native.Monitors();
            if (settings.Monitor < all.Count) monitor = all[settings.Monitor];
        }
        if (monitor == 0) monitor = Native.MonitorFromWindow(_game, Native.MONITOR_DEFAULTTONEAREST);
        return Native.MonitorRect(monitor);
    }

    private void PollCapture(UpscaleSettings settings, long now, bool present)
    {
        var r = _renderer!;
        var frame = _capture!.TryGetLatest(out int dropped);
        if (frame == null) return;
        var content = frame.ContentSize;
        try
        {
            _captured += 1 + dropped;
            if (_lastCaptureTicks != 0)
            {
                double dt = Math.Clamp(Seconds(now - _lastCaptureTicks) / (1 + dropped), 1 / 1000.0, 0.5);
                _captureIntervalS += (dt - _captureIntervalS) * 0.15;
            }
            _lastCaptureTicks = now;
            if (!present || !_geometryOk) return;

            // Recorte da área do cliente dentro do que a captura entrega (os limites visíveis da janela).
            var desc = frame.Texture.Description;
            int left = Math.Max(0, _client.Left - _frame.Left), top = Math.Max(0, _client.Top - _frame.Top);
            int maxW = Math.Min(content.Width, (int)desc.Width) - left, maxH = Math.Min(content.Height, (int)desc.Height) - top;
            int w = Math.Min(_client.Width, maxW), h = Math.Min(_client.Height, maxH);
            if (w < 16 || h < 16) return;
            if (w != r.SrcW || h != r.SrcH)
            {
                r.SetSource(w, h);
                r.ClearOutputs();
                _queue.Clear();
                _lastShown = null;
            }

            _dst = Fit(w, h, r.OutW, r.OutH);
            bool wantFg = settings.FrameGen == FrameGenMode.X2;
            r.BeginTiming();
            r.Ingest(frame.Texture, left, top, wantFg);
            r.ScaleReal(settings.Filter, settings.Sharpness, _dst);
            // Interpola só se há atualização de monitor livre para o quadro extra (jogo a <= ~60% da taxa do monitor).
            _fgActive = wantFg && r.HasPrevious && (!_vsync || _captureIntervalS >= 1.6 * _vsyncIntervalS);
            if (_fgActive) r.InterpolateAndScale(settings.Filter, settings.Sharpness, _dst);
            if (settings.ShowStats)
            {
                r.DrawText(r.OutReal, _dst, _statsText);
                if (_fgActive) r.DrawText(r.OutMid, _dst, _statsText);
            }
            r.EndTiming();

            _queue.Clear();
            long source = frame.SystemRelativeTime;
            if (_fgActive)
            {
                _queue.Enqueue(new Entry(r.OutMid, false, source, now));
                _queue.Enqueue(new Entry(r.OutReal, true, source, now + Ticks(_captureIntervalS / 2)));
            }
            else _queue.Enqueue(new Entry(r.OutReal, true, source, now));
        }
        finally
        {
            frame.Dispose();
            // A janela mudou de tamanho: o pool passa a entregar o tamanho novo (só depois de soltar o quadro).
            _capture.EnsurePoolSize(content);
        }
    }

    private bool PresentNext(long now)
    {
        var r = _renderer!;
        Entry? next = null;
        if (_vsync)
        {
            if (_queue.Count > 0) next = _queue.Dequeue();
        }
        else if (_queue.Count > 0 && _queue.Peek().DueTicks <= now) next = _queue.Dequeue();

        var tex = next?.Tex ?? (_vsync ? _lastShown : null);
        if (tex == null) return false;
        if (!_window!.Visible) _window.Show();
        r.Present(tex, _vsync);

        long after = Now;
        if (_vsync && _lastPresentTicks != 0)
        {
            double dt = Seconds(after - _lastPresentTicks);
            if (dt > 1 / 600.0 && dt < 1 / 20.0) _vsyncIntervalS += (dt - _vsyncIntervalS) * 0.05;
        }
        _lastPresentTicks = after;
        if (next == null) return true;
        _shown++;
        _lastShown = next.Tex;
        if (next.Real && next.SourceHns > 0)
        {
            double ms = (NowHns() - next.SourceHns) / 10_000.0;
            if (ms >= 0 && ms < 1000) { _latencySum += ms; _latencyCount++; }
        }
        return true;
    }

    private void PublishStats(long now)
    {
        var r = _renderer!;
        double secs = Math.Max(1e-3, Seconds(now - _statsStart));
        double capFps = _captured / secs, outFps = _shown / secs;
        double gpu = _shown > 0 ? _gpuMs / _shown : 0;
        double lat = _latencyCount > 0 ? _latencySum / _latencyCount : 0;
        _owner.PublishStats(new UpscaleStats(r.SrcW, r.SrcH, _dst.Width, _dst.Height, capFps, outFps, gpu, lat));
        var inv = CultureInfo.InvariantCulture;
        _statsText = string.Format(inv, "FPS {0:0} > {1:0}  GPU {2:0.0} MS  LAT {3:0} MS{4}", capFps, outFps, gpu, lat, _fgActive ? "  FG 2X" : "");
        _captured = _shown = _latencyCount = 0;
        _latencySum = _gpuMs = 0;
        _statsStart = now;
    }

    /// <summary>Maior retângulo com a proporção da fonte dentro da saída, centralizado (barras pretas no que sobra).</summary>
    internal static UpscaleRect Fit(int srcW, int srcH, int outW, int outH)
    {
        if (srcW <= 0 || srcH <= 0 || outW <= 0 || outH <= 0) return new UpscaleRect(0, 0, Math.Max(outW, 1), Math.Max(outH, 1));
        double scale = Math.Min(outW / (double)srcW, outH / (double)srcH);
        int w = Math.Clamp((int)Math.Round(srcW * scale), 1, outW);
        int h = Math.Clamp((int)Math.Round(srcH * scale), 1, outH);
        return new UpscaleRect((outW - w) / 2, (outH - h) / 2, w, h);
    }

    public void Dispose()
    {
        try { _window?.Hide(); } catch { }
        try { _capture?.Dispose(); } catch { }
        _capture = null;
        try { _renderer?.Dispose(); } catch { }
        _renderer = null;
        try { _window?.Dispose(); } catch { }
        _window = null;
        if (_timerPeriod) { Native.timeEndPeriod(1); _timerPeriod = false; }
    }
}
