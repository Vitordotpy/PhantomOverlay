using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Material.Icons;
using PhantomOverlay.Controls;
using PhantomOverlay.Services;
using PhantomOverlay.Space;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Uso do espaço: escaneia uma unidade ou pasta e mostra um treemap (SpaceTreemap) com o que ocupa o disco,
/// atualizado ao vivo durante a varredura. Lógica em PhantomOverlay.Core/Space (SpaceScanner, SquarifiedLayout).
///
/// Ferramenta de desenvolvimento: a variável de ambiente PHANTOM_SPACE_AUTOSCAN=&lt;pasta&gt; inicia a varredura
/// dessa pasta na primeira vez que a tela abre (usada com --screenshot). Sem a variável, nada muda.
/// </summary>
public partial class SpacePage : PageBase
{
    private static readonly long[] MinSizes = { 0, 1L << 20, 10L << 20, 50L << 20, 100L << 20, 500L << 20, 1L << 30 };

    private SpaceScanner? _scanner;
    private CancellationTokenSource? _cts;
    private SpaceNode? _tree;           // raiz da última varredura completa
    private SpaceNode? _view;           // pasta mostrada no mapa
    private SpaceDrive? _drive;         // unidade da varredura (livre/total)
    private string? _target;            // caminho escolhido para escanear
    private string? _customPath;        // pasta escolhida em "Escolher pasta…"
    private TimeSpan _lastElapsed;
    private long _lastErrors;
    private bool _autoScanDone;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _extDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public SpacePage()
    {
        InitializeComponent();
        Map.EmptyText = L.T("Escolha uma unidade ou pasta e clique em ESCANEAR.");
        Map.ZoomRequested += SetView;
        Map.UpRequested += GoUp;
        Map.ItemContextRequested += ShowContextMenu;
        _timer.Tick += (_, _) => LiveUpdate();
        _extDebounce.Tick += (_, _) => { _extDebounce.Stop(); Map.Highlight = SpaceTypes.ParseExtensions(ExtFilter.Text); };
        ActualThemeVariantChanged += (_, _) => Dispatcher.UIThread.Post(() => { BuildLegend(); UpdateList(); }, DispatcherPriority.Background);

        DeviceWatcher.DrivesChanged += () => _ = BuildTargetsAsync();
        _ = BuildTargetsAsync();
        BuildLegend();
        UpdateSummary();
        UpdateBreadcrumb();
    }

    public override void OnShown()
    {
        if (!_autoScanDone)
        {
            _autoScanDone = true;
            string? auto = Environment.GetEnvironmentVariable("PHANTOM_SPACE_AUTOSCAN");
            if (!string.IsNullOrWhiteSpace(auto) && Directory.Exists(auto))
            {
                _customPath = auto;
                _ = BuildTargetsAsync().ContinueWith(_ => Dispatcher.UIThread.Post(() => StartScan(auto)));
            }
        }
    }

    public override void OnAppClosing()
    {
        _cts?.Cancel();
        _timer.Stop();
    }

    // ================= Onde escanear =================

    private sealed record Target(string Path, string Text, string Tip);

    private async Task BuildTargetsAsync()
    {
        List<Target> targets;
        if (OperatingSystem.IsWindows())
        {
            targets = DeviceWatcher.Drives
                .Where(d => d.Total > 0)
                .Select(d => new Target(d.Letter + "\\", string.IsNullOrWhiteSpace(d.Label) ? d.Letter : $"{d.Letter}  {d.Label}",
                                        $"{d.Sizes}" + (d.Meta.Length > 0 ? $"\n{d.Meta}" : "")))
                .ToList();
        }
        else
        {
            var list = await Task.Run(SpaceDrives.ListUnix);
            targets = list.Select(d => new Target(d.Path, d.Title,
                L.F("{0} usados · {1} livres de {2}", SpaceFormat.Size(d.Total - d.Free), SpaceFormat.Size(d.Free), SpaceFormat.Size(d.Total)))).ToList();
        }
        if (_customPath != null && !targets.Any(t => SamePath(t.Path, _customPath)))
            targets.Add(new Target(_customPath, ShortName(_customPath), _customPath));

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TargetChips.Children.Clear();
            foreach (var t in targets)
            {
                var chip = new RadioButton
                {
                    Content = t.Text, GroupName = "spaceTarget", Tag = t.Path, Classes = { "chip", "nopersist" },
                };
                ToolTip.SetTip(chip, t.Tip);
                chip.IsCheckedChanged += (_, _) => { if (chip.IsChecked == true) _target = (string)chip.Tag!; };
                TargetChips.Children.Add(chip);
            }
            // Mantém a escolha; senão a unidade do sistema (ou a primeira).
            string? want = _target ?? (OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory) : "/");
            var pick = TargetChips.Children.OfType<RadioButton>().FirstOrDefault(c => SamePath((string)c.Tag!, want))
                       ?? TargetChips.Children.OfType<RadioButton>().FirstOrDefault();
            if (pick != null) pick.IsChecked = true;
        });
    }

    private static bool SamePath(string? a, string? b)
        => a != null && b != null && string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'),
               OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string ShortName(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private async void BtnPick_Click(object? sender, RoutedEventArgs e)
    {
        if (_scanner?.IsRunning == true) return;
        string? path = await Dialogs.PickFolder(L.T("Escolher pasta para escanear"));
        if (string.IsNullOrEmpty(path)) return;
        _customPath = path;
        _target = path;
        await BuildTargetsAsync();
        StartScan(path);
    }

    private void BtnScan_Click(object? sender, RoutedEventArgs e)
    {
        if (_target != null) StartScan(_target);
    }

    private void BtnStop_Click(object? sender, RoutedEventArgs e) => _cts?.Cancel();

    // ================= Varredura =================

    private async void StartScan(string path, SpaceNode? replace = null)
    {
        if (_scanner?.IsRunning == true) return;
        if (!Directory.Exists(path))
        {
            await Dialogs.Warn(L.F("A pasta não existe ou não está acessível:\n{0}", path));
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var opt = new SpaceScanOptions { SmallFileThreshold = SpaceScanOptions.SuggestedThreshold(path) };
        SpaceScanner scanner;
        try { scanner = new SpaceScanner(path, opt, replace); }
        catch (Exception ex) { await Dialogs.Warn(L.F("Não foi possível escanear:\n{0}", ex.Message)); return; }
        _scanner = scanner;

        if (replace == null)
        {
            _tree = scanner.Root;
            _drive = SpaceDrives.FindDrive(path);
        }
        SetView(scanner.Root);
        Map.EmptyText = L.T("Lendo…");

        BtnScan.IsEnabled = false;
        BtnPick.IsEnabled = false;
        BtnStop.IsEnabled = true;
        ScanBar.Opacity = 1;
        _timer.Start();
        LiveUpdate();

        try { await scanner.RunAsync(_cts.Token); }
        catch (Exception ex) { ScanStatus.Text = L.F("Erro na varredura: {0}", ex.Message); }

        _timer.Stop();
        if (replace != null && !scanner.Canceled && _scanner == scanner)
        {
            var node = scanner.SpliceInto();
            SetView(node);
        }
        _lastElapsed = scanner.Elapsed;
        _lastErrors = scanner.Progress.Errors;
        BtnScan.IsEnabled = true;
        BtnPick.IsEnabled = true;
        BtnStop.IsEnabled = false;
        ScanBar.Opacity = 0;
        ScanBar.IsIndeterminate = false;
        Map.EmptyText = L.T("Nada para mostrar: a pasta está vazia ou sem acesso.");
        Map.Refresh();
        UpdateList();
        UpdateSummary();
        UpdateBreadcrumb();

        var root = scanner.Root;
        ScanStatus.Text = L.F(scanner.Canceled ? "Interrompido em {0} · {1} arquivos · {2} pastas · {3}" : "Concluído em {0} · {1} arquivos · {2} pastas · {3}",
                              SpaceFormat.Duration(scanner.Elapsed), SpaceFormat.Count(root.Files), SpaceFormat.Count(root.Folders), SpaceFormat.Size(root.Size)) +
                          (_lastErrors > 0 ? " · " + L.F("{0} pastas sem acesso", SpaceFormat.Count(_lastErrors)) : "");
        ScanPath.Text = scanner.Canceled ? L.T("o mapa mostra o que foi lido até parar") : "";
    }

    private void LiveUpdate()
    {
        var s = _scanner;
        if (s == null) return;
        var p = s.Progress;
        if (p.Running)
        {
            ScanStatus.Text = L.F("Escaneando… {0} arquivos · {1} pastas · {2} · {3}",
                                  SpaceFormat.Count(p.Files), SpaceFormat.Count(p.Folders), SpaceFormat.Size(p.Bytes), SpaceFormat.Duration(p.Elapsed));
            ScanPath.Text = p.CurrentPath;
            // Unidade inteira: a barra anda pelo espaço usado; pasta: indeterminada.
            long used = _drive != null ? _drive.Total - _drive.Free : 0;
            bool driveRoot = s.Replaces == null && _drive != null && SamePath(_drive.Path, s.RootPath) && used > 0;
            ScanBar.IsIndeterminate = !driveRoot;
            if (driveRoot) ScanBar.Value = Math.Min(0.99, (double)p.Bytes / used);
        }
        Map.Refresh();
        UpdateList();
        UpdateSummary();
        foreach (var b in Crumbs.Children.OfType<Button>())
            if (b.Tag is SpaceNode n) b.Content = CrumbText(n);
    }

    private static string CrumbText(SpaceNode n) => $"{n.Name}  ·  {SpaceFormat.Size(n.Size)}";

    // ================= Navegação no mapa =================

    private void SetView(SpaceNode node)
    {
        _view = node;
        Map.Root = node;
        UpdateBreadcrumb();
        UpdateList();
    }

    private void GoUp()
    {
        if (_view?.Parent is { } p) SetView(p);
    }

    private void BtnUp_Click(object? sender, RoutedEventArgs e) => GoUp();

    private void UpdateBreadcrumb()
    {
        Crumbs.Children.Clear();
        BtnUp.IsEnabled = _view?.Parent != null;
        if (_view == null)
        {
            Crumbs.Children.Add(new TextBlock { Text = L.T("Nenhuma varredura ainda"), Classes = { "faint" }, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            return;
        }
        var chain = new List<SpaceNode>();
        for (var n = _view; n != null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        // Caminhos longos: mostra o começo, "…" e os últimos níveis.
        const int maxShown = 7;
        for (int i = 0; i < chain.Count; i++)
        {
            if (chain.Count > maxShown && i >= 1 && i < chain.Count - (maxShown - 2))
            {
                if (i == 1) Crumbs.Children.Add(Sep("…"));
                continue;
            }
            var node = chain[i];
            if (i > 0) Crumbs.Children.Add(Sep("›"));
            var b = new Button
            {
                Content = CrumbText(node),
                Classes = { "crumb" },
                Tag = node,
            };
            if (node == _view) b.Classes.Add("current");
            b.Click += (_, _) => SetView(node);
            Crumbs.Children.Add(b);
        }

        static TextBlock Sep(string s) => new()
        {
            Text = s, Classes = { "faint" }, FontSize = 12.5, Margin = new Thickness(2, 0), VerticalAlignment = VerticalAlignment.Center,
        };
    }

    // ================= Lista e resumo =================

    public sealed class ItemRow
    {
        public required SpaceNode Node { get; init; }
        public required string Name { get; init; }
        public required string Path { get; init; }
        public required string SizeText { get; init; }
        public required string PctText { get; init; }
        public required double Fraction { get; init; }
        public required IBrush Swatch { get; init; }
        public required MaterialIconKind Icon { get; init; }
    }

    private void UpdateList()
    {
        var view = _view;
        if (view == null) { BigList.ItemsSource = null; ListCount.Text = ""; return; }
        var kids = view.SortedChildren();
        long total = Math.Max(1, view.Size);
        var folderBrush = ThemeService.Brush("Muted");
        var rows = kids.Take(30).Where(k => k.Size > 0).Select(k => new ItemRow
        {
            Node = k,
            Name = k.Name,
            Path = k.FullPath,
            SizeText = SpaceFormat.Size(k.Size),
            PctText = SpaceFormat.Percent((double)k.Size / total),
            Fraction = (double)k.Size / total,
            Swatch = k.IsFolder ? folderBrush : new ImmutableSolidColorBrush(SpaceTreemap.GroupColor(k.Group)),
            Icon = k.IsFolder ? MaterialIconKind.Folder
                 : k.Kind == SpaceKind.SmallFiles ? MaterialIconKind.FileMultiple
                 : MaterialIconKind.File,
        }).ToList();
        BigList.ItemsSource = rows;
        ListCount.Text = kids.Length > rows.Count ? L.F("{0} de {1}", rows.Count, SpaceFormat.Count(kids.Length)) : "";
    }

    private void BigItem_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ItemRow row) return;
        if (row.Node.IsFolder) SetView(row.Node);
        else ShowContextMenu(row.Node, sender as Control);
    }

    private void UpdateSummary()
    {
        var rows = new List<(string Label, string Value)>();
        var root = _tree;
        if (root == null)
        {
            rows.Add(("Escaneado", "—"));
        }
        else
        {
            rows.Add(("Pasta escaneada", ShortName(root.FullPath)));
            rows.Add(("Total", SpaceFormat.Size(root.Size)));
            rows.Add(("No disco (aprox.)", SpaceFormat.Size(root.Allocated)));
            rows.Add(("Arquivos", SpaceFormat.Count(root.Files)));
            rows.Add(("Pastas", SpaceFormat.Count(root.Folders)));
            if (_drive != null)
            {
                rows.Add(("Livre na unidade", L.F("{0} de {1}", SpaceFormat.Size(_drive.Free), SpaceFormat.Size(_drive.Total))));
            }
            bool running = _scanner?.IsRunning == true;
            rows.Add(("Tempo", running ? SpaceFormat.Duration(_scanner!.Elapsed) + "…" : SpaceFormat.Duration(_lastElapsed)));
            if (!running && _lastErrors > 0) rows.Add(("Sem acesso", L.F("{0} pastas", SpaceFormat.Count(_lastErrors))));
            if (_view != null && _view != root)
                rows.Add(("Pasta aberta", $"{SpaceFormat.Size(_view.Size)} · {SpaceFormat.Percent(root.Size > 0 ? (double)_view.Size / root.Size : 0)}"));
        }

        SummaryGrid.Children.Clear();
        SummaryGrid.RowDefinitions.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            SummaryGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var l = new TextBlock { Text = L.T(rows[i].Label), Classes = { "muted" }, FontSize = 12, Margin = new Thickness(0, 3) };
            var v = new TextBlock
            {
                Text = rows[i].Value, FontSize = 12, Margin = new Thickness(12, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180,
            };
            Grid.SetRow(l, i);
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            SummaryGrid.Children.Add(l);
            SummaryGrid.Children.Add(v);
        }
    }

    // ================= Filtros e legenda =================

    private void ColorMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (Map == null) return;
        bool depth = ColorByDepth.IsChecked == true;
        Map.ColorByDepth = depth;
        Legend.IsVisible = !depth;
    }

    private void MinSize_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (Map == null) return;
        int i = Math.Clamp((int)Math.Round(MinSize.Value), 0, MinSizes.Length - 1);
        Map.MinBytes = MinSizes[i];
        MinSizeText.Text = i == 0 ? L.T("Todos") : L.F("a partir de {0}", SpaceFormat.Size(MinSizes[i]));
    }

    private void ExtFilter_Changed(object? sender, TextChangedEventArgs e)
    {
        _extDebounce.Stop();
        _extDebounce.Start();
    }

    private void BuildLegend()
    {
        Legend.Children.Clear();
        foreach (var g in SpaceTypes.AllGroups)
        {
            Legend.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 14, 2),
                Children =
                {
                    new Border
                    {
                        Width = 10, Height = 10, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center,
                        Background = new ImmutableSolidColorBrush(SpaceTreemap.GroupColor(g)), Margin = new Thickness(0, 0, 6, 0),
                    },
                    new TextBlock { Text = SpaceTypes.GroupName(g), FontSize = 11.5, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center },
                }
            });
        }
    }

    // ================= Menu do botão direito =================

    private void ShowContextMenu(SpaceNode node) => ShowContextMenu(node, Map);

    private void ShowContextMenu(SpaceNode node, Control? anchor)
    {
        bool running = _scanner?.IsRunning == true;
        var folder = node.IsFolder ? node : node.Parent;
        var items = new List<Control>();

        MenuItem Item(string header, MaterialIconKind icon, Action act, bool enabled = true)
        {
            var mi = new MenuItem
            {
                Header = L.T(header), IsEnabled = enabled,
                Icon = new Material.Icons.Avalonia.MaterialIcon { Kind = icon, Width = 15, Height = 15 },
            };
            mi.Click += (_, _) => act();
            return mi;
        }

        string openText = OperatingSystem.IsWindows() ? "Abrir no Explorer" : "Abrir pasta";
        items.Add(Item(openText, MaterialIconKind.FolderOpenOutline, () => OpenInFileManager(node)));
        items.Add(Item("Copiar caminho", MaterialIconKind.ContentCopy, () => CopyPath(node.Kind == SpaceKind.SmallFiles ? node.FolderPath : node.FullPath)));
        if (node.IsFolder && node != _view)
            items.Add(Item("Entrar nesta pasta", MaterialIconKind.ArrowDownRight, () => SetView(node)));
        if (_view?.Parent != null)
            items.Add(Item("Subir um nível", MaterialIconKind.ArrowUp, GoUp));
        if (folder != null)
        {
            items.Add(new Separator());
            items.Add(Item("Escanear de novo esta pasta", MaterialIconKind.Refresh, () => Rescan(folder), !running));
        }

        var menu = new ContextMenu { ItemsSource = items };
        menu.Open(anchor ?? Map);
    }

    private void Rescan(SpaceNode folder)
    {
        string path = folder.FullPath;
        if (folder.Parent == null || folder == _tree)
        {
            _target = path;
            StartScan(path);
        }
        else StartScan(path, folder);
    }

    private static void OpenInFileManager(SpaceNode node)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (node.Kind == SpaceKind.File)
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{node.FullPath}\"") { UseShellExecute = true });
                else
                    Dialogs.OpenUrl(node.FolderPath);
            }
            else Dialogs.OpenUrl(node.FolderPath); // xdg-open na pasta
        }
        catch { }
    }

    private async void CopyPath(string path)
    {
        try
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb != null) await cb.SetTextAsync(path);
        }
        catch { }
    }
}
