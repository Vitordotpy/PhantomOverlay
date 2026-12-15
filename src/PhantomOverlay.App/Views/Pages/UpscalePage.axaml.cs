using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using PhantomOverlay.Services;
using PhantomOverlay.Upscale;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Upscaling: liga e desliga o motor de escala por captura (UpscaleService), escolhe o jogo, o filtro (FSR 1, NIS,
/// linear), a nitidez, a geração de quadros (experimental), o monitor e o que mostrar, num perfil padrão ou próprio do
/// jogo (AppSettings.UpscaleDefault / UpscaleByGame), e mostra os números do motor ao vivo.
/// </summary>
public partial class UpscalePage : PageBase
{
    private bool _loading = true;
    private List<UpscaleWindow> _windows = new();
    private static AppSettings S => Hub.Settings;

    public UpscalePage()
    {
        InitializeComponent();
        UpscaleService.Init();
        UpscaleService.StateChanged += () => { if (IsVisible) Refresh(); };
        Hub.Tick += () => { if (IsVisible) UpdateLive(); };
        LinuxNote.IsVisible = OperatingSystem.IsLinux();
        LoadProfile();
        _loading = false;
    }

    public override void OnShown()
    {
        RefreshWindows();
        FillMonitors();
        Refresh();
    }

    public override void OnAppClosing() => UpscaleService.Shutdown();

    // ---------------- Alvo ----------------

    /// <summary>A janela que o botão liga: o jogo detectado ou a escolhida na lista.</summary>
    private UpscaleWindow? Target => RbWindow.IsChecked == true
        ? (CmbWindows.SelectedItem as ComboBoxItem)?.Tag as UpscaleWindow
        : UpscaleService.LastGame;

    /// <summary>Chave do jogo do perfil em edição (null = só o padrão).</summary>
    private string? TargetKey => UpscaleService.Running ? UpscaleService.Current?.GameKey : Target?.GameKey;

    private void RefreshWindows()
    {
        _windows = UpscaleService.VisibleWindows();
        var keep = (CmbWindows.SelectedItem as ComboBoxItem)?.Tag as UpscaleWindow;
        bool was = _loading;
        _loading = true;
        var items = _windows.Select(w => new ComboBoxItem { Content = w.Title, Tag = w }).ToList();
        CmbWindows.ItemsSource = items;
        CmbWindows.SelectedItem = items.FirstOrDefault(i => keep != null && ((UpscaleWindow)i.Tag!).Window == keep.Window) ?? items.FirstOrDefault();
        CmbWindows.PlaceholderText = items.Count == 0 ? L.T("Nenhuma janela encontrada") : null;
        _loading = was;
    }

    private void BtnRefreshWindows_Click(object? sender, RoutedEventArgs e) => RefreshWindows();

    private void Target_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || sender is RadioButton { IsChecked: false }) return;
        LoadProfile();
        Refresh();
    }

    private void CmbWindows_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (RbWindow.IsChecked != true) RbWindow.IsChecked = true;
        LoadProfile();
        Refresh();
    }

    // ---------------- Ligar e desligar ----------------

    private void BtnToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (UpscaleService.Running) UpscaleService.Stop();
        else
        {
            var t = Target;
            if (t == null)
            {
                ErrorText.Text = RbWindow.IsChecked == true
                    ? L.T("Escolha uma janela na lista.")
                    : L.T("Nenhum jogo detectado ainda: abra o jogo (ele precisa ficar em primeiro plano por um instante) ou escolha a janela na lista.");
                ErrorText.IsVisible = true;
                return;
            }
            UpscaleService.Start(t, out _);
        }
        Refresh();
    }

    // ---------------- Perfil ----------------

    /// <summary>Configuração em edição: a própria do jogo, se houver; senão a padrão.</summary>
    private UpscaleSettings Ed => S.UpscaleFor(TargetKey);

    private void LoadProfile()
    {
        bool was = _loading;
        _loading = true;
        string? key = TargetKey;
        bool own = key != null && S.UpscaleByGame.ContainsKey(key);
        ChkOwnProfile.IsEnabled = key != null;
        ChkOwnProfile.IsChecked = own;
        ChkAuto.IsEnabled = key != null;
        ChkAuto.IsChecked = key != null && S.UpscaleAutoStart.Contains(key);
        ProfileName.Text = own ? L.F("Editando: {0}", GameName(key!)) : L.T("Editando: padrão (todos os jogos)");
        var ed = Ed;
        foreach (var rb in FilterPanel.Children.OfType<RadioButton>()) rb.IsChecked = (string?)rb.Tag == ed.Filter.ToString();
        SldSharp.Value = Math.Round(Math.Clamp(ed.Sharpness, 0, 1) * 100);
        ChkFrameGen.IsChecked = ed.FrameGen == FrameGenMode.X2;
        ChkShowStats.IsChecked = ed.ShowStats;
        FillMonitors();
        UpdateTexts();
        _loading = was;
    }

    private static string GameName(string key) => GameMatcher.DisplayName(key);

    private void ChkOwnProfile_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || TargetKey is not { } key) return;
        if (ChkOwnProfile.IsChecked == true) S.UpscaleByGame[key] = S.UpscaleDefault.Clone();
        else S.UpscaleByGame.Remove(key);
        Saved();
        LoadProfile();
    }

    private void ChkAuto_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || TargetKey is not { } key) return;
        S.UpscaleAutoStart.Remove(key);
        if (ChkAuto.IsChecked == true) S.UpscaleAutoStart.Add(key);
        Saved();
    }

    private void SldSharp_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        SharpValue.Text = $"{SldSharp.Value:0}%";
        Option_Changed(sender, e);
    }

    private bool _queued;

    private void Option_Changed(object? sender, RoutedEventArgs e)
    {
        // Ao trocar de chip, o novo é marcado antes do antigo ser desmarcado: lê tudo depois que o grupo assentar.
        if (_loading || _queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(SaveOptions);
    }

    private void SaveOptions()
    {
        _queued = false;
        var ed = Ed;
        var tag = FilterPanel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;
        if (Enum.TryParse<UpscaleFilter>(tag, out var f)) ed.Filter = f;
        ed.Sharpness = Math.Round(SldSharp.Value) / 100.0;
        ed.FrameGen = ChkFrameGen.IsChecked == true ? FrameGenMode.X2 : FrameGenMode.Off;
        ed.ShowStats = ChkShowStats.IsChecked == true;
        if (CmbMonitor.SelectedItem is ComboBoxItem { Tag: int m }) ed.Monitor = m;
        Saved();
        UpdateTexts();
    }

    private DispatcherTimer? _saveTimer;

    /// <summary>Grava (agrupando mudanças seguidas) e aplica no motor, se o perfil mudado for o que está valendo.</summary>
    private void Saved()
    {
        UpscaleService.ProfileChanged();
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _saveTimer.Tick += (_, _) => { _saveTimer!.Stop(); try { S.Save(); } catch { } };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FillMonitors()
    {
        var screens = Hub.MainWindow?.Screens.All ?? (IReadOnlyList<Avalonia.Platform.Screen>)Array.Empty<Avalonia.Platform.Screen>();
        bool was = _loading;
        _loading = true;
        var items = new List<ComboBoxItem> { new() { Content = L.T("O monitor onde está o jogo"), Tag = -1 } };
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
        CmbMonitor.SelectedItem = items.FirstOrDefault(x => (int)x.Tag! == Ed.Monitor) ?? items[0];
        _loading = was;
    }

    private void UpdateTexts()
    {
        var f = Ed.Filter;
        FilterHint.Text = f switch
        {
            UpscaleFilter.Fsr => L.T("AMD FidelityFX Super Resolution 1: escala que respeita as bordas, seguida de nitidez adaptativa (RCAS). O melhor para a maioria dos jogos."),
            UpscaleFilter.Nis => L.T("NVIDIA Image Scaling: escala com filtros direcionais e nitidez embutida. Bom em texturas finas; um pouco mais pesado."),
            _ => L.T("Bilinear simples: o mais leve e o mais suave (a nitidez não se aplica)."),
        };
        SldSharp.IsEnabled = f != UpscaleFilter.Linear;
        SharpValue.Text = $"{SldSharp.Value:0}%";
    }

    // ---------------- Estado ----------------

    private void Refresh()
    {
        bool supported = UpscaleService.IsSupported(out var reason);
        bool running = UpscaleService.Running;
        EngineName.Text = UpscaleService.Engine != null ? L.F("Motor: {0}", UpscaleService.Engine.Name) : "";
        EngineReason.Text = reason ?? "";
        EngineReason.IsVisible = !string.IsNullOrEmpty(reason);
        EngineReason.Foreground = supported ? (IBrush)Brush.Parse("#FFC24B") : Brush.Parse("#FF5A5A");
        HotkeyWarn.IsVisible = UpscaleService.HotkeyTaken;
        ErrorText.Text = UpscaleService.LastError ?? "";
        ErrorText.IsVisible = !running && !string.IsNullOrEmpty(UpscaleService.LastError);
        BtnToggle.IsEnabled = supported;
        ToggleText.Text = running ? L.T("DESLIGAR") : L.T("LIGAR");
        ToggleIcon.Kind = running ? MaterialIconKind.Stop : MaterialIconKind.Play;
        StatusDot.Fill = Brush.Parse(running ? "#3DDC84" : supported ? "#6B6B6B" : "#FF5A5A");
        StatusText.Text = !supported ? L.T("Indisponível nesta sessão")
            : running ? L.F("Ligado em {0}", UpscaleService.Current?.Title ?? "")
            : L.T("Desligado");
        var g = UpscaleService.LastGame;
        DetectedGame.Text = g != null ? g.Title + (g.GameKey != null && !g.GameKey.StartsWith("exe:") ? " · " + GameName(g.GameKey) : "")
                                      : L.T("Nenhum jogo detectado ainda (abra o jogo e deixe ele em primeiro plano).");
        if (!_loading) LoadProfile();
        UpdateLive();
    }

    private void UpdateLive()
    {
        var st = UpscaleService.Stats;
        if (st == null)
        {
            StatCapture.Text = StatOutput.Text = StatGpu.Text = StatLatency.Text = StatRes.Text = "—";
            if (StatusText.Text != null && UpscaleService.Running != (ToggleText.Text == L.T("DESLIGAR"))) Refresh();
            return;
        }
        var inv = CultureInfo.CurrentCulture;
        StatCapture.Text = st.CaptureFps.ToString("0", inv);
        StatOutput.Text = st.OutputFps.ToString("0", inv);
        StatGpu.Text = st.GpuMs.ToString("0.00", inv);
        StatLatency.Text = st.LatencyMs.ToString("0.0", inv);
        StatRes.Text = $"{st.SourceWidth}×{st.SourceHeight} → {st.OutputWidth}×{st.OutputHeight}";
    }
}
