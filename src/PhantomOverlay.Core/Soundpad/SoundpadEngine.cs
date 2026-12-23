namespace PhantomOverlay.Soundpad;

/// <summary>O que o motor deve manter aberto. Mic e Monitor: null = padrão do sistema, "" = nenhum.</summary>
public sealed record EngineConfig(bool ToCable, string? Mic, string? Cable, string? Monitor);

/// <summary>
/// Motor do soundpad: soma o microfone real e os sons no cabo virtual e toca os sons (sem a voz) no fone do usuário.
/// Cada saída puxa o áudio no próprio relógio, com a própria posição em cada som. O áudio do microfone só passa pela
/// memória: não é gravado nem enviado.
/// </summary>
public sealed class SoundpadEngine : IDisposable
{
    private const int CableBus = 0, MonitorBus = 1;

    private sealed class Voice
    {
        public required string Id;
        public required SoundClip Clip;
        public required float Gain;
        public readonly bool[] Active = new bool[2];
        public readonly int[] Pos = new int[2];
        public bool Stopping;
    }

    /// <summary>Um dos três dispositivos do motor.</summary>
    private sealed class Slot
    {
        public string? OpenId;
        public IAudioStream? Stream;
        public string? Error;
        public void Close() { Stream?.Dispose(); Stream = null; OpenId = null; }
    }

    private readonly IAudioBackend _backend;
    private readonly object _setup = new();       // abrir e fechar dispositivos
    private readonly List<Voice> _voices = new(); // também é a trava dos sons
    private readonly MicBuffer _micBuf = new();
    private readonly Slot _mic = new(), _cable = new(), _monitor = new();
    private bool _cableReady, _disposed;
    private volatile float _micGain = 1, _soundGain = 1, _monitorGain = 1, _micPeak;

    public SoundpadEngine(IAudioBackend backend) => _backend = backend;

    public static IAudioBackend? CreateBackend() =>
        OperatingSystem.IsWindows() ? new WindowsAudio() : OperatingSystem.IsLinux() ? new LinuxAudio() : null;

    /// <summary>Um som começou ou terminou (fora da thread da interface).</summary>
    public event Action? PlayingChanged;

    public string? MicError => _mic.Error;
    public string? CableError => _cable.Error;
    public string? MonitorError => _monitor.Error;
    public bool HasErrors => MicError != null || CableError != null || MonitorError != null;
    public bool CableOpen => _cable.Stream is { Error: null };

    /// <summary>Pico do microfone desde a última leitura (0 a 1).</summary>
    public float TakeMicPeak() { float p = _micPeak; _micPeak = 0; return p; }

    public void SetVolumes(double mic, double sounds, double monitor)
    {
        _micGain = (float)(mic / 100);
        _soundGain = (float)(sounds / 100);
        _monitorGain = (float)(monitor / 100);
    }

    // ---------------- Dispositivos ----------------

    /// <summary>
    /// Abre o que falta, troca o que mudou e tenta de novo o que falhou; o que já está certo continua tocando. Pode ser
    /// chamado de tempos em tempos. Demora: chamar fora da thread da interface.
    /// </summary>
    public void Apply(EngineConfig c)
    {
        lock (_setup)
        {
            if (_disposed) return;
            // Mesmo desligado: o cabo precisa ser conhecido para não tocar nele quando for a saída padrão.
            AudioDevice? cable = null;
            try
            {
                var all = _backend.Cables();
                cable = (all.FirstOrDefault(x => x.Output.Id == c.Cable) ?? all.FirstOrDefault())?.Output;
            }
            catch { }
            if (c.ToCable)
            {
                try
                {
                    if (!_cableReady) { _backend.PrepareCable(); _cableReady = true; }
                    if (cable == null) throw new InvalidOperationException(L.T("Nenhum cabo de áudio virtual encontrado."));
                    Ensure(_cable, cable.Id, () => _backend.OpenOutput(cable.Id, (b, n) => Render(CableBus, b, n)), CableBus);
                }
                catch (Exception ex) { Fail(_cable, ex, CableBus); }
            }
            else
            {
                Drop(_cable, CableBus);
                if (_cableReady) { _backend.ReleaseCable(); _cableReady = false; }
            }

            try
            {
                bool want = _cable.Stream != null && c.Mic != ""; // sem o cabo aberto, o microfone nem é aberto
                string? id = want ? Resolve(c.Mic, _backend.Inputs(), _backend.DefaultInput(), cable) : null;
                if (id == null && want) throw new InvalidOperationException(L.T("Nenhum microfone encontrado."));
                if (id == null) { _mic.Close(); _mic.Error = null; _micBuf.Clear(); }
                else Ensure(_mic, id, () => _backend.OpenInput(id, OnMic), -1);
            }
            catch (Exception ex) { Fail(_mic, ex, -1); }

            try
            {
                string? id = c.Monitor != "" ? Resolve(c.Monitor, _backend.Outputs(), _backend.DefaultOutput(), cable) : null;
                if (id == null && c.Monitor != "") throw new InvalidOperationException(L.T("Nenhuma saída de áudio encontrada."));
                if (id == null) Drop(_monitor, MonitorBus);
                else Ensure(_monitor, id, () => _backend.OpenOutput(id, (b, n) => Render(MonitorBus, b, n)), MonitorBus);
            }
            catch (Exception ex) { Fail(_monitor, ex, MonitorBus); }
        }
    }

    /// <summary>
    /// Id a abrir: o escolhido, se estiver conectado; senão o padrão. Nunca o próprio cabo (instalar um cabo costuma
    /// torná-lo o padrão do Windows, e ouvir a si mesmo daria eco sem fim).
    /// </summary>
    internal static string? Resolve(string? wanted, IReadOnlyList<AudioDevice> all, string? def, AudioDevice? cable)
    {
        var ok = all.Where(d => cable == null || d.Group != cable.Group).ToList();
        return (ok.FirstOrDefault(d => d.Id == wanted) ?? ok.FirstOrDefault(d => d.Id == def) ?? ok.FirstOrDefault())?.Id;
    }

    private void Ensure(Slot s, string id, Func<IAudioStream> open, int bus)
    {
        if (s.OpenId == id && s.Stream is { Error: null }) { s.Error = null; return; }
        Drop(s, bus);
        s.Stream = open();
        s.OpenId = id;
    }

    private void Drop(Slot s, int bus)
    {
        s.Close();
        s.Error = null;
        if (bus >= 0) DetachBus(bus);
    }

    private void Fail(Slot s, Exception ex, int bus)
    {
        Drop(s, bus);
        s.Error = ex is UnauthorizedAccessException
            ? L.T("O sistema bloqueou o acesso. No Windows: Configurações > Privacidade e segurança > Microfone.")
            : ex.Message;
    }

    /// <summary>A saída fechou: os sons não esperam mais por ela para terminar.</summary>
    private void DetachBus(int bus)
    {
        bool ended;
        lock (_voices)
        {
            foreach (var v in _voices) v.Active[bus] = false;
            ended = _voices.RemoveAll(v => !v.Active[0] && !v.Active[1]) > 0;
        }
        if (ended) PlayingChanged?.Invoke();
    }

    // ---------------- Sons ----------------

    public bool IsPlaying(string id) { lock (_voices) return _voices.Any(v => v.Id == id && !v.Stopping); }
    public bool AnyPlaying { get { lock (_voices) return _voices.Count > 0; } }

    /// <summary>onlyMe: toca só no fone. Devolve false se não há saída aberta para tocar.</summary>
    public bool Play(string id, SoundClip clip, double volume, bool onlyMe, bool stopOthers)
    {
        var v = new Voice { Id = id, Clip = clip, Gain = (float)(volume / 100) };
        v.Active[CableBus] = !onlyMe && CableOpen;
        v.Active[MonitorBus] = _monitor.Stream is { Error: null };
        if (!v.Active[CableBus] && !v.Active[MonitorBus]) return false;
        lock (_voices)
        {
            foreach (var o in _voices) if (stopOthers || o.Id == id) o.Stopping = true;
            _voices.Add(v);
        }
        PlayingChanged?.Invoke();
        return true;
    }

    /// <summary>Para um som, ou todos (null).</summary>
    public void Stop(string? id = null)
    {
        lock (_voices) foreach (var v in _voices) if (id == null || v.Id == id) v.Stopping = true;
        PlayingChanged?.Invoke();
    }

    // ---------------- Mistura (threads de áudio) ----------------

    private void OnMic(float[] buf, int frames)
    {
        float peak = _micPeak;
        for (int i = 0; i < frames * 2; i++) peak = Math.Max(peak, Math.Abs(buf[i]));
        _micPeak = peak;
        _micBuf.Write(buf, frames);
    }

    private void Render(int bus, float[] buf, int frames)
    {
        Array.Clear(buf, 0, frames * 2);
        if (bus == CableBus)
        {
            _micBuf.Read(buf, frames);
            float g = _micGain;
            if (g != 1) for (int i = 0; i < frames * 2; i++) buf[i] *= g;
        }

        bool ended = false;
        float busGain = bus == CableBus ? _soundGain : _monitorGain;
        lock (_voices)
        {
            for (int k = _voices.Count - 1; k >= 0; k--)
            {
                var v = _voices[k];
                if (!v.Active[bus]) continue;
                if (v.Stopping)
                {
                    FadeOut(v, bus, buf, frames, v.Gain * busGain);
                    v.Active[bus] = false;
                }
                else
                {
                    bool done = v.Clip.Done; // antes de misturar: o que chegar depois fica para a próxima vez
                    v.Pos[bus] += v.Clip.MixInto(buf, 0, v.Pos[bus], frames, v.Gain * busGain);
                    if (done && v.Pos[bus] >= v.Clip.Frames) v.Active[bus] = false;
                }
                if (!v.Active[0] && !v.Active[1]) { _voices.RemoveAt(k); ended = true; }
            }
        }
        for (int i = 0; i < frames * 2; i++) buf[i] = SoftClip(buf[i]);
        if (ended && PlayingChanged is { } h) ThreadPool.QueueUserWorkItem(_ => h());
    }

    /// <summary>Últimos ~5 ms do som descendo até zero, para parar sem estalo.</summary>
    private static void FadeOut(Voice v, int bus, float[] buf, int frames, float gain)
    {
        int n = Math.Min(frames, SoundClip.Rate / 200);
        for (int i = 0; i < n; i++) v.Clip.MixInto(buf, i, v.Pos[bus] + i, 1, gain * (1 - (float)i / n));
    }

    /// <summary>Até 0,8 passa igual; acima disso, comprime em vez de estourar (voz e som juntos podem passar de 1).</summary>
    internal static float SoftClip(float x)
    {
        float a = Math.Abs(x);
        return a <= 0.8f ? x : MathF.CopySign(0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f), x);
    }

    public void Dispose()
    {
        lock (_setup)
        {
            _disposed = true;
            _mic.Close(); _cable.Close(); _monitor.Close();
            if (_cableReady) _backend.ReleaseCable();
            _cableReady = false;
        }
    }
}

/// <summary>
/// Fila entre o relógio do microfone e o do cabo. Espera juntar um pouco antes de começar e, quando os relógios se
/// afastam e ela cresce, corta o excesso com uma emenda suave, para o atraso da voz não aumentar com o tempo.
/// </summary>
internal sealed class MicBuffer
{
    private const int Size = SoundClip.Rate / 2, Start = SoundClip.Rate / 50, Max = SoundClip.Rate * 8 / 100, Fade = 240;
    private readonly float[] _ring = new float[Size * 2];
    private long _w, _r;
    private bool _running;

    public void Clear() { lock (_ring) { _w = _r = 0; _running = false; } }

    public void Write(float[] src, int frames)
    {
        lock (_ring)
        {
            for (int i = Math.Max(0, frames - Size); i < frames; i++, _w++)
            {
                int at = (int)(_w % Size) * 2;
                _ring[at] = src[i * 2];
                _ring[at + 1] = src[i * 2 + 1];
            }
            if (_w - _r > Size) _r = _w - Size;
        }
    }

    public void Read(float[] dst, int frames)
    {
        lock (_ring)
        {
            bool fadeIn = !_running;
            if (!_running)
            {
                if (_w - _r < Math.Max(Start, frames)) return;
                _running = true;
            }
            long old = -1;
            int keep = Math.Max(Start, frames) + Fade;
            if (_w - _r > Math.Max(Max, frames * 3)) { old = _r; _r = _w - keep; }
            int n = (int)Math.Min(frames, _w - _r);
            for (int i = 0; i < n; i++, _r++)
            {
                int at = (int)(_r % Size) * 2;
                float l = _ring[at], r = _ring[at + 1];
                if (old >= 0 && i < Fade)
                {
                    int o = (int)((old + i) % Size) * 2;
                    float t = (float)i / Fade;
                    l = l * t + _ring[o] * (1 - t);
                    r = r * t + _ring[o + 1] * (1 - t);
                }
                dst[i * 2] = l;
                dst[i * 2 + 1] = r;
            }
            if (n < frames)
            {
                // Secou: junta de novo antes de voltar, descendo até zero no fim do que havia.
                _running = false;
                int f = Math.Min(n, Fade);
                for (int i = 0; i < f; i++)
                {
                    float g = 1 - (i + 1f) / f;
                    dst[(n - f + i) * 2] *= g;
                    dst[(n - f + i) * 2 + 1] *= g;
                }
            }
            if (fadeIn)
                for (int i = 0; i < Math.Min(n, Fade); i++)
                {
                    float g = (float)i / Fade;
                    dst[i * 2] *= g;
                    dst[i * 2 + 1] *= g;
                }
        }
    }
}
