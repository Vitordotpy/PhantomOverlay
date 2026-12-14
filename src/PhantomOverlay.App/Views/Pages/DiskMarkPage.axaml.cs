using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Material.Icons;
using Material.Icons.Avalonia;
using PhantomOverlay.Controls;
using PhantomOverlay.DiskMark;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Disk Mark: leitura/escrita sequencial e aleatória com fila real (perfis Padrão, Desempenho NVMe, Real e Pico),
/// melhor de N passadas, resultado em MB/s, GB/s, IOPS ou latência, histórico e resumo em texto.
/// </summary>
public partial class DiskMarkPage : PageBase
{
    private static CultureInfo Pt => DmMeasure.Culture;
    private static readonly double[] Durations = { 2, 5, 10, 20 };
    private static readonly double[] Intervals = { 0, 1, 3, 5, 10, 30 };

    private sealed record Target(string Folder, string Text);
    public sealed record HistoryItem(string When, string Summary, string Score);

    private readonly List<DiskMarkCell> _readCells = new(), _writeCells = new();
    private readonly List<Button> _testButtons = new();
    private DmProfile _profile = DmProfiles.All[0];
    private CancellationTokenSource? _cts;
    private DmRun? _lastRun;
    private string _lastTarget = "";
    private bool _running;

    public DiskMarkPage()
    {
        InitializeComponent();
        if (L.Active) LblUnit.Text = L.T("UNIDADE (medida)"); // aqui é unidade de medida, não o disco
        foreach (long s in DiskMarkRunner.Sizes) SizeBox.Items.Add(new ComboBoxItem { Content = DiskMarkRunner.SizeText(s) });
        SizeBox.SelectedIndex = Array.IndexOf(DiskMarkRunner.Sizes, 1L << 30);
        LoadTargets();
        BuildRows();
        LoadHistory();
        // Arquivo de teste de uma execução interrompida (app fechado à força) é apagado aqui.
        _ = Task.Run(DiskMarkRunner.CleanupLeftovers);
    }

    public override void OnShown()
    {
        if (!_running) { LoadTargets(); RefreshWarnings(); }
        LoadHistory();
    }

    public override void OnAppClosing() => _cts?.Cancel();

    // ======================= Destino =======================

    private void LoadTargets()
    {
        string? saved = Hub.Settings.UiState.TryGetValue("DiskMark.Target", out var v) ? v : null;
        string? current = (TargetBox.SelectedItem as ComboBoxItem)?.Tag is Target sel ? sel.Folder : saved;
        var list = new List<Target>();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                        string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : $" {d.VolumeLabel}";
                        list.Add(new Target(d.Name, $"{d.Name.TrimEnd('\\')}{label} · " + L.F("{0} livres de {1}", Gb(d.AvailableFreeSpace), Gb(d.TotalSize))));
                    }
                    catch { }
                }
            }
            else
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (Directory.Exists(home)) list.Add(new Target(home, L.F("{0} (pasta pessoal)", home)));
                foreach (var line in File.ReadLines("/proc/mounts"))
                {
                    var p = line.Split(' ');
                    if (p.Length < 3 || !p[0].StartsWith("/dev/")) continue;
                    string mnt = p[1].Replace("\\040", " ");
                    if (mnt.StartsWith("/boot") || mnt.StartsWith("/snap") || list.Any(x => x.Folder == mnt)) continue;
                    try
                    {
                        var di = new DriveInfo(mnt);
                        list.Add(new Target(mnt, $"{mnt} · " + L.F("{0} livres de {1}", Gb(di.AvailableFreeSpace), Gb(di.TotalSize))));
                    }
                    catch { }
                }
            }
        }
        catch { }
        // Pasta escolhida pelo usuário (que não seja a raiz de uma unidade listada)
        if (saved != null && Directory.Exists(saved) && list.All(x => !SamePath(x.Folder, saved)))
            list.Add(new Target(saved, L.F("Pasta: {0}", saved)));

        TargetBox.Items.Clear();
        foreach (var t in list) TargetBox.Items.Add(new ComboBoxItem { Content = t.Text, Tag = t });
        int idx = list.FindIndex(x => current != null && SamePath(x.Folder, current));
        if (idx < 0) idx = list.FindIndex(x => SamePath(x.Folder, Path.GetPathRoot(Environment.SystemDirectory) ?? ""));
        TargetBox.SelectedIndex = list.Count == 0 ? -1 : Math.Max(0, idx);
    }

    private static bool SamePath(string a, string b)
        => string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Gb(long b) => b >= 1L << 40 ? $"{b / (double)(1L << 40):0.#} TiB" : $"{b / (double)(1L << 30):0} GiB";

    private Target? SelectedTarget => (TargetBox.SelectedItem as ComboBoxItem)?.Tag as Target;

    private void Target_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (SelectedTarget is { } t && !(Hub.Settings.UiState.TryGetValue("DiskMark.Target", out var old) && old == t.Folder))
        {
            Hub.Settings.UiState["DiskMark.Target"] = t.Folder;
            try { Hub.Settings.Save(); } catch { }
        }
        RefreshWarnings();
    }

    private async void BtnFolder_Click(object? sender, RoutedEventArgs e)
    {
        string? folder = await Dialogs.PickFolder(L.T("Pasta para o arquivo de teste"));
        if (folder == null) return;
        Hub.Settings.UiState["DiskMark.Target"] = folder;
        try { Hub.Settings.Save(); } catch { }
        TargetBox.SelectedIndex = -1;
        LoadTargets();
    }

    private void Options_Changed(object? sender, SelectionChangedEventArgs e) => RefreshWarnings();

    private long SelectedSize => SizeBox.SelectedIndex is int i && i >= 0 && i < DiskMarkRunner.Sizes.Length ? DiskMarkRunner.Sizes[i] : 1L << 30;

    private void RefreshWarnings()
    {
        if (Warnings == null) return;
        Warnings.Children.Clear();
        if (SelectedTarget is not { } t) return;
        foreach (var (text, blocking) in DiskMarkRunner.Check(t.Folder, SelectedSize))
        {
            var b = new Border
            {
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    Children =
                    {
                        new MaterialIcon { Kind = blocking ? MaterialIconKind.AlertOctagonOutline : MaterialIconKind.AlertOutline, Width = 16, Height = 16,
                                           Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top },
                    }
                }
            };
            var tb = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(tb, 1);
            ((Grid)b.Child).Children.Add(tb);
            b.Classes.Add("warn");
            if (blocking) b.Classes.Add("block");
            Warnings.Children.Add(b);
        }
        Warnings.IsVisible = Warnings.Children.Count > 0;
    }

    // ======================= Perfil, linhas e unidade =======================

    private void Profile_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true } rb)
        {
            _profile = rb == ProfNvme ? DmProfiles.All[1] : rb == ProfReal ? DmProfiles.All[2] : rb == ProfPeak ? DmProfiles.All[3] : DmProfiles.All[0];
            BuildRows();
        }
    }

    private void BuildRows()
    {
        if (TestGrid == null) return;
        ProfileText.Text = L.T(_profile.Description);
        // Mantém a linha 0 (TUDO + cabeçalhos) e recria o resto
        foreach (var c in TestGrid.Children.Where(c => Grid.GetRow(c) > 0).ToList()) TestGrid.Children.Remove(c);
        while (TestGrid.RowDefinitions.Count > 1) TestGrid.RowDefinitions.RemoveAt(1);
        _readCells.Clear(); _writeCells.Clear(); _testButtons.Clear();

        for (int i = 0; i < _profile.Tests.Length; i++)
        {
            var t = _profile.Tests[i];
            TestGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            int row = i + 1, index = i;

            var name = new TextBlock { Text = t.Name, FontSize = 16, FontWeight = FontWeight.SemiBold };
            var queue = new TextBlock { Text = t.QueueText, FontSize = 12, Opacity = 0.7 };
            var btn = new Button { Content = new StackPanel { Children = { name, queue } } };
            btn.Classes.Add("outline");
            btn.Classes.Add("dmtest");
            ToolTip.SetTip(btn, L.F(t.Sequential ? "Rodar só este teste: sequencial, blocos de {0}iB" : "Rodar só este teste: aleatório, blocos de {0}iB", t.BlockText) + ", " +
                                L.F(t.Queue == 1 ? "{0} requisição na fila" : "{0} requisições na fila", t.Queue) + " × " +
                                L.F(t.Threads == 1 ? "{0} thread" : "{0} threads", t.Threads));
            btn.Click += async (_, _) => await RunFromUi(new List<int> { index });
            Grid.SetRow(btn, row);
            TestGrid.Children.Add(btn);
            _testButtons.Add(btn);

            var rc = new DiskMarkCell();
            var wc = new DiskMarkCell();
            Grid.SetRow(rc, row); Grid.SetColumn(rc, 2);
            Grid.SetRow(wc, row); Grid.SetColumn(wc, 4);
            TestGrid.Children.Add(rc);
            TestGrid.Children.Add(wc);
            _readCells.Add(rc);
            _writeCells.Add(wc);
        }
        _lastRun = null;
        BtnCopy.IsEnabled = false;
        RenderCells();
    }

    private DmUnit Unit => UnitGB.IsChecked == true ? DmUnit.GBps : UnitIops.IsChecked == true ? DmUnit.Iops
                         : UnitLat.IsChecked == true ? DmUnit.LatencyUs : DmUnit.MBps;

    private void Unit_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true }) RenderCells();
    }

    private void RenderCells()
    {
        if (ReadUnit == null) return;
        var u = Unit;
        ReadUnit.Text = WriteUnit.Text = DmMeasure.UnitText(u) + (u == DmUnit.LatencyUs ? L.T(" · menor é melhor") : "");
        var all = _readCells.Concat(_writeCells).Select(c => c.Result).Where(m => m != null).Select(m => m!.Value(u)).ToList();
        double best = all.Count == 0 ? 0 : u == DmUnit.LatencyUs ? all.Min() : all.Max();
        foreach (var c in _readCells.Concat(_writeCells)) c.Render(u, best);
    }

    // ======================= Execução =======================

    private async void BtnAll_Click(object? sender, RoutedEventArgs e)
        => await RunFromUi(Enumerable.Range(0, _profile.Tests.Length).ToList());

    private void BtnStop_Click(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StatusText.Text = L.T("Parando…");
        BtnStop.IsEnabled = false;
    }

    private async Task RunFromUi(List<int> indexes)
    {
        if (_running) return;
        if (SelectedTarget is not { } t) { await Dialogs.Warn(L.T("Escolha a unidade ou pasta do teste.")); return; }
        var opt = new DmOptions
        {
            Folder = t.Folder,
            SizeBytes = SelectedSize,
            Passes = Math.Clamp(PassesBox.SelectedIndex + 1, 1, 9),
            MeasureSeconds = Durations[Math.Clamp(DurationBox.SelectedIndex, 0, Durations.Length - 1)],
            IntervalSeconds = Intervals[Math.Clamp(IntervalBox.SelectedIndex, 0, Intervals.Length - 1)],
            ZeroFill = DataZero.IsChecked == true,
            Read = ModeBox.SelectedIndex != 2,
            Write = ModeBox.SelectedIndex != 1,
        };
        string label = OperatingSystem.IsWindows() && Path.GetPathRoot(t.Folder) is string root && SamePath(root, t.Folder)
            ? root.TrimEnd('\\') : t.Folder;
        await Run(indexes, opt, label);
    }

    private async Task Run(List<int> indexes, DmOptions opt, string targetLabel)
    {
        if (_running) return;
        if (Hub.BenchBusy) { await Dialogs.Warn(L.T("Termine o outro teste antes.")); return; }
        var blocking = DiskMarkRunner.Check(opt.Folder, opt.SizeBytes).Where(w => w.Blocking).ToList();
        if (blocking.Count > 0) { RefreshWarnings(); await Dialogs.Warn(blocking[0].Text); return; }

        var tests = indexes.Select(i => _profile.Tests[i]).ToList();
        foreach (int i in indexes)
        {
            if (opt.Read) { _readCells[i].Clear(); }
            if (opt.Write) { _writeCells[i].Clear(); }
        }
        RenderCells();
        SetRunning(true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        DiskMarkCell? lastRunning = null;

        var progress = new Progress<DmProgress>(p =>
        {
            Progress.Value = p.Fraction;
            StatusText.Text = p.Phase;
            DiskMarkCell? cell = null;
            if (p.Test != null && Array.IndexOf(_profile.Tests, p.Test) is int idx and >= 0)
                cell = p.Write == true ? _writeCells[idx] : _readCells[idx];
            if (cell != lastRunning)
            {
                lastRunning?.SetRunning(false);
                cell?.SetRunning(true);
                lastRunning = cell;
            }
        });
        void OnResult(DmResult r) => Dispatcher.UIThread.Post(() =>
        {
            int idx = Array.IndexOf(_profile.Tests, r.Test);
            if (idx < 0) return;
            if (r.Read != null) _readCells[idx].SetMeasure(r.Read);
            if (r.Write != null) _writeCells[idx].SetMeasure(r.Write);
            RenderCells();
        });

        try
        {
            var profile = _profile;
            var run = await Task.Run(() => DiskMarkRunner.RunAsync(opt, profile, tests, progress, OnResult, ct));
            lastRunning?.SetRunning(false);
            // Resultado final (garante que a tela tem a melhor passada de cada célula)
            foreach (var r in run.Results)
            {
                int idx = Array.IndexOf(_profile.Tests, r.Test);
                if (idx < 0) continue;
                if (r.Read != null) _readCells[idx].SetMeasure(r.Read);
                if (r.Write != null) _writeCells[idx].SetMeasure(r.Write);
            }
            RenderCells();
            _lastRun = MergeVisible(run);
            _lastTarget = targetLabel;
            BtnCopy.IsEnabled = true;

            bool any = run.Results.Any(r => r.Read != null || r.Write != null);
            StatusText.Text = run.Cancelled ? L.T("Interrompido. Os números mostrados são parciais.")
                            : L.F("Concluído às {0:HH:mm:ss}.", DateTime.Now) + (run.Note != null ? " " + run.Note : "");
            if (any && !run.Cancelled) SaveRecord(run, targetLabel);
        }
        catch (Exception ex)
        {
            lastRunning?.SetRunning(false);
            StatusText.Text = L.F("Falhou: {0}", ex.Message);
            await Dialogs.Warn(L.F("Não foi possível concluir o teste de disco:\n{0}", ex.Message));
        }
        finally
        {
            SetRunning(false);
            _cts?.Dispose();
            _cts = null;
            RefreshWarnings();
        }
    }

    /// <summary>Resultado da tela inteira (também das células de execuções anteriores) para copiar.</summary>
    private DmRun MergeVisible(DmRun run)
    {
        var merged = new DmRun { Options = run.Options, ProfileName = run.ProfileName, DirectIo = run.DirectIo, Note = run.Note, Cancelled = run.Cancelled, At = run.At };
        for (int i = 0; i < _profile.Tests.Length; i++)
            merged.Results.Add(new DmResult { Test = _profile.Tests[i], Read = _readCells[i].Result, Write = _writeCells[i].Result });
        return merged;
    }

    private void SetRunning(bool on)
    {
        _running = on;
        Hub.TestStatus = on ? "rodando" : "parado";
        Hub.BenchBusy = on;
        BtnAll.IsEnabled = !on;
        foreach (var b in _testButtons) b.IsEnabled = !on;
        OptionsCard.IsEnabled = !on;
        BtnStop.IsEnabled = on;
        Progress.IsVisible = on;
        if (on) { Progress.Value = 0; StatusText.Text = L.T("Preparando…"); }
    }

    private void SaveRecord(DmRun run, string target)
    {
        try
        {
            string line = DiskMarkText.OneLine(run, target);
            double score = DiskMarkText.Score(run);
            Hub.Settings.BenchRecords.Add(new BenchRecord(DateTime.Now, "diskmark", score, line));
            // Guarda só os 30 mais recentes deste teste
            var mine = Hub.Settings.BenchRecords.Where(r => r.Test == "diskmark").OrderByDescending(r => r.Date).Skip(30).ToList();
            foreach (var old in mine) Hub.Settings.BenchRecords.Remove(old);
            Hub.Settings.Save();
            var first = run.Results.FirstOrDefault(r => r.Read != null || r.Write != null);
            string headline = first?.Read != null ? L.F("{0} leitura {1} MB/s", first.Test.Full, first.Read.MBps.ToString("N0", Pt))
                            : first?.Write != null ? L.F("{0} escrita {1} MB/s", first.Test.Full, first.Write.MBps.ToString("N0", Pt)) : "";
            Hub.AddEvent("SpeedometerMedium", L.T("Disk Mark concluído"), $"{target} · {L.T(run.ProfileName)} · {headline}",
                         $"{score.ToString("N0", Pt)} MB/s");
        }
        catch { }
        LoadHistory();
    }

    private void LoadHistory()
    {
        var items = Hub.Settings.BenchRecords.Where(r => r.Test == "diskmark").OrderByDescending(r => r.Date).Take(15)
            .Select(r => new HistoryItem(r.Date.ToString("dd/MM/yyyy HH:mm"), DiskMarkText.LocalizeLine(r.Summary), $"{r.Score.ToString("N0", Pt)} MB/s")).ToList();
        HistoryList.ItemsSource = items;
        HistoryEmpty.IsVisible = items.Count == 0;
        int total = Hub.Settings.BenchRecords.Count(r => r.Test == "diskmark");
        HistoryCount.Text = total > 0 ? L.F(total == 1 ? "{0} resultado" : "{0} resultados", total) : "";
    }

    // ======================= Copiar =======================

    private async void BtnCopy_Click(object? sender, RoutedEventArgs e)
    {
        if (_lastRun == null) return;
        try
        {
            string model = "";
            if (OperatingSystem.IsWindows() && _lastTarget.Length >= 2 && _lastTarget[1] == ':')
            {
                string letter = _lastTarget[..2];
                model = await Task.Run(() => DriveMap.Read().FirstOrDefault(d => d.Letter.Equals(letter, StringComparison.OrdinalIgnoreCase))?.Disk ?? "");
            }
            string version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";
            string text = DiskMarkText.Summary(_lastRun, _lastTarget, model, version);
            var cb = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException(L.T("área de transferência indisponível"));
            await cb.SetTextAsync(text);
            BtnCopyText.Text = L.T("COPIADO");
            await Task.Delay(1500);
        }
        catch (Exception ex)
        {
            await Dialogs.Warn(L.F("Não foi possível copiar o resultado: {0}", ex.Message));
        }
        finally { BtnCopyText.Text = L.T("COPIAR RESULTADO"); }
    }
}
