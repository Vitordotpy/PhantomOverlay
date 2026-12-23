using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhantomOverlay.Soundpad;

/// <summary>WASAPI em modo compartilhado, por eventos; o Windows converte de/para o formato do dispositivo.</summary>
public sealed class WindowsAudio : IAudioBackend
{
    private static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(SoundClip.Rate, 2);

    // Nomes de cabos virtuais conhecidos, na ordem de preferência.
    private static readonly string[] CableNames = { "CABLE Input", "VB-Audio Virtual Cable", "VB-Audio", "Virtual Audio Cable", "Virtual Cable", "Voicemeeter" };

    public bool CheapQueries => true;
    public void PrepareCable() { }
    public void ReleaseCable() { }

    public IReadOnlyList<AudioDevice> Outputs() => List(DataFlow.Render);
    public IReadOnlyList<AudioDevice> Inputs() => List(DataFlow.Capture);
    public string? DefaultOutput() => Default(DataFlow.Render);
    public string? DefaultInput() => Default(DataFlow.Capture);

    private static List<AudioDevice> List(DataFlow flow)
    {
        var list = new List<AudioDevice>();
        using var e = new MMDeviceEnumerator();
        foreach (var d in e.EnumerateAudioEndPoints(flow, DeviceState.Active))
            using (d)
                try { list.Add(new AudioDevice(d.ID, d.FriendlyName, d.DeviceFriendlyName)); } catch { }
        return list;
    }

    private static string? Default(DataFlow flow)
    {
        try
        {
            using var e = new MMDeviceEnumerator();
            if (!e.HasDefaultAudioEndpoint(flow, Role.Console)) return null;
            using var d = e.GetDefaultAudioEndpoint(flow, Role.Console);
            return d.ID;
        }
        catch { return null; }
    }

    /// <summary>Saídas com nome de cabo virtual que têm um microfone do mesmo driver do outro lado.</summary>
    public IReadOnlyList<VirtualCable> Cables()
    {
        var mics = Inputs();
        return Outputs()
            .Select(o => (Out: o, Rank: Array.FindIndex(CableNames, n => o.Name.Contains(n, StringComparison.OrdinalIgnoreCase)),
                          Mic: mics.FirstOrDefault(m => m.Group == o.Group)))
            .Where(x => x.Rank >= 0 && x.Mic != null)
            .OrderBy(x => x.Rank)
            .Select(x => new VirtualCable(x.Out, x.Mic!.Name))
            .ToList();
    }

    public IAudioStream OpenOutput(string id, AudioCallback fill)
    {
        using var e = new MMDeviceEnumerator();
        return new OutStream(e.GetDevice(id), fill);
    }

    public IAudioStream OpenInput(string id, AudioCallback data)
    {
        using var e = new MMDeviceEnumerator();
        var d = e.GetDevice(id);
        // Uma saída no lugar do microfone é escutada por loopback (usado no teste do motor).
        return new InStream(d, d.DataFlow == DataFlow.Render ? new WasapiLoopbackCapture(d) : new WasapiCapture(d, true, 20), data);
    }

    private sealed class OutStream : IAudioStream, IWaveProvider
    {
        private readonly MMDevice _device;
        private readonly WasapiOut _out;
        private readonly AudioCallback _fill;
        private float[] _buf = Array.Empty<float>();
        private volatile bool _closing;
        public Exception? Error { get; private set; }
        public WaveFormat WaveFormat => Format;

        public OutStream(MMDevice d, AudioCallback fill)
        {
            _device = d;
            _fill = fill;
            _out = new WasapiOut(d, AudioClientShareMode.Shared, true, 30);
            try
            {
                _out.PlaybackStopped += (_, a) => { if (!_closing) Error = a.Exception ?? new IOException(L.T("O dispositivo parou.")); };
                _out.Init(this);
                _out.Play();
            }
            catch { _closing = true; _out.Dispose(); d.Dispose(); throw; }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int frames = count / 8;
            if (_buf.Length < frames * 2) _buf = new float[frames * 2];
            _fill(_buf, frames);
            Buffer.BlockCopy(_buf, 0, buffer, offset, frames * 8);
            return frames * 8;
        }

        public void Dispose()
        {
            _closing = true;
            try { _out.Dispose(); } catch { }
            _device.Dispose();
        }
    }

    private sealed class InStream : IAudioStream
    {
        private readonly MMDevice _device;
        private readonly WasapiCapture _in;
        private float[] _buf = Array.Empty<float>();
        private volatile bool _closing;
        public Exception? Error { get; private set; }

        public InStream(MMDevice d, WasapiCapture capture, AudioCallback data)
        {
            _device = d;
            _in = capture;
            try
            {
                _in.WaveFormat = Format;
                _in.DataAvailable += (_, a) =>
                {
                    int frames = a.BytesRecorded / 8;
                    if (frames == 0) return;
                    if (_buf.Length < frames * 2) _buf = new float[frames * 2];
                    Buffer.BlockCopy(a.Buffer, 0, _buf, 0, frames * 8);
                    data(_buf, frames);
                };
                _in.RecordingStopped += (_, a) => { if (!_closing) Error = a.Exception ?? new IOException(L.T("O dispositivo parou.")); };
                _in.StartRecording();
            }
            catch { _closing = true; _in.Dispose(); d.Dispose(); throw; }
        }

        public void Dispose()
        {
            _closing = true;
            try { _in.Dispose(); } catch { }
            _device.Dispose();
        }
    }
}
