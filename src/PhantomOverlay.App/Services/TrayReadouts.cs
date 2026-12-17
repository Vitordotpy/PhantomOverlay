using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay.Services;

/// <summary>
/// Leitura que pode ficar fixa ao lado da bandeja. Label = nome completo (chave de tradução); Short = nome curto na faixa;
/// Unit = "°C" (convertida para °F se escolhido), "%", "W", "MB/s" ou ""; Rule = chave do limite de cor do overlay.
/// Short é traduzido na hora de desenhar (CPU, GPU... ficam iguais em todos os idiomas).
/// </summary>
public sealed record TrayMetric(string Key, string Label, string Short, string Unit, Func<float?> Read, string? Rule = null);

/// <summary>
/// Leituras fixas ao lado do relógio. Dois jeitos (Settings.TrayReadoutsMode):
/// "taskbar": texto "CPU: 56%" dentro da barra de tarefas, à esquerda da bandeja (Windows: TaskbarBand), ou ao lado
///            do ícone do app no painel (Linux: LinuxPanelLabel, rótulo do AppIndicator; sem cores por item);
/// "icons": um ícone na bandeja por item, com o número desenhado (no Windows 11 promovido para fora da seta ^).
/// Atualiza a cada segundo.
/// </summary>
public static class TrayReadouts
{
    public static readonly TrayMetric[] All =
    {
        new("cpu.temp", "Temperatura da CPU", "CPU", "°C", () => Hub.Monitor.CpuTemperature, "cpu_temp"),
        new("cpu.load", "Uso da CPU", "CPU", "%", () => Hub.Monitor.CpuLoad, "cpu_load"),
        new("cpu.power", "Consumo da CPU", "CPU", "W", () => Hub.Monitor.CpuPower),
        new("gpu.temp", "Temperatura da GPU", "GPU", "°C", Hub.MainGpuTemp, "gpu_temp"),
        new("gpu.load", "Uso da GPU", "GPU", "%", Hub.MainGpuLoad, "gpu_load"),
        new("gpu.power", "Consumo da GPU", "GPU", "W", Hub.MainGpuPower),
        new("gpu.vram", "VRAM em uso", "VRAM", "%", () => GpuSensor(SensorType.Load, "GPU Memory"), "vram_pct"),
        new("ram.load", "RAM em uso", "RAM", "%", () => Hub.Monitor.Rows.FirstOrDefault(r =>
            r.HardwareType == HardwareType.Memory && r.Type == SensorType.Load && r.Name == "Memory")?.RawValue, "ram_pct"),
        new("disk.active", "Uso do disco (tempo ativo)", "Disco", "%", () => (float?)DiskActivity.Read(Hub.Settings.TrayDisk).ActivePct, "disk_active"),
        new("disk.read", "Leitura dos discos", "Leitura", "MB/s", () => (float?)(DiskActivity.Read(Hub.Settings.TrayDisk).ReadBps / 1048576), "disk_read"),
        new("disk.write", "Escrita dos discos", "Escrita", "MB/s", () => (float?)(DiskActivity.Read(Hub.Settings.TrayDisk).WriteBps / 1048576), "disk_write"),
        new("fps", "FPS do jogo em foco", "FPS", "", () => Hub.Frames.Running && OperatingSystem.IsWindows() && Hub.Frames.GetForegroundStats() is { HasFps: true } s ? (float)s.Fps : null, "fps"),
    };

    /// <summary>
    /// Disco a que a leitura se refere, para mostrar: o escolhido em Configurações; com "todos", o mais ocupado no uso
    /// (leitura e escrita são a soma, sem disco). Null para os outros itens.
    /// </summary>
    private static string? DiskOf(TrayMetric m)
    {
        if (!m.Key.StartsWith("disk.")) return null;
        string? disk = Hub.Settings.TrayDisk;
        if (string.IsNullOrEmpty(disk) && m.Key == "disk.active") disk = DiskActivity.Read().Disk;
        return string.IsNullOrEmpty(disk) ? null : DiskActivity.DisplayName(disk);
    }

    /// <summary>Rótulo na faixa: "CPU", "Disco D", "Leitura D" (os dois-pontos vêm depois).</summary>
    private static string ShortOf(TrayMetric m) => DiskOf(m) is { } d ? $"{L.T(m.Short)} {d.TrimEnd(':')}" : L.T(m.Short);

    private static float? GpuSensor(SensorType type, string name)
        => Hub.Gpus.Count == 0 ? null
            : Hub.Monitor.Rows.FirstOrDefault(r => r.Hardware == Hub.Gpus[0].Name && r.Type == type && r.Name == name)?.RawValue;

    /// <summary>Valor já na unidade de exibição ("56%", "52°C", "65 W", "144"); "–" sem leitura.</summary>
    public static string FormatValue(TrayMetric m, float? v)
    {
        if (v is not float f || float.IsNaN(f)) return "–";
        return m.Unit switch
        {
            "°C" => Units.FormatTemp(f, "0", space: false),
            "%" => Math.Round(f).ToString("0", CultureInfo.CurrentCulture) + "%",
            "W" => Math.Round(f).ToString("0", CultureInfo.CurrentCulture) + " W",
            "MB/s" => DiskActivity.FormatRate(f * 1048576.0),
            _ => Math.Round(f).ToString("0", CultureInfo.CurrentCulture),
        };
    }

    private static string ModeNow =>
        Hub.Settings.TrayReadoutsMode == "taskbar" && (OperatingSystem.IsWindows() || (OperatingSystem.IsLinux() && !_panelFailed))
            ? "taskbar" : "icons";

    // Linux: item de painel com rótulo (modo "taskbar").
    private static LinuxPanelLabel? _panel;
    private static bool _panelCreating, _panelFailed;

    private static readonly Dictionary<string, TrayIcon> _icons = new();
    private static readonly Dictionary<string, string> _lastText = new();
    private static bool _started;
    private static TaskbarBand? _band;
    private static string _bandSig = "";
    private static bool _bandHover;
    private static int _bandCheck;

    public static void Start()
    {
        if (_started) return;
        _started = true;
        Hub.Tick += Update;
        Apply();
    }

    /// <summary>Recria os ícones / a faixa conforme Hub.Settings (chamar depois de mudar a escolha).</summary>
    public static void Apply()
    {
        if (!_started) return;
        var wanted = Hub.Settings.TrayReadouts.Where(k => All.Any(m => m.Key == k)).ToList();
        bool taskbar = ModeNow == "taskbar";
        if (OperatingSystem.IsWindows()) TaskbarBand.Log($"Apply: modo {ModeNow}, itens {string.Join(",", wanted)}");

        // Faixa na barra de tarefas
        if (OperatingSystem.IsWindows())
        {
            if (taskbar && wanted.Count > 0) EnsureBand();
            else CloseBand();
        }
        if (OperatingSystem.IsLinux())
        {
            if (taskbar && wanted.Count > 0) EnsurePanel();
            else ClosePanel();
        }

        // Ícones na bandeja
        if (!App.TrayAvailable) { _lastText.Clear(); Update(); return; }
        var iconKeys = taskbar ? new List<string>() : wanted;
        var icons = TrayIcon.GetIcons(Application.Current!) ?? new TrayIcons();
        foreach (var key in _icons.Keys.Except(iconKeys).ToList())
        {
            _icons[key].IsVisible = false;
            icons.Remove(_icons[key]);
            _icons[key].Dispose();
            _icons.Remove(key);
            _lastText.Remove(key);
        }
        foreach (var key in iconKeys.Where(k => !_icons.ContainsKey(k)))
        {
            var icon = new TrayIcon { ToolTipText = L.T(All.First(m => m.Key == key).Label), IsVisible = true };
            icon.Clicked += (_, _) => (Application.Current as App)?.ShowMain();
            icon.Menu = (TrayIcon.GetIcons(Application.Current!)?.FirstOrDefault())?.Menu; // mesmo menu do ícone principal
            _icons[key] = icon;
            icons.Add(icon);
        }
        TrayIcon.SetIcons(Application.Current!, icons);
        _lastText.Clear();
        _bandSig = "";
        Update();
        // O Windows só cria o registro de cada ícone depois que ele aparece: tenta promover em seguida e mais tarde.
        if (OperatingSystem.IsWindows() && _icons.Count > 0)
            foreach (var delay in new[] { 1.5, 6 })
                Avalonia.Threading.DispatcherTimer.RunOnce(Promote, TimeSpan.FromSeconds(delay));
    }

    private static float? ReadSafe(TrayMetric m)
    {
        try { return m.Read(); } catch { return null; }
    }

    private static string ColorOf(TrayMetric m, float? v, string auto)
    {
        var s = Hub.Settings;
        if (m.Rule != null)
        {
            var lvl = OverlayMetrics.Level(m.Rule, v, s.Overlay.Rules);
            if (lvl == OverlayLevel.Crit) return s.Overlay.CritColor;
            if (lvl == OverlayLevel.Warn) return s.Overlay.WarnColor;
        }
        if (s.TrayReadoutColors.TryGetValue(m.Key, out var c)) return c;
        return auto ?? s.TrayReadoutColor;
    }

    private static void Update()
    {
        if (OperatingSystem.IsWindows()) UpdateBand();
        if (_panel != null) UpdatePanel();

        foreach (var (key, icon) in _icons)
        {
            var m = All.First(x => x.Key == key);
            float? v = ReadSafe(m);
            string text = v is not float f ? "–"
                : m.Unit == "MB/s" && f >= 999.5 ? (f / 1024).ToString("0.#", CultureInfo.InvariantCulture) + "G" // 1.2G = 1,2 GB/s
                : Math.Round(m.Unit == "°C" ? Units.Temp(f) : f).ToString("0", CultureInfo.InvariantCulture);
            if (text.Length > 4 || (text.Length > 3 && !text.EndsWith('G'))) text = "99+";
            string colorHex = ColorOf(m, v, Hub.Settings.TrayReadoutColor);
            string sig = text + colorHex;
            if (_lastText.TryGetValue(key, out var last) && last == sig) continue;
            _lastText[key] = sig;
            icon.Icon = Render(text, colorHex);
            string name = DiskOf(m) is { } dn ? $"{L.T(m.Label)} ({dn})" : L.T(m.Label);
            icon.ToolTipText = v != null ? $"{name}: {FormatValue(m, v)}" : $"{name}: {L.T("sem leitura")}";
        }
    }

    // ---------------- Linux: rótulo no painel ----------------

    private static void EnsurePanel()
    {
        if (_panel != null || _panelCreating) return;
        _panelCreating = true;
        var app = Application.Current as App;
        _ = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var panel = await LinuxPanelLabel.CreateAsync(() => app?.ShowMain(), () => app?.Exit());
            _panelCreating = false;
            if (panel == null)
            {
                _panelFailed = true; // sem painel que aceite o item: volta aos ícones
                Apply();
                return;
            }
            if (ModeNow != "taskbar" || !Hub.Settings.TrayReadouts.Any(k => All.Any(m => m.Key == k))) { panel.Dispose(); return; }
            _panel = panel;
            App.SetMainTrayVisible(false); // o item do rótulo já tem o ícone e o menu do app
            UpdatePanel();
        });
    }

    private static void ClosePanel()
    {
        if (_panel == null) return;
        _panel.Dispose();
        _panel = null;
        App.SetMainTrayVisible(true);
    }

    private static void UpdatePanel()
    {
        var metrics = Hub.Settings.TrayReadouts.Select(k => All.FirstOrDefault(m => m.Key == k)).OfType<TrayMetric>().ToList();
        var values = metrics.Select(m => (m, v: ReadSafe(m))).ToList();
        string label = string.Join("   ", values.Select(x => $"{x.m.Short}: {FormatValue(x.m, x.v)}"));
        string tip = string.Join("\n", values.Select(x => $"{L.T(x.m.Label)}: {(x.v != null ? FormatValue(x.m, x.v) : L.T("sem leitura"))}"));
        _panel?.Set(label, tip);
    }

    // ---------------- Faixa na barra de tarefas ----------------

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EnsureBand()
    {
        if (_band is { Alive: true }) return;
        CloseBand();
        _band = TaskbarBand.Create();
        TaskbarBand.Log(_band == null ? "faixa não criada" : "faixa criada");
        if (_band == null) return;
        _band.Clicked += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => (Application.Current as App)?.ShowMain());
        _band.Hover += h => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _bandHover = h; _bandSig = ""; UpdateBand(); });
        _bandSig = "";
    }

    private static void CloseBand()
    {
        if (!OperatingSystem.IsWindows()) return;
        _band?.Dispose();
        _band = null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void UpdateBand()
    {
        if (ModeNow != "taskbar") return;
        var keys = Hub.Settings.TrayReadouts.Where(k => All.Any(m => m.Key == k)).ToList();
        if (keys.Count == 0) return;

        // O Explorer reiniciou (a faixa morre junto com a barra): recria. Confere a cada 5 s.
        if (_band == null || (++_bandCheck % 5 == 0 && !_band.Alive)) { EnsureBand(); if (_band == null) return; }

        var (height, scale, horizontal) = TaskbarBand.Measure();
        bool light = TaskbarBand.LightTaskbar();
        string auto = light ? "#1B1B1B" : "#FFFFFF";
        var items = keys.Select(k => All.First(m => m.Key == k))
                        .Select(m => { var v = ReadSafe(m); return (Label: ShortOf(m) + ":", Value: FormatValue(m, v), Color: ColorOf(m, v, auto)); })
                        .ToList();

        string sig = string.Join("|", items) + $"{height}{scale}{horizontal}{light}{_bandHover}";
        if (sig == _bandSig) { if (_bandCheck % 5 == 0) _band.Reposition(); return; }
        _bandSig = sig;

        var frame = RenderBand(items, height, scale, horizontal, auto, light);
        if (frame != null) _band.SetFrame(frame.Value.Pixels, frame.Value.W, frame.Value.H);
    }

    /// <summary>
    /// Desenha as leituras em colunas de duas linhas (barra horizontal com 40 px ou mais) ou numa linha só,
    /// "CPU: 56%" com o nome na cor do texto da barra e o valor na cor do item (ou de atenção/crítico).
    /// </summary>
    private static (byte[] Pixels, int W, int H)? RenderBand(List<(string Label, string Value, string Color)> items,
                                                              int heightPx, double scale, bool horizontal, string auto, bool light)
    {
        // Tudo em pixels, numa imagem a 96 DPI e sem transformação: com escala acima de 100% (ex.: 125%), desenhar
        // com a escala dentro da imagem deixava o texto fora do lugar em alguns PCs (a escala era aplicada duas vezes).
        double hDip = heightPx / scale;
        int rows = horizontal ? (hDip >= 40 ? 2 : 1) : 1;
        double font = (rows == 2 ? 12 : 12.5) * scale;
        var face = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
        var bold = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
        IBrush Brush(string hex) { try { return new SolidColorBrush(Color.Parse(hex)); } catch { return Brushes.White; } }
        var labelBrush = new SolidColorBrush(Color.Parse(auto), 0.78);

        FormattedText Ft(string s, Typeface tf, IBrush b) => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, font, b);

        var cells = items.Select(i => (L: Ft(i.Label, face, labelBrush), V: Ft(i.Value, bold, Brush(i.Color)))).ToList();
        double gapLV = 4 * scale, colGap = 12 * scale, padX = 6 * scale, rowGap = 2 * scale;
        double lineH = cells.Count > 0 ? cells.Max(c => Math.Max(c.L.Height, c.V.Height)) : 16 * scale;

        // Colunas: em duas linhas, itens 0/1 na primeira coluna, 2/3 na segunda...; em vertical, um por linha.
        var cols = new List<List<int>>();
        if (horizontal) for (int i = 0; i < cells.Count; i += rows) cols.Add(Enumerable.Range(i, Math.Min(rows, cells.Count - i)).ToList());
        else cols.Add(Enumerable.Range(0, cells.Count).ToList());

        var colW = cols.Select(c => (LW: c.Max(i => cells[i].L.Width), VW: c.Max(i => cells[i].V.Width))).ToList();
        double wBand = padX * 2 + colW.Sum(c => c.LW + gapLV + c.VW) + colGap * (cols.Count - 1);
        double contentH = (horizontal ? rows : cells.Count) * lineH + (horizontal && rows == 2 ? rowGap : 0);
        double hBand = horizontal ? heightPx : contentH + 8 * scale;

        int wPx = (int)Math.Ceiling(wBand), hPx = (int)Math.Ceiling(hBand);
        if (wPx <= 0 || hPx <= 0) return null;

        using var rtb = new RenderTargetBitmap(new PixelSize(wPx, hPx), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        using (ctx.PushRenderOptions(new RenderOptions { TextRenderingMode = TextRenderingMode.Antialias, EdgeMode = EdgeMode.Antialias }))
        {
            if (_bandHover)
            {
                var hover = new SolidColorBrush(light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255));
                ctx.DrawRectangle(hover, null, new RoundedRect(new Rect(scale, 4 * scale, wBand - 2 * scale, hBand - 8 * scale), 4 * scale));
            }
            double x = padX;
            for (int c = 0; c < cols.Count; c++)
            {
                var col = cols[c];
                double top = (hBand - (col.Count * lineH + (col.Count == 2 ? rowGap : 0))) / 2;
                for (int r = 0; r < col.Count; r++)
                {
                    var (lt, vt) = cells[col[r]];
                    double y = top + r * (lineH + rowGap);
                    ctx.DrawText(lt, new Point(x, y + (lineH - lt.Height) / 2));
                    ctx.DrawText(vt, new Point(x + colW[c].LW + gapLV, y + (lineH - vt.Height) / 2));
                }
                x += colW[c].LW + gapLV + colW[c].VW + colGap;
            }
        }

        if (Environment.GetEnvironmentVariable("PHANTOM_BAND_PNG") is { Length: > 0 } dump)
            try { rtb.Save(dump); } catch { }

        int stride = wPx * 4;
        var buf = new byte[stride * hPx];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(buf, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { rtb.CopyPixels(new PixelRect(0, 0, wPx, hPx), handle.AddrOfPinnedObject(), buf.Length, stride); }
        finally { handle.Free(); }

        // UpdateLayeredWindow quer BGRA pré-multiplicado; troca R e B se o Skia entregou RGBA.
        if (rtb.Format is { } fmt && fmt == Avalonia.Platform.PixelFormat.Rgba8888)
            for (int i = 0; i < buf.Length; i += 4) (buf[i], buf[i + 2]) = (buf[i + 2], buf[i]);
        return (buf, wPx, hPx);
    }

    /// <summary>Desenha o número num ícone 32×32 transparente (o sistema reduz para 16 px conforme a escala da tela).</summary>
    private static WindowIcon Render(string text, string colorHex)
    {
        const int size = 32;
        Color color;
        try { color = Color.Parse(colorHex); } catch { color = Colors.White; }
        using var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            double fontSize = text.Length switch { 1 => 28, 2 => 25, _ => 18 };
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), fontSize, new SolidColorBrush(color));
            // Contorno escuro fino para ler bem em barras claras e escuras.
            var origin = new Point((size - ft.Width) / 2, (size - ft.Height) / 2);
            var outline = ft.BuildGeometry(origin);
            if (outline != null)
            {
                ctx.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), 3), outline);
                ctx.DrawGeometry(new SolidColorBrush(color), null, outline);
            }
            else ctx.DrawText(ft, origin);
        }
        using var ms = new MemoryStream();
        rtb.Save(ms);
        ms.Position = 0;
        return new WindowIcon(ms);
    }

    // ---------------- Fora da seta ^ (Windows 11) ----------------

    // Pastas conhecidas que o Explorer usa no começo do caminho do programa em NotifyIconSettings.
    private static readonly Dictionary<string, Environment.SpecialFolder> KnownFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{6D809377-6AF0-444B-8957-A3773F02200E}"] = Environment.SpecialFolder.ProgramFiles,
        ["{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}"] = Environment.SpecialFolder.ProgramFilesX86,
        ["{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}"] = Environment.SpecialFolder.System,
        ["{F38BF404-1D43-42F2-9305-67DE0B28FC23}"] = Environment.SpecialFolder.Windows,
    };

    private static string ExpandKnownFolder(string path)
    {
        if (path.Length > 38 && path[0] == '{' && path[37] == '}' && KnownFolders.TryGetValue(path[..38], out var sf))
            return Environment.GetFolderPath(sf) + path[38..];
        return path;
    }

    /// <summary>
    /// Windows 11 guarda em HKCU\Control Panel\NotifyIconSettings, por ícone, se ele fica na barra (IsPromoted = 1)
    /// ou escondido na seta ^ (o padrão de ícones novos). É o mesmo interruptor de Configurações › Personalização ›
    /// Barra de tarefas › Outros ícones da bandeja. Liga (ou desliga) só para os ícones de leitura deste programa.
    /// </summary>
    private static void Promote()
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not string exe) return;
        bool want = true; // modo ícones: sempre à mostra na barra
        var labels = All.Select(m => m.Label).Concat(All.Select(m => L.T(m.Label))).ToHashSet();
        bool changed = false;
        try
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root == null) return; // Windows 10: não existe; lá o usuário arrasta o ícone para a barra
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name, writable: true);
                if (k?.GetValue("ExecutablePath") is not string path || k.GetValue("InitialTooltip") is not string tip) continue;
                if (!string.Equals(ExpandKnownFolder(path), exe, StringComparison.OrdinalIgnoreCase) || !labels.Contains(tip)) continue;
                int now = k.GetValue("IsPromoted") is int v ? v : 0;
                if (now == (want ? 1 : 0)) continue;
                k.SetValue("IsPromoted", want ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
                changed = true;
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Promover ícones: " + ex.Message); }

        // Reapresenta os ícones para o Explorer reler a escolha na hora.
        if (changed)
            foreach (var icon in _icons.Values) { icon.IsVisible = false; icon.IsVisible = true; }
    }

    public static void Stop()
    {
        CloseBand();
        _panel?.Dispose();
        _panel = null;
        foreach (var i in _icons.Values) { i.IsVisible = false; i.Dispose(); }
        _icons.Clear();
    }
}
