using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PhantomOverlay.Wallpaper;

namespace PhantomOverlay.Services;

/// <summary>
/// Liga o motor do papel de parede (Core/Wallpaper) às configurações e aos monitores do Avalonia: monta a configuração,
/// liga junto com o app, refaz quando os monitores mudam e para ao fechar (o fundo original volta). Também cuida da
/// biblioteca (importar, remover, exemplos) e das miniaturas em cache. Chamado na thread da interface.
/// </summary>
public static class WallpaperService
{
    /// <summary>Exemplos que vêm com o app (pasta Wallpapers, ao lado do executável).</summary>
    private static readonly (string File, string Name)[] Examples =
    {
        ("Wallpapers/aurora.glsl", "Aurora"),
        ("Wallpapers/gradiente-vivo.glsl", "Gradiente vivo"),
        ("Wallpapers/montanhas.jpg", "Montanhas"),
    };

    public const int ThumbW = 320, ThumbH = 180;

    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Thumbs = new();
    private static readonly SemaphoreSlim ThumbGate = new(2, 2);
    private static bool _started;
    private static nint _nvml;
    private static bool _nvmlTried;

    private static WallpaperSettings S => Hub.Settings.Wallpaper;

    /// <summary>Motor ligou, desligou ou mandou um retrato novo (thread da interface).</summary>
    public static event Action? StateChanged;

    public static bool On => S.Enabled && WallpaperEngine.Running;

    public static void Start()
    {
        if (_started) return;
        _started = true;
        AddExamples();
        WallpaperEngine.StatusChanged += () => Dispatcher.UIThread.Post(() => StateChanged?.Invoke());
        // Captura de desenvolvimento: só liga com PHANTOM_SHOT_WALLPAPER=1 (a instância instalada pode já estar mostrando o dela).
        if (AppSettings.ReadOnly)
        {
            if (Environment.GetEnvironmentVariable("PHANTOM_SHOT_WALLPAPER") != "1") return;
            S.Enabled = true;
            // As chaves dos monitores mudam de máquina para máquina: o que estiver no primeiro vale para todos.
            var mons = Monitors();
            var slot = S.Monitors.Values.FirstOrDefault(v => v.ItemId != null) ?? new WallpaperSlot { ItemId = S.Library.FirstOrDefault()?.Id };
            if (mons.All(m => !S.Monitors.ContainsKey(m.Key)))
                foreach (var m in mons) S.Monitors[m.Key] = slot;
        }
        if (Hub.MainWindow?.Screens is { } screens) screens.Changed += (_, _) => { if (S.Enabled) Apply(); };
        if (S.Enabled) Apply();
    }

    public static void Shutdown()
    {
        if (!_started) return;
        WallpaperEngine.Stop(3000);
    }

    public static void Save() { try { Hub.Settings.Save(); } catch { } }

    public static void SetOn(bool on)
    {
        S.Enabled = on;
        Save();
        Apply();
    }

    /// <summary>Manda ao motor a configuração atual (ou para, se desligado).</summary>
    public static void Apply()
    {
        if (!S.Enabled || (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_WALLPAPER") != "1"))
        {
            if (WallpaperEngine.Running) WallpaperEngine.Apply(null);
            StateChanged?.Invoke();
            return;
        }
        WallpaperEngine.Unsupported(out bool blocking);
        WallpaperEngine.Apply(blocking ? null : BuildConfig());
        StateChanged?.Invoke();
    }

    // ---------------- Monitores e configuração ----------------

    /// <summary>Monitores em pixels físicos, como o Avalonia os vê (o mesmo sistema de coordenadas das janelas nativas).</summary>
    public static List<WallpaperMonitor> Monitors()
    {
        var list = new List<WallpaperMonitor>();
        var all = Hub.MainWindow?.Screens?.All;
        if (all == null) return list;
        var names = all.Select(s => s.DisplayName ?? "").ToList();
        for (int i = 0; i < all.Count; i++)
        {
            var sc = all[i];
            string dn = sc.DisplayName ?? "";
            // A chave é o nome do conector/monitor quando ele é único (sobrevive à troca de ordem); senão, a posição.
            string key = dn.Length > 0 && names.Count(n => n == dn) == 1 ? dn : "#" + i;
            string name = dn.Length == 0 ? L.F("Monitor {0}", i + 1) : L.F("Monitor {0} · {1}", i + 1, dn);
            var b = sc.Bounds;
            list.Add(new WallpaperMonitor(key, name, b.X, b.Y, b.Width, b.Height, sc.IsPrimary));
        }
        return list;
    }

    public static WallpaperSlot SlotFor(string key)
    {
        if (!S.Monitors.TryGetValue(key, out var slot)) S.Monitors[key] = slot = new WallpaperSlot();
        return slot;
    }

    private static string? _lastMonitors;

    private static WallpaperConfig BuildConfig()
    {
        var mons = Monitors();
        string desc = string.Join("; ", mons.Select(m => $"{m.Key} {m.W}x{m.H}+{m.X}+{m.Y}" + (m.Primary ? " (principal)" : "")));
        if (desc != _lastMonitors)
        {
            _lastMonitors = desc;
            AppLog.Info("Wallpaper", "Monitores: " + (desc.Length > 0 ? desc : "nenhum"));
        }
        var surfaces = new List<WallpaperSurfaceSpec>();
        if (S.Layout == "span" && mons.Count > 0)
        {
            int x0 = mons.Min(m => m.X), y0 = mons.Min(m => m.Y), x1 = mons.Max(m => m.X + m.W), y1 = mons.Max(m => m.Y + m.H);
            var area = new WallpaperMonitor("span", L.T("Todos os monitores"), x0, y0, x1 - x0, y1 - y0, true);
            if (S.Item(S.Span.ItemId) is { } it)
                surfaces.Add(new WallpaperSurfaceSpec("span", area.Name, area, mons, it.FullPath, it.Kind, S.Span.Fit, S.Span.Effect));
        }
        else
        {
            foreach (var m in mons)
                if (S.Monitors.TryGetValue(m.Key, out var slot) && S.Item(slot.ItemId) is { } it)
                    surfaces.Add(new WallpaperSurfaceSpec(m.Key, m.Name, m, new[] { m }, it.FullPath, it.Kind, slot.Fit, slot.Effect));
        }
        return new WallpaperConfig(surfaces, S.FpsLimit, S.HardwareDecode, S.Sound, S.Volume, S.PauseOnFullscreen, S.PauseOnBattery, S.PauseOnLock);
    }

    // ---------------- Biblioteca ----------------

    private static void AddExamples()
    {
        if (S.ExamplesAdded) return;
        foreach (var (file, name) in Examples)
        {
            string full = Path.Combine(AppContext.BaseDirectory, file);
            if (!File.Exists(full) || S.Library.Any(i => i.Example && i.Path == file)) continue;
            S.Library.Add(new WallpaperItem { Path = file, Name = name, Kind = WallpaperKinds.Detect(full), Example = true });
        }
        S.ExamplesAdded = true;
        Save();
    }

    /// <summary>Põe os arquivos na biblioteca. Devolve os que não entraram, com o motivo.</summary>
    public static async Task<(List<WallpaperItem> Added, List<string> Bad)> Import(IEnumerable<string> paths)
    {
        var added = new List<WallpaperItem>();
        var bad = new List<string>();
        foreach (var p in paths.Distinct())
        {
            string file = Path.GetFileName(p);
            if (Directory.Exists(p)) { bad.Add(L.F("{0}: é uma pasta; escolha os arquivos.", file)); continue; }
            if (!File.Exists(p)) { bad.Add(L.F("{0}: arquivo não encontrado.", file)); continue; }
            if (S.Library.FirstOrDefault(i => !i.Example && i.Path == p) is { } dup) { added.Add(dup); continue; }
            var kind = await Task.Run(() => WallpaperKinds.Detect(p));
            if (kind == WallpaperKind.Unknown) { bad.Add(L.F("{0}: tipo de arquivo que o papel de parede não abre.", file)); continue; }
            if (kind == WallpaperKind.Web) { bad.Add(L.F("{0}: páginas web (HTML) ainda não entram (veja a nota no fim da tela).", file)); continue; }
            if (kind == WallpaperKind.Shader && await Task.Run(() => WallpaperThumbs.CheckShader(p)) is { } err)
            {
                bad.Add(L.F("{0}: o shader não compilou: {1}", file, FirstLines(err, 3)));
                continue;
            }
            var item = new WallpaperItem { Path = p, Name = Path.GetFileNameWithoutExtension(p), Kind = kind };
            S.Library.Add(item);
            added.Add(item);
        }
        if (added.Count > 0) Save();
        if (bad.Count > 0) AppLog.Warn("Wallpaper", "Não entraram na biblioteca: " + string.Join("; ", bad));
        return (added, bad);
    }

    public static void Remove(WallpaperItem item)
    {
        S.Library.Remove(item);
        foreach (var slot in S.Monitors.Values.Append(S.Span))
            if (slot.ItemId == item.Id) slot.ItemId = null;
        Save();
        Apply();
    }

    /// <summary>Monitores (nomes) que mostram este item agora, conforme o modo.</summary>
    public static bool InUse(WallpaperItem item) => S.Layout == "span"
        ? S.Span.ItemId == item.Id
        : Monitors().Any(m => S.Monitors.TryGetValue(m.Key, out var s) && s.ItemId == item.Id);

    private static string FirstLines(string s, int n) =>
        string.Join(" ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(n));

    // ---------------- Miniaturas ----------------

    private static string ThumbFolder => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhantomOverlay", "cache", "wallpaper")
        : Path.Combine(LinuxFs.CacheHome(), "PhantomOverlay", "wallpaper");

    /// <summary>Miniatura do item (cache em disco pelo caminho, tamanho e data do arquivo). Null se o arquivo não abre.</summary>
    public static Task<Bitmap?> Thumb(WallpaperItem item)
    {
        string path = item.FullPath;
        string stamp;
        try { var fi = new FileInfo(path); stamp = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{ThumbW}x{ThumbH}"; }
        catch { return Task.FromResult<Bitmap?>(null); }
        return Thumbs.GetOrAdd(stamp, _ => Task.Run(async () =>
        {
            string file = Path.Combine(ThumbFolder, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(stamp)))[..20] + ".png");
            try { if (File.Exists(file)) return new Bitmap(file); } catch { }
            await ThumbGate.WaitAsync();
            try
            {
                var t = WallpaperThumbs.Make(path, item.Kind, ThumbW, ThumbH);
                byte[] png = WallpaperThumbs.Png(t);
                try { Directory.CreateDirectory(ThumbFolder); File.WriteAllBytes(file, png); } catch { }
                using var ms = new MemoryStream(png);
                return new Bitmap(ms);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Wallpaper", $"Miniatura de {Path.GetFileName(path)}: {ex.Message}");
                return (Bitmap?)null;
            }
            finally { ThumbGate.Release(); }
        }));
    }

    // ---------------- Custo na placa ----------------

    /// <summary>Uso do decodificador de vídeo da NVIDIA (NVDEC), em %, quando houver NVML.</summary>
    public static uint? NvidiaDecoderLoad()
    {
        if (!_nvmlTried)
        {
            _nvmlTried = true;
            try { if (Nvml.Available) _nvml = Nvml.Devices().Select(d => d.Handle).FirstOrDefault(); } catch { }
        }
        return _nvml == 0 ? null : Nvml.DecoderUtil(_nvml);
    }
}
