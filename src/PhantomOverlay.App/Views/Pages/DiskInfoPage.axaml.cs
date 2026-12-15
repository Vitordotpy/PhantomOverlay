using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using Material.Icons.Avalonia;
using PhantomOverlay.DiskInfo;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Disk Info: saúde S.M.A.R.T. de cada disco físico (identificação, modo de transferência, recursos, uso, temperatura,
/// tabela de atributos ATA ou log de saúde NVMe), com atualização automática e alerta de temperatura por disco.
/// </summary>
public partial class DiskInfoPage : PageBase
{
    private static CultureInfo Pt => DiskInfoReader.Culture;

    private DiskInfoSnapshot? _snap;
    private string? _selectedKey;
    private bool _showSerial;
    private bool _loading;
    /// <summary>O snapshot atual veio da leitura como administrador (pkexec smartctl).</summary>
    private bool _adminSnap;
    private bool _suppressAlertEvents;
    private int _minutes;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Dictionary<string, DateTime> _lastAlert = new();

    public DiskInfoPage()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => OnMinute();
        _clock.Start();
        // Alertas de temperatura já configurados valem desde a abertura do app, mesmo sem abrir a tela.
        if (AnyAlertConfigured()) Dispatcher.UIThread.Post(() => _ = Refresh(silent: true), DispatcherPriority.Background);
    }

    public override void OnShown()
    {
        if (_snap == null && !_loading) _ = Refresh(silent: false);
    }

    public override void OnAppClosing() => _clock.Stop();

    // ======================= Leitura =======================

    /// <param name="admin">Linux: relê com "pkexec smartctl" (pede a senha uma vez).</param>
    private async Task Refresh(bool silent, bool admin = false)
    {
        if (_loading) return;
        _loading = true;
        BtnRefresh.IsEnabled = false;
        BtnAdmin.IsEnabled = false;
        if (admin) SubText.Text = L.T("Aguardando a senha de administrador…");
        else if (!silent || _snap == null) SubText.Text = L.T("Lendo os discos…");
        try
        {
            var sensors = Hub.SensorsReady ? Hub.Monitor.Rows.ToList() : null;
            DiskInfoSnapshot snap;
            try { snap = await Task.Run(() => admin ? DiskInfoReader.ReadAllElevated() : DiskInfoReader.ReadAll(sensors)); }
            catch (Exception ex) when (admin)
            {
                SubText.Text = L.F("Leitura como administrador não concluída: {0}", ex.Message);
                return;
            }
            if (silent && _adminSnap && _snap != null && !snap.Elevated)
            {
                // Releitura automática sem root (alerta/atualização periódica): pedir a senha a cada minuto não dá, então
                // a tabela lida como administrador fica e só a temperatura é atualizada.
                foreach (var d in _snap.Drives)
                    if (snap.Drives.FirstOrDefault(x => x.Device == d.Device) is { Temperature: double t }) d.Temperature = t;
                snap = _snap;
            }
            else _adminSnap = admin;
            _snap = snap;
            Render();
            CheckAlerts();
        }
        catch (Exception ex)
        {
            SubText.Text = L.F("Não foi possível ler os discos: {0}", ex.Message);
        }
        finally
        {
            _loading = false;
            BtnRefresh.IsEnabled = true;
            BtnAdmin.IsEnabled = true;
        }
    }

    private async void BtnAdmin_Click(object? sender, RoutedEventArgs e) => await Refresh(silent: false, admin: true);

    private void OnMinute()
    {
        _minutes++;
        int every = AutoRefresh.SelectedIndex switch { 1 => 1, 2 => 5, 3 => 10, _ => 0 };
        bool due = every > 0 && _minutes % every == 0;
        // Com alerta ligado em algum disco, confere a temperatura a cada minuto mesmo no modo manual.
        if (due || AnyAlertConfigured()) _ = Refresh(silent: true);
    }

    private void AutoRefresh_Changed(object? sender, SelectionChangedEventArgs e) => _minutes = 0;

    private async void BtnRefresh_Click(object? sender, RoutedEventArgs e) => await Refresh(silent: false);

    // ======================= Desenho =======================

    private void Render()
    {
        if (_snap == null) return;
        var s = _snap;
        int n = s.Drives.Count;
        SubText.Text = n == 0
            ? L.T("Nenhum disco físico encontrado.")
            : L.F(n == 1 ? "{0} disco · lido às {1:HH:mm:ss}" : "{0} discos · lido às {1:HH:mm:ss}", n, s.At)
              + (s.Elevated ? L.T(" · acesso direto (administrador)") : L.T(" · sem administrador"));

        NoteBox.IsVisible = !string.IsNullOrEmpty(s.Note);
        NoteText.Text = s.Note ?? "";
        BtnAdmin.IsVisible = s.CanElevate;

        DrivePills.Children.Clear();
        if (n == 0) { Body.IsVisible = false; return; }
        if (_selectedKey == null || s.Drives.All(d => d.Key != _selectedKey)) _selectedKey = s.Drives[0].Key;

        foreach (var d in s.Drives)
        {
            var pill = new RadioButton
            {
                GroupName = "DiskInfoDrives",
                Content = PillContent(d),
                IsChecked = d.Key == _selectedKey,
                Tag = d.Key,
            };
            pill.Classes.Add("dipill");
            pill.Classes.Add("nopersist");
            ToolTip.SetTip(pill, $"{d.Model}\n{d.Device}");
            pill.IsCheckedChanged += (_, _) =>
            {
                if (pill.IsChecked != true) return;
                _selectedKey = (string)pill.Tag!;
                ShowDrive();
            };
            DrivePills.Children.Add(pill);
        }
        Body.IsVisible = true;
        ShowDrive();
    }

    private static MaterialIconKind StatusIcon(HealthStatus s) => s switch
    {
        HealthStatus.Good => MaterialIconKind.CheckCircleOutline,
        HealthStatus.Caution => MaterialIconKind.AlertOutline,
        HealthStatus.Bad => MaterialIconKind.AlertOctagon,
        _ => MaterialIconKind.HelpCircleOutline,
    };

    private Control PillContent(DriveReport d)
    {
        string status = HealthText.Of(d.Status) + (d.HealthPercent is int hp ? $" {hp}%" : "");
        var top = new DockPanel { LastChildFill = false };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        left.Children.Add(new MaterialIcon { Kind = StatusIcon(d.Status), Width = 16, Height = 16 });
        left.Children.Add(new TextBlock { Text = status, FontWeight = FontWeight.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(left, Dock.Left);
        top.Children.Add(left);
        var temp = new TextBlock
        {
            Text = DiskInfoReader.Temp(d.Temperature),
            FontFamily = (FontFamily)Application.Current!.FindResource("Mono")!,
            FontSize = 13,
            Margin = new Thickness(18, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(temp, Dock.Right);
        top.Children.Add(temp);

        string where = d.Mounts.Count > 0 ? string.Join(" ", d.Mounts.Take(3)) + (d.Mounts.Count > 3 ? " …" : "") : L.F("Disco {0}", d.Index);
        var sub = new TextBlock { Text = $"{where} · {ShortModel(d.Model)}", TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230, Margin = new Thickness(0, 4, 0, 0) };
        sub.Classes.Add("pillsub");
        return new StackPanel { Children = { top, sub } };
    }

    private static string ShortModel(string m) => m.Length > 28 ? m[..27] + "…" : m;

    private DriveReport? Selected => _snap?.Drives.FirstOrDefault(d => d.Key == _selectedKey);

    private void ShowDrive()
    {
        if (Selected is not { } d) return;

        // ----- Saúde -----
        HealthRing.Fraction = (d.HealthPercent ?? 0) / 100.0;
        HealthRing.Opacity = d.HealthPercent != null ? 1 : 0.35;
        HealthPct.Text = d.HealthPercent is int hp ? $"{hp}%" : "—";
        HealthPctLabel.Text = d.HealthPercent != null ? L.T("vida útil") : (d.IsSsd == false ? L.T("HDD: sem %") : L.T("sem dado"));
        HealthWord.Text = HealthText.Of(d.Status).ToUpper(Pt);
        SetBadge(HealthBadge, d.Status);
        HealthReasons.Text = string.Join(" ", d.Reasons);

        // ----- Temperatura -----
        TempValue.Text = DiskInfoReader.Temp(d.Temperature);
        var limits = new List<string>();
        if (d.TempWarning is double w) limits.Add(L.F("aviso do fabricante {0}", Units.FormatTemp(w)));
        if (d.TempCritical is double c) limits.Add(L.F("crítico {0}", Units.FormatTemp(c)));
        TempLimits.Text = limits.Count > 0 ? string.Join(" · ", limits) : L.T("O disco não informa limites.");
        _suppressAlertEvents = true;
        // Limite de alerta é guardado em °C; o campo mostra na unidade escolhida.
        TempAlertValue.Minimum = (decimal)Math.Round(Units.Temp(30));
        TempAlertValue.Maximum = (decimal)Math.Round(Units.Temp(100));
        TempAlertUnit.Text = Units.TempUnit;
        var (on, limit) = AlertFor(d);
        ChkTempAlert.IsChecked = on;
        TempAlertValue.Value = Math.Clamp((decimal)Math.Round(Units.Temp((double)limit)), TempAlertValue.Minimum, TempAlertValue.Maximum);
        TempAlertValue.IsEnabled = on;
        _suppressAlertEvents = false;
        TempHotIcon.IsVisible = on && d.Temperature is double t && t >= (double)limit;

        // ----- Identificação -----
        DriveTitle.Text = d.Model;
        DriveMeta.Text = string.Join(" · ", new[] { d.Device, d.Standard ?? "", DiskInfoReader.SourcesText(d) }.Where(x => x.Length > 0));
        DriveCapacity.Text = DiskInfoReader.Capacity(d.CapacityBytes);
        BuildInfoGrid(d);
        BuildFeatures(d);
        DriveNotes.Text = string.Join("\n", d.Notes);
        DriveNotes.IsVisible = d.Notes.Count > 0;

        // ----- Atributos -----
        AttrTitle.Text = d.IsNvme ? L.T("LOG DE SAÚDE NVMe") : L.T("ATRIBUTOS S.M.A.R.T.");
        AttrSource.Text = d.SmartRead ? L.F("{0} itens", d.Attributes.Count) : "";
        // NVMe não tem atual/pior/limite
        foreach (int i in new[] { 3, 4, 5 }) AttrGrid.Columns[i].IsVisible = !d.IsNvme;
        // "Leitura" (valor interpretado): sempre no NVMe; no ATA só quando o smartctl interpretou cada bruto
        AttrGrid.Columns[8].IsVisible = d.IsNvme || d.Sources.Contains("smartctl");
        // "LEITURA" aqui é o valor interpretado (no Disk Mark é a leitura do disco): chave própria nos outros idiomas.
        if (L.Active) AttrGrid.Columns[8].Header = L.T("LEITURA (valor interpretado)");
        AttrGrid.ItemsSource = d.Attributes.ToList();
        AttrGrid.IsVisible = d.Attributes.Count > 0;
        AttrEmpty.IsVisible = d.Attributes.Count == 0;
        AttrEmpty.Text = OperatingSystem.IsWindows()
            ? L.T("A tabela de atributos não pôde ser lida neste disco.") + " " + (_snap!.Elevated
                ? L.T("O controlador (ou a ponte USB) não repassa comandos S.M.A.R.T.")
                : L.T("Abra o PhantomOverlay como administrador para tentar o acesso direto."))
            : L.T("A tabela de atributos vem do smartctl.") + " " + (_snap!.Note ?? "");
    }

    private static void SetBadge(Border b, HealthStatus s)
    {
        b.Classes.Set("caution", s == HealthStatus.Caution);
        b.Classes.Set("bad", s == HealthStatus.Bad);
        b.Classes.Set("unknown", s == HealthStatus.Unknown);
    }

    private void BuildInfoGrid(DriveReport d)
    {
        var rows = new List<(string Key, Control Value)>();
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) rows.Add((DiskInfoReader.Label(k), Val(v))); }

        Add("Firmware", d.Firmware.Length > 0 ? d.Firmware : "—");
        rows.Add((L.T("Número de série"), SerialControl(d)));
        Add("Interface", DiskInfoReader.InterfaceText(d));
        string transfer = DiskInfoReader.Transfer(d);
        if (transfer == "—" && !_snap!.Elevated && OperatingSystem.IsWindows() && !d.IsNvme) transfer = L.T("requer administrador");
        Add("Modo de transferência", transfer);
        Add("Unidades", d.Mounts.Count > 0 ? string.Join("  ", d.Mounts) : "—");
        Add("Rotação", DiskInfoReader.Rotation(d));
        Add("Buffer", d.BufferBytes is long bb ? SmartParser.FormatBytes(bb) : "—");
        Add("Horas ligado", DiskInfoReader.Hours(d.PowerOnHours));
        Add("Vezes ligado", d.PowerOnCount?.ToString("N0", Pt) ?? "—");
        Add("Leituras do host", DiskInfoReader.Bytes(d.HostReadsBytes));
        Add("Gravações do host", DiskInfoReader.Bytes(d.HostWritesBytes));
        Add("Gravações na NAND", DiskInfoReader.Bytes(d.NandWritesBytes));

        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
        int half = (rows.Count + 1) / 2;
        for (int r = 0; r < half; r++) InfoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (int i = 0; i < rows.Count; i++)
        {
            var cell = new Border
            {
                BorderBrush = ThemeService.Brush("Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("150,*"),
                    Children = { new TextBlock { Text = rows[i].Key, Foreground = ThemeService.Brush("Muted"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center } },
                },
            };
            // Linha usa o pincel dinâmico (acompanha o tema claro/escuro)
            cell.Bind(Border.BorderBrushProperty, cell.GetResourceObservable("Line"));
            var g = (Grid)cell.Child!;
            ((TextBlock)g.Children[0]).Bind(TextBlock.ForegroundProperty, g.Children[0].GetResourceObservable("Muted"));
            Grid.SetColumn(rows[i].Value, 1);
            g.Children.Add(rows[i].Value);
            Grid.SetRow(cell, i % half);
            Grid.SetColumn(cell, i < half ? 0 : 2);
            InfoGrid.Children.Add(cell);
        }
    }

    private static Control Val(string text) => new SelectableTextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    private Control SerialControl(DriveReport d)
    {
        if (d.Serial.Length == 0) return Val("—");
        var text = new SelectableTextBlock
        {
            Text = _showSerial ? d.Serial : d.MaskedSerial,
            FontSize = 12.5,
            FontFamily = (FontFamily)Application.Current!.FindResource("Mono")!,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var btn = new Button { Content = _showSerial ? L.T("ocultar") : L.T("mostrar"), FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        btn.Classes.Add("link");
        btn.Click += (_, _) => { _showSerial = !_showSerial; ShowDrive(); };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { text, btn } };
    }

    private void BuildFeatures(DriveReport d)
    {
        FeatureChips.Children.Clear();
        if (d.Features.Count == 0)
        {
            FeatureChips.Children.Add(new TextBlock { Text = L.T("Não informado."), Classes = { "muted" }, FontSize = 12 });
            return;
        }
        foreach (var f in d.Features)
        {
            var chip = new Border { Child = new TextBlock { Text = L.T(f.Name) } };
            chip.Classes.Add("feat");
            string state;
            if (f.Supported == false) { chip.Classes.Add("off"); state = L.T("não suportado"); }
            else if (f.Supported == null) { chip.Classes.Add("disabled"); state = L.T("não informado"); }
            else if (f.Enabled == false) { chip.Classes.Add("disabled"); state = L.T("suportado, desligado"); }
            else state = f.Enabled == true ? L.T("suportado e ligado") : L.T("suportado");
            ToolTip.SetTip(chip, (f.Tip != null ? f.Tip + "\n" : "") + state);
            FeatureChips.Children.Add(chip);
        }
    }

    // ======================= Alerta de temperatura (por disco) =======================

    private static string AlertKey(DriveReport d) => $"DiskInfo.TempAlert.{d.Key}";

    private static double DefaultLimit(DriveReport d)
        => d.TempWarning is double w && w > 30 ? w : d.IsSsd == false ? 55 : 70;

    /// <summary>Guardado em Settings.UiState: "1|70" (ligado|limite).</summary>
    private static (bool On, decimal Limit) AlertFor(DriveReport d)
    {
        if (Hub.Settings.UiState.TryGetValue(AlertKey(d), out var v))
        {
            var p = v.Split('|');
            if (p.Length == 2 && decimal.TryParse(p[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var lim))
                return (p[0] == "1", Math.Clamp(lim, 30, 100));
        }
        return (false, (decimal)DefaultLimit(d));
    }

    private static void SaveAlert(DriveReport d, bool on, decimal limit)
    {
        Hub.Settings.UiState[AlertKey(d)] = $"{(on ? 1 : 0)}|{limit.ToString(CultureInfo.InvariantCulture)}";
        try { Hub.Settings.Save(); } catch { }
    }

    private static bool AnyAlertConfigured()
        => Hub.Settings.UiState.Any(kv => kv.Key.StartsWith("DiskInfo.TempAlert.") && kv.Value.StartsWith("1|"));

    private void TempAlert_Changed(object? sender, RoutedEventArgs e)
    {
        if (_suppressAlertEvents || Selected is not { } d) return;
        bool on = ChkTempAlert.IsChecked == true;
        TempAlertValue.IsEnabled = on;
        SaveAlert(d, on, TempAlertValue.Value is decimal shown ? ShownToCelsius(shown) : (decimal)DefaultLimit(d));
        CheckAlerts();
        ShowDrive();
    }

    private void TempAlertValue_Changed(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_suppressAlertEvents || Selected is not { } d || e.NewValue is not decimal v) return;
        decimal limit = ShownToCelsius(v);
        SaveAlert(d, ChkTempAlert.IsChecked == true, limit);
        TempHotIcon.IsVisible = ChkTempAlert.IsChecked == true && d.Temperature is double t && t >= (double)limit;
    }

    /// <summary>Valor digitado no campo (unidade escolhida) → °C para guardar.</summary>
    private static decimal ShownToCelsius(decimal shown) => (decimal)Math.Round(Units.ToCelsius((double)shown), 1);

    private void CheckAlerts()
    {
        if (_snap == null) return;
        foreach (var d in _snap.Drives)
        {
            var (on, limit) = AlertFor(d);
            if (!on || d.Temperature is not double t || t < (double)limit) continue;
            // No máximo um aviso a cada 15 min por disco
            if (_lastAlert.TryGetValue(d.Key, out var last) && DateTime.Now - last < TimeSpan.FromMinutes(15)) continue;
            _lastAlert[d.Key] = DateTime.Now;
            string where = d.Mounts.Count > 0 ? $" ({string.Join(" ", d.Mounts)})" : "";
            Hub.Toast(L.T("Disco quente"), L.F("{0}: {1}, acima do limite de {2}.\nMelhore a ventilação ou pause tarefas pesadas.",
                d.Model + where, Units.FormatTemp(t), Units.FormatTemp((double)limit)), "ThermometerAlert");
        }
    }

    // ======================= Relatório =======================

    private async void BtnCopy_Click(object? sender, RoutedEventArgs e)
    {
        if (_snap == null) return;
        string version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
        string text = DiskInfoReader.Report(_snap, _showSerial, version);
        try
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb == null) throw new InvalidOperationException(L.T("área de transferência indisponível"));
            await cb.SetTextAsync(text);
            BtnCopyText.Text = L.T("COPIADO");
            await Task.Delay(1500);
        }
        catch (Exception ex)
        {
            await Dialogs.Warn(L.F("Não foi possível copiar o relatório: {0}", ex.Message));
        }
        finally { BtnCopyText.Text = L.T("COPIAR RELATÓRIO"); }
    }
}
