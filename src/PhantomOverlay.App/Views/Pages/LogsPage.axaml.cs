using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Logs: as últimas linhas do AppLog ao vivo, com filtro por nível e área, e os botões para mandar o log a alguém
/// (copiar com o cabeçalho de versão e sistema, salvar em arquivo, abrir a pasta dos arquivos, limpar a lista).
/// </summary>
public partial class LogsPage : PageBase
{
    private sealed record Row(string Text, IBrush Brush);

    private static readonly IBrush WarnBrush = new SolidColorBrush(Color.Parse("#D9A21B"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#FF5A5A"));
    private static readonly string[] KnownAreas = { "App", "Share", "Overlay", "Upscale", "Sensores", "MangoHud", "Wallpaper" };

    private readonly AvaloniaList<Row> _rows = new();
    private readonly List<LogEntry> _pending = new();
    private readonly DispatcherTimer _timer;
    private bool _reload = true;
    private volatile bool _active;
    private bool _fillingAreas;

    protected override bool PersistState => false;

    public LogsPage()
    {
        InitializeComponent();
        LstLog.ItemsSource = _rows;
        LstLog.ItemTemplate = new FuncDataTemplate<Row>((r, _) => new TextBlock
        {
            Text = r?.Text,
            Foreground = r?.Brush ?? Brushes.Gray,
            FontFamily = (FontFamily)Application.Current!.FindResource("Mono")!,
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
        });
        FillAreas();
        FolderText.Text = AppLog.Folder is { } f ? L.F("Arquivos: {0} (até 3 de 2 MB)", f) : L.T("Esta instância não grava arquivo de log.");
        BtnFolder.IsEnabled = AppLog.Folder != null;
        // Com a tela fechada nada se acumula: ao abrir, ela relê o log inteiro.
        AppLog.Added += e =>
        {
            if (!_active) return;
            lock (_pending) _pending.Add(e);
        };
        AppLog.Cleared += () => { lock (_pending) _pending.Clear(); _reload = true; };
        // A lista anda em lotes (uma rajada de linhas não trava a janela), e só com a tela aberta.
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Flush());
    }

    public override void OnShown()
    {
        _reload = true;
        _active = true;
        FillAreas();
        Flush();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _active = false;
        _timer.Stop();
    }

    private LogLevel MinLevel => RbError.IsChecked == true ? LogLevel.Error : RbWarn.IsChecked == true ? LogLevel.Warn : LogLevel.Info;
    private string? Area => CmbArea.SelectedIndex > 0 ? CmbArea.SelectedItem as string : null;

    private bool Passes(LogEntry e) => e.Level >= MinLevel && (Area == null || e.Area == Area);

    private static Row ToRow(LogEntry e) => new(e.ToString(), e.Level switch
    {
        LogLevel.Error => ErrorBrush,
        LogLevel.Warn => WarnBrush,
        _ => (IBrush?)Application.Current?.FindResource("Fg") as IBrush ?? Brushes.Gainsboro,
    });

    private void Flush()
    {
        if (!IsVisible) { _active = false; _timer.Stop(); return; }
        List<LogEntry> add;
        if (_reload)
        {
            _reload = false;
            lock (_pending) _pending.Clear();
            add = AppLog.Snapshot();
            _rows.Clear();
        }
        else
        {
            lock (_pending)
            {
                if (_pending.Count == 0) return;
                add = _pending.ToList();
                _pending.Clear();
            }
        }
        var rows = add.Where(Passes).Select(ToRow).ToList();
        _rows.AddRange(rows);
        if (_rows.Count > AppLog.Capacity) _rows.RemoveRange(0, _rows.Count - AppLog.Capacity);
        if (add.Any(e => !KnownAreas.Contains(e.Area))) FillAreas();
        CountText.Text = L.F("{0} linhas mostradas", _rows.Count);
        if (ChkFollow.IsChecked == true && _rows.Count > 0) LstLog.ScrollIntoView(_rows[^1]);
    }

    private void FillAreas()
    {
        var areas = KnownAreas.Concat(AppLog.Snapshot().Select(e => e.Area)).Distinct().ToList();
        if (CmbArea.ItemCount == areas.Count + 1) return;
        string? keep = Area;
        _fillingAreas = true;
        CmbArea.ItemsSource = new[] { L.T("Todas") }.Concat(areas).ToList();
        CmbArea.SelectedIndex = keep != null ? Math.Max(0, areas.IndexOf(keep) + 1) : 0;
        _fillingAreas = false;
    }

    private void Filter_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true }) Reload();
    }

    private void Area_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_fillingAreas) Reload();
    }

    private void Reload()
    {
        if (_timer == null) return; // durante o InitializeComponent
        _reload = true;
        Flush();
    }

    private async void BtnCopy_Click(object? sender, RoutedEventArgs e)
    {
        StatusText.Text = await CopyLog(this, null) ? L.T("Copiado: cole na conversa com quem pediu.") : L.T("Não foi possível copiar.");
    }

    /// <summary>Copia o log (com o cabeçalho) para a área de transferência. Também usado pelo "Copiar log" do Compartilhar tela.</summary>
    public static async Task<bool> CopyLog(Visual from, Func<LogEntry, bool>? filter)
    {
        try
        {
            var cb = TopLevel.GetTopLevel(from)?.Clipboard;
            if (cb == null) return false;
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, AppLog.Export(filter));
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("App", "Copiar o log falhou", ex);
            return false;
        }
    }

    private async void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await Dialogs.SaveFile(L.T("Salvar o log"), $"PhantomOverlay-log-{DateTime.Now:yyyyMMdd-HHmm}.txt",
                                                  (L.T("Texto"), new[] { "*.txt" }));
            if (path == null) return;
            await File.WriteAllTextAsync(path, AppLog.Export());
            StatusText.Text = L.F("Salvo em {0}", path);
        }
        catch (Exception ex)
        {
            StatusText.Text = L.F("Erro: {0}", ex.Message);
            AppLog.Warn("App", "Salvar o log falhou", ex);
        }
    }

    private void BtnFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (AppLog.Folder is not { } f) return;
        try { Directory.CreateDirectory(f); } catch { }
        Dialogs.OpenUrl(f);
    }

    private void BtnClear_Click(object? sender, RoutedEventArgs e)
    {
        AppLog.Clear();
        _rows.Clear();
        CountText.Text = L.F("{0} linhas mostradas", 0);
        StatusText.Text = L.T("Lista limpa (os arquivos continuam na pasta).");
    }
}
