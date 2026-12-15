using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
    // Upscaling pelo gamescope (Linux): o que foi detectado, se a Steam é a do Flatpak e as opções atuais na Steam do jogo aberto.
    private GamescopeInfo? _gsInfo;
    private bool _gsFlatpakSteam, _gsBusy, _gsQueued;
    private string? _gsSteamCurrent;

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
        if (OperatingSystem.IsLinux())
        {
            LGsCard.IsVisible = true;
            _ = DetectGamescopeAsync();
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
        LoadGamescope(g, p);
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
        UpdateGamescopeUi(); // fora da Steam, o comando do gamescope inclui estes argumentos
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
            if (!await EnsureSteamClosedAsync()) return;
            // O upscaling (gamescope) aplicado antes continua: só os argumentos do jogo são trocados.
            if (Gamescope.ExtractPrefix(await Task.Run(() => SteamInfo.GetLaunchOptions(g.Id))) is string gsPrefix)
                opts = Gamescope.MergeSteamOptions(opts, gsPrefix);
            string? err = await Task.Run(() => SteamInfo.SetLaunchOptions(g.Id, opts));
            LStatus.Text = err ?? (opts.Length > 0 ? L.F("Opções gravadas na Steam: {0}. Clique em JOGAR (a Steam abre sozinha).", opts) : L.T("Opções da Steam limpas para este jogo."));
            if (_lg == g)
            {
                LSteamNow.Text = SteamNowText(g);
                _gsSteamCurrent = SteamInfo.GetLaunchOptions(g.Id);
                UpdateGamescopeUi();
            }
        }
        finally { BtnSteamApply.IsEnabled = true; }
    }

    /// <summary>A Steam precisa estar fechada para gravar as opções: pede confirmação e a fecha. False = não fechou (ou o usuário desistiu).</summary>
    private async Task<bool> EnsureSteamClosedAsync()
    {
        if (!SteamInfo.IsRunning) return true;
        bool ok = await Dialogs.Confirm(
            L.T("A Steam precisa ser fechada para gravar as opções de inicialização (senão ela as sobrescreve ao sair).\n\nFechar a Steam agora? Jogos abertos serão encerrados. Feito um backup do arquivo antes de alterar."),
            L.T("JOGOS · Steam"));
        if (!ok) return false;
        LStatus.Text = L.T("Fechando a Steam…");
        if (await SteamInfo.ShutdownAsync()) return true;
        LStatus.Text = L.T("A Steam não fechou. Feche-a manualmente e tente de novo.");
        return false;
    }

    // ---------------- Upscaling (gamescope, Linux) ----------------

    private async Task DetectGamescopeAsync()
    {
        _gsInfo = null;
        UpdateGamescopeUi();
        var (info, flatpak) = await Task.Run(() => (Gamescope.Detect(), SteamInfo.IsFlatpak));
        _gsInfo = info;
        _gsFlatpakSteam = flatpak;
        UpdateGamescopeUi();
    }

    private async void BtnGsRedetect_Click(object? sender, RoutedEventArgs e) => await DetectGamescopeAsync();

    /// <summary>Resolução do monitor da janela (pixels físicos), para a saída do gamescope.</summary>
    private (int W, int H) MonitorSize()
    {
        var screens = TopLevel.GetTopLevel(this)?.Screens;
        var scr = screens?.ScreenFromVisual(this) ?? screens?.Primary ?? screens?.All.FirstOrDefault();
        return scr != null && scr.Bounds.Width > 0 ? (scr.Bounds.Width, scr.Bounds.Height) : (1920, 1080);
    }

    /// <summary>Gamescope que vale para este jogo: (disponível, opções novas). Steam do Flatpak = a extensão; o resto = o do sistema.</summary>
    private (bool Available, bool Modern) GamescopeFor(LibGame g)
    {
        if (_gsInfo == null) return (false, true);
        if (g.IsSteam && _gsFlatpakSteam) return (_gsInfo.FlatpakExtension, true); // a extensão acompanha o gamescope novo
        return (_gsInfo.Native, _gsInfo.ModernFlags);
    }

    private void LoadGamescope(LibGame g, GameProfile p)
    {
        if (!OperatingSystem.IsLinux()) return;
        var o = p.Gamescope;
        SetChip(LGsScalePanel, o.Scale);
        LGsCustomW.Text = o.CustomWidth > 0 ? o.CustomWidth.ToString() : "";
        LGsCustomH.Text = o.CustomHeight > 0 ? o.CustomHeight.ToString() : "";
        SetChip(LGsOutPanel, o.Output);
        SetChip(LGsFilterPanel, o.Filter);
        LGsSharp.Value = Math.Clamp(o.Sharpness, 0, 20);
        SetChip(LGsFpsPanel, o.FpsLimit.ToString());
        LGsFull.IsChecked = o.Fullscreen;
        LGsOn.IsChecked = o.Enabled;
        _gsSteamCurrent = g.IsSteam ? SteamInfo.GetLaunchOptions(g.Id) : null;
    }

    private void SaveGamescopeFromControls()
    {
        if (_lLoading || _lp == null || LGsPreview == null) return;
        var o = _lp.Gamescope;
        o.Scale = CheckedTag(LGsScalePanel) ?? "quality";
        o.CustomWidth = int.TryParse(LGsCustomW.Text?.Trim(), out int cw) && cw > 0 ? Math.Min(cw, 16384) : 0;
        o.CustomHeight = int.TryParse(LGsCustomH.Text?.Trim(), out int ch) && ch > 0 ? Math.Min(ch, 16384) : 0;
        o.Output = CheckedTag(LGsOutPanel) ?? "";
        o.Filter = CheckedTag(LGsFilterPanel) ?? "fsr";
        o.Sharpness = (int)Math.Round(LGsSharp.Value);
        o.FpsLimit = int.TryParse(CheckedTag(LGsFpsPanel), out int fps) ? fps : 0;
        o.Fullscreen = LGsFull.IsChecked == true;
        o.Enabled = LGsOn.IsChecked == true;
        try { Hub.Settings.Save(); } catch { }
        UpdateGamescopeUi();
    }

    /// <summary>Chips e caixas de seleção: grava depois que o grupo de chips assentar (como LProfile_Changed).</summary>
    private void LGs_Changed(object? sender, RoutedEventArgs e)
    {
        if (_lLoading || _gsQueued) return;
        _gsQueued = true;
        var profile = _lp;
        Dispatcher.UIThread.Post(() =>
        {
            _gsQueued = false;
            if (_lp == profile) SaveGamescopeFromControls();
        });
    }

    private void LGsText_Changed(object? sender, TextChangedEventArgs e) => SaveGamescopeFromControls();

    private void LGsSharp_Changed(object? sender, RangeBaseValueChangedEventArgs e) => SaveGamescopeFromControls();

    private static string ShellQuote(string s) => s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || "/._-+=:,%@".Contains(c)) ? s : "'" + s.Replace("'", "'\\''") + "'";

    private void UpdateGamescopeUi()
    {
        if (!OperatingSystem.IsLinux() || LGsPreview == null || _lg == null || _lp == null) return;
        var g = _lg;
        var o = _lp.Gamescope;
        bool steam = g.IsSteam, viaUri = !steam && g.LaunchUri != null;
        var (mw, mh) = MonitorSize();
        LGsOutMonitor.Content = L.F("Monitor ({0}x{1})", mw, mh);
        LGsCustomBox.IsVisible = o.Scale == "custom";
        var (ow, oh) = Gamescope.OutputSize(o, mw, mh);
        var (iw, ih) = Gamescope.InternalSize(o, ow, oh);
        LGsSizes.Text = L.F("O jogo roda em {0}x{1} e a imagem sai em {2}x{3}.", iw, ih, ow, oh);
        bool sharp = Gamescope.FilterHasSharpness(o.Filter);
        LGsSharp.IsEnabled = sharp;
        LGsSharpText.Text = sharp
            ? L.F("Nitidez: {0} (no gamescope, 0 = máxima e 20 = mínima; o padrão é 2)", Math.Clamp(o.Sharpness, 0, 20))
            : L.T("Nitidez: só com FSR ou NIS");
        LGsOn.IsVisible = !steam && !viaUri;

        var (available, modern) = GamescopeFor(g);
        string prefix = Gamescope.Prefix(o, mw, mh, modern);
        bool flatpakSteam = steam && _gsFlatpakSteam;
        LGsMissing.IsVisible = _gsInfo != null && !available && !viaUri;
        LGsMissingTitle.Text = flatpakSteam
            ? L.T("A extensão do gamescope para a Steam do Flatpak não está instalada.")
            : L.T("O gamescope não está instalado.");
        LGsMissingText.Text = Gamescope.InstallHelp(flatpakSteam);

        string found = _gsInfo == null ? L.T("Procurando o gamescope…")
            : flatpakSteam ? (_gsInfo.FlatpakExtension ? L.T("Steam do Flatpak: extensão do gamescope instalada.") : "")
            : _gsInfo.Native
                ? L.F("gamescope {0} em {1}.", _gsInfo.Version?.ToString() ?? L.T("(versão desconhecida)"), _gsInfo.NativePath)
                  + (_gsInfo.ModernFlags ? "" : " " + L.T("Versão anterior à 3.12: usando as opções antigas (-U, -Y, -n e --fsr-sharpness)."))
                : "";

        LGsSteamBox.IsVisible = steam;
        if (steam)
        {
            LGsPreviewLabel.Text = L.T("FICARÁ ASSIM NA STEAM");
            LGsPreview.Text = Gamescope.MergeSteamOptions(_gsSteamCurrent, prefix);
            string? cur = Gamescope.ExtractPrefix(_gsSteamCurrent);
            LGsSteamNow.Text = cur == null ? L.T("Na Steam: o gamescope não está nas opções deste jogo.")
                : cur == prefix ? L.T("Na Steam: já aplicado com estas opções.")
                : L.F("Na Steam agora: {0} (diferente destas opções; aplique de novo para trocar).", cur);
            BtnGsApply.IsEnabled = available && !_gsBusy;
            BtnGsRemove.IsEnabled = cur != null && !_gsBusy;
            LGsNote.Text = (found.Length > 0 ? found + "\n" : "") +
                L.T("APLICAR NA STEAM fecha a Steam (com confirmação), junta o gamescope às opções que já existem (MangoHud, variáveis e argumentos ficam) e guarda uma cópia do arquivo. REMOVER tira só o gamescope.");
        }
        else if (viaUri)
        {
            LGsPreviewLabel.Text = L.T("COMANDO");
            LGsPreview.Text = prefix + " %command%";
            LGsNote.Text = L.T("Esta loja abre o jogo por um atalho e o app não consegue pôr o gamescope na frente. Copie o comando acima para as opções de inicialização da própria loja (troque %command% pelo jogo, se ela não usar esse nome).");
        }
        else
        {
            LGsPreviewLabel.Text = L.T("COMANDO");
            string exe = _lp.ExePath ?? g.ExePath ?? L.T("<executável>");
            string args = (g.Args + " " + GameLauncher.BuildArgs(_lp)).Trim();
            LGsPreview.Text = prefix + " " + ShellQuote(exe) + (args.Length > 0 ? " " + args : "");
            LGsOn.IsEnabled = available || o.Enabled; // sem gamescope ainda dá para desligar
            LGsNote.Text = (found.Length > 0 ? found + "\n" : "") + (!available
                ? L.T("Instale o gamescope para abrir este jogo com upscaling.")
                : o.Enabled ? L.T("Ligado: o JOGAR abre o jogo com este comando.")
                : L.T("Desligado: o JOGAR abre o jogo sem o gamescope."));
        }
    }

    private async void BtnGsApply_Click(object? sender, RoutedEventArgs e) => await ChangeSteamGamescopeAsync(remove: false);

    private async void BtnGsRemove_Click(object? sender, RoutedEventArgs e) => await ChangeSteamGamescopeAsync(remove: true);

    /// <summary>Põe (ou tira) o gamescope nas opções de inicialização da Steam deste jogo, mantendo o resto.</summary>
    private async Task ChangeSteamGamescopeAsync(bool remove)
    {
        var g = _lg;
        var p = _lp;
        if (g == null || !g.IsSteam || p == null || _gsBusy) return;
        var (available, modern) = GamescopeFor(g);
        if (!remove && !available) return;
        var (mw, mh) = MonitorSize();
        string prefix = Gamescope.Prefix(p.Gamescope, mw, mh, modern);
        _gsBusy = true;
        UpdateGamescopeUi();
        try
        {
            if (!await EnsureSteamClosedAsync()) return;
            // Lido de novo com a Steam fechada: ela grava o arquivo ao sair.
            string? cur = await Task.Run(() => SteamInfo.GetLaunchOptions(g.Id));
            string opts = remove ? Gamescope.RemoveFromSteamOptions(cur) : Gamescope.MergeSteamOptions(cur, prefix);
            string? err = await Task.Run(() => SteamInfo.SetLaunchOptions(g.Id, opts));
            LStatus.Text = err ?? (remove
                ? opts.Length > 0 ? L.F("gamescope removido. Opções da Steam agora: {0}", opts) : L.T("gamescope removido. As opções da Steam deste jogo ficaram vazias.")
                : L.F("Upscaling aplicado na Steam: {0}. Clique em JOGAR (a Steam abre sozinha).", opts));
            if (_lg == g)
            {
                _gsSteamCurrent = SteamInfo.GetLaunchOptions(g.Id);
                LSteamNow.Text = SteamNowText(g);
            }
        }
        finally
        {
            _gsBusy = false;
            UpdateGamescopeUi();
        }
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
                        if (_lg == g) { LExeText.Text = L.F("Executável: {0}", exe); UpdateGamescopeUi(); }
                    }
                }),
                _launchCts.Token, MonitorSize());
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
