using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NLayer;
using NVorbis;

namespace PhantomOverlay.Soundpad;

/// <summary>
/// Som decodificado na memória (48 kHz, estéreo, 16 bits), em blocos de 1 s. A decodificação roda em segundo plano e o
/// som já pode tocar enquanto ela continua, então arquivos longos começam na hora.
/// </summary>
public sealed class SoundClip
{
    public const int Rate = 48000;
    public const int MaxSeconds = 600;
    public static readonly string[] Extensions = { "mp3", "wav", "ogg", "m4a", "aac", "flac", "wma", "opus" };

    private readonly short[]?[] _blocks = new short[MaxSeconds][];
    private int _frames;          // quadros prontos (publicado com Volatile)
    private volatile bool _done;
    private volatile bool _cancel;

    public Task Loading { get; private set; } = Task.CompletedTask;
    public string? Error { get; private set; }
    /// <summary>O arquivo passa do limite de duração e foi cortado.</summary>
    public bool TooLong { get; private set; }
    public bool Done => _done;
    public int Frames => Volatile.Read(ref _frames);
    public double Seconds => (double)Frames / Rate;

    private SoundClip() { }

    /// <summary>Começa a carregar em segundo plano. Loading nunca falha: o motivo fica em Error.</summary>
    public static SoundClip Open(string path)
    {
        var c = new SoundClip();
        c.Loading = Task.Run(() =>
        {
            try { c.Decode(path); }
            catch (Exception ex) { c.Error = ex.Message; }
            finally { c._done = true; }
        });
        return c;
    }

    /// <summary>Interrompe a decodificação (som removido).</summary>
    public void Cancel() => _cancel = true;

    /// <summary>Soma ao destino (estéreo intercalado) a partir de um quadro. Devolve quantos quadros estavam prontos.</summary>
    public int MixInto(float[] dst, int offsetFrames, int from, int count, float gain)
    {
        int n = Math.Min(count, Frames - from);
        for (int i = 0; i < n;)
        {
            int pos = from + i, at = pos % Rate, run = Math.Min(n - i, Rate - at);
            var b = _blocks[pos / Rate]!;
            float g = gain / 32768f;
            int d = (offsetFrames + i) * 2, s = at * 2;
            for (int k = 0; k < run * 2; k++) dst[d + k] += b[s + k] * g;
            i += run;
        }
        return Math.Max(0, n);
    }

    private void Decode(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(L.T("O arquivo do som não existe mais."));
        IDisposable? owner = null;
        try
        {
            ISampleProvider src;
            try { (src, owner) = OpenManaged(path) ?? OpenSystem(path); }
            catch when (OpenedByManaged(path)) { (src, owner) = OpenSystem(path); }
            Fill(ToStereo48k(src));
        }
        finally { owner?.Dispose(); }
        if (Frames == 0) throw new InvalidDataException(L.T("O arquivo não tem áudio."));
    }

    private void Fill(ISampleProvider src)
    {
        var buf = new float[Rate / 5 * 2];
        int frames = 0;
        while (!_cancel)
        {
            int got = src.Read(buf, 0, buf.Length) / 2;
            if (got <= 0) break;
            for (int i = 0; i < got; i++, frames++)
            {
                if (frames >= MaxSeconds * Rate) { TooLong = true; return; }
                var b = _blocks[frames / Rate] ??= new short[Rate * 2];
                int at = frames % Rate * 2;
                b[at] = ToShort(buf[i * 2]);
                b[at + 1] = ToShort(buf[i * 2 + 1]);
            }
            Volatile.Write(ref _frames, frames);
        }
    }

    private static short ToShort(float f) => (short)(Math.Clamp(f, -1f, 1f) * 32767f);

    private static ISampleProvider ToStereo48k(ISampleProvider s)
    {
        if (s.WaveFormat.Channels != 2) s = new StereoProvider(s);
        return s.WaveFormat.SampleRate == Rate ? s : new WdlResamplingSampleProvider(s, Rate);
    }

    private static string Ext(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
    private static bool OpenedByManaged(string path) => Ext(path) is "wav" or "mp3" or "ogg";

    /// <summary>WAV, MP3 e OGG Vorbis: decodificadores próprios, iguais no Windows e no Linux.</summary>
    private static (ISampleProvider, IDisposable)? OpenManaged(string path)
    {
        switch (Ext(path))
        {
            case "wav":
                var w = new WaveFileReader(path);
                try { return (WavSamples(w), w); }
                catch { w.Dispose(); throw; }
            case "mp3":
                var m = new MpegFile(path);
                if (m.SampleRate <= 0 || m.Channels <= 0) { m.Dispose(); throw new InvalidDataException(); }
                return (new FuncProvider(m.SampleRate, m.Channels, m.ReadSamples), m);
            case "ogg":
                var v = new VorbisReader(path);
                return (new FuncProvider(v.SampleRate, v.Channels, v.ReadSamples), v);
            default: return null;
        }
    }

    private static ISampleProvider WavSamples(WaveFileReader w)
    {
        var f = w.WaveFormat;
        if (f.Encoding != WaveFormatEncoding.Extensible) return w.ToSampleProvider();
        // WAVE_FORMAT_EXTENSIBLE: o formato de verdade está nos 2 primeiros bytes do GUID, depois de bits válidos e canais.
        var extra = (f as WaveFormatExtraData)?.ExtraData ?? throw new InvalidDataException();
        bool isFloat = BitConverter.ToUInt16(extra, 6) == 3;
        var real = isFloat ? WaveFormat.CreateIeeeFloatWaveFormat(f.SampleRate, f.Channels) : new WaveFormat(f.SampleRate, f.BitsPerSample, f.Channels);
        return new RawSourceWaveStream(w, real).ToSampleProvider();
    }

    /// <summary>Outros formatos (M4A, FLAC, WMA...): Media Foundation no Windows, ffmpeg no Linux.</summary>
    private static (ISampleProvider, IDisposable) OpenSystem(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var r = new MediaFoundationReader(path);
            return (r.ToSampleProvider(), r);
        }
        string ff = LinuxCmd.Which("ffmpeg") ?? throw new NotSupportedException(L.T("Instale o ffmpeg para usar este formato, ou converta para MP3, WAV ou OGG."));
        var f = new FfmpegSource(ff, path);
        return (f, f);
    }

    private sealed class FuncProvider(int rate, int channels, Func<float[], int, int, int> read) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        public int Read(float[] buffer, int offset, int count) => read(buffer, offset, count);
    }

    /// <summary>Mono vira os dois lados; com mais de 2 canais, ficam os dois da frente com o central.</summary>
    private sealed class StereoProvider(ISampleProvider src) : ISampleProvider
    {
        private readonly int _ch = src.WaveFormat.Channels;
        private float[] _tmp = Array.Empty<float>();
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(src.WaveFormat.SampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int need = count / 2 * _ch;
            if (_tmp.Length < need) _tmp = new float[need];
            int n = src.Read(_tmp, 0, need) / _ch;
            for (int i = 0; i < n; i++)
            {
                float l = _tmp[i * _ch], r = _ch > 1 ? _tmp[i * _ch + 1] : l;
                if (_ch >= 5) { float c = _tmp[i * _ch + 2] * 0.7f; l += c; r += c; }
                buffer[offset + i * 2] = l;
                buffer[offset + i * 2 + 1] = r;
            }
            return n * 2;
        }
    }

    private sealed class FfmpegSource : ISampleProvider, IDisposable
    {
        private readonly Process _p;
        private byte[] _tmp = Array.Empty<byte>();
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);

        public FfmpegSource(string exe, string path)
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
            foreach (var a in new[] { "-nostdin", "-v", "quiet", "-i", path, "-vn", "-f", "f32le", "-ac", "2", "-ar", $"{Rate}", "-" }) psi.ArgumentList.Add(a);
            _p = Process.Start(psi) ?? throw new InvalidOperationException(L.F("Não foi possível iniciar {0}.", "ffmpeg"));
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (_tmp.Length < count * 4) _tmp = new byte[count * 4];
            int got = _p.StandardOutput.BaseStream.ReadAtLeast(_tmp.AsSpan(0, count * 4), count * 4, false) / 8 * 2;
            Buffer.BlockCopy(_tmp, 0, buffer, offset * 4, got * 4);
            return got;
        }

        public void Dispose()
        {
            try { if (!_p.HasExited) _p.Kill(); } catch { }
            _p.Dispose();
        }
    }
}
