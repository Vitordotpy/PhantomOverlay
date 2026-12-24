using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Material.Icons;
using Material.Icons.Avalonia;
using PhantomOverlay.Services;
using PhantomOverlay.Wallpaper;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// Papel de parede animado: liga e desliga o motor (WallpaperService), escolhe onde mostrar (um por monitor ou um só
/// por todos), o encaixe e o efeito, cuida da biblioteca (com miniaturas e arrastar arquivos) e mostra quanto custa.
/// </summary>
public partial class WallpaperPage : PageBase
{
    private static WallpaperSettings S => Hub.Settings.Wallpaper;

    private readonly Dictionary<string, Border> _tiles = new();
    private List<WallpaperMonitor> _monitors = new();
    private string? _target; // monitor sendo editado (modo "um por monitor")
    private bool _loading = true;

    public WallpaperPage()
    {
        InitializeComponent();
        RbMonitor.IsChecked = S.Layout != "span";
        RbSpan.IsChecked = S.Layout == "span";
        Select(CmbFps, S.FpsLimit.ToString());
        if (CmbFps.SelectedItem == null) Select(CmbFps, "30");
        ChkHw.IsChecked = S.HardwareDecode;
        ChkFull.IsChecked = S.PauseOnFullscreen;
        ChkBattery.IsChecked = S.PauseOnBattery;
        ChkLock.IsChecked = S.PauseOnLock;
        ChkSound.IsChecked = S.Sound;
        SldVolume.Value = S.Volume;
        VolText.Text = $"{S.Volume}%";
        LibraryHint.Text = L.T("Clique num item para pôr no monitor escolhido. Dá para arrastar arquivos para esta tela.");
        NoteOs.Text = OperatingSystem.IsWindows()
            ? L.T("No Windows, o vídeo fica atrás dos ícones da área de trabalho. Ao parar, o PhantomOverlay pede ao Windows para redesenhar o papel de parede de antes.")
            : L.T("No Linux (X11), o papel de parede é uma janela do tipo área de trabalho, abaixo de tudo. No GNOME (Zorin, Ubuntu), os ícones da área de trabalho também são uma janela desse tipo: o PhantomOverlay fica abaixo dela, então os ícones continuam por cima. Se algum dia o vídeo cobrir os ícones, desligue e ligue de novo.");
        _loading = false;

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropOverlay.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);

        WallpaperService.StateChanged += () => { if (IsVisible) RefreshStatus(); };
        Hub.Tick += () => { if (IsVisible) RefreshCost(); };
    }

    public override void OnShown()
    {
        FillMonitors();
        BuildLibrary();
        RefreshTarget();
        RefreshStatus();
        RefreshCost();
    }

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == tag);

    private static string? TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    // ---------------- Estado ----------------

    private void BtnToggle_Click(object? sender, RoutedEventArgs e)
    {
        ShowProblem(null);
        bool on = !S.Enabled;
        if (on && !HasAnything())
        {
            ShowProblem(L.T("Escolha antes o que mostrar: clique num item da biblioteca."));
            return;
        }
        WallpaperService.SetOn(on);
        RefreshStatus();
    }

    /// <summary>Há algo escolhido para algum monitor (no modo atual)?</summary>
    private bool HasAnything() => S.Layout == "span"
        ? S.Item(S.Span.ItemId) != null
        : _monitors.Any(m => S.Monitors.TryGetValue(m.Key, out var s) && S.Item(s.ItemId) != null);

    private void RefreshStatus()
    {
        string? why = WallpaperEngine.Unsupported(out bool blocking);
        var st = WallpaperEngine.Status;
        WarnCard.IsVisible = why != null || st.Note != null;
        WarnText.Text = string.Join("\n", new[] { why, st.Note }.Where(x => x != null));

        bool on = S.Enabled && !blocking;
        bool running = on && st.Running && st.Error == null;
        bool paused = running && st.Surfaces.Count > 0 && st.Surfaces.All(s => s.Paused);
        StatusText.Text = blocking ? L.T("Indisponível nesta sessão")
            : !S.Enabled ? L.T("Desligado")
            : st.Error != null ? L.T("Parou com erro")
            : !HasAnything() ? L.T("Ligado, sem nada escolhido")
            : !st.Running ? L.T("Ligando...")
            : paused ? L.T("Pausado") : L.T("Ligado");
        StatusDot.Fill = new SolidColorBrush(Color.Parse(st.Error != null && S.Enabled ? "#FF5A5A" : paused ? "#FFC24B" : running ? "#4ADE80" : on ? "#FFC24B" : "#6B6B6B"));
        ErrorText.Text = S.Enabled ? st.Error ?? "" : "";
        ErrorText.IsVisible = ErrorText.Text.Length > 0;
        ToggleText.Text = S.Enabled ? L.T("DESLIGAR") : L.T("LIGAR");
        ToggleIcon.Kind = S.Enabled ? MaterialIconKind.Stop : MaterialIconKind.Play;
        BtnToggle.IsEnabled = S.Enabled || !blocking;

        SurfaceList.Children.Clear();
        if (S.Enabled)
            foreach (var s in st.Surfaces)
            {
                string line = $"{s.Name}: {s.State}";
                if (s.Error == null && s.Info.Length > 0) line += $" · {s.Info}";
                if (s.Fps > 0 && !s.Paused) line += $" · {s.Fps:0} FPS";
                var tb = new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                tb.Foreground = s.Error != null ? new SolidColorBrush(Color.Parse("#FF5A5A")) : (IBrush?)this.FindResource("Muted") ?? Brushes.Gray;
                if (s.Error != null) tb.Text += "\n" + s.Error;
                SurfaceList.Children.Add(tb);
            }
        SurfaceList.IsVisible = SurfaceList.Children.Count > 0;
    }

    private void RefreshCost()
    {
        var st = WallpaperEngine.Status;
        bool running = S.Enabled && st.Running;
        CostCpu.Text = running && st.CpuTotal is double t && st.CpuCore is double c
            ? L.F("Processador: {0:0.0}% do total ({1:0}% de um núcleo)", t, c)
            : L.F("Processador: {0}", running ? L.T("medindo...") : L.T("nada (desligado)"));
        float? gpu = Hub.MainGpuLoad();
        CostGpu.Text = gpu is float g ? L.F("Placa de vídeo (tudo junto): {0:0}%", g) : L.T("Placa de vídeo: sem leitura");
        uint? dec = running ? WallpaperService.NvidiaDecoderLoad() : null;
        string hw = st.HwDecoders.Count > 0 ? string.Join(", ", st.HwDecoders) : L.T("nenhuma (processador ou sem vídeo)");
        CostDec.Text = !running ? "" : dec is uint d ? L.F("Decodificação na placa: {0} · uso do NVDEC {1}%", hw, d) : L.F("Decodificação na placa: {0}", hw);
        CostDec.IsVisible = CostDec.Text.Length > 0;
        CostGl.Text = running && st.Gl.Length > 0 ? L.F("Desenho: {0}", st.Gl) : "";
        CostGl.IsVisible = CostGl.Text.Length > 0;
    }

    private void ShowProblem(string? text)
    {
        ProblemText.Text = text ?? "";
        ProblemText.IsVisible = !string.IsNullOrEmpty(text);
    }

    // ---------------- Onde mostrar ----------------

    private void FillMonitors()
    {
        _monitors = WallpaperService.Monitors();
        bool was = _loading;
        _loading = true;
        var items = _monitors.Select(m => new ComboBoxItem
        {
            Content = $"{m.Name} · {m.W}×{m.H}" + (m.Primary ? " · " + L.T("principal") : ""),
            Tag = m.Key,
        }).ToList();
        CmbMonitor.ItemsSource = items;
        if (_target == null || _monitors.All(m => m.Key != _target))
            _target = (_monitors.FirstOrDefault(m => m.Primary) ?? _monitors.FirstOrDefault())?.Key;
        CmbMonitor.SelectedItem = items.FirstOrDefault(i => i.Tag as string == _target);
        _loading = was;
    }

    /// <summary>A escolha que a tela edita agora: a do modo estendido ou a do monitor selecionado.</summary>
    private WallpaperSlot? CurrentSlot => S.Layout == "span" ? S.Span : _target != null ? WallpaperService.SlotFor(_target) : null;

    private void RefreshTarget()
    {
        bool span = S.Layout == "span";
        MonitorPanel.IsVisible = !span && _monitors.Count > 1;
        var slot = CurrentSlot;
        var item = S.Item(slot?.ItemId);
        ShowingLabel.Text = span ? L.T("EM TODOS OS MONITORES") : _monitors.Count > 1 ? L.T("NESTE MONITOR") : L.T("MOSTRANDO");
        ShowingText.Text = item != null ? $"{item.Name} ({WallpaperKinds.Label(item.Kind)})" : L.T("Nada (fica o fundo do sistema)");
        BtnClear.IsEnabled = item != null;
        bool was = _loading;
        _loading = true;
        Select(CmbFit, slot?.Fit ?? WallpaperFit.Fill);
        Select(CmbEffect, slot?.Effect ?? WallpaperEffect.None);
        CmbFit.IsEnabled = CmbEffect.IsEnabled = slot != null;
        _loading = was;
        foreach (var (id, tile) in _tiles)
            tile.Classes.Set("inuse", S.Item(id) is { } it && WallpaperService.InUse(it));
    }

    private void Layout_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton { IsChecked: true } rb) return;
        S.Layout = rb == RbSpan ? "span" : "monitor";
        // Primeira vez no modo estendido: começa com o que está no monitor escolhido.
        if (S.Layout == "span" && S.Span.ItemId == null && _target != null && S.Monitors.TryGetValue(_target, out var m))
        {
            S.Span.ItemId = m.ItemId;
            S.Span.Fit = m.Fit;
            S.Span.Effect = m.Effect;
        }
        Changed();
    }

    private void Monitor_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _target = TagOf(CmbMonitor);
        RefreshTarget();
    }

    private void Look_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || CurrentSlot is not { } slot) return;
        slot.Fit = TagOf(CmbFit) ?? WallpaperFit.Fill;
        slot.Effect = TagOf(CmbEffect) ?? WallpaperEffect.None;
        Changed();
    }

    private void BtnClear_Click(object? sender, RoutedEventArgs e)
    {
        if (CurrentSlot is not { } slot) return;
        slot.ItemId = null;
        Changed();
    }

    /// <summary>Salva, manda ao motor e atualiza a tela.</summary>
    private void Changed()
    {
        WallpaperService.Save();
        WallpaperService.Apply();
        RefreshTarget();
        RefreshStatus();
    }

    // ---------------- Desempenho e som ----------------

    private void Fps_Changed(object? sender, SelectionChangedEventArgs e) => Perf_Changed(sender, e);

    private void Perf_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (int.TryParse(TagOf(CmbFps), out int fps)) S.FpsLimit = fps;
        S.HardwareDecode = ChkHw.IsChecked == true;
        S.PauseOnFullscreen = ChkFull.IsChecked == true;
        S.PauseOnBattery = ChkBattery.IsChecked == true;
        S.PauseOnLock = ChkLock.IsChecked == true;
        Changed();
    }

    private void Sound_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.Sound = ChkSound.IsChecked == true;
        Changed();
    }

    private void Volume_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        S.Volume = (int)Math.Round(SldVolume.Value);
        VolText.Text = $"{S.Volume}%";
        // O volume vale na hora (o motor lê a opção a cada bloco de som); salvar e reaplicar pode esperar.
        if (S.Enabled) WallpaperService.Apply();
        SaveSoon();
    }

    // ---------------- Biblioteca ----------------

    private async void BtnAdd_Click(object? sender, RoutedEventArgs e)
    {
        var all = WallpaperKinds.All.Select(x => "*" + x).ToArray();
        var files = await Dialogs.OpenFiles(L.T("Escolha vídeos, animações, imagens ou shaders"),
            (L.T("Papéis de parede"), all),
            (L.T("Vídeo"), WallpaperKinds.Video.Select(x => "*" + x).ToArray()),
            (L.T("Animação"), WallpaperKinds.Animated.Concat(new[] { ".png", ".webp" }).Select(x => "*" + x).ToArray()),
            (L.T("Imagem"), WallpaperKinds.Image.Select(x => "*" + x).ToArray()),
            (L.T("Shader"), WallpaperKinds.Shader.Select(x => "*" + x).ToArray()));
        await Import(files);
    }

    private async Task Import(IReadOnlyCollection<string> files)
    {
        if (files.Count == 0) return;
        BtnAdd.IsEnabled = false;
        ShowProblem(null);
        try
        {
            var (added, bad) = await WallpaperService.Import(files);
            if (bad.Count > 0) ShowProblem(L.T("Não deu para adicionar:") + "\n" + string.Join("\n", bad));
            BuildLibrary();
            // Um arquivo só, e nada escolhido ainda: já põe na tela que está sendo editada.
            if (added.Count == 1 && CurrentSlot is { ItemId: null } slot)
            {
                slot.ItemId = added[0].Id;
                Changed();
            }
        }
        finally { BtnAdd.IsEnabled = true; }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        bool files = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.IsVisible = files;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        var paths = (e.DataTransfer.TryGetFiles() ?? Array.Empty<IStorageItem>())
            .Select(f => f.TryGetLocalPath()).Where(p => p != null).Select(p => p!).ToList();
        e.Handled = true;
        await Import(paths);
    }

    private void BuildLibrary()
    {
        _tiles.Clear();
        LibraryPanel.Children.Clear();
        foreach (var item in S.Library) LibraryPanel.Children.Add(BuildTile(item));
        EmptyText.IsVisible = S.Library.Count == 0;
        RefreshTarget();
    }

    private Control BuildTile(WallpaperItem item)
    {
        var image = new Image { Width = 192, Height = 108, Stretch = Stretch.UniformToFill };
        var placeholder = new MaterialIcon { Kind = KindIcon(item.Kind), Width = 32, Height = 32, Foreground = (IBrush?)this.FindResource("Faint") ?? Brushes.Gray };
        var picture = new Border
        {
            Width = 192, Height = 108, CornerRadius = new CornerRadius(8), ClipToBounds = true,
            Background = (IBrush?)this.FindResource("Card") ?? Brushes.Black,
            Child = new Panel { Children = { placeholder, image } },
        };
        bool exists = File.Exists(item.FullPath);
        if (exists)
            _ = LoadThumb(item, image, placeholder);
        else
            placeholder.Kind = MaterialIconKind.FileAlertOutline;

        // Nome dos exemplos traduzido (as chaves estão em wallpaper.*.json); os da pessoa ficam como estão.
        var name = new TextBlock { Text = item.Example ? L.T(item.Name) : item.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 8, 0, 0) };
        string sub = WallpaperKinds.Label(item.Kind) + " · " + Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant()
                     + (item.Example ? " · " + L.T("exemplo") : "") + (exists ? "" : " · " + L.T("arquivo sumiu"));
        var kind = new TextBlock { Text = sub, FontSize = 11, Margin = new Thickness(2, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        kind.Foreground = (IBrush?)this.FindResource(exists ? "Muted" : "Faint") ?? Brushes.Gray;

        var del = new Button { Content = new MaterialIcon { Kind = MaterialIconKind.TrashCanOutline, Width = 16, Height = 16 }, Padding = new Thickness(6), VerticalAlignment = VerticalAlignment.Bottom };
        del.Classes.Add("link");
        ToolTip.SetTip(del, L.T("Tirar da biblioteca (o arquivo não é apagado)"));
        del.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!await Dialogs.Confirm(L.F("Tirar \"{0}\" da biblioteca? O arquivo original não é apagado.", item.Name))) return;
            WallpaperService.Remove(item);
            BuildLibrary();
            RefreshStatus();
        };

        var info = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var texts = new StackPanel { Children = { name, kind } };
        Grid.SetColumn(del, 1);
        info.Children.Add(texts);
        info.Children.Add(del);

        var tile = new Border { Child = new StackPanel { Children = { picture, info } } };
        tile.Classes.Add("tile");
        ToolTip.SetTip(tile, item.FullPath);
        tile.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || e.Handled) return;
            if (!exists) { ShowProblem(L.F("O arquivo não existe mais: {0}", item.FullPath)); return; }
            if (CurrentSlot is not { } slot) return;
            ShowProblem(null);
            slot.ItemId = item.Id;
            if (item.Kind != WallpaperKind.Image) slot.Effect = WallpaperEffect.None;
            Changed();
            if (!S.Enabled) ShowProblem(L.T("Escolhido. Clique em LIGAR para mostrar."));
        };
        _tiles[item.Id] = tile;
        return tile;
    }

    private static async Task LoadThumb(WallpaperItem item, Image image, MaterialIcon placeholder)
    {
        var bmp = await WallpaperService.Thumb(item);
        if (bmp != null) image.Source = bmp;
        else placeholder.Kind = MaterialIconKind.FileAlertOutline;
    }

    private static MaterialIconKind KindIcon(WallpaperKind k) => k switch
    {
        WallpaperKind.Video => MaterialIconKind.FilmstripBox,
        WallpaperKind.Animated => MaterialIconKind.Animation,
        WallpaperKind.Shader => MaterialIconKind.CodeBraces,
        _ => MaterialIconKind.ImageOutline,
    };
}
