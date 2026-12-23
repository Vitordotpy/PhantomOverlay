using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using Material.Icons.Avalonia;
using PhantomOverlay.Services;
using PhantomOverlay.Soundpad;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Soundpad: liga e desliga o motor (SoundpadService), escolhe microfone, cabo virtual e fone, e cuida da lista de sons
/// com nome, tecla global e volume de cada um.
/// </summary>
public partial class SoundpadPage : PageBase
{
    private const string CableSite = "https://vb-audio.com/Cable/";
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#FFC24B"));

    /// <summary>Controles de uma linha que mudam com o estado.</summary>
    private sealed record Row(SoundpadSound Sound, MaterialIcon PlayIcon, Button KeyButton);

    private readonly List<Row> _rows = new();
    private readonly DispatcherTimer _meter = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly Button _stopKeyButton;
    private SoundpadDevices? _devices;
    private bool _loading = true, _reading;
    private int _tick;

    // Tecla sendo escolhida: o botão clicado, quem recebe a tecla e o som (ou as configurações, para "parar todos").
    private Button? _recButton;
    private Action<string?>? _recSet;
    private object? _recOwner;

    private static SoundpadSettings S => Hub.Settings.Soundpad;

    public SoundpadPage()
    {
        InitializeComponent();
        SldMic.Value = S.MicVolume;
        SldSound.Value = S.SoundVolume;
        SldMonitor.Value = S.MonitorVolume;
        ChkOne.IsChecked = S.OneAtATime;
        ChkAgain.IsChecked = S.PressAgainStops;
        CablePanel.IsVisible = OperatingSystem.IsWindows();
        _stopKeyButton = KeyButton(() => S.StopKey, k => S.StopKey = k, S);
        ToolTip.SetTip(_stopKeyButton, L.T("Tecla que para todos os sons"));
        StopKeyHost.Content = _stopKeyButton;
        BuildRows();
        ShowVolumes();
        _loading = false;

        SoundpadService.StateChanged += () => { if (IsVisible) Refresh(); };
        SoundpadService.Problem += ShowProblem;
        // A lista de dispositivos acompanha o que é ligado e desligado enquanto a tela está aberta.
        Hub.Tick += () => { if (IsVisible && OperatingSystem.IsWindows() && ++_tick % 5 == 0) _ = ReadDevices(); };
        _meter.Tick += (_, _) =>
        {
            if (!IsVisible) { _meter.Stop(); return; }
            double peak = SoundpadService.Engine?.TakeMicPeak() ?? 0;
            MicMeter.Value = Math.Max(peak, MicMeter.Value * 0.85);
        };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && !IsVisible) EndRecording(); };
    }

    public override void OnShown()
    {
        Refresh();
        _meter.Start();
        _ = ReadDevices();
    }

    // ---------------- Dispositivos ----------------

    private async Task ReadDevices()
    {
        if (_reading || CmbMic.IsDropDownOpen || CmbCable.IsDropDownOpen || CmbMonitor.IsDropDownOpen) return;
        _reading = true;
        try
        {
            var d = await SoundpadService.ReadDevices();
            if (_devices is { } o && o.Error == d.Error && o.Inputs.SequenceEqual(d.Inputs) && o.Outputs.SequenceEqual(d.Outputs) && o.Cables.SequenceEqual(d.Cables)) return;
            _devices = d;
            FillDevices();
        }
        finally { _reading = false; }
        Refresh();
    }

    private void FillDevices()
    {
        if (_devices is not { } d) return;
        bool was = _loading;
        _loading = true;
        string? cable = CurrentCable?.Output.Group;
        Fill(CmbMic, d.Inputs.Where(x => x.Group != cable), S.MicId, (null, L.T("Padrão do sistema")), ("", L.T("Nenhum (só os sons)")));
        Fill(CmbMonitor, d.Outputs.Where(x => x.Group != cable), S.MonitorId, (null, L.T("Padrão do sistema")), ("", L.T("Não ouvir")));
        Fill(CmbCable, d.Cables.Select(c => c.Output), CurrentCable?.Output.Id);
        CmbCable.PlaceholderText = L.T("Nenhum cabo encontrado");
        _loading = was;
    }

    private static void Fill(ComboBox box, IEnumerable<AudioDevice> devices, string? selected, params (string? Id, string Name)[] first)
    {
        var items = first.Select(f => new ComboBoxItem { Content = f.Name, Tag = f.Id })
            .Concat(devices.Select(d => new ComboBoxItem { Content = d.Name, Tag = d.Id })).ToList();
        // Escolhido, mas desconectado: continua na lista, para não perder a escolha.
        if (!string.IsNullOrEmpty(selected) && items.All(i => i.Tag as string != selected))
            items.Add(new ComboBoxItem { Content = L.T("Dispositivo desconectado"), Tag = selected });
        box.ItemsSource = items;
        box.SelectedItem = items.FirstOrDefault(i => i.Tag as string == selected);
    }

    /// <summary>Cabo em uso: o escolhido ou o primeiro encontrado (o mesmo critério do motor).</summary>
    private VirtualCable? CurrentCable => _devices?.Cables is { } c ? c.FirstOrDefault(x => x.Output.Id == S.CableId) ?? c.FirstOrDefault() : null;

    private void Device_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || (sender as ComboBox)?.SelectedItem is not ComboBoxItem { Tag: var tag }) return;
        string? id = tag as string;
        if (sender == CmbMic) S.MicId = id;
        else if (sender == CmbMonitor) S.MonitorId = id;
        else S.CableId = id;
        SoundpadService.Save();
        if (sender == CmbCable) FillDevices();
        Refresh();
        _ = SoundpadService.ApplyDevices();
    }

    private void BtnRefresh_Click(object? sender, RoutedEventArgs e) => _ = ReadDevices();
    private void BtnCableSite_Click(object? sender, RoutedEventArgs e) => Dialogs.OpenUrl(CableSite);

    // ---------------- Estado ----------------

    private void BtnToggle_Click(object? sender, RoutedEventArgs e)
    {
        ShowProblem(null);
        SoundpadService.SetOn(!SoundpadService.On);
    }

    private void Refresh()
    {
        bool on = SoundpadService.On;
        var cable = CurrentCable;
        var eng = SoundpadService.Engine;
        bool known = _devices != null;

        SetupCard.IsVisible = OperatingSystem.IsWindows() && known && cable == null;
        UsePanel.IsVisible = cable != null;
        CableMic.Text = cable?.MicName ?? "";

        var errors = new List<string>();
        if (_devices?.Error is { } de) errors.Add(de);
        else if (on && eng != null)
        {
            if (eng.CableError is { } ce) errors.Add(ce);
            if (eng.MicError is { } me) errors.Add(L.F("Microfone: {0}", me));
            if (eng.MonitorError is { } oe) errors.Add(L.F("Saída para ouvir: {0}", oe));
        }
        ErrorText.Text = string.Join("\n", errors);
        ErrorText.IsVisible = errors.Count > 0;

        bool ok = on && eng?.CableOpen == true;
        StatusText.Text = !SoundpadService.Supported ? L.T("Indisponível neste sistema") : ok ? L.T("Ligado") : on ? L.T("Ligando...") : L.T("Desligado");
        StatusDot.Fill = new SolidColorBrush(Color.Parse(ok ? "#4ADE80" : on ? "#FFC24B" : "#6B6B6B"));
        ToggleText.Text = on ? L.T("DESLIGAR") : L.T("LIGAR");
        ToggleIcon.Kind = on ? MaterialIconKind.Stop : MaterialIconKind.Play;
        BtnToggle.IsEnabled = on || (SoundpadService.Supported && cable != null);
        if (!on) MicMeter.Value = 0;

        BtnStopAll.IsEnabled = eng?.AnyPlaying == true;
        EmptyText.IsVisible = S.Sounds.Count == 0;
        foreach (var r in _rows)
        {
            r.PlayIcon.Kind = SoundpadService.IsPlaying(r.Sound) ? MaterialIconKind.Stop : MaterialIconKind.Play;
            ShowKey(r.KeyButton, r.Sound.Key);
        }
        ShowKey(_stopKeyButton, S.StopKey);
    }

    private void ShowProblem(string? text)
    {
        ProblemText.Text = text ?? "";
        ProblemText.IsVisible = !string.IsNullOrEmpty(text);
    }

    // ---------------- Volumes e opções ----------------

    private void Volume_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        S.MicVolume = Math.Round(SldMic.Value);
        S.SoundVolume = Math.Round(SldSound.Value);
        S.MonitorVolume = Math.Round(SldMonitor.Value);
        ShowVolumes();
        SoundpadService.ApplyVolumes();
        SaveSoon();
    }

    private void ShowVolumes()
    {
        MicVolText.Text = $"{S.MicVolume:0}%";
        SoundVolText.Text = $"{S.SoundVolume:0}%";
        MonVolText.Text = $"{S.MonitorVolume:0}%";
    }

    private void Option_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.OneAtATime = ChkOne.IsChecked == true;
        S.PressAgainStops = ChkAgain.IsChecked == true;
        SoundpadService.Save();
    }

    // ---------------- Lista de sons ----------------

    private async void BtnAdd_Click(object? sender, RoutedEventArgs e)
    {
        var files = await Dialogs.OpenFiles(L.T("Escolha os sons"), (L.T("Áudio"), SoundClip.Extensions.Select(x => "*." + x).ToArray()));
        if (files.Count == 0) return;
        BtnAdd.IsEnabled = false;
        ShowProblem(null);
        try
        {
            var bad = await SoundpadService.Import(files);
            if (bad.Count > 0) ShowProblem(L.T("Não deu para adicionar:") + "\n" + string.Join("\n", bad));
        }
        finally { BtnAdd.IsEnabled = true; }
        BuildRows();
        Refresh();
    }

    private void BtnStopAll_Click(object? sender, RoutedEventArgs e) => SoundpadService.Stop();

    private void BuildRows()
    {
        EndRecording();
        _rows.Clear();
        SoundList.Children.Clear();
        foreach (var s in S.Sounds) SoundList.Children.Add(BuildRow(s));
    }

    private Control BuildRow(SoundpadSound s)
    {
        var playIcon = new MaterialIcon { Kind = MaterialIconKind.Play, Width = 18, Height = 18 };
        var play = IconButton(playIcon, L.T("Tocar (para os outros, com o soundpad ligado)"));
        play.Click += (_, _) =>
        {
            ShowProblem(null);
            if (SoundpadService.IsPlaying(s)) SoundpadService.Stop(s);
            else _ = SoundpadService.Play(s, false);
        };
        var preview = IconButton(new MaterialIcon { Kind = MaterialIconKind.Headphones, Width = 18, Height = 18 }, L.T("Ouvir só no meu fone"));
        preview.Click += (_, _) => { ShowProblem(null); _ = SoundpadService.Play(s, true); };

        var name = new TextBox { Text = s.Name, MaxLength = 60, VerticalAlignment = VerticalAlignment.Center };
        name.Classes.Add("nopersist");
        name.TextChanged += (_, _) => { s.Name = name.Text ?? ""; SaveSoon(); };

        var time = new TextBlock { Text = TimeSpan.FromSeconds(s.Seconds).ToString(@"m\:ss"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        time.Classes.Add("mono");
        time.Classes.Add("muted");

        var key = KeyButton(() => s.Key, k => s.Key = k, s);

        var volText = new TextBlock { Text = $"{s.Volume:0}%", Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        volText.Classes.Add("mono");
        var vol = new Slider { Minimum = 0, Maximum = 200, Value = s.Volume, VerticalAlignment = VerticalAlignment.Center };
        vol.Classes.Add("nopersist");
        ToolTip.SetTip(vol, L.T("Volume deste som (vale na próxima vez que tocar)"));
        vol.ValueChanged += (_, _) => { s.Volume = Math.Round(vol.Value); volText.Text = $"{s.Volume:0}%"; SaveSoon(); };

        var del = IconButton(new MaterialIcon { Kind = MaterialIconKind.TrashCanOutline, Width = 18, Height = 18 }, L.T("Remover"));
        del.Click += async (_, _) =>
        {
            if (!await Dialogs.Confirm(L.F("Remover \"{0}\" do soundpad? O arquivo original não é apagado.", s.Name))) return;
            SoundpadService.Remove(s);
            BuildRows();
            Refresh();
        };

        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,56,16,170,16,130,Auto,8,Auto") };
        void Put(Control c, int col) { Grid.SetColumn(c, col); g.Children.Add(c); }
        name.Margin = new Thickness(6, 0, 0, 0);
        Put(play, 0); Put(preview, 1); Put(name, 2); Put(time, 3); Put(key, 5); Put(vol, 7); Put(volText, 8); Put(del, 10);
        _rows.Add(new Row(s, playIcon, key));
        return g;
    }

    private static Button IconButton(MaterialIcon icon, string tip)
    {
        var b = new Button { Content = icon, Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Center };
        b.Classes.Add("link");
        ToolTip.SetTip(b, tip);
        return b;
    }

    // ---------------- Escolher a tecla ----------------

    private Button KeyButton(Func<string?> get, Action<string?> set, object owner)
    {
        var b = new Button { Padding = new Thickness(12, 9), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, MinWidth = 150 };
        b.Classes.Add("outline");
        ShowKey(b, get());
        b.Click += (_, _) =>
        {
            if (_recButton == b) { EndRecording(); return; }
            EndRecording();
            _recButton = b;
            _recSet = set;
            _recOwner = owner;
            b.Content = L.T("Aperte a tecla...");
            ShowProblem(L.T("Aperte a tecla ou combinação. Esc cancela e Delete tira a tecla."));
            _ = SoundpadService.PauseKeys(true);
            b.Focus();
        };
        // Na descida (tunnel): antes de o botão tratar Espaço e Enter como clique.
        b.AddHandler(KeyDownEvent, OnRecordKey, RoutingStrategies.Tunnel);
        b.LostFocus += (_, _) => { if (_recButton == b) EndRecording(); };
        return b;
    }

    private void ShowKey(Button b, string? key)
    {
        if (b == _recButton) return;
        var k = KeyCombo.Parse(key);
        bool taken = k != null && SoundpadService.FailedKeys.Contains(k);
        b.Content = new TextBlock { Text = b == _stopKeyButton ? (k != null ? L.F("Parar: {0}", k.Display) : L.T("Tecla para parar")) : k?.Display ?? L.T("Definir tecla"), TextTrimming = TextTrimming.CharacterEllipsis };
        if (taken) ((TextBlock)b.Content).Foreground = Warn;
        if (b != _stopKeyButton || taken)
            ToolTip.SetTip(b, taken ? L.T("Essa tecla não está valendo: outro programa já a usa.") : null);
        else ToolTip.SetTip(b, L.T("Tecla que para todos os sons"));
    }

    private void OnRecordKey(object? sender, KeyEventArgs e)
    {
        if (_recButton == null || sender != _recButton) return;
        e.Handled = true;
        var mods = e.KeyModifiers;
        if (e.Key == Key.Escape) { ShowProblem(null); EndRecording(); return; }
        if (e.Key is Key.Delete or Key.Back && mods == KeyModifiers.None) { ShowProblem(null); SetKey(null); return; }
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;

        // PageUp/PageDown têm dois nomes no Avalonia (Prior/Next).
        string name = e.Key switch { Key.PageUp => "PageUp", Key.PageDown => "PageDown", _ => e.Key.ToString() };
        if (!KeyCombo.IsKnown(name)) { ShowProblem(L.T("Essa tecla não pode ser usada. Tente F1 a F24, o teclado numérico ou Ctrl/Alt com uma letra.")); return; }
        var k = new KeyCombo(mods.HasFlag(KeyModifiers.Control), mods.HasFlag(KeyModifiers.Alt), mods.HasFlag(KeyModifiers.Shift), name);
        if (!k.IsAllowed) { ShowProblem(L.T("Letras, números e setas precisam de Ctrl ou Alt junto: sozinhos, você não conseguiria mais digitá-los.")); return; }
        if (SoundpadService.OwnerOf(k, _recOwner) is { } other) { ShowProblem(L.F("{0} já é a tecla de \"{1}\".", k.Display, other)); return; }
        ShowProblem(null);
        SetKey(k.ToString());
    }

    private void SetKey(string? key)
    {
        _recSet?.Invoke(key);
        SoundpadService.Save();
        EndRecording();
    }

    private void EndRecording()
    {
        if (_recButton == null) return;
        _recButton = null;
        _recSet = null;
        _recOwner = null;
        Refresh();
        _ = SoundpadService.PauseKeys(false); // registra de novo, já com a tecla nova
    }
}
