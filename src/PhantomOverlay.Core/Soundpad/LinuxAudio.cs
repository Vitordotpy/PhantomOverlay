using System.Runtime.InteropServices;

namespace PhantomOverlay.Soundpad;

/// <summary>
/// PulseAudio, ou PipeWire pela camada pipewire-pulse: áudio pela libpulse-simple e, com o pactl, um microfone virtual
/// próprio (saída nula + fonte ligada ao monitor dela), que some ao desligar o soundpad. Não precisa de driver nem de root.
/// </summary>
public sealed class LinuxAudio : IAudioBackend
{
    private const string Sink = "phantom_soundpad", Mic = "phantom_soundpad_mic", MicLabel = "PhantomOverlay-Mic";

    public bool CheapQueries => false; // cada consulta abre um processo

    private static string Pactl(params string[] args)
    {
        string exe = LinuxCmd.Which("pactl") ?? throw new NotSupportedException(L.T("Instale o pactl (pacote pulseaudio-utils ou libpulse) para usar o soundpad."));
        var (code, o, e) = LinuxCmd.Run(exe, args);
        return code == 0 ? o : throw new InvalidOperationException($"pactl {args[0]}: {LinuxCmd.LastLine(e)}");
    }

    private static List<AudioDevice> List(string kind)
    {
        var list = new List<AudioDevice>();
        string? name = null;
        foreach (var raw in Pactl("list", kind).Split('\n'))
        {
            string l = raw.Trim();
            if (l.StartsWith("Name: ")) name = l[6..];
            else if (l.StartsWith("Description: ") && name != null)
            {
                if (!name.EndsWith(".monitor") && name != Sink && name != Mic) list.Add(new AudioDevice(name, l[13..], name));
                name = null;
            }
        }
        return list;
    }

    public IReadOnlyList<AudioDevice> Outputs() => List("sinks");
    public IReadOnlyList<AudioDevice> Inputs() => List("sources");
    public string? DefaultOutput() => Default("Default Sink: ");
    public string? DefaultInput() => Default("Default Source: ");

    private static string? Default(string prefix) =>
        Pactl("info").Split('\n').FirstOrDefault(l => l.StartsWith(prefix))?[prefix.Length..].Trim();

    public IReadOnlyList<VirtualCable> Cables() => LinuxCmd.Which("pactl") == null
        ? Array.Empty<VirtualCable>()
        : new[] { new VirtualCable(new AudioDevice(Sink, MicLabel, Sink), MicLabel) };

    public void PrepareCable()
    {
        ReleaseCable(); // sobra de uma vez em que o app fechou sem desligar
        Pactl("load-module", "module-null-sink", $"sink_name={Sink}", "rate=48000", "channels=2", "sink_properties=device.description=PhantomOverlay-Soundpad");
        Pactl("load-module", "module-remap-source", $"master={Sink}.monitor", $"source_name={Mic}", $"source_properties=device.description={MicLabel}");
    }

    public void ReleaseCable()
    {
        try
        {
            // De trás para frente: a fonte depende da saída nula.
            foreach (var l in Pactl("list", "short", "modules").Split('\n').Reverse())
                if ((l.Contains($"sink_name={Sink}") || l.Contains($"source_name={Mic}")) && l.Split('\t') is [var id, ..])
                    try { Pactl("unload-module", id); } catch { }
        }
        catch { }
    }

    public IAudioStream OpenOutput(string id, AudioCallback fill) => new Stream(id, fill, true);
    public IAudioStream OpenInput(string id, AudioCallback data) => new Stream(id, data, false);

    private sealed class Stream : IAudioStream
    {
        private const int Block = 480; // 10 ms
        private readonly IntPtr _pa;
        private readonly Thread _thread;
        private volatile bool _stop;
        public Exception? Error { get; private set; }

        public Stream(string device, AudioCallback cb, bool output)
        {
            var spec = new SampleSpec { format = 5 /* FLOAT32LE */, rate = SoundClip.Rate, channels = 2 };
            var attr = new BufferAttr
            {
                maxlength = uint.MaxValue, prebuf = uint.MaxValue, minreq = uint.MaxValue,
                tlength = SoundClip.Rate * 8 / 1000 * 40, fragsize = SoundClip.Rate * 8 / 1000 * 10,
            };
            _pa = pa_simple_new(null, "PhantomOverlay", output ? 1 : 2, device, "Soundpad", ref spec, IntPtr.Zero, ref attr, out int err);
            if (_pa == IntPtr.Zero) throw new IOException(Marshal.PtrToStringUTF8(pa_strerror(err)) ?? $"PulseAudio {err}");
            _thread = new Thread(() =>
            {
                var buf = new float[Block * 2];
                try
                {
                    while (!_stop)
                    {
                        int e;
                        if (output)
                        {
                            cb(buf, Block);
                            if (pa_simple_write(_pa, buf, Block * 8, out e) < 0) { Fail(e); break; }
                        }
                        else
                        {
                            if (pa_simple_read(_pa, buf, Block * 8, out e) < 0) { Fail(e); break; }
                            cb(buf, Block);
                        }
                    }
                }
                catch (Exception ex) { Error = ex; }
                finally { pa_simple_free(_pa); }
            }) { IsBackground = true, Name = output ? "Soundpad: saída" : "Soundpad: microfone", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        private void Fail(int e) { if (!_stop) Error = new IOException(Marshal.PtrToStringUTF8(pa_strerror(e)) ?? $"PulseAudio {e}"); }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(500);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SampleSpec { public int format; public uint rate; public byte channels; }
    [StructLayout(LayoutKind.Sequential)] private struct BufferAttr { public uint maxlength, tlength, prebuf, minreq, fragsize; }

    [DllImport("libpulse-simple.so.0")]
    private static extern IntPtr pa_simple_new([MarshalAs(UnmanagedType.LPUTF8Str)] string? server, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int dir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dev, [MarshalAs(UnmanagedType.LPUTF8Str)] string stream, ref SampleSpec spec, IntPtr map, ref BufferAttr attr, out int error);
    [DllImport("libpulse-simple.so.0")] private static extern int pa_simple_write(IntPtr s, float[] data, nuint bytes, out int error);
    [DllImport("libpulse-simple.so.0")] private static extern int pa_simple_read(IntPtr s, [Out] float[] data, nuint bytes, out int error);
    [DllImport("libpulse-simple.so.0")] private static extern void pa_simple_free(IntPtr s);
    [DllImport("libpulse.so.0")] private static extern IntPtr pa_strerror(int error);
}
