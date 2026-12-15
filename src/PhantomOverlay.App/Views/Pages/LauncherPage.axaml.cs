using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Biblioteca (JOGOS): lista os jogos instalados, guarda um perfil por jogo e inicia aplicando o perfil.</summary>
public partial class LauncherPage : PageBase
{
    private List<LibGame> _libGames = new();
    private LibGame? _lg;
    private GameProfile? _lp;
    private bool _lLoading, _launcherInited, _saveQueued;
    private CancellationTokenSource? _launchCts;
    private readonly Dictionary<string, string?> _exeGuess = new();

    // Rótulos e dicas em português; traduzidos ao criar os botões (L.T).
    private static readonly (string Label, string Token, string? Hint)[] ExtraPresets =
    {
        ("Pular intro (-novid)", "-novid", null), ("Prioridade alta (-high)", "-high", null), ("Sem limite de FPS (+fps_max 0)", "+fps_max 0", null),
        ("Sem joystick (-nojoy)", "-nojoy", null), ("Abrir console (-console)", "-console", null),
        ("Programas de terceiros (-allow_third_party_software)", "-allow_third_party_software",
         "CS2: libera programas que o modo confiável bloqueia, como a captura de jogo do OBS, ReShade e alguns overlays.\nAtenção: a Valve diz que usar esta opção pode reduzir o seu Fator de Confiança (Trust Factor) no matchmaking."),
    };

    public LauncherPage()
    {
        _lLoading = true; // os chips disparam IsCheckedChanged durante InitializeComponent
        InitializeComponent();
        _lLoading = false;
        if (!OperatingSystem.IsWindows())
        {
            // Linux: jogos nativos não têm .exe (binário ELF ou script); os do Proton/Wine continuam com .exe.
            BtnAddExe.Content = L.T("+ ADICIONAR EXECUTÁVEL");
            BtnPickExe.Content = L.T("ESCOLHER O EXECUTÁVEL");
        }
    }

    /// <summary>Filtros do seletor de executável: no Windows só .exe; no Linux qualquer arquivo (ELF, .sh, AppImage) ou .exe (Proton/Wine).</summary>
    private static (string Name, string[] Patterns)[] ExeFilters() => OperatingSystem.IsWindows()
        ? new[] { (L.T("Programas (*.exe)"), new[] { "*.exe" }) }
        : new[] { (L.T("Todos os arquivos"), new[] { "*" }), (L.T("Programas do Windows (*.exe)"), new[] { "*.exe" }) };

    private static string PickExeTitle => OperatingSystem.IsWindows() ? L.T("Escolha o .exe do jogo") : L.T("Escolha o executável do jogo");

    /// <summary>Linux: avisa se o arquivo escolhido não pode ser executado (sem +x e sem ser .exe do Proton/Wine).</summary>
    private static string? ExecWarning(string file)
    {
        if (OperatingSystem.IsWindows() || file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var mode = File.GetUnixFileMode(file);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                return L.F("Atenção: {0} não tem permissão de execução. Rode \"chmod +x\" nele antes de jogar.", Path.GetFileName(file));
        }
        catch { }
        return null;
    }

    public override void OnShown() => InitLauncher();

    public override void OnAppClosing() => _launchCts?.Cancel();

    private void InitLauncher()
    {
        if (_launcherInited) return;
        _launcherInited = true;
        foreach (var (label, token, hint) in ExtraPresets)
        {
            var b = new Button
            {
                Content = L.T(label), Tag = token,
                Padding = new Thickness(10, 4, 10, 4), FontSize = 11, Margin = new Thickness(0, 0, 6, 6),
            };
            b.Classes.Add("outline");
            if (hint != null) ToolTip.SetTip(b, L.T(hint));
            b.Click += (_, _) =>
            {
                string t = (string)b.Tag!;
                string cur = LExtra.Text ?? "";
                if (!cur.Contains(t, StringComparison.OrdinalIgnoreCase))
                    LExtra.Text = (cur.Trim() + " " + t).Trim();
            };
            LExtraPresets.Children.Add(b);
        }
        _ = ScanGamesAsync();
    }

    // ---------------- Lista ----------------

    private async Task ScanGamesAsync()
    {
        BtnScanGames.IsEnabled = false;
        LGameCount.Text = L.T("Procurando seus jogos…");
        try
        {
            var custom = Hub.Settings.CustomGames.ToList();
            _libGames = await Task.Run(() => GameLibrary.Scan(custom));
            GameMatcher.SetGames(_libGames); // perfis de overlay por jogo usam a mesma lista
            ApplyGameFilter();
            var byStore = _libGames.GroupBy(g => g.Store).Select(x => $"{x.Key} {x.Count()}");
            LGameCount.Text = _libGames.Count == 0
                ? L.T("Nenhum jogo encontrado. Use + ADICIONAR .EXE para incluir um à mão.")
                : L.F("{0} jogos · {1}", _libGames.Count, string.Join(" · ", byStore));
        }
        catch (Exception ex) { LGameCount.Text = L.F("Falhou: {0}", ex.Message); }
        finally { BtnScanGames.IsEnabled = true; }
    }

    private void ApplyGameFilter()
    {
        string q = LGameSearch.Text?.Trim() ?? "";
        string? keep = _lg?.Key;
        var list = _libGames.Where(g => q.Length == 0 || g.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        LGameList.ItemsSource = list;
        if (keep != null) LGameList.SelectedItem = list.FirstOrDefault(g => g.Key == keep);
    }

    private void LGameSearch_Changed(object? sender, TextChangedEventArgs e)
    {
        if (LGameList == null) return;
        ApplyGameFilter();
    }

    private async void BtnScanGames_Click(object? sender, RoutedEventArgs e) => await ScanGamesAsync();

    private async void BtnAddExe_Click(object? sender, RoutedEventArgs e)
    {
        string? file = await Dialogs.OpenFile(PickExeTitle, ExeFilters());
        if (file == null) return;
        if (!Hub.Settings.CustomGames.Any(c => c.Exe.Equals(file, StringComparison.OrdinalIgnoreCase)))
        {
            Hub.Settings.CustomGames.Add(new CustomGame { Name = Path.GetFileNameWithoutExtension(file), Exe = file });
            Hub.Settings.Save();
        }
        await ScanGamesAsync();
        LGameList.SelectedItem = (LGameList.ItemsSource as IEnumerable<LibGame>)?.FirstOrDefault(g => g.Store == "Manual" && g.Id == file);
        if (ExecWarning(file) is string warn) LStatus.Text = warn;
    }

    // ---------------- Perfil ----------------

    private static void SetChip(Panel panel, string tag)
    {
        var chips = panel.Children.OfType<RadioButton>().ToList();
        var hit = chips.FirstOrDefault(c => (string?)c.Tag == tag) ?? chips.FirstOrDefault();
        if (hit != null) hit.IsChecked = true;
    }

    private static string? CheckedTag(Panel panel)
        => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;

    private async void LGameList_Changed(object? sender, SelectionChangedEventArgs e)
    {
        _lg = LGameList.SelectedItem as LibGame;
        if (_lg == null) { LDetail.IsVisible = false; LEmpty.IsVisible = true; _lp = null; return; }
        LDetail.IsVisible = true;
        LEmpty.IsVisible = false;

        var g = _lg;
        if (!Hub.Settings.GameProfiles.TryGetValue(g.Key, out var p)) { p = new GameProfile(); Hub.Settings.GameProfiles[g.Key] = p; }
        _lLoading = true;
        _lp = p;
        LTitle.Text = g.Name;
        LSub.Text = $"{g.Store} · {g.InstallDir}";
        SetChip(LPriorityPanel, p.Priority);
        LChkPlan.IsChecked = p.HighPerfPlan;
        LChkGpu.IsChecked = p.GpuHigh;
        LChkFso.IsChecked = p.DisableFso;
        SetChip(LModePanel, p.WinMode);
        SetChip(LResPanel, p.Res);
        SetChip(LHzPanel, p.Hz.ToString());
        SetChip(LStylePanel, p.Style);
        LExtra.Text = p.Extra;
        LHelpers.ItemsSource = null;
        LHelpers.ItemsSource = p.Helpers;
        LSteamBox.IsVisible = g.IsSteam;
        LSteamNow.Text = g.IsSteam ? SteamNowText(g) : "";
        LGfxNote.Text = g.IsSteam
            ? L.T("Os argumentos só passam a valer na Steam depois de APLICAR NAS OPÇÕES DA STEAM (a Steam é fechada nessa hora). Depois, o JOGAR abre pela Steam normalmente.")
            : g.LaunchUri != null
                ? L.T("Esta loja abre o jogo por um atalho que não aceita argumentos: use as opções de inicialização da própria loja. Desempenho e programas auxiliares funcionam normalmente.")
                : L.T("Os argumentos são enviados direto ao .exe quando você clica em JOGAR.");
        LStatus.Text = "";
        _lLoading = false;
        UpdateLauncherPreview();
        await ShowExeAsync(g, p);
    }

    private async Task ShowExeAsync(LibGame g, GameProfile p)
    {
        string? exe = p.ExePath ?? g.ExePath;
        if (exe == null)
        {
            LExeText.Text = L.T("Procurando o executável…");
            if (!_exeGuess.TryGetValue(g.Key, out exe))
            {
                string dir = g.InstallDir, name = g.Name;
                exe = await Task.Run(() => GameLauncher.FindMainExe(dir, name));
                _exeGuess[g.Key] = exe;
            }
            if (_lg != g) return; // o usuário já trocou de jogo
            LExeText.Text = exe != null ? L.F("Executável (detectado, confirme): {0}", exe) : L.T("Executável não identificado. Ele é descoberto ao jogar, ou escolha manualmente.");
        }
        else LExeText.Text = L.F("Executável: {0}", exe);
    }

    private void SaveProfileFromControls()
    {
        if (_lLoading || _lp == null || LPreview == null) return;
        _lp.Priority = CheckedTag(LPriorityPanel) ?? "normal";
        _lp.HighPerfPlan = LChkPlan.IsChecked == true;
        _lp.GpuHigh = LChkGpu.IsChecked == true;
        _lp.DisableFso = LChkFso.IsChecked == true;
        _lp.WinMode = CheckedTag(LModePanel) ?? "default";
        _lp.Res = CheckedTag(LResPanel) ?? "default";
        _lp.Hz = int.TryParse(CheckedTag(LHzPanel), out int hz) ? hz : 0;
        _lp.Style = CheckedTag(LStylePanel) ?? "source";
        _lp.Extra = LExtra.Text?.Trim() ?? "";
        try { Hub.Settings.Save(); } catch { }
        UpdateLauncherPreview();
    }

    /// <summary>
    /// Mudança feita pelo usuário. Ao trocar de chip, o novo é marcado antes do antigo ser desmarcado: grava depois que o
    /// grupo assentar. Mudanças feitas ao carregar um perfil (_lLoading) são ignoradas.
    /// </summary>
    private void LProfile_Changed(object? sender, RoutedEventArgs e)
    {
        if (_lLoading || _saveQueued) return;
        _saveQueued = true;
        var profile = _lp;
        Dispatcher.UIThread.Post(() =>
        {
            _saveQueued = false;
            if (_lp == profile) SaveProfileFromControls();
        });
    }

    private void LExtra_Changed(object? sender, TextChangedEventArgs e) => SaveProfileFromControls();

    private void UpdateLauncherPreview()
    {
        if (_lp == null || LPreview == null) return;
        string a = GameLauncher.BuildArgs(_lp);
        LPreview.Text = a.Length > 0 ? a : L.T("(nenhum argumento)");
    }

    private void BtnRecommended_Click(object? sender, RoutedEventArgs e)
    {
        if (_lp == null) return;
        _lLoading = true;
        SetChip(LPriorityPanel, "high");
        LChkPlan.IsChecked = true;
        LChkGpu.IsChecked = true;
        LChkFso.IsChecked = true;
        _lLoading = false;
        SaveProfileFromControls();
        LStatus.Text = L.T("Perfil para mais FPS ligado: prioridade alta, Alto desempenho, GPU dedicada e sem otimizações de tela cheia.");
    }

    private async void BtnPickExe_Click(object? sender, RoutedEventArgs e)
    {
        if (_lg == null || _lp == null) return;
        var g = _lg;
        var p = _lp;
        string? file = await OpenFileIn(PickExeTitle, Directory.Exists(g.InstallDir) ? g.InstallDir : null, ExeFilters());
        if (file == null) return;
        p.ExePath = file;
        try { Hub.Settings.Save(); } catch { }
        if (_lg == g) await ShowExeAsync(g, p);
        if (_lg == g && ExecWarning(file) is string warn) LStatus.Text = warn;
    }

    /// <summary>Como Dialogs.OpenFile, mas abrindo numa pasta inicial (a do jogo).</summary>
    private static async Task<string?> OpenFileIn(string title, string? folder, params (string Name, string[] Patterns)[] filters)
    {
        var sp = Hub.MainWindow?.StorageProvider;
        if (sp == null) return null;
        IStorageFolder? start = null;
        if (folder != null) { try { start = await sp.TryGetFolderFromPathAsync(folder); } catch { } }
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    // ---------------- Programas auxiliares ----------------

    private async void BtnAddHelper_Click(object? sender, RoutedEventArgs e)
    {
        if (_lp == null) return;
        var p = _lp;
        string? file = await Dialogs.OpenFile(L.T("Programa para abrir junto com o jogo"),
                                              OperatingSystem.IsWindows()
                                                  ? new[] { (L.T("Programas e scripts"), new[] { "*.exe", "*.bat", "*.cmd", "*.lnk" }) }
                                                  : new[] { (L.T("Todos os arquivos"), new[] { "*" }) });
        if (file == null) return;
        p.Helpers.Add(new HelperProgram { Path = file, CloseWithGame = LHelperClose.IsChecked == true });
        try { Hub.Settings.Save(); } catch { }
        if (_lp != p) return;
        LHelpers.ItemsSource = null;
        LHelpers.ItemsSource = p.Helpers;
    }

    private void BtnRemoveHelper_Click(object? sender, RoutedEventArgs e)
    {
        if (_lp == null || (sender as Control)?.Tag is not HelperProgram h) return;
        _lp.Helpers.Remove(h);
        try { Hub.Settings.Save(); } catch { }
        LHelpers.ItemsSource = null;
        LHelpers.ItemsSource = _lp.Helpers;
    }

    // ---------------- Steam: opções de inicialização ----------------

    private static string SteamNowText(LibGame g)
        => L.F("Opções atuais na Steam: {0}", SteamInfo.GetLaunchOptions(g.Id) is { Length: > 0 } cur ? cur : L.T("(nenhuma)"));

    private async void BtnSteamApply_Click(object? sender, RoutedEventArgs e)
    {
        var g = _lg;
        if (g == null || !g.IsSteam || _lp == null) return;
        string opts = GameLauncher.BuildArgs(_lp);
        BtnSteamApply.IsEnabled = false;
        try
        {
            if (SteamInfo.IsRunning)
            {
                bool ok = await Dialogs.Confirm(
                    L.T("A Steam precisa ser fechada para gravar as opções de inicialização (senão ela as sobrescreve ao sair).\n\nFechar a Steam agora? Jogos abertos serão encerrados. Feito um backup do arquivo antes de alterar."),
                    L.T("JOGOS · Steam"));
                if (!ok) return;
                LStatus.Text = L.T("Fechando a Steam…");
                if (!await SteamInfo.ShutdownAsync()) { LStatus.Text = L.T("A Steam não fechou. Feche-a manualmente e tente de novo."); return; }
            }
            string? err = await Task.Run(() => SteamInfo.SetLaunchOptions(g.Id, opts));
            LStatus.Text = err ?? (opts.Length > 0 ? L.F("Opções gravadas na Steam: {0}. Clique em JOGAR (a Steam abre sozinha).", opts) : L.T("Opções da Steam limpas para este jogo."));
            LSteamNow.Text = SteamNowText(g);
        }
        finally { BtnSteamApply.IsEnabled = true; }
    }

    // ---------------- Jogar ----------------

    private async void BtnPlay_Click(object? sender, RoutedEventArgs e)
    {
        if (_launchCts != null) { _launchCts.Cancel(); return; }
        var g = _lg;
        var p = _lp;
        if (g == null || p == null) return;

        _launchCts = new CancellationTokenSource();
        BtnPlay.Content = L.T("PARAR ACOMPANHAMENTO");
        try
        {
            await GameLauncher.RunAsync(g, p,
                t => Dispatcher.UIThread.Post(() => LStatus.Text = t),
                exe => Dispatcher.UIThread.Post(() =>
                {
                    if (!string.Equals(p.ExePath, exe, StringComparison.OrdinalIgnoreCase))
                    {
                        p.ExePath = exe;
                        try { Hub.Settings.Save(); } catch { }
                        if (_lg == g) LExeText.Text = L.F("Executável: {0}", exe);
                    }
                }),
                _launchCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LStatus.Text = L.F("Falhou: {0}", ex.Message); }
        finally
        {
            _launchCts?.Dispose();
            _launchCts = null;
            BtnPlay.Content = L.T("JOGAR");
        }
    }
}
