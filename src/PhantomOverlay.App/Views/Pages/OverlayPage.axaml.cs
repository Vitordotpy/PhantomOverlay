using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LibreHardwareMonitor.Hardware;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Overlay: liga/desliga o OSD sobre o jogo (também pelo atalho global Ctrl+Shift+O), quando ele aparece, posição livre
/// (miniatura do monitor ou arrastando na própria tela), monitor, tamanho (fixo ou pela resolução), fundo, disposição,
/// cores com limites e o que mostrar. A janela em si é Views/OverlayWindow; o desenho é Views/OverlayView
/// (o mesmo da pré-visualização).
/// </summary>
public partial class OverlayPage : PageBase
{
    private const int HotkeyId = 0x5245; // "RE"
    private const uint WM_HOTKEY = 0x0312;

    private OverlayWindow? _overlay;
    private DispatcherTimer? _overlayTimer;
    private bool _loading = true, _queued;
    private IntPtr _hotkeyHwnd;

    private HashSet<string>? _ovShow;
    private HashSet<string> OvShow => _ovShow ??= Hub.Settings.OverlayItems is { } l ? l.ToHashSet() : OverlayMetrics.Defaults();

    private static AppSettings S => Hub.Settings;

    public OverlayPage()
    {
        InitializeComponent();

        LoadOptions();
        BuildOverlayPicker();
        BuildRules();
        WireOptions();
        _loading = false;

        Hub.GpusLoaded += InitOverlay;
        if (Hub.GpusReady) InitOverlay();

        // Um relógio só: atualiza o overlay e a pré-visualização (esta só com a tela aberta).
        _overlayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _overlayTimer.Tick += (_, _) => UpdateOverlay();
        _overlayTimer.Start();

        if (OperatingSystem.IsWindows())
        {
            Hub.WndProc += HotkeyHook;
            // A MainWindow ainda está sendo construída: registra o atalho logo depois (ou quando ela abrir).
            Dispatcher.UIThread.Post(RegisterOverlayHotkey);
            if (Hub.MainWindow != null) Hub.MainWindow.Opened += (_, _) => RegisterOverlayHotkey();
        }
    }

    private void InitOverlay() => UpdateOverlayStatus(null);

    public override void OnShown()
    {
        if (_rulesFahrenheit != Units.Fahrenheit) // a unidade mudou em Configurações: refaz a tabela de limites
        {
            bool was = _loading;
            _loading = true;
            BuildRules();
            _loading = was;
        }
        FillMonitors();
        UpdatePad();
        UpdateOverlay();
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

    // ---------------- Liga/desliga e quando aparece ----------------

    private void ChkOverlay_Changed(object? sender, RoutedEventArgs e)
    {
        if (ChkOverlay.IsChecked != true && _overlay?.Editing == true) SetEditMode(false);
        UpdateOverlay();
    }

    private OverlayWindow EnsureWindow()
    {
        if (_overlay != null) return _overlay;
        _overlay = new OverlayWindow();
        _overlay.ApplySettings();
        _overlay.PositionPicked += (fx, fy, monitor) =>
        {
            S.OverlayPosX = fx; S.OverlayPosY = fy;
            if (S.OverlayMonitor >= 0 && monitor >= 0) S.OverlayMonitor = monitor; // monitor fixo: segue para onde foi arrastado
            SaveSoon();
            UpdatePad();
        };
        _overlay.EditFinished += () => SetEditMode(false);
        return _overlay;
    }

    /// <summary>O overlay deve estar na tela agora? (interruptor, modo "quando aparece", pausas de benchmark, posicionamento)</summary>
    private bool ShouldShow(FrameStats? f)
    {
        if (_overlay?.Editing == true) return true;
        if (ChkOverlay.IsChecked != true || Hub.OverlayPaused) return false;
        return S.OverlayShowMode switch
        {
            "games" => f != null,
            "nodesktop" => !OverlayWindow.IsDesktopForeground(),
            _ => true,
        };
    }

    private void UpdateOverlay()
    {
        bool want = ChkOverlay.IsChecked == true || _overlay?.Editing == true;
        if (!want && !IsVisible) { _overlay?.Hide(); return; }

        var f = OperatingSystem.IsWindows() ? Hub.Frames.GetForegroundStats() : null;
        var lines = BuildOverlayLines(f);
        string? extra = OvShow.Contains("clock") ? DateTime.Now.ToString("HH:mm") : null;

        if (ShouldShow(f))
        {
            var w = EnsureWindow();
            if (!w.IsVisible) w.Show();
            w.Update(f, lines, OvShow, extra);
            w.KeepOnTop(); // o jogo pode ter passado na frente (janela sem borda "sempre no topo")
        }
        else _overlay?.Hide();

        if (IsVisible)
        {
            Preview.Update(f, lines, OvShow, extra);
            UpdateOverlayStatus(f);
            UpdatePad();
        }
    }

    private void UpdateOverlayStatus(FrameStats? f)
    {
        if (!OperatingSystem.IsWindows()) OvStatus.Text = L.T("Detecção de FPS indisponível: só funciona no Windows (ETW)");
        else if (Hub.Frames.Error != null) OvStatus.Text = L.F("Detecção de FPS indisponível: {0}", Hub.Frames.Error);
        else if (f != null) OvStatus.Text = L.F("Ativa · {0}: {1:0} FPS ({2:0.0} ms) · 1% low {3:0}", f.ProcessName, f.Fps, f.FrameTimeMs, f.Low1Fps);
        else OvStatus.Text = L.T("Ativa · aguardando um jogo em primeiro plano");
    }

    // ---------------- Opções ----------------

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private static void Check(Panel panel, string tag)
    {
        foreach (var rb in panel.Children.OfType<RadioButton>()) rb.IsChecked = (string?)rb.Tag == tag;
    }

    private static Color ParseColor(string hex, string fallback)
    {
        try { return Color.Parse(hex); } catch { return Color.Parse(fallback); }
    }

    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private void LoadOptions()
    {
        _loading = true;
        Check(ShowModePanel, S.OverlayShowMode);
        Check(LayoutPanel, S.OverlayHorizontal ? "h" : "v");
        SldScale.Value = Math.Round(S.OverlayScale * 100);
        ChkAutoScale.IsChecked = S.OverlayAutoScale;
        SldOpacity.Value = S.OverlayOpacity;
        SldTextSize.Value = S.OverlayTextSize;
        SldFpsSize.Value = S.OverlayFpsSize;
        ChkColorize.IsChecked = S.OverlayColorize;
        PickLabel.Color = ParseColor(S.OverlayLabelColor, "#8C8C8C");
        PickValue.Color = ParseColor(S.OverlayValueColor, "#F5F5F5");
        PickWarn.Color = ParseColor(S.OverlayWarnColor, "#FFC24B");
        PickCrit.Color = ParseColor(S.OverlayCritColor, "#FF5A5A");
        FillMonitors();
        UpdateTexts();
        _loading = false;
    }

    private void WireOptions()
    {
        foreach (var rb in ShowModePanel.Children.OfType<RadioButton>().Concat(LayoutPanel.Children.OfType<RadioButton>()))
            rb.IsCheckedChanged += (_, _) => QueueSave();
        SldScale.ValueChanged += (_, _) => QueueSave();
        SldOpacity.ValueChanged += (_, _) => QueueSave();
        SldTextSize.ValueChanged += (_, _) => QueueSave();
        SldFpsSize.ValueChanged += (_, _) => QueueSave();
        ChkAutoScale.IsCheckedChanged += (_, _) => QueueSave();
        ChkColorize.IsCheckedChanged += (_, _) => QueueSave();
        CmbMonitor.SelectionChanged += (_, _) => QueueSave();
        foreach (var p in new[] { PickLabel, PickValue, PickWarn, PickCrit })
            p.ColorChanged += (_, _) => QueueSave();

        Pad.Dragging += (fx, fy) =>
        {
            S.OverlayPosX = fx; S.OverlayPosY = fy;
            _overlay?.Reposition();
        };
        Pad.Picked += (fx, fy) => { S.OverlayPosX = fx; S.OverlayPosY = fy; SaveSoon(); };
    }

    private void QueueSave()
    {
        // Ao trocar de chip, o novo é marcado antes do antigo ser desmarcado: lê tudo depois que o grupo assentar.
        if (_loading || _queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(SaveOptions);
    }

    private void BtnFontReset_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        SldTextSize.Value = 12;
        SldFpsSize.Value = 24;
    }

    private void SaveOptions()
    {
        _queued = false;
        S.OverlayShowMode = CheckedTag(ShowModePanel) ?? "always";
        S.OverlayHorizontal = CheckedTag(LayoutPanel) == "h";
        S.OverlayScale = Math.Round(SldScale.Value) / 100.0;
        S.OverlayAutoScale = ChkAutoScale.IsChecked == true;
        S.OverlayOpacity = (int)Math.Round(SldOpacity.Value);
        S.OverlayTextSize = Math.Round(SldTextSize.Value);
        S.OverlayFpsSize = Math.Round(SldFpsSize.Value);
        S.OverlayColorize = ChkColorize.IsChecked == true;
        S.OverlayLabelColor = Hex(PickLabel.Color);
        S.OverlayValueColor = Hex(PickValue.Color);
        S.OverlayWarnColor = Hex(PickWarn.Color);
        S.OverlayCritColor = Hex(PickCrit.Color);
        if (CmbMonitor.SelectedItem is ComboBoxItem { Tag: int mon }) S.OverlayMonitor = mon;
        SaveSoon();
        ApplyStyle();
    }

    private void ApplyStyle()
    {
        UpdateTexts();
        Preview.ApplyStyle(S);
        _overlay?.ApplySettings();
        UpdatePad();
        UpdateOverlay();
    }

    private void UpdateTexts()
    {
        ScaleText.Text = S.OverlayAutoScale ? L.F("{0:0}% × resolução", S.OverlayScale * 100) : $"{S.OverlayScale * 100:0}%";
        TextSizeText.Text = $"{S.OverlayTextSize:0} pt";
        FpsSizeText.Text = $"{S.OverlayFpsSize:0} pt";
        OpacityText.Text = S.OverlayOpacity == 0 ? L.T("sem fundo") : $"{S.OverlayOpacity}%";
        ShowModeHint.Text = S.OverlayShowMode switch
        {
            "games" => OperatingSystem.IsWindows()
                ? L.T("Aparece só quando um jogo (ou outro programa que desenha quadros) está em primeiro plano.")
                : L.T("Fora do Windows não há detecção de jogo: com esta opção o overlay não aparece."),
            "nodesktop" => OperatingSystem.IsWindows()
                ? L.T("Some quando você clica na área de trabalho ou na barra de tarefas; volta ao abrir qualquer janela.")
                : L.T("Fora do Windows o overlay não detecta a área de trabalho e fica sempre visível."),
            _ => L.T("Fica na tela o tempo todo enquanto estiver ligado."),
        };
    }

    // Várias mudanças seguidas (arrastar slider, escolher cor) viram uma gravação só.
    private DispatcherTimer? _saveTimer;
    private void SaveSoon()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _saveTimer.Tick += (_, _) => { _saveTimer!.Stop(); try { S.Save(); } catch { } };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // ---------------- Monitor e miniatura da posição ----------------

    private Avalonia.Controls.Screens? Screens => TopLevel.GetTopLevel(this)?.Screens ?? Hub.MainWindow?.Screens;

    private void FillMonitors()
    {
        var screens = Screens?.All ?? (IReadOnlyList<Avalonia.Platform.Screen>)Array.Empty<Avalonia.Platform.Screen>();
        bool was = _loading;
        _loading = true;
        var items = new List<ComboBoxItem> { new() { Content = L.T("Segue o monitor do jogo"), Tag = -1 } };
        for (int i = 0; i < screens.Count; i++)
        {
            var sc = screens[i];
            string name = string.IsNullOrWhiteSpace(sc.DisplayName) ? L.F("Monitor {0}", i + 1) : L.F("Monitor {0} · {1}", i + 1, sc.DisplayName);
            string text = sc.IsPrimary
                ? L.F("{0} ({1}×{2}, principal)", name, sc.Bounds.Width, sc.Bounds.Height)
                : $"{name} ({sc.Bounds.Width}×{sc.Bounds.Height})";
            items.Add(new ComboBoxItem { Content = text, Tag = i });
        }
        CmbMonitor.ItemsSource = items;
        CmbMonitor.SelectedItem = items.FirstOrDefault(x => (int)x.Tag! == S.OverlayMonitor) ?? items[0];
        _loading = was;
    }

    /// <summary>Tela mostrada na miniatura: a fixa escolhida, ou a principal.</summary>
    private Avalonia.Platform.Screen? PadScreen()
    {
        var all = Screens?.All;
        if (all == null || all.Count == 0) return null;
        return S.OverlayMonitor >= 0 && S.OverlayMonitor < all.Count ? all[S.OverlayMonitor] : Screens!.Primary ?? all[0];
    }

    private void UpdatePad()
    {
        var (fx, fy) = OverlayWindow.Fractions(S);
        Pad.PosX = fx; Pad.PosY = fy;
        var sc = PadScreen();
        if (sc == null) return;
        var b = sc.Bounds;
        Pad.Aspect = b.Width / (double)Math.Max(1, b.Height);
        Pad.Caption = $"{b.Width}×{b.Height}";
        // Tamanho do overlay na tela: o desenho (em DIPs) × escala efetiva × DPI do monitor, em pixels físicos.
        double eff = OverlayWindow.EffectiveScale(S, b.Height, sc.Scaling);
        var size = Preview.Bounds.Size;
        if (size.Width > 0)
            Pad.BoxFraction = new Size(size.Width * eff * sc.Scaling / b.Width, size.Height * eff * sc.Scaling / b.Height);
        // Prévia no tamanho real (limitada para caber no cartão).
        double pv = Math.Min(eff * sc.Scaling / Math.Max(0.5, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1), 1.6);
        PreviewScale.LayoutTransform = new ScaleTransform(pv, pv);
    }

    private void Snap_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string tag) return;
        var parts = tag.Split(',');
        S.OverlayPosX = double.Parse(parts[0], CultureInfo.InvariantCulture);
        S.OverlayPosY = double.Parse(parts[1], CultureInfo.InvariantCulture);
        SaveSoon();
        UpdatePad();
        _overlay?.Reposition();
    }

    // ---------------- Posicionar arrastando na própria tela ----------------

    private void BtnEditOnScreen_Click(object? sender, RoutedEventArgs e) => SetEditMode(_overlay?.Editing != true);

    private void SetEditMode(bool on)
    {
        var w = EnsureWindow();
        w.SetEditMode(on);
        EditOnScreenText.Text = on ? L.T("CONCLUIR") : L.T("POSICIONAR NA TELA");
        EditHint.IsVisible = on;
        UpdateOverlay();
        if (on) { w.Show(); w.Reposition(); }
    }

    // ---------------- Cores e limites por item ----------------

    private bool _rulesFahrenheit;

    private void BuildRules()
    {
        _rulesFahrenheit = Units.Fahrenheit;
        RulesPanel.Children.Clear();
        foreach (var info in OverlayMetrics.Rules)
        {
            S.OverlayRules.TryGetValue(info.Key, out var rule);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,Auto,24,Auto,24,Auto,*"), Margin = new Thickness(0, 3) };

            row.Children.Add(new TextBlock { Text = OverlayMetrics.LabelOf(info.Key), VerticalAlignment = VerticalAlignment.Center });

            var picker = new ColorPicker { IsAlphaEnabled = false, Width = 70, HorizontalAlignment = HorizontalAlignment.Left };
            picker.Classes.Add("nopersist");
            picker.Color = ParseColor(rule?.Color ?? S.OverlayValueColor, "#F5F5F5");
            ToolTip.SetTip(picker, L.T("Cor normal deste item"));
            picker.ColorChanged += (_, e) =>
            {
                if (_loading) return;
                Rule(info).Color = Hex(e.NewColor);
                RulesChanged();
            };
            Grid.SetColumn(picker, 1);
            row.Children.Add(picker);

            string op = info.LowerIsWorse ? "≤" : "≥";
            // Limites de temperatura ficam guardados em °C; aqui aparecem (e são digitados) na unidade escolhida.
            bool temp = info.Unit == "°C";
            NumericUpDown Limit(double? value, Action<double?> set)
            {
                double? shown = value is double c && temp ? Math.Round(Units.Temp(c), 1) : value;
                var n = new NumericUpDown { Value = shown is double v ? (decimal)v : null, Watermark = L.T("sem"), VerticalAlignment = VerticalAlignment.Center };
                n.Classes.Add("limit");
                n.Classes.Add("nopersist");
                n.ValueChanged += (_, _) =>
                {
                    if (_loading) return;
                    set(n.Value is decimal d ? (temp ? Math.Round(Units.ToCelsius((double)d), 2) : (double)d) : null);
                    RulesChanged();
                };
                return n;
            }
            var warn = Limit(rule != null ? rule.Warn : info.Warn, v => Rule(info).Warn = v);
            var crit = Limit(rule != null ? rule.Crit : info.Crit, v => Rule(info).Crit = v);
            var warnBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = op, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeService.Brush("Muted") }, warn } };
            var critBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = op, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeService.Brush("Muted") }, crit } };
            Grid.SetColumn(warnBox, 3); Grid.SetColumn(critBox, 5);
            row.Children.Add(warnBox); row.Children.Add(critBox);

            var unit = new TextBlock { Text = OverlayMetrics.ShownUnit(info), Foreground = ThemeService.Brush("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            Grid.SetColumn(unit, 6);
            row.Children.Add(unit);
            RulesPanel.Children.Add(row);
        }
    }

    /// <summary>Regra do usuário para o item (criada com os limites sugeridos na primeira mudança).</summary>
    private static OverlayColorRule Rule(OverlayRuleInfo info)
    {
        if (!S.OverlayRules.TryGetValue(info.Key, out var r))
            S.OverlayRules[info.Key] = r = new OverlayColorRule { Warn = info.Warn, Crit = info.Crit };
        return r;
    }

    private void RulesChanged()
    {
        SaveSoon();
        Preview.ApplyStyle(S);
        _overlay?.ApplySettings();
        UpdateOverlay();
    }

    private void ResetColors_Click(object? sender, RoutedEventArgs e)
    {
        S.OverlayRules.Clear();
        S.OverlayColorize = true;
        S.OverlayLabelColor = "#8C8C8C"; S.OverlayValueColor = "#F5F5F5";
        S.OverlayWarnColor = "#FFC24B"; S.OverlayCritColor = "#FF5A5A";
        LoadOptions();
        _loading = true;
        BuildRules();
        _loading = false;
        SaveSoon();
        ApplyStyle();
    }

    // ---------------- O que mostrar ----------------

    /// <summary>Cria as caixas de seleção da aba Overlay, agrupadas por componente.</summary>
    private void BuildOverlayPicker()
    {
        OvItemsPanel.Children.Clear();
        foreach (var group in OverlayMetrics.All.GroupBy(m => m.Group))
        {
            var label = new TextBlock { Text = L.T(group.Key).ToUpperInvariant(), Margin = new Thickness(0, 10, 0, 4) };
            label.Classes.Add("label");
            OvItemsPanel.Children.Add(label);
            var wrap = new WrapPanel();
            foreach (var m in group)
            {
                var cb = new CheckBox { Content = L.T(m.Label), Tag = m.Key, IsChecked = OvShow.Contains(m.Key), Margin = new Thickness(0, 0, 18, 6) };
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

    /// <summary>Monta as linhas GPU / VRAM / CPU / RAM só com o que foi escolhido; linha vazia não aparece.
    /// Cada valor leva a chave e o número, para o overlay colorir pelos limites.</summary>
    private List<OverlayLine> BuildOverlayLines(FrameStats? f)
    {
        var show = OvShow;
        var s = BottleneckAnalyzer.Sample(Hub.Monitor, Hub.Gpus.FirstOrDefault(), f);
        var lines = new List<OverlayLine>();
        // Temperaturas: texto na unidade escolhida; o valor (para as cores) continua em °C, como os limites.
        OverlaySegment T(string k, float? v) => new(k, v is float x ? Units.FormatTemp(x, "0") : "—", v);
        OverlaySegment P(string k, double? v) => new(k, v is double x ? $"{x:0}%" : "—", v);
        OverlaySegment Seg(string k, string text, double? v = null) => new(k, text, v);
        void Line(string label, List<OverlaySegment> parts) { if (parts.Count > 0) lines.Add(new OverlayLine(label, parts)); }

        var gpu = new List<OverlaySegment>();
        if (show.Contains("gpu_load")) gpu.Add(P("gpu_load", s.GpuLoad));
        if (show.Contains("gpu_temp")) gpu.Add(T("gpu_temp", s.GpuTemp));
        if (show.Contains("gpu_hotspot"))
        {
            var hs = GpuRow(SensorType.Temperature, "GPU Hot Spot")?.RawValue;
            gpu.Add(Seg("gpu_hotspot", "HS " + (hs is float h ? Units.FormatTemp(h, "0") : "—"), hs));
        }
        if (show.Contains("gpu_clock")) { var c = MainGpuClock(Nvml.ClockGraphics, "GPU Core"); gpu.Add(Seg("gpu_clock", c is uint cc ? $"{cc} MHz" : "— MHz", c)); }
        if (show.Contains("gpu_memclock")) { var mc = MainGpuClock(Nvml.ClockMem, "GPU Memory"); gpu.Add(Seg("gpu_memclock", mc is uint m ? $"mem {m} MHz" : "mem —", mc)); }
        if (show.Contains("gpu_power")) { var w = Hub.MainGpuPower(); gpu.Add(Seg("gpu_power", w is float ww ? $"{ww:0} W" : "— W", w)); }
        if (show.Contains("gpu_volt")) gpu.Add(Seg("gpu_volt", GpuRow(SensorType.Voltage, "GPU Core")?.RawValue is float v ? $"{v:0.000} V" : "— V"));
        if (show.Contains("gpu_fan"))
            gpu.Add(GpuRow(SensorType.Fan, "GPU Fan", true)?.RawValue is float rpm && rpm > 0 ? Seg("gpu_fan", $"{rpm:0} RPM", rpm)
                  : GpuRow(SensorType.Control, "GPU Fan", true)?.RawValue is float pct ? Seg("gpu_fan", $"fan {pct:0}%", pct) : Seg("gpu_fan", "fan —"));
        if (show.Contains("gpu_perfcap") && Hub.MainGpuPerfCap() is { Length: > 0 } cap) gpu.Add(Seg("gpu_perfcap", cap));
        Line("GPU", gpu);

        var vram = new List<OverlaySegment>();
        var vr = MainGpuVram();
        if (show.Contains("vram_used")) vram.Add(Seg("vram_used", vr is { } a ? $"{a.Used:0.0} GB" : "—", vr?.Used));
        if (show.Contains("vram_pct")) vram.Add(P("vram_pct", s.VramPct));
        if (show.Contains("vram_temp")) vram.Add(T("vram_temp", GpuRow(SensorType.Temperature, "GPU Memory")?.RawValue));
        Line("VRAM", vram);

        var cpu = new List<OverlaySegment>();
        var (avg, max) = CpuClocks();
        if (show.Contains("cpu_load")) cpu.Add(P("cpu_load", s.CpuTotal));
        if (show.Contains("cpu_maxcore")) cpu.Add(Seg("cpu_maxcore", s.CpuMaxCore is float mx ? L.F("núcleo {0:0}%", mx) : L.T("núcleo —"), s.CpuMaxCore));
        if (show.Contains("cpu_temp")) cpu.Add(T("cpu_temp", s.CpuTemp));
        if (show.Contains("cpu_clock")) cpu.Add(Seg("cpu_clock", avg is float ca ? $"{ca / 1000:0.00} GHz" : "— GHz", avg / 1000));
        if (show.Contains("cpu_clockmax")) cpu.Add(Seg("cpu_clockmax", max is float cm ? L.F("pico {0:0.00} GHz", cm / 1000) : L.T("pico —"), max / 1000));
        if (show.Contains("cpu_power"))
        {
            float? cw = Hub.Monitor.CpuPower is float p && p > 0 ? p : null; // 0 = sem leitura (precisa de administrador)
            cpu.Add(Seg("cpu_power", cw is float x ? $"{x:0} W" : "— W", cw));
        }
        Line("CPU", cpu);

        var ram = new List<OverlaySegment>();
        var (total, availB) = OperatingSystem.IsWindows() ? Optimizer.MemoryStatus() : (0L, 0L);
        if (show.Contains("ram_used")) ram.Add(Seg("ram_used", total > 0 ? $"{(total - availB) / 1073741824.0:0.0} GB" : "—"));
        if (show.Contains("ram_pct")) ram.Add(P("ram_pct", s.RamPct));
        Line("RAM", ram);
        return lines;
    }

    // ---------------- Win32 (só Windows) ----------------

    private const uint MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
