using System.Diagnostics;
using Concentus;
using Concentus.Enums;
using PhantomOverlay.Share.Capture;

namespace PhantomOverlay.Share.Audio;

// Som do sistema no Compartilhar tela (#31): captura do que toca no PC de quem hospeda, Opus a 48 kHz estéreo em quadros
// de 20 ms (Concentus, C# puro), RTP com o carimbo de tempo do mesmo relógio do vídeo (microssegundos de parede × 48/1000),
// e saída no PC de quem assiste com volume e mudo. O carimbo comum deixa quem assiste medir o desvio de sincronia.

public static class ShareAudioFormat
{
    public const int Rate = 48000, Channels = 2, FrameSamples = 960; // 20 ms
    public const int PayloadType = 111;
    public static uint RtpTs(long unixUs) => (uint)(unixUs * 48 / 1000);
}

/// <summary>Fonte de áudio: entrega quadros de 20 ms (960 amostras × 2 canais, 16 bits) com a hora da captura.</summary>
internal interface IShareAudioSource : IDisposable
{
    string Describe();
    /// <summary>Quadro de 20 ms pronto (thread da captura).</summary>
    event Action<short[], long>? Frame;
    void Start();
}

internal static class ShareAudioSources
{
    /// <summary>
    /// Som do sistema: no Linux, o monitor da saída padrão pelo PipeWire/PulseAudio (parec); no Windows, o loopback do
    /// WASAPI. PHANTOM_SHARE_TONE=1 troca pelo tom de teste (bip de 1 kHz de 100 ms a cada segundo cheio do relógio).
    /// </summary>
    public static IShareAudioSource Open()
    {
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_TONE") == "1") return new ToneSource();
        if (OperatingSystem.IsWindows()) return new WasapiLoopbackSource();
        return new ParecSource();
    }
}

/// <summary>Junta amostras soltas em quadros de 20 ms, com a hora de captura da primeira amostra de cada quadro.</summary>
internal sealed class FrameAssembler(Action<short[], long> emit)
{
    private short[] _buf = new short[ShareAudioFormat.FrameSamples * ShareAudioFormat.Channels];
    private int _fill;
    private long _startUs;

    /// <summary><paramref name="endUs"/> = hora da última amostra do bloco.</summary>
    public void Push(ReadOnlySpan<short> interleaved, long endUs)
    {
        int frames = interleaved.Length / ShareAudioFormat.Channels;
        long firstUs = endUs - frames * 1_000_000L / ShareAudioFormat.Rate;
        int i = 0;
        while (i < interleaved.Length)
        {
            if (_fill == 0) _startUs = firstUs + (i / ShareAudioFormat.Channels) * 1_000_000L / ShareAudioFormat.Rate;
            int n = Math.Min(_buf.Length - _fill, interleaved.Length - i);
            interleaved.Slice(i, n).CopyTo(_buf.AsSpan(_fill));
            _fill += n; i += n;
            if (_fill == _buf.Length)
            {
                emit(_buf, _startUs);
                _buf = new short[_buf.Length];
                _fill = 0;
            }
        }
    }
}

/// <summary>Linux: parec no monitor da saída padrão (funciona no PulseAudio e no PipeWire com pipewire-pulse).</summary>
internal sealed class ParecSource : IShareAudioSource
{
    private Process? _p;
    private Thread? _t;
    private volatile bool _stop;
    public event Action<short[], long>? Frame;
    public string Describe() => L.T("monitor da saída padrão (parec)");

    public void Start()
    {
        var psi = new ProcessStartInfo("parec")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in new[] { "--device=@DEFAULT_MONITOR@", "--format=s16le", "--rate=48000", "--channels=2", "--latency-msec=20", "--raw",
                                  "--client-name=PhantomOverlay", "--stream-name=Compartilhar tela" })
            psi.ArgumentList.Add(a);
        _p = Process.Start(psi) ?? throw new InvalidOperationException("parec não abriu");
        var asm = new FrameAssembler((f, us) => Frame?.Invoke(f, us));
        _t = new Thread(() =>
        {
            var s = _p.StandardOutput.BaseStream;
            var bytes = new byte[3840];
            try
            {
                while (!_stop)
                {
                    int n = s.Read(bytes, 0, bytes.Length);
                    if (n <= 0) break;
                    n &= ~3;
                    asm.Push(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(bytes.AsSpan(0, n)), ShareCaptures.NowUs());
                }
            }
            catch { }
            if (!_stop) AppLog.Warn("Share", "Som: o parec parou: " + _p.StandardError.ReadToEnd().Trim());
        }) { IsBackground = true, Name = "Compartilhar tela (som)" };
        _t.Start();
    }

    public void Dispose()
    {
        _stop = true;
        try { _p?.Kill(); } catch { }
        _p?.Dispose();
    }
}

/// <summary>Windows: loopback do WASAPI (o que toca na saída padrão), convertido para 48 kHz estéreo 16 bits.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WasapiLoopbackSource : IShareAudioSource
{
    private NAudio.Wave.WasapiLoopbackCapture? _cap;
    public event Action<short[], long>? Frame;
    public string Describe() => L.T("loopback do WASAPI") + (_cap != null ? $" ({_cap.WaveFormat.SampleRate} Hz, {_cap.WaveFormat.Channels} ch)" : "");

    public void Start()
    {
        _cap = new NAudio.Wave.WasapiLoopbackCapture();
        var fmt = _cap.WaveFormat;
        var asm = new FrameAssembler((f, us) => Frame?.Invoke(f, us));
        double pos = 0; // posição fracionária na reamostragem (quando a saída não é 48 kHz)
        float lastL = 0, lastR = 0;
        _cap.DataAvailable += (_, e) =>
        {
            long now = ShareCaptures.NowUs();
            int ch = fmt.Channels, inFrames;
            float[] l, r;
            if (fmt.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat || fmt.BitsPerSample == 32)
            {
                var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
                inFrames = f.Length / ch; l = new float[inFrames]; r = new float[inFrames];
                for (int i = 0; i < inFrames; i++) { l[i] = f[i * ch]; r[i] = f[i * ch + (ch > 1 ? 1 : 0)]; }
            }
            else
            {
                var s = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded));
                inFrames = s.Length / ch; l = new float[inFrames]; r = new float[inFrames];
                for (int i = 0; i < inFrames; i++) { l[i] = s[i * ch] / 32768f; r[i] = s[i * ch + (ch > 1 ? 1 : 0)] / 32768f; }
            }
            double step = fmt.SampleRate / (double)ShareAudioFormat.Rate;
            var outS = new List<short>(inFrames * 2 * ShareAudioFormat.Rate / Math.Max(1, fmt.SampleRate) + 4);
            while (pos < inFrames)
            {
                int i0 = (int)pos; double fr = pos - i0;
                float a0 = i0 == 0 ? lastL : l[i0 - 1], b0 = i0 == 0 ? lastR : r[i0 - 1];
                float a = (float)(a0 + (l[i0] - a0) * fr), b = (float)(b0 + (r[i0] - b0) * fr);
                outS.Add((short)Math.Clamp(a * 32767, -32768, 32767));
                outS.Add((short)Math.Clamp(b * 32767, -32768, 32767));
                pos += step;
            }
            pos -= inFrames;
            if (inFrames > 0) { lastL = l[^1]; lastR = r[^1]; }
            asm.Push(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(outS), now);
        };
        _cap.StartRecording();
    }

    public void Dispose()
    {
        try { _cap?.StopRecording(); } catch { }
        _cap?.Dispose();
    }
}

/// <summary>Teste: bip de 1 kHz por 100 ms começando em cada segundo cheio do relógio de parede (o do carimbo do vídeo).</summary>
internal sealed class ToneSource : IShareAudioSource
{
    private Thread? _t;
    private volatile bool _stop;
    public event Action<short[], long>? Frame;
    public string Describe() => L.T("tom de teste (1 kHz, 100 ms a cada segundo)");

    public void Start()
    {
        _t = new Thread(() =>
        {
            // Quadros alinhados a 20 ms do relógio de parede, gerados no tempo deles.
            long frameUs = 20_000, t = (ShareCaptures.NowUs() / frameUs + 1) * frameUs;
            while (!_stop)
            {
                long wait = t - ShareCaptures.NowUs();
                if (wait > 1000) Thread.Sleep((int)(wait / 1000));
                var buf = new short[ShareAudioFormat.FrameSamples * 2];
                for (int i = 0; i < ShareAudioFormat.FrameSamples; i++)
                {
                    long us = t + i * 1_000_000L / ShareAudioFormat.Rate;
                    long inSec = us % 1_000_000;
                    short v = inSec < 100_000 ? (short)(Math.Sin(2 * Math.PI * 1000 * inSec / 1e6) * 12000) : (short)0;
                    buf[2 * i] = v; buf[2 * i + 1] = v;
                }
                Frame?.Invoke(buf, t);
                t += frameUs;
            }
        }) { IsBackground = true, Name = "Compartilhar tela (tom de teste)" };
        _t.Start();
    }

    public void Dispose() => _stop = true;
}

/// <summary>Codificador Opus (um por sala; o mesmo pacote vai para todos).</summary>
internal sealed class ShareOpusEncoder
{
    private readonly IOpusEncoder _enc = OpusCodecFactory.CreateEncoder(ShareAudioFormat.Rate, ShareAudioFormat.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
    private readonly byte[] _out = new byte[1500];

    public ShareOpusEncoder(int kbps = 128)
    {
        _enc.Bitrate = kbps * 1000;
        _enc.UseInbandFEC = true;
        _enc.PacketLossPercent = 5;
    }

    public byte[] Encode(short[] pcm)
    {
        int n = _enc.Encode(pcm, ShareAudioFormat.FrameSamples, _out, _out.Length);
        return _out.AsSpan(0, n).ToArray();
    }
}

/// <summary>
/// Saída do som em quem assiste: decodifica o Opus e toca com volume e mudo. Tudo numa thread própria: a thread que recebe
/// os pacotes (a mesma do vídeo e do canal de dados) nunca espera a placa de som. Fila de até 200 ms; passou disso (rajada
/// depois de um engasgo da rede), joga fora o excesso para o som não ficar atrasado para sempre.
/// </summary>
public sealed class ShareAudioPlayer : IDisposable
{
    private readonly IOpusDecoder _dec = OpusCodecFactory.CreateDecoder(ShareAudioFormat.Rate, ShareAudioFormat.Channels);
    private readonly short[] _pcm = new short[ShareAudioFormat.FrameSamples * ShareAudioFormat.Channels * 6];
    private readonly IShareAudioSink _sink;
    private readonly System.Threading.Channels.Channel<(ushort Seq, uint Ts, byte[] Payload)> _queue =
        System.Threading.Channels.Channel.CreateUnbounded<(ushort, uint, byte[])>(); // SingleReader = true não sabe contar (Count)
    private readonly Thread _thread;
    private ushort _lastSeq;
    private bool _haveSeq;
    private volatile bool _stop;
    private const int MaxQueued = 10, KeepAfterDrop = 2; // 200 ms; depois de jogar fora, fica com 40 ms

    /// <summary>0 a 1.</summary>
    public double Volume { get; set; } = 1;
    public bool Muted { get; set; }
    /// <summary>Quadros de 20 ms jogados fora porque a fila passou de 200 ms.</summary>
    public long Dropped { get; private set; }
    public string Describe() => _sink.Describe();

    /// <summary>Quadro tocado: hora estimada em que sai na caixa (relógio local, µs), carimbo RTP e o PCM (para medições).</summary>
    public event Action<long, uint, short[], int>? Played;

    public ShareAudioPlayer()
    {
        _sink = OperatingSystem.IsWindows() ? new WasapiSink() : new PacatSink();
        _thread = new Thread(Run) { IsBackground = true, Name = "Compartilhar tela (saída do som)" };
        _thread.Start();
    }

    public void Push(ushort seq, uint ts, byte[] payload) => _queue.Writer.TryWrite((seq, ts, payload));

    private void Run()
    {
        var r = _queue.Reader;
        try
        {
            while (!_stop)
            {
                if (!r.WaitToReadAsync().AsTask().GetAwaiter().GetResult()) break;
                if (r.Count > MaxQueued)
                {
                    int drop = r.Count - KeepAfterDrop;
                    for (int i = 0; i < drop && r.TryRead(out _); i++) Dropped++;
                    _haveSeq = false;
                    if (Dropped <= 50 || Dropped % 500 < drop) AppLog.Info("Share", $"Som: a fila passou de 200 ms, {drop} quadros jogados fora (total {Dropped})");
                }
                if (!r.TryRead(out var p)) continue;
                Play(p.Seq, p.Ts, p.Payload);
            }
        }
        catch (Exception ex) { if (!_stop) AppLog.Warn("Share", "Som: a saída parou: " + ex.Message); }
    }

    private void Play(ushort seq, uint ts, byte[] payload)
    {
        try
        {
            // Pacote perdido: o Opus esconde a falha (PLC) em vez de pular.
            if (_haveSeq && (ushort)(seq - _lastSeq) is > 1 and < 6)
                for (int k = 1; k < (ushort)(seq - _lastSeq); k++)
                {
                    int lost = _dec.Decode(ReadOnlySpan<byte>.Empty, _pcm, ShareAudioFormat.FrameSamples, false);
                    Write(_pcm, lost, ts - (uint)((ushort)(seq - _lastSeq) - k) * ShareAudioFormat.FrameSamples);
                }
            _lastSeq = seq; _haveSeq = true;
            int n = _dec.Decode(payload, _pcm, _pcm.Length / ShareAudioFormat.Channels, false);
            Write(_pcm, n, ts);
        }
        catch (Exception ex) { AppLog.Warn("Share", "Som: pacote Opus recusado: " + ex.Message); }
    }

    private void Write(short[] pcm, int frames, uint ts)
    {
        int count = frames * ShareAudioFormat.Channels;
        double g = Muted ? 0 : Math.Clamp(Volume, 0, 1);
        var outBuf = new short[count];
        if (g >= 0.999) Array.Copy(pcm, outBuf, count);
        else for (int i = 0; i < count; i++) outBuf[i] = (short)(pcm[i] * g);
        _sink.Write(outBuf);
        // A escrita volta quando o buffer da saída tem lugar: o quadro sai na caixa depois do que já está no buffer.
        long playAt = ShareCaptures.NowUs() + (long)(_sink.LatencyMs * 1000);
        Played?.Invoke(playAt, ts, pcm, count);
    }

    public void Dispose()
    {
        _stop = true;
        _queue.Writer.TryComplete();
        _thread.Join(500);
        _sink.Dispose();
    }
}

internal interface IShareAudioSink : IDisposable
{
    void Write(short[] interleaved);
    double LatencyMs { get; }
    string Describe();
}

/// <summary>Linux: pacat (PulseAudio/PipeWire) com buffer de 40 ms. A escrita espera quando o buffer está cheio.</summary>
internal sealed class PacatSink : IShareAudioSink
{
    private Process? _p;
    private Stream? _in;
    private bool _failed;
    // O cano até o pacat guarda 64 KB por padrão (340 ms de som): cheio numa rajada (ex.: enquanto o pacat abre), viraria
    // atraso para sempre. Ele fica com 4 KB (21 ms): a escrita espera o pacat, e a fila do ShareAudioPlayer joga fora o
    // excesso. Atraso da saída = 40 ms do pacat + até 21 ms do cano.
    public double LatencyMs => 40 + 10;
    public string Describe() => "pacat (40 ms de buffer)";
    /// <summary>Nome do fluxo no mixer do sistema (PulseAudio/PipeWire).</summary>
    public string StreamName { get; init; } = "Compartilhar tela";
    /// <summary>Área dos avisos no log.</summary>
    public string LogArea { get; init; } = "Share";

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);
    private const int F_SETPIPE_SZ = 1031;

    private Stream? Open()
    {
        if (_in != null || _failed) return _in;
        try
        {
            var psi = new ProcessStartInfo("pacat") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "--playback", "--format=s16le", "--rate=48000", "--channels=2", "--latency-msec=40", "--raw",
                                      "--client-name=PhantomOverlay", "--stream-name=" + StreamName })
                psi.ArgumentList.Add(a);
            _p = Process.Start(psi);
            _in = _p?.StandardInput.BaseStream;
            if (_in is System.IO.Pipes.PipeStream ps)
                try { fcntl((int)ps.SafePipeHandle.DangerousGetHandle(), F_SETPIPE_SZ, 4096); } catch { }
        }
        catch (Exception ex)
        {
            _failed = true;
            AppLog.Warn(LogArea, "Som: o pacat não abriu (sem PulseAudio/PipeWire?): " + ex.Message);
        }
        return _in;
    }

    public void Write(short[] interleaved)
    {
        try
        {
            var s = Open();
            if (s == null) return;
            s.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(interleaved.AsSpan()));
            s.Flush();
        }
        catch (Exception ex) when (!_failed)
        {
            _failed = true;
            AppLog.Warn(LogArea, "Som: a saída parou: " + ex.Message);
        }
    }

    public void Dispose()
    {
        try { _in?.Dispose(); } catch { }
        try { if (_p is { HasExited: false }) _p.Kill(); } catch { }
        _p?.Dispose();
    }
}

/// <summary>Windows: WASAPI compartilhado na saída padrão, com 40 ms de buffer; a escrita não espera, então o excesso acima de 150 ms é jogado fora.</summary>
internal sealed class WasapiSink : IShareAudioSink
{
    private NAudio.Wave.BufferedWaveProvider? _buf;
    private NAudio.Wave.WasapiOut? _out;
    public double LatencyMs => 40 + (_buf?.BufferedDuration.TotalMilliseconds ?? 0);
    public string Describe() => "WASAPI (40 ms de buffer)";

    public void Write(short[] interleaved)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (_out == null)
        {
            _buf = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(ShareAudioFormat.Rate, 16, ShareAudioFormat.Channels))
            {
                BufferDuration = TimeSpan.FromMilliseconds(500), DiscardOnBufferOverflow = true,
            };
            _out = new NAudio.Wave.WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 40);
            _out.Init(_buf);
            _out.Play();
        }
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(interleaved.AsSpan()).ToArray();
        if (_buf!.BufferedDuration.TotalMilliseconds > 150) _buf.ClearBuffer();
        _buf.AddSamples(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        try { _out?.Stop(); } catch { }
        _out?.Dispose();
    }
}
