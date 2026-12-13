using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay.Services;

/// <summary>Leitura que pode ficar fixa na bandeja. Short = rótulo curto (aparece na dica); Unit = sufixo.</summary>
public sealed record TrayMetric(string Key, string Label, string Short, string Unit, Func<float?> Read);

/// <summary>
/// Leituras fixas ao lado do relógio (como o HWiNFO): um ícone na bandeja por item escolhido, com o número desenhado,
/// atualizado a cada segundo. No Windows os ícones novos vão para a área "oculta"; arraste-os para a barra para ficarem visíveis.
/// </summary>
public static class TrayReadouts
{
    public static readonly TrayMetric[] All =
    {
        new("cpu.temp", "Temperatura da CPU", "CPU", "°C", () => Hub.Monitor.CpuTemperature),
        new("cpu.load", "Uso da CPU", "CPU", "%", () => Hub.Monitor.CpuLoad),
        new("cpu.power", "Consumo da CPU", "CPU", "W", () => Hub.Monitor.CpuPower),
        new("gpu.temp", "Temperatura da GPU", "GPU", "°C", Hub.MainGpuTemp),
        new("gpu.load", "Uso da GPU", "GPU", "%", Hub.MainGpuLoad),
        new("gpu.power", "Consumo da GPU", "GPU", "W", Hub.MainGpuPower),
        new("gpu.vram", "VRAM em uso", "VRAM", "%", () => GpuSensor(SensorType.Load, "GPU Memory")),
        new("ram.load", "RAM em uso", "RAM", "%", () => Hub.Monitor.Rows.FirstOrDefault(r =>
            r.HardwareType == HardwareType.Memory && r.Type == SensorType.Load && r.Name == "Memory")?.RawValue),
        new("fps", "FPS do jogo em foco", "FPS", "", () => Hub.Frames.Running && OperatingSystem.IsWindows() && Hub.Frames.GetForegroundStats() is { } s ? (float)s.Fps : null),
    };

    private static float? GpuSensor(SensorType type, string name)
        => Hub.Gpus.Count == 0 ? null
            : Hub.Monitor.Rows.FirstOrDefault(r => r.Hardware == Hub.Gpus[0].Name && r.Type == type && r.Name == name)?.RawValue;

    private static readonly Dictionary<string, TrayIcon> _icons = new();
    private static readonly Dictionary<string, string> _lastText = new();
    private static bool _started;

    public static void Start()
    {
        if (_started) return;
        _started = true;
        Hub.Tick += Update;
        Apply();
    }

    /// <summary>Recria os ícones conforme Hub.Settings.TrayReadouts (chamar depois de mudar a escolha).</summary>
    public static void Apply()
    {
        if (!App.TrayAvailable) return;
        var wanted = Hub.Settings.TrayReadouts.Where(k => All.Any(m => m.Key == k)).ToList();
        var icons = TrayIcon.GetIcons(Application.Current!) ?? new TrayIcons();

        foreach (var key in _icons.Keys.Except(wanted).ToList())
        {
            _icons[key].IsVisible = false;
            icons.Remove(_icons[key]);
            _icons[key].Dispose();
            _icons.Remove(key);
            _lastText.Remove(key);
        }
        foreach (var key in wanted.Where(k => !_icons.ContainsKey(k)))
        {
            var icon = new TrayIcon { ToolTipText = All.First(m => m.Key == key).Label, IsVisible = true };
            icon.Clicked += (_, _) => (Application.Current as App)?.ShowMain();
            icon.Menu = (TrayIcon.GetIcons(Application.Current!)?.FirstOrDefault())?.Menu; // mesmo menu do ícone principal
            _icons[key] = icon;
            icons.Add(icon);
        }
        TrayIcon.SetIcons(Application.Current!, icons);
        _lastText.Clear();
        Update();
    }

    private static void Update()
    {
        foreach (var (key, icon) in _icons)
        {
            var m = All.First(x => x.Key == key);
            float? v = null;
            try { v = m.Read(); } catch { }
            string text = v is float f ? Math.Round(f).ToString("0", CultureInfo.InvariantCulture) : "–";
            if (text.Length > 3) text = "99+";
            string colorHex = Hub.Settings.TrayReadoutColors.TryGetValue(key, out var c) ? c : Hub.Settings.TrayReadoutColor;
            string sig = text + colorHex;
            if (_lastText.TryGetValue(key, out var last) && last == sig) continue;
            _lastText[key] = sig;
            icon.Icon = Render(text, colorHex);
            icon.ToolTipText = v is float fv ? $"{m.Label}: {fv:0.#} {m.Unit}".TrimEnd() : $"{m.Label}: sem leitura";
        }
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

    public static void Stop()
    {
        foreach (var i in _icons.Values) { i.IsVisible = false; i.Dispose(); }
        _icons.Clear();
    }
}
