using System.Collections.Concurrent;
using Avalonia.Threading;
using PhantomOverlay.Soundpad;

namespace PhantomOverlay.Services;

/// <summary>Dispositivos de áudio lidos para a tela.</summary>
public sealed record SoundpadDevices(IReadOnlyList<AudioDevice> Inputs, IReadOnlyList<AudioDevice> Outputs, IReadOnlyList<VirtualCable> Cables, string? Error);

/// <summary>
/// Liga o motor do soundpad às configurações: abre e reabre os dispositivos, registra as teclas globais e guarda os sons
/// na memória. Tudo aqui é chamado na thread da interface, menos as teclas, que tocam direto da thread delas.
/// </summary>
public static class SoundpadService
{
    /// <summary>Sons até esta duração ficam prontos na memória enquanto o soundpad está ligado.</summary>
    private const double PreloadSeconds = 60;

    private static readonly IAudioBackend? Backend = SoundpadEngine.CreateBackend();
    private static SoundpadEngine? _engine;
    private static GlobalHotkeys? _keys;
    private static readonly ConcurrentDictionary<string, SoundClip> Clips = new();
    private static readonly SemaphoreSlim Gate = new(1, 1); // dispositivos e teclas mudam um de cada vez
    private static bool _keysPaused, _preview, _busy;
    private static int _tick, _idle;

    private static SoundpadSettings S => Hub.Settings.Soundpad;

    public static bool Supported => Backend != null;
    public static bool On => S.Enabled && _engine != null;
    public static SoundpadEngine? Engine => _engine;
    /// <summary>Teclas que outro programa já usa (só enquanto ligado).</summary>
    public static IReadOnlyCollection<KeyCombo> FailedKeys { get; private set; } = Array.Empty<KeyCombo>();

    /// <summary>Ligou, desligou, mudou de dispositivo, ou um som começou/terminou (thread da interface).</summary>
    public static event Action? StateChanged;
    /// <summary>Aviso para mostrar na tela, ex.: arquivo que não abre (thread da interface).</summary>
    public static event Action<string>? Problem;

    public static void Start()
    {
        if (Backend == null || AppSettings.ReadOnly) return; // captura de desenvolvimento: a instância aberta já usa o áudio
        _engine = new SoundpadEngine(Backend);
        _engine.PlayingChanged += () => Dispatcher.UIThread.Post(OnPlayingChanged);
        Hub.Tick += OnTick;
        if (S.Enabled) TurnOn();
    }

    public static void Shutdown()
    {
        if (_engine == null) return;
        Hub.Tick -= OnTick;
        var (e, k) = (_engine, _keys);
        _engine = null;
        _keys = null;
        // Fora da thread da interface e com limite: um driver de áudio travado não pode segurar o app aberto.
        Task.Run(() => { k?.Dispose(); e.Dispose(); }).Wait(2000);
    }

    public static void SetOn(bool on)
    {
        if (_engine == null || S.Enabled == on) return;
        S.Enabled = on;
        Save();
        if (on) TurnOn();
        else
        {
            _preview = false;
            _engine.Stop();
            _ = ApplyDevices();
            _ = ApplyKeys();
            Clips.Clear();
        }
        StateChanged?.Invoke();
    }

    private static void TurnOn()
    {
        foreach (var s in S.Sounds.Where(s => s.Seconds <= PreloadSeconds)) ClipOf(s);
        _ = ApplyDevices();
        _ = ApplyKeys();
    }

    // ---------------- Dispositivos ----------------

    /// <summary>Abre os dispositivos escolhidos (ou troca, se mudaram).</summary>
    public static async Task ApplyDevices()
    {
        if (_engine is not { } e) return;
        _busy = true;
        await Gate.WaitAsync();
        try
        {
            ApplyVolumes();
            // Desligado, só a prévia no fone abre uma saída, e só enquanto toca.
            var c = S.Enabled ? new EngineConfig(true, S.MicId, S.CableId, S.MonitorId)
                              : new EngineConfig(false, "", null, _preview ? (S.MonitorId == "" ? null : S.MonitorId) : "");
            await Task.Run(() => e.Apply(c));
        }
        catch (Exception ex) { Problem?.Invoke(ex.Message); }
        finally { Gate.Release(); _busy = false; }
        StateChanged?.Invoke();
    }

    public static void ApplyVolumes() => _engine?.SetVolumes(S.MicVolume, S.SoundVolume, S.MonitorVolume);

    /// <summary>Lê os dispositivos em segundo plano (para as listas da tela).</summary>
    public static Task<SoundpadDevices> ReadDevices() => Task.Run(() =>
    {
        var none = Array.Empty<AudioDevice>();
        if (Backend == null) return new SoundpadDevices(none, none, Array.Empty<VirtualCable>(), null);
        try { return new SoundpadDevices(Backend.Inputs(), Backend.Outputs(), Backend.Cables(), null); }
        catch (Exception ex) { return new SoundpadDevices(none, none, Array.Empty<VirtualCable>(), ex.Message); }
    });

    private static void OnTick()
    {
        if (_engine is not { } e || _busy) return;
        if (S.Enabled)
        {
            // Dispositivo que voltou, ou padrão do sistema que mudou. No Linux a consulta é mais cara: só se algo falhou.
            if (++_tick % 5 == 0 && (Backend!.CheapQueries || e.HasErrors)) _ = ApplyDevices();
        }
        else if (_preview)
        {
            _idle = e.AnyPlaying ? 0 : _idle + 1;
            if (_idle < 3) return;
            _preview = false;
            _idle = 0;
            Clips.Clear();
            _ = ApplyDevices();
        }
    }

    // ---------------- Teclas ----------------

    /// <summary>Solta as teclas enquanto o usuário escolhe uma nova (senão a tecla em uso tocaria o som).</summary>
    public static Task PauseKeys(bool paused)
    {
        _keysPaused = paused;
        return ApplyKeys();
    }

    public static async Task ApplyKeys()
    {
        if (_engine == null) return;
        await Gate.WaitAsync();
        try
        {
            var list = new List<(KeyCombo, Action)>();
            if (S.Enabled && !_keysPaused)
            {
                if (KeyCombo.Parse(S.StopKey) is { } stop) list.Add((stop, () => _engine?.Stop()));
                foreach (var s in S.Sounds)
                    if (KeyCombo.Parse(s.Key) is { IsAllowed: true } k && list.All(x => x.Item1 != k)) list.Add((k, () => PlayFromKey(s)));
            }
            var old = _keys;
            _keys = null;
            var now = await Task.Run(() => { old?.Dispose(); return GlobalHotkeys.Start(list); });
            if (_engine == null) { now.Dispose(); return; } // o app fechou no meio
            _keys = now;
            FailedKeys = now.Failed;
        }
        catch (Exception ex) { Problem?.Invoke(ex.Message); }
        finally { Gate.Release(); }
        StateChanged?.Invoke();
    }

    /// <summary>Quem já usa a tecla: outro som, ou a de parar tudo. Null se está livre.</summary>
    public static string? OwnerOf(KeyCombo k, object? except)
    {
        if (except != (object)S && KeyCombo.Parse(S.StopKey) == k) return L.T("Parar todos");
        return S.Sounds.FirstOrDefault(s => s != except && KeyCombo.Parse(s.Key) == k)?.Name;
    }

    /// <summary>Roda na thread das teclas.</summary>
    private static void PlayFromKey(SoundpadSound s)
    {
        if (_engine is not { } e) return;
        if (S.PressAgainStops && e.IsPlaying(s.Id)) e.Stop(s.Id);
        else PlayNow(e, s, false);
    }

    // ---------------- Sons ----------------

    public static bool IsPlaying(SoundpadSound s) => _engine?.IsPlaying(s.Id) == true;
    public static void Stop(SoundpadSound? s = null) => _engine?.Stop(s?.Id);

    /// <summary>onlyMe: prévia, só no fone. Com o soundpad desligado é sempre só no fone.</summary>
    public static async Task Play(SoundpadSound s, bool onlyMe)
    {
        if (_engine is not { } e) return;
        if (!S.Enabled && !_preview)
        {
            _preview = true;
            _idle = 0;
            await ApplyDevices();
        }
        _idle = 0;
        if (!PlayNow(e, s, onlyMe || !S.Enabled))
            Problem?.Invoke(e.MonitorError ?? e.CableError ?? L.T("Escolha uma saída em \"Ouvir os sons em\" para ouvir a prévia."));
    }

    private static bool PlayNow(SoundpadEngine e, SoundpadSound s, bool onlyMe)
    {
        var clip = ClipOf(s);
        bool ok = e.Play(s.Id, clip, s.Volume, onlyMe, S.OneAtATime);
        _ = clip.Loading.ContinueWith(_ =>
        {
            if (clip.Error is not { } err) return;
            Clips.TryRemove(s.Id, out var _);
            Dispatcher.UIThread.Post(() => Problem?.Invoke($"{s.Name}: {err}"));
        });
        return ok;
    }

    private static SoundClip ClipOf(SoundpadSound s) => Clips.GetOrAdd(s.Id, _ => SoundClip.Open(s.FullPath));

    private static void OnPlayingChanged()
    {
        // Sons longos ocupam bastante memória: ficam só enquanto tocam.
        foreach (var s in S.Sounds.Where(s => s.Seconds > PreloadSeconds && !IsPlaying(s)))
            if (Clips.TryRemove(s.Id, out var c)) c.Cancel();
        StateChanged?.Invoke();
    }

    /// <summary>Copia os arquivos para a pasta do soundpad. Devolve o que não deu para adicionar ("nome: motivo").</summary>
    public static async Task<List<string>> Import(IEnumerable<string> files)
    {
        var bad = new List<string>();
        foreach (var f in files)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            try
            {
                var clip = SoundClip.Open(f);
                await clip.Loading;
                if (clip.Error != null) { bad.Add($"{name}: {clip.Error}"); continue; }
                if (clip.TooLong) { bad.Add($"{name}: {L.F("passa do limite de {0} minutos.", SoundClip.MaxSeconds / 60)}"); continue; }
                var s = new SoundpadSound { Name = name.Length > 60 ? name[..60] : name, Seconds = clip.Seconds };
                s.File = s.Id + Path.GetExtension(f).ToLowerInvariant();
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(SoundpadSettings.SoundsFolder);
                    File.Copy(f, s.FullPath);
                });
                if (On && s.Seconds <= PreloadSeconds) Clips[s.Id] = clip;
                S.Sounds.Add(s);
            }
            catch (Exception ex) { bad.Add($"{name}: {ex.Message}"); }
        }
        Save();
        return bad;
    }

    /// <summary>Tira o som da lista e apaga a cópia dele (o arquivo original fica).</summary>
    public static void Remove(SoundpadSound s)
    {
        _engine?.Stop(s.Id);
        if (Clips.TryRemove(s.Id, out var c)) c.Cancel();
        S.Sounds.Remove(s);
        Save();
        try { File.Delete(s.FullPath); } catch { }
        if (s.Key != null) _ = ApplyKeys();
    }

    public static void Save() { try { Hub.Settings.Save(); } catch { } }
}
