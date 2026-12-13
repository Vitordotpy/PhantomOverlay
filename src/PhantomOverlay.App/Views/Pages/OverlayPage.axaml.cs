using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LibreHardwareMonitor.Hardware;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Overlay: liga/desliga o OSD sobre o jogo (também pelo atalho global Ctrl+Shift+O), canto, tamanho, o que mostrar
/// e o estado da detecção de FPS. A janela em si é Views/OverlayWindow.
/// </summary>
public partial class OverlayPage : PageBase
{
    private const int HotkeyId = 0x5245; // "RE"
    private const uint WM_HOTKEY = 0x0312;

    private OverlayWindow? _overlay;
    private DispatcherTimer? _overlayTimer;
    private bool _overlayReady, _optionQueued;
    private IntPtr _hotkeyHwnd;

    private HashSet<string>? _ovShow;
    private HashSet<string> OvShow => _ovShow ??= Hub.Settings.OverlayItems is { } l ? l.ToHashSet() : OverlayMetrics.Defaults();

    public OverlayPage()
    {
        InitializeComponent();

        // Preferências do overlay (não dependem do hardware).
        foreach (var rb in OvCornerPanel.Children.OfType<RadioButton>())
            rb.IsChecked = (string?)rb.Tag == Hub.Settings.OverlayCorner;
        foreach (var rb in OvScalePanel.Children.OfType<RadioButton>())
            rb.IsChecked = Math.Abs(double.Parse((string)rb.Tag!, CultureInfo.InvariantCulture) - Hub.Settings.OverlayScale) < 0.01;
        BuildOverlayPicker();
        _overlayReady = true;

        Hub.GpusLoaded += InitOverlay;
        if (Hub.GpusReady) InitOverlay();

        if (OperatingSystem.IsWindows())
        {
            Hub.WndProc += HotkeyHook;
            // A MainWindow ainda está sendo construída: registra o atalho logo depois (ou quando ela abrir).
            Dispatcher.UIThread.Post(RegisterOverlayHotkey);
            if (Hub.MainWindow != null) Hub.MainWindow.Opened += (_, _) => RegisterOverlayHotkey();
        }
    }

    private void InitOverlay()
    {
        // Monitor de FPS (ETW) começa quando o hardware é conhecido, como no WPF. Start() ignora se já estiver rodando.
        if (OperatingSystem.IsWindows()) Hub.Frames.Start();
        UpdateOverlayStatus(null);
    }

    public override void OnAppClosing()
    {
        _overlayTimer?.Stop();
        _overlay?.Close();
        _overlay = null;
        if (OperatingSystem.IsWindows())
        {
            Hub.WndProc -= HotkeyHook;
            if (_hotkeyHwnd != IntPtr.Zero) UnregisterHotKey(_hotkeyHwnd, HotkeyId);
            _hotkeyHwnd = IntPtr.Zero;
        }
    }

    // ---------------- Atalho global (Ctrl + Shift + O) ----------------

    private void RegisterOverlayHotkey()
    {
        if (!OperatingSystem.IsWindows() || _hotkeyHwnd != IntPtr.Zero) return;
        var hwnd = Hub.MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        // Ctrl + Shift + O, sem repetição ao segurar
        if (RegisterHotKey(hwnd, HotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, 0x4F))
            _hotkeyHwnd = hwnd;
    }

    private IntPtr HotkeyHook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            ChkOverlay.IsChecked = ChkOverlay.IsChecked != true;
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ---------------- Liga/desliga e opções ----------------

    private void ChkOverlay_Changed(object? sender, RoutedEventArgs e)
    {
        if (ChkOverlay.IsChecked == true)
        {
            _overlay ??= new OverlayWindow();
            ApplyOverlayOptions();
            _overlay.Show();
            if (_overlayTimer == null)
            {
                _overlayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _overlayTimer.Tick += (_, _) => UpdateOverlay();
            }
            _overlayTimer.Start();
            UpdateOverlay();
        }
        else
        {
            _overlayTimer?.Stop();
            _overlay?.Hide();
        }
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private void OvOption_Changed(object? sender, RoutedEventArgs e)
    {
        // Ao trocar de chip, o novo é marcado antes do antigo ser desmarcado: lê o grupo depois que ele assentar.
        if (!_overlayReady || _optionQueued) return;
        _optionQueued = true;
        Dispatcher.UIThread.Post(SaveOverlayOptions);
    }

    private void SaveOverlayOptions()
    {
        _optionQueued = false;
        Hub.Settings.OverlayCorner = CheckedTag(OvCornerPanel) ?? "TL";
        Hub.Settings.OverlayScale = double.Parse(CheckedTag(OvScalePanel) ?? "1", CultureInfo.InvariantCulture);
        Hub.Settings.Save();
        ApplyOverlayOptions();
    }

    private void ApplyOverlayOptions()
    {
        if (_overlay == null) return;
        _overlay.Corner = Hub.Settings.OverlayCorner;
        _overlay.SetScale(Hub.Settings.OverlayScale);
        _overlay.Reposition();
    }

    private void UpdateOverlay()
    {
        var f = OperatingSystem.IsWindows() ? Hub.Frames.GetForegroundStats() : null;
        if (_overlay != null && _overlay.IsVisible)
        {
            _overlay.Update(f, BuildOverlayLines(f), OvShow, OvShow.Contains("clock") ? DateTime.Now.ToString("HH:mm") : null);
            _overlay.KeepOnTop(); // o jogo pode ter passado na frente (janela sem borda "sempre no topo")
        }
        UpdateOverlayStatus(f);
    }

    private void UpdateOverlayStatus(FrameStats? f)
    {
        if (!OperatingSystem.IsWindows()) OvStatus.Text = "Detecção de FPS indisponível: só funciona no Windows (ETW)";
        else if (Hub.Frames.Error != null) OvStatus.Text = $"Detecção de FPS indisponível: {Hub.Frames.Error}";
        else if (f != null) OvStatus.Text = $"Ativa · {f.ProcessName}: {f.Fps:0} FPS ({f.FrameTimeMs:0.0} ms) · 1% low {f.Low1Fps:0}";
        else OvStatus.Text = "Ativa · aguardando um jogo em primeiro plano";
    }

    // ---------------- O que mostrar ----------------

    /// <summary>Cria as caixas de seleção da aba Overlay, agrupadas por componente.</summary>
    private void BuildOverlayPicker()
    {
        OvItemsPanel.Children.Clear();
        foreach (var group in OverlayMetrics.All.GroupBy(m => m.Group))
        {
            var label = new TextBlock { Text = group.Key.ToUpperInvariant(), Margin = new Thickness(0, 10, 0, 4) };
            label.Classes.Add("label");
            OvItemsPanel.Children.Add(label);
            var wrap = new WrapPanel();
            foreach (var m in group)
            {
                var cb = new CheckBox { Content = m.Label, Tag = m.Key, IsChecked = OvShow.Contains(m.Key), Margin = new Thickness(0, 0, 18, 6) };
                cb.Click += (_, _) =>
                {
                    if (cb.IsChecked == true) OvShow.Add(m.Key); else OvShow.Remove(m.Key);
                    SaveOverlayItems();
                };
                wrap.Children.Add(cb);
            }
            OvItemsPanel.Children.Add(wrap);
        }
    }

    private void SaveOverlayItems()
    {
        Hub.Settings.OverlayItems = OverlayMetrics.All.Select(m => m.Key).Where(OvShow.Contains).ToList();
        Hub.Settings.Save();
        UpdateOverlay();
    }

    private void OvPreset_Click(object? sender, RoutedEventArgs e)
    {
        var keys = ((sender as Control)?.Tag as string) switch
        {
            "all" => OverlayMetrics.All.Select(m => m.Key).ToHashSet(),
            "min" => new HashSet<string> { "fps", "frametime", "low1" },
            _ => OverlayMetrics.Defaults(),
        };
        _ovShow = keys;
        SaveOverlayItems();
        BuildOverlayPicker();
    }

    // ---------------- Leitura dos sensores ----------------

    private static SensorRow? GpuRow(SensorType type, string name, bool startsWith = false) =>
        Hub.Gpus.Count == 0 ? null : Hub.Monitor.Rows.FirstOrDefault(r => r.Hardware == Hub.Gpus[0].Name && r.Type == type &&
                                                                         (startsWith ? r.Name.StartsWith(name) : r.Name == name) && r.RawValue != null);

    private static uint? MainGpuClock(int nvmlType, string lhmName)
    {
        var gpus = Hub.Gpus;
        if (gpus.Count > 0 && gpus[0].NvmlHandle != IntPtr.Zero && Nvml.Clock(gpus[0].NvmlHandle, nvmlType) is uint c) return c;
        return GpuRow(SensorType.Clock, lhmName)?.RawValue is float v && v > 0 ? (uint)v : null;
    }

    /// <summary>VRAM usada e total em GB: NVML quando disponível, senão LibreHardwareMonitor (MB).</summary>
    private static (double Used, double Total)? MainGpuVram()
    {
        var gpus = Hub.Gpus;
        if (gpus.Count == 0) return null;
        if (gpus[0].NvmlHandle != IntPtr.Zero && Nvml.MemoryInfo(gpus[0].NvmlHandle) is Nvml.Memory m && m.Total > 0)
            return (m.Used / 1073741824.0, m.Total / 1073741824.0);
        if (GpuRow(SensorType.SmallData, "GPU Memory Used")?.RawValue is float u && GpuRow(SensorType.SmallData, "GPU Memory Total")?.RawValue is float t && t > 0)
            return (u / 1024.0, t / 1024.0);
        return null;
    }

    /// <summary>
    /// Clock da CPU: média só dos núcleos que estão trabalhando (carga ≥ 10%), como o Gerenciador de Tarefas; se todos
    /// estiverem ociosos, usa o núcleo mais rápido. (No WPF era MainWindow.CpuClockStats, também usado pela Visão geral.)
    /// </summary>
    private static (float? Avg, float? Max) CpuClocks()
    {
        // Clocks: "Core #3", e "P-Core #3" / "E-Core #3" nos Intel híbridos. Cargas: "CPU Core #3" (sem "Thread").
        var clocks = new List<(int Index, float Mhz)>();
        var loads = new Dictionary<int, float>();
        foreach (var r in Hub.Monitor.Rows)
        {
            if (r.HardwareType != HardwareType.Cpu || r.RawValue is not float v) continue;
            if (r.Type == SensorType.Clock && v > 0 && Regex.Match(r.Name, @"^(?:[PE]-)?Core #(\d+)$") is { Success: true } mc)
                clocks.Add((int.Parse(mc.Groups[1].Value), v));
            else if (r.Type == SensorType.Load && Regex.Match(r.Name, @"^CPU Core #(\d+)$") is { Success: true } ml)
                loads[int.Parse(ml.Groups[1].Value)] = v;
        }
        if (clocks.Count == 0) return (null, null);
        float max = clocks.Max(c => c.Mhz);
        var busy = clocks.Where(c => loads.TryGetValue(c.Index, out var l) && l >= 10f).Select(c => c.Mhz).ToList();
        return (busy.Count > 0 ? busy.Average() : max, max);
    }

    /// <summary>Monta as linhas GPU / VRAM / CPU / RAM só com o que foi escolhido; linha vazia não aparece.</summary>
    private List<OverlayLine> BuildOverlayLines(FrameStats? f)
    {
        var show = OvShow;
        var s = BottleneckAnalyzer.Sample(Hub.Monitor, Hub.Gpus.FirstOrDefault(), f);
        var lines = new List<OverlayLine>();
        string T(float? v) => v is float x ? $"{x:0} °C" : "—";
        string P(double? v) => v is double x ? $"{x:0}%" : "—";
        void Line(string label, List<string> parts) { if (parts.Count > 0) lines.Add(new OverlayLine(label, string.Join("  ", parts))); }

        var gpu = new List<string>();
        if (show.Contains("gpu_load")) gpu.Add(P(s.GpuLoad));
        if (show.Contains("gpu_temp")) gpu.Add(T(s.GpuTemp));
        if (show.Contains("gpu_hotspot")) gpu.Add("HS " + T(GpuRow(SensorType.Temperature, "GPU Hot Spot")?.RawValue));
        if (show.Contains("gpu_clock")) gpu.Add(MainGpuClock(Nvml.ClockGraphics, "GPU Core") is uint c ? $"{c} MHz" : "— MHz");
        if (show.Contains("gpu_memclock")) gpu.Add(MainGpuClock(Nvml.ClockMem, "GPU Memory") is uint mc ? $"mem {mc} MHz" : "mem —");
        if (show.Contains("gpu_power")) gpu.Add(Hub.MainGpuPower() is float w ? $"{w:0} W" : "— W");
        if (show.Contains("gpu_volt")) gpu.Add(GpuRow(SensorType.Voltage, "GPU Core")?.RawValue is float v ? $"{v:0.000} V" : "— V");
        if (show.Contains("gpu_fan"))
            gpu.Add(GpuRow(SensorType.Fan, "GPU Fan", true)?.RawValue is float rpm && rpm > 0 ? $"{rpm:0} RPM"
                  : GpuRow(SensorType.Control, "GPU Fan", true)?.RawValue is float pct ? $"fan {pct:0}%" : "fan —");
        if (show.Contains("gpu_perfcap") && Hub.MainGpuPerfCap() is { Length: > 0 } cap) gpu.Add(cap);
        Line("GPU", gpu);

        var vram = new List<string>();
        var vr = MainGpuVram();
        if (show.Contains("vram_used")) vram.Add(vr is { } a ? $"{a.Used:0.0} GB" : "—");
        if (show.Contains("vram_pct")) vram.Add(P(s.VramPct));
        if (show.Contains("vram_temp")) vram.Add(T(GpuRow(SensorType.Temperature, "GPU Memory")?.RawValue));
        Line("VRAM", vram);

        var cpu = new List<string>();
        var (avg, max) = CpuClocks();
        if (show.Contains("cpu_load")) cpu.Add(P(s.CpuTotal));
        if (show.Contains("cpu_maxcore")) cpu.Add(s.CpuMaxCore is float mx ? $"núcleo {mx:0}%" : "núcleo —");
        if (show.Contains("cpu_temp")) cpu.Add(T(s.CpuTemp));
        if (show.Contains("cpu_clock")) cpu.Add(avg is float ca ? $"{ca / 1000:0.00} GHz" : "— GHz");
        if (show.Contains("cpu_clockmax")) cpu.Add(max is float cm ? $"pico {cm / 1000:0.00} GHz" : "pico —");
        if (show.Contains("cpu_power")) cpu.Add(Hub.Monitor.CpuPower is float cw && cw > 0 ? $"{cw:0} W" : "— W"); // 0 = sem leitura (precisa de administrador)
        Line("CPU", cpu);

        var ram = new List<string>();
        var (total, availB) = OperatingSystem.IsWindows() ? Optimizer.MemoryStatus() : (0L, 0L);
        if (show.Contains("ram_used")) ram.Add(total > 0 ? $"{(total - availB) / 1073741824.0:0.0} GB" : "—");
        if (show.Contains("ram_pct")) ram.Add(P(s.RamPct));
        Line("RAM", ram);
        return lines;
    }

    // ---------------- Win32 (só Windows) ----------------

    private const uint MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
