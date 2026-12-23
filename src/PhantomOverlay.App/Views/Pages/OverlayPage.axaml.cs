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
using PhantomOverlay.Controls;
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
    private X11Hotkey? _x11Hotkey;
    private bool _hotkeyWarned;

    private HashSet<string>? _ovShow;
    /// <summary>Itens do perfil em edição (caixas de seleção e pré-visualização).</summary>
    private HashSet<string> OvShow => _ovShow ??= Ed.Shown();

    private static AppSettings S => Hub.Settings;

    /// <summary>Perfil em edição ("" = Padrão) e o estilo dele: tudo o que a tela mostra e muda.</summary>
    private string _editId = "";
    private OverlayStyle Ed => S.OverlayStyleOf(_editId) ?? S.Overlay;
    /// <summary>Jogo em primeiro plano (chave de GameMatcher) e o perfil que vale para ele.</summary>
    private string? _gameKey;
    private string _activeId = "";

    public OverlayPage()
    {
        InitializeComponent();

        ChkOverlay.IsChecked = S.OverlayOn && !AppSettings.ReadOnly;
        LoadOptions();
        BuildOverlayPicker();
        BuildRules();
        BuildLabelColors();
        WireOptions();
        FillProfiles();
        _loading = false;

        // Perfis por jogo: a lista de jogos vem da mesma busca da tela de jogos.
        GameMatcher.GamesChanged += () => Dispatcher.UIThread.Post(BuildGameRows);
        if (!GameMatcher.Scanned) GameMatcher.ScanInBackground(S.CustomGames);
        BuildGameRows();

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
        else if (OperatingSystem.IsLinux()) Dispatcher.UIThread.Post(RegisterOverlayHotkey); // X11: não precisa de janela

        if (OperatingSystem.IsLinux()) ShowLinuxFpsHelp();
    }

    private void InitOverlay() => UpdateOverlayStatus(null);

    public override void OnShown()
    {
        if (_rulesFahrenheit != Units.Fahrenheit) // a unidade mudou em Configurações: refaz a tabela de limites
        {
            bool was = _loading;
            _loading = true;
            BuildRules();
            BuildLabelColors();
        BuildLabelColors();
            _loading = was;
        }
        FillMonitors();
        UpdatePad();
        UpdateOverlay();
        if (OperatingSystem.IsLinux() && !_fpsBusy) RefreshFpsState();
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
        _x11Hotkey?.Dispose();
        _x11Hotkey = null;
    }

    // ---------------- Atalho global (Ctrl + Shift + O) ----------------

    private void RegisterOverlayHotkey()
    {
        // Captura de desenvolvimento: roda ao lado da instância aberta, que já tem o atalho.
        if (AppSettings.ReadOnly) return;
        if (OperatingSystem.IsLinux())
        {
            if (_x11Hotkey != null || !X11.Available) return;
            // Ctrl + Shift + O na raiz do X; o aviso chega na thread do atalho e o interruptor muda na thread da interface.
            _x11Hotkey = X11Hotkey.Start(X11Hotkey.XK_o, X11Hotkey.ControlMask | X11Hotkey.ShiftMask,
                () => Dispatcher.UIThread.Post(ToggleOverlay), out var status);
            if (status == X11Hotkey.Status.Taken) HotkeyUnavailable();
            return;
        }
        if (!OperatingSystem.IsWindows() || _hotkeyHwnd != IntPtr.Zero) return;
        var hwnd = Hub.MainWindow?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        // Ctrl + Shift + O, sem repetição ao segurar
        if (RegisterHotKey(hwnd, HotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, 0x4F))
            _hotkeyHwnd = hwnd;
        else HotkeyUnavailable();
    }

    private void ToggleOverlay() => ChkOverlay.IsChecked = ChkOverlay.IsChecked != true;

    /// <summary>Outro programa já usa o Ctrl + Shift + O: o app segue sem o atalho, avisa uma vez e mostra o motivo na tela.</summary>
    private void HotkeyUnavailable()
    {
        HotkeyWarn.IsVisible = true;
        if (_hotkeyWarned) return;
        _hotkeyWarned = true;
        Hub.Toast(L.T("Atalho do overlay indisponível"),
                  L.T("Ctrl + Shift + O já é usado por outro programa. Ligue e desligue o overlay pela tela Overlay."), "KeyboardOffOutline");
    }

    private IntPtr HotkeyHook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            ToggleOverlay();
            handled = true;
        }
        return IntPtr.Zero;
    }

    // ---------------- Liga/desliga e quando aparece ----------------

    private void ChkOverlay_Changed(object? sender, RoutedEventArgs e)
    {
        if (ChkOverlay.IsChecked != true && _overlay?.Editing == true) SetEditMode(false);
        if (S.OverlayOn != (ChkOverlay.IsChecked == true)) { S.OverlayOn = ChkOverlay.IsChecked == true; SaveSoon(); }
        UpdateOverlay();
    }

    private OverlayWindow EnsureWindow()
    {
        if (_overlay != null) return _overlay;
        _overlay = new OverlayWindow();
        _overlay.ApplySettings();
        _overlay.PositionPicked += (fx, fy, monitor) =>
        {
            Ed.PosX = fx; Ed.PosY = fy;
            if (Ed.Monitor >= 0 && monitor >= 0) Ed.Monitor = monitor; // monitor fixo: segue para onde foi arrastado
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

        var f = Hub.Frames.GetForegroundStats();
        // Captura de desenvolvimento: PHANTOM_SHOT_FPS=171 simula um jogo na pré-visualização (sem salvar).
        if (f == null && AppSettings.ReadOnly && double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHOT_FPS"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double fakeFps) && fakeFps > 0)
            f = new FrameStats(0, Environment.GetEnvironmentVariable("PHANTOM_SHOT_GAMENAME") ?? "jogo.exe", fakeFps, 1000 / fakeFps, fakeFps * 0.72,
                Enumerable.Range(0, 120).Select(i => 1000 / fakeFps * (1 + 0.15 * Math.Sin(i * 0.7) + (i % 37 == 0 ? 0.8 : 0))).ToList());
        // Perfil do momento: o do jogo em primeiro plano (ou o de todos os jogos); fora de jogo, o Padrão.
        // Enquanto se posiciona na tela, a janela mostra o perfil em edição.
        _gameKey = f == null ? null : f.GameKey ?? (f.ProcessId == 0 ? GameMatcher.ExeKey(f.ProcessName) : GameMatcher.KeyFor(f.ProcessId, f.ProcessName));
        _activeId = S.OverlayProfileFor(_gameKey);
        var winStyle = _overlay?.Editing == true ? Ed : S.OverlayStyleOf(_activeId) ?? S.Overlay;
        string? Clock(ISet<string> show) => show.Contains("clock") ? DateTime.Now.ToString("HH:mm") : null;

        List<OverlayLine>? previewLines = null;
        if (ShouldShow(f))
        {
            var w = EnsureWindow();
            if (!ReferenceEquals(w.Style, winStyle)) w.SetStyle(winStyle);
            HashSet<string> show = ReferenceEquals(winStyle, Ed) ? OvShow : winStyle.Shown();
            var lines = BuildOverlayLines(f, show, winStyle.Disk);
            if (ReferenceEquals(show, OvShow)) previewLines = lines;
            if (!w.IsVisible) w.Show();
            w.Update(f, lines, show, Clock(show));
            w.KeepOnTop(); // o jogo pode ter passado na frente (janela sem borda "sempre no topo")
        }
        else _overlay?.Hide();

        TrackLinuxGame(f);
        if (IsVisible)
        {
            Preview.Update(f, previewLines ?? BuildOverlayLines(f, OvShow, Ed.Disk), OvShow, Clock(OvShow));
            UpdateOverlayStatus(f);
            UpdateActiveProfileText();
            UpdatePad();
        }
    }

    private void UpdateOverlayStatus(FrameStats? f)
    {
        if (OperatingSystem.IsLinux())
            OvStatus.Text = !X11.Available ? L.T("Detecção de jogo indisponível: precisa de uma sessão X11 (ou XWayland)")
                : f is { HasFps: true } ? L.F("Ativa · {0}: {1:0} FPS ({2:0.0} ms) · 1% low {3:0}", f.ProcessName, f.Fps, f.FrameTimeMs, f.Low1Fps) + " · MangoHud"
                : f != null ? L.F("Ativa · {0} em primeiro plano (sem FPS: ligue o log do MangoHud, veja abaixo)", f.ProcessName)
                : L.T("Ativa · aguardando um jogo em primeiro plano");
        else if (!OperatingSystem.IsWindows()) OvStatus.Text = L.T("Detecção de FPS indisponível: só funciona no Windows (ETW)");
        else if (Hub.Frames.Error != null) OvStatus.Text = L.F("Detecção de FPS indisponível: {0}", Hub.Frames.Error);
        else if (f != null) OvStatus.Text = L.F("Ativa · {0}: {1:0} FPS ({2:0.0} ms) · 1% low {3:0}", f.ProcessName, f.Fps, f.FrameTimeMs, f.Low1Fps);
        else OvStatus.Text = L.T("Ativa · aguardando um jogo em primeiro plano");
    }

    /// <summary>
    /// Linux: o texto do ETW dá lugar à explicação do MangoHud, de onde vem o FPS, e aparece o cartão "FPS no Linux"
    /// (ATIVAR FPS NESTE JOGO), com o passo a passo manual no "Avançado".
    /// </summary>
    private void ShowLinuxFpsHelp()
    {
        FpsHowText.Text = L.T("No Linux não dá para contar os quadros de outro programa sem entrar nele. O FPS vem do log do MangoHud (versão 0.7 ou mais nova), uma camada Vulkan/OpenGL que o próprio jogo carrega. Sem o MangoHud, o jogo é detectado e o overlay mostra os sensores, mas não o FPS: use ATIVAR FPS NESTE JOGO, mais abaixo.");
        MangoHudCmd.Text = MangoHudLog.SteamLaunchOptions;
        HeroicHowText.Text = L.T("No Heroic (ou Lutris, Bottles): nas configurações do jogo, em Avançado > Variáveis de ambiente, crie MANGOHUD com o valor 1 e MANGOHUD_CONFIG com o valor abaixo. Não ligue a opção \"MangoHud\" do lançador: ela injeta o MangoHud também no launcher do jogo, e alguns (como o do Black Desert) travam no carregamento. Heroic em Flatpak: instale também a extensão org.freedesktop.Platform.VulkanLayer.MangoHud do Flathub, do mesmo ramo do runtime do Heroic. Depois, abra o jogo de novo.");
        HeroicCmd.Text = MangoHudLog.ConfigValue;
        LinuxFpsCard.IsVisible = true;
        _fpsLoading = true;
        ChkMangoHudHud.IsChecked = S.MangoHudShowHud;
        _fpsLoading = false;
        if (!AppSettings.ReadOnly) try { Directory.CreateDirectory(MangoHudLog.DefaultFolder); } catch { } // o MangoHud não cria a pasta do log
        // Captura de desenvolvimento: PHANTOM_SHOT_FPSGAME="Nome|Lançador|id" (Lançador = um FpsLauncher; id = appName do
        // Heroic ou appid da Steam) simula o jogo detectado. Só lê; nada é gravado no modo --screenshot.
        if (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_FPSGAME") is { Length: > 0 } shot)
        {
            var parts = shot.Split('|');
            var l = parts.Length > 1 && Enum.TryParse<FpsLauncher>(parts[1], out var pl) ? pl : FpsLauncher.HeroicFlatpak;
            string? id = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null;
            bool steam = l is FpsLauncher.SteamNative or FpsLauncher.SteamFlatpak;
            _fpsGame = new FpsGame(l, parts[0], steam ? id : null, steam ? null : id, null, null)
                { FlatpakId = l == FpsLauncher.SteamFlatpak ? MangoHudSetup.SteamFlatpak : l == FpsLauncher.HeroicFlatpak ? MangoHudSetup.HeroicFlatpak : null };
        }
        RefreshFpsState();
    }

    // ---------------- FPS no Linux: ATIVAR FPS NESTE JOGO ----------------

    /// <summary>Jogo em que o botão age: o detectado em primeiro plano (ou o último detectado).</summary>
    private FpsGame? _fpsGame;
    private string? _fpsGameKey;
    private int _fpsPid;
    private FpsStatus? _fpsStatus;
    private bool _fpsBusy, _fpsLoading, _fpsRefreshing;
    /// <summary>Desde quando o jogo em primeiro plano está sem FPS (para o aviso de uma vez por jogo).</summary>
    private long _noFpsSince;
    private bool _offerChecking;

    private static readonly MangoHudPaths FpsPaths = MangoHudPaths.Current();

    private static string LauncherName(FpsLauncher l) => l switch
    {
        FpsLauncher.SteamNative => "Steam",
        FpsLauncher.SteamFlatpak => L.T("Steam (Flatpak)"),
        FpsLauncher.HeroicNative => "Heroic",
        FpsLauncher.HeroicFlatpak => L.T("Heroic (Flatpak)"),
        FpsLauncher.Lutris => "Lutris",
        FpsLauncher.Bottles => "Bottles",
        _ => L.T("outro lançador"),
    };

    /// <summary>Linux, a cada atualização: guarda o jogo em primeiro plano e, se ele seguir sem FPS, avisa uma vez.</summary>
    private void TrackLinuxGame(FrameStats? f)
    {
        if (!OperatingSystem.IsLinux() || AppSettings.ReadOnly) return;
        if (f == null || f.ProcessId <= 0) { _noFpsSince = 0; return; }
        if (f.ProcessId != _fpsPid)
        {
            _fpsPid = f.ProcessId;
            _noFpsSince = 0;
            if (LinuxGames.Foreground() is { } g && g.Pid == f.ProcessId)
            {
                try
                {
                    _fpsGame = MangoHudLaunchers.Identify(g, LinuxGames.Environ(g.Pid), f.ProcessName);
                    _fpsGameKey = _gameKey;
                    RefreshFpsState();
                }
                catch { }
            }
        }
        if (f.HasFps || _fpsGame is not { Supported: true } game || _fpsGameKey == null || S.FpsOfferShown.Contains(_fpsGameKey)) { if (f.HasFps) _noFpsSince = 0; return; }
        long now = Environment.TickCount64;
        if (_noFpsSince == 0) { _noFpsSince = now; return; }
        if (now - _noFpsSince < 15_000 || _offerChecking) return;
        // 15 s em jogo sem FPS: se o lançador ainda não liga o MangoHud, oferece (uma vez por jogo, mesmo se ignorado).
        _offerChecking = true;
        string key = _fpsGameKey;
        _ = Task.Run(() => FpsSetup.Status(FpsPaths, game, S.MangoHudShowHud)).ContinueWith(t =>
        {
            _offerChecking = false;
            if (!S.FpsOfferShown.Contains(key)) S.FpsOfferShown.Add(key);
            SaveSoon();
            if (t.IsCompletedSuccessfully && t.Result.GameOn == true) return; // já ligado: só falta reabrir o jogo
            Hub.Toast(L.T("FPS deste jogo no overlay"),
                L.F("{0} está aberto sem FPS. Clique aqui (ou em Overlay > ATIVAR FPS NESTE JOGO) para o app ligar o MangoHud; vale ao abrir o jogo de novo.", game.Name),
                "Speedometer", () =>
                {
                    (Application.Current as App)?.ShowMain();
                    Hub.Navigate?.Invoke("Overlay");
                });
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Lê o estado (MangoHud, configuração, lançador) fora da thread da interface e atualiza o cartão.</summary>
    private void RefreshFpsState()
    {
        if (!OperatingSystem.IsLinux() || _fpsRefreshing) return;
        _fpsRefreshing = true;
        var g = _fpsGame;
        bool show = S.MangoHudShowHud;
        UpdateFpsCard();
        _ = Task.Run(() => FpsSetup.Status(FpsPaths, g, show)).ContinueWith(t =>
        {
            _fpsRefreshing = false;
            if (t.IsCompletedSuccessfully && ReferenceEquals(g, _fpsGame)) _fpsStatus = t.Result;
            UpdateFpsCard();
            if (!ReferenceEquals(g, _fpsGame)) RefreshFpsState();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void UpdateFpsCard()
    {
        var g = _fpsGame;
        var st = _fpsStatus;
        LfGame.Text = g == null
            ? L.T("Nenhum jogo detectado ainda: abra o jogo, volte para esta tela e clique no botão.")
            : L.F("Jogo: {0} · {1}", g.Name, LauncherName(g.Launcher));
        var lines = new List<string>();
        if (st != null)
        {
            if (g?.Flatpak == true)
                lines.Add(st.Flatpak == null ? L.F("MangoHud: o {0} não foi achado no Flatpak deste usuário.", g.FlatpakId ?? "?")
                    : st.Flatpak.ExtensionInstalled ? L.F("MangoHud: extensão do Flathub instalada (ramo {0}).", st.Flatpak.Branch ?? "?")
                    : L.F("MangoHud: falta a extensão do Flathub (ramo {0}); o botão instala.", st.Flatpak.Branch ?? "?"));
            else if (st.System.Usable) lines.Add(L.F("MangoHud: {0} do sistema.", st.System.Version!.ToString()));
            else if (st.OwnLayer) lines.Add(L.F("MangoHud: {0} baixado pelo app (camada na sua pasta pessoal).", MangoHudSetup.LayerVersion));
            else lines.Add(L.F("MangoHud: não instalado; o botão baixa o {0} oficial do GitHub (sem senha).", MangoHudSetup.LayerVersion));
            if (g?.Flatpak != true && st.System.OldPresent)
                lines.Add(L.F("Há um MangoHud antigo no sistema ({0}): ele não grava o FPS durante o jogo. Se aparecerem dois HUDs, desinstale-o.", st.System.Version?.ToString() ?? L.T("versão desconhecida")));
            lines.Add(st.ConfigOk ? L.F("Configuração: pronta (log em {0}).", FpsPaths.LogFolder) : L.T("Configuração: falta; o botão grava em ~/.config/MangoHud/MangoHud.conf."));
            if (g != null)
                lines.Add(!g.Supported ? L.T("Este lançador ainda não é automático: use o Avançado, abaixo.")
                    : st.GameOn == true ? L.F("Neste jogo: ligado no {0}. Se o FPS não aparece, feche e abra o jogo de novo.", LauncherName(g.Launcher))
                    : st.GameOn == false ? L.T("Neste jogo: desligado.")
                    : L.T("Neste jogo: não deu para ler a configuração do lançador."));
        }
        else lines.Add(L.T("Conferindo o MangoHud…"));
        LfState.Text = string.Join("\n", lines);
        bool can = g is { Supported: true } && !_fpsBusy && !AppSettings.ReadOnly;
        BtnFpsEnable.IsEnabled = can;
        BtnFpsDisable.IsEnabled = can && st?.GameOn == true;
        BtnFpsRefresh.IsEnabled = !_fpsBusy;
        LfProgress.IsVisible = _fpsBusy;
    }

    private async void BtnFpsEnable_Click(object? sender, RoutedEventArgs e)
    {
        var g = _fpsGame;
        if (g == null || !g.Supported || _fpsBusy) return;
        _fpsBusy = true;
        UpdateFpsCard();
        void Status(string t) => LfStatus.Text = t;
        try
        {
            if (g.IsSteam && !await LauncherClose.EnsureSteamClosedAsync(Status)) return;
            if (g.IsHeroic && !await LauncherClose.EnsureHeroicClosedAsync(FpsPaths, Status)) return;
            var progress = new Progress<string>(Status);
            bool show = S.MangoHudShowHud;
            string? err = await Task.Run(() => FpsSetup.EnableAsync(FpsPaths, g, show, progress));
            await Task.Delay(50); // a última etapa do Progress chega antes da mensagem final
            LfStatus.Text = err ?? (g.IsHeroic
                ? L.T("Pronto: abra o Heroic e o jogo de novo. O FPS aparece no overlay alguns segundos depois de o jogo abrir.")
                : L.T("Pronto: feche e abra o jogo de novo. O FPS aparece no overlay alguns segundos depois de o jogo abrir."));
            if (err == null) Hub.AddEvent("Speedometer", L.T("FPS ativado"), L.F("{0} · {1}", g.Name, LauncherName(g.Launcher)));
        }
        catch (Exception ex) { LfStatus.Text = L.F("Erro: {0}", ex.Message); AppLog.Warn("Overlay", "Limitador de FPS", ex); }
        finally
        {
            _fpsBusy = false;
            RefreshFpsState();
        }
    }

    private async void BtnFpsDisable_Click(object? sender, RoutedEventArgs e)
    {
        var g = _fpsGame;
        if (g == null || !g.Supported || _fpsBusy) return;
        _fpsBusy = true;
        UpdateFpsCard();
        void Status(string t) => LfStatus.Text = t;
        try
        {
            if (g.IsSteam && !await LauncherClose.EnsureSteamClosedAsync(Status)) return;
            if (g.IsHeroic && !await LauncherClose.EnsureHeroicClosedAsync(FpsPaths, Status)) return;
            string? err = await Task.Run(() => FpsSetup.Disable(FpsPaths, g));
            LfStatus.Text = err ?? L.T("MangoHud desligado neste jogo. O que foi instalado continua (serve para outros jogos).");
        }
        catch (Exception ex) { LfStatus.Text = L.F("Erro: {0}", ex.Message); AppLog.Warn("Overlay", "Limitador de FPS", ex); }
        finally
        {
            _fpsBusy = false;
            RefreshFpsState();
        }
    }

    private void BtnFpsRefresh_Click(object? sender, RoutedEventArgs e) => RefreshFpsState();

    /// <summary>Mostrar/esconder o HUD do MangoHud: salva e, se o bloco já está no MangoHud.conf, refaz o bloco.</summary>
    private async void ChkMangoHudHud_Changed(object? sender, RoutedEventArgs e)
    {
        if (_fpsLoading) return;
        bool show = ChkMangoHudHud.IsChecked == true;
        if (S.MangoHudShowHud == show) return;
        S.MangoHudShowHud = show;
        SaveSoon();
        if (AppSettings.ReadOnly) return;
        bool had = await Task.Run(() => MangoHudSetup.ConfigReady(FpsPaths, !show));
        if (!had) { RefreshFpsState(); return; }
        string? err = await Task.Run(() => MangoHudSetup.WriteConfig(FpsPaths, show));
        LfStatus.Text = err ?? (show ? L.T("HUD do MangoHud visível a partir da próxima vez que o jogo abrir.") : L.T("HUD do MangoHud escondido a partir da próxima vez que o jogo abrir."));
        RefreshFpsState();
    }

    private async void BtnCopyHeroic_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb != null) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, MangoHudLog.ConfigValue);
        }
        catch { }
    }

    private async void BtnCopyMangoHud_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var cb = TopLevel.GetTopLevel(this)?.Clipboard;
            if (cb != null) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, MangoHudLog.SteamLaunchOptions);
        }
        catch { }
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
        Check(LayoutPanel, Ed.Horizontal ? "h" : "v");
        SldScale.Value = Math.Round(Ed.Scale * 100);
        ChkAutoScale.IsChecked = Ed.AutoScale;
        SldOpacity.Value = Ed.Opacity;
        SldEdge.Value = Ed.EdgeMargin;
        SldTextSize.Value = Ed.TextSize;
        SldFpsSize.Value = Ed.FpsSize;
        ChkColorize.IsChecked = Ed.Colorize;
        PickLabel.Color = ParseColor(Ed.LabelColor, "#8C8C8C");
        PickValue.Color = ParseColor(Ed.ValueColor, "#F5F5F5");
        PickWarn.Color = ParseColor(Ed.WarnColor, "#FFC24B");
        PickCrit.Color = ParseColor(Ed.CritColor, "#FF5A5A");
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
        SldEdge.ValueChanged += (_, _) => QueueSave();
        SldTextSize.ValueChanged += (_, _) => QueueSave();
        SldFpsSize.ValueChanged += (_, _) => QueueSave();
        ChkAutoScale.IsCheckedChanged += (_, _) => QueueSave();
        ChkColorize.IsCheckedChanged += (_, _) => QueueSave();
        CmbMonitor.SelectionChanged += (_, _) => QueueSave();
        foreach (var p in new[] { PickLabel, PickValue, PickWarn, PickCrit })
            p.ColorChanged += _ => QueueSave();

        Pad.Dragging += (fx, fy) =>
        {
            Ed.PosX = fx; Ed.PosY = fy;
            _overlay?.Reposition();
        };
        Pad.Picked += (fx, fy) => { Ed.PosX = fx; Ed.PosY = fy; SaveSoon(); };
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
        Ed.Horizontal = CheckedTag(LayoutPanel) == "h";
        Ed.Scale = Math.Round(SldScale.Value) / 100.0;
        Ed.AutoScale = ChkAutoScale.IsChecked == true;
        Ed.Opacity = (int)Math.Round(SldOpacity.Value);
        Ed.EdgeMargin = Math.Round(SldEdge.Value);
        Ed.TextSize = Math.Round(SldTextSize.Value);
        Ed.FpsSize = Math.Round(SldFpsSize.Value);
        Ed.Colorize = ChkColorize.IsChecked == true;
        string labelBefore = Ed.LabelColor;
        Ed.LabelColor = Hex(PickLabel.Color);
        if (labelBefore != Ed.LabelColor) // rótulos sem cor própria seguem a geral: atualiza o que eles mostram
        {
            _loading = true;
            BuildLabelColors();
            _loading = false;
        }
        Ed.ValueColor = Hex(PickValue.Color);
        Ed.WarnColor = Hex(PickWarn.Color);
        Ed.CritColor = Hex(PickCrit.Color);
        if (CmbMonitor.SelectedItem is ComboBoxItem { Tag: int mon }) Ed.Monitor = mon;
        SaveSoon();
        ApplyStyle();
    }

    private void ApplyStyle()
    {
        UpdateTexts();
        Preview.ApplyStyle(Ed);
        _overlay?.ApplySettings();
        UpdatePad();
        Pad.EdgeFraction = OverlayWindow.EdgeFraction(Ed);
        Pad.InvalidateVisual(); // a distância da borda muda o desenho mesmo sem mudar a posição
        UpdateOverlay();
    }

    private void UpdateTexts()
    {
        ScaleText.Text = Ed.AutoScale ? L.F("{0:0}% × resolução", Ed.Scale * 100) : $"{Ed.Scale * 100:0}%";
        TextSizeText.Text = $"{Ed.TextSize:0} pt";
        FpsSizeText.Text = $"{Ed.FpsSize:0} pt";
        OpacityText.Text = Ed.Opacity == 0 ? L.T("sem fundo") : $"{Ed.Opacity}%";
        EdgeText.Text = Ed.EdgeMargin <= 0 ? L.T("encostado") : $"{Ed.EdgeMargin:0} px";
        ShowModeHint.Text = S.OverlayShowMode switch
        {
            "games" => OperatingSystem.IsWindows()
                ? L.T("Aparece só quando um jogo (ou outro programa que desenha quadros) está em primeiro plano.")
                : L.T("Aparece só quando um jogo está em primeiro plano: aberto pela Steam (inclusive Proton) ou pelo Lutris, ou que esteja na Biblioteca (adicione à mão os outros)."),
            "nodesktop" => OperatingSystem.IsWindows()
                ? L.T("Some quando você clica na área de trabalho ou na barra de tarefas; volta ao abrir qualquer janela.")
                : L.T("Some quando nenhuma janela está ativa ou a área de trabalho está em foco; volta ao abrir qualquer janela."),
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
            _saveTimer.Tick += (_, _) => { _saveTimer!.Stop(); try { S.Save(); } catch (Exception ex) { AppLog.Warn("Overlay", "Salvar configurações", ex); } };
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
        CmbMonitor.SelectedItem = items.FirstOrDefault(x => (int)x.Tag! == Ed.Monitor) ?? items[0];
        _loading = was;
    }

    /// <summary>Tela mostrada na miniatura: a fixa escolhida, ou a principal.</summary>
    private Avalonia.Platform.Screen? PadScreen()
    {
        var all = Screens?.All;
        if (all == null || all.Count == 0) return null;
        return Ed.Monitor >= 0 && Ed.Monitor < all.Count ? all[Ed.Monitor] : Screens!.Primary ?? all[0];
    }

    private void UpdatePad()
    {
        var (fx, fy) = OverlayWindow.Fractions(Ed);
        Pad.PosX = fx; Pad.PosY = fy;
        var sc = PadScreen();
        if (sc == null) return;
        var b = sc.Bounds;
        Pad.Aspect = b.Width / (double)Math.Max(1, b.Height);
        Pad.Caption = $"{b.Width}×{b.Height}";
        // Tamanho do overlay na tela: o desenho (em DIPs) × escala efetiva × DPI do monitor, em pixels físicos.
        double eff = OverlayWindow.EffectiveScale(Ed, b.Height, sc.Scaling);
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
        Ed.PosX = double.Parse(parts[0], CultureInfo.InvariantCulture);
        Ed.PosY = double.Parse(parts[1], CultureInfo.InvariantCulture);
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

    // ---------------- Perfis ----------------

    private string ProfileName(string id) => id == "" ? L.T("Padrão") : S.OverlayProfiles.FirstOrDefault(p => p.Id == id)?.Name ?? L.T("Padrão");

    private List<ComboBoxItem> ProfileItems()
    {
        var items = new List<ComboBoxItem> { new() { Content = L.T("Padrão"), Tag = "" } };
        items.AddRange(S.OverlayProfiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                                        .Select(p => new ComboBoxItem { Content = p.Name, Tag = p.Id }));
        return items;
    }

    /// <summary>Preenche "perfil em edição" e "todos os jogos", e refaz a lista de jogos (os nomes podem ter mudado).</summary>
    private void FillProfiles()
    {
        bool was = _loading;
        _loading = true;
        if (S.OverlayStyleOf(_editId) == null) _editId = "";
        var edit = ProfileItems();
        CmbProfile.ItemsSource = edit;
        CmbProfile.SelectedItem = edit.First(i => (string)i.Tag! == _editId);
        var all = ProfileItems();
        CmbAllGames.ItemsSource = all;
        CmbAllGames.SelectedItem = all.FirstOrDefault(i => (string)i.Tag! == S.OverlayAllGamesProfile) ?? all[0];
        BtnRenameProfile.IsEnabled = BtnDeleteProfile.IsEnabled = _editId != "";
        _loading = was;
        BuildGameRows();
    }

    private void CmbProfile_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || CmbProfile.SelectedItem is not ComboBoxItem { Tag: string id } || id == _editId) return;
        SwitchEdited(id);
    }

    /// <summary>Passa a editar outro perfil: recarrega todos os controles com os valores dele.</summary>
    private void SwitchEdited(string id)
    {
        _editId = id;
        _ovShow = null;
        LoadOptions();
        _loading = true;
        BuildOverlayPicker();
        BuildRules();
        BuildLabelColors();
        _loading = false;
        BtnRenameProfile.IsEnabled = BtnDeleteProfile.IsEnabled = _editId != "";
        if (_overlay?.Editing == true) _overlay.SetStyle(Ed);
        ApplyStyle();
    }

    private async void BtnNewProfile_Click(object? sender, RoutedEventArgs e)
    {
        string? name = await Dialogs.Prompt(L.T("Novo perfil"),
            L.F("Nome do perfil (ex.: o jogo ou o estilo). Ele começa como cópia de \"{0}\".", ProfileName(_editId)));
        if (name == null) return;
        var p = new OverlayProfile { Name = name, Style = Ed.Clone() };
        S.OverlayProfiles.Add(p);
        S.Save();
        _editId = p.Id;
        FillProfiles();
        SwitchEdited(p.Id);
    }

    private async void BtnRenameProfile_Click(object? sender, RoutedEventArgs e)
    {
        var p = S.OverlayProfiles.FirstOrDefault(x => x.Id == _editId);
        if (p == null) return;
        string? name = await Dialogs.Prompt(L.T("Renomear perfil"), L.T("Novo nome do perfil:"), p.Name);
        if (name == null) return;
        p.Name = name;
        S.Save();
        FillProfiles();
    }

    private async void BtnDeleteProfile_Click(object? sender, RoutedEventArgs e)
    {
        var p = S.OverlayProfiles.FirstOrDefault(x => x.Id == _editId);
        if (p == null) return;
        int games = S.OverlayGameProfiles.Count(kv => kv.Value == p.Id);
        string text = games > 0
            ? L.F("Excluir o perfil \"{0}\"? {1} jogo(s) que usam ele passam a usar o perfil de todos os jogos.", p.Name, games)
            : L.F("Excluir o perfil \"{0}\"?", p.Name);
        if (!await Dialogs.Confirm(text)) return;
        S.OverlayProfiles.Remove(p);
        foreach (var k in S.OverlayGameProfiles.Where(kv => kv.Value == p.Id).Select(kv => kv.Key).ToList())
            S.OverlayGameProfiles.Remove(k);
        if (S.OverlayAllGamesProfile == p.Id) S.OverlayAllGamesProfile = "";
        S.Save();
        FillProfiles();
        SwitchEdited("");
    }

    private void CmbAllGames_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || CmbAllGames.SelectedItem is not ComboBoxItem { Tag: string id }) return;
        S.OverlayAllGamesProfile = id;
        S.Save();
        BuildGameRows(); // o texto "como todos os jogos (…)" muda
        UpdateOverlay();
    }

    private void GameProfilesFilter_Changed(object? sender, TextChangedEventArgs e) => BuildGameRows();

    /// <summary>
    /// Uma linha por jogo instalado (mais os executáveis já escolhidos e o jogo aberto agora, se ele não estiver na
    /// biblioteca), com o perfil dele. Os jogos com perfil próprio ficam no topo.
    /// </summary>
    private void BuildGameRows()
    {
        if (GameProfilesPanel == null) return;
        var entries = GameMatcher.Games.Select(g => (Key: g.Key, Name: g.Name, Store: g.Store)).ToList();
        var known = entries.Select(x => x.Key).ToHashSet();
        foreach (var key in S.OverlayGameProfiles.Keys.Append(_gameKey ?? "").Where(k => k.Length > 0 && !known.Contains(k)).Distinct())
        {
            entries.Add((key, GameMatcher.DisplayName(key), key.StartsWith("exe:") ? L.T("aberto agora") : ""));
            known.Add(key);
        }
        string q = GameProfilesFilter.Text?.Trim() ?? "";
        var shown = entries.Where(x => q.Length == 0 || x.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                           .OrderByDescending(x => S.OverlayGameProfiles.ContainsKey(x.Key))
                           .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                           .ToList();

        int custom = S.OverlayGameProfiles.Count;
        GameProfilesCount.Text = !GameMatcher.Scanned && entries.Count == 0
            ? L.T("procurando jogos…")
            : L.F("{0} jogos · {1} com perfil próprio", entries.Count, custom);

        GameProfilesPanel.Children.Clear();
        if (GameMatcher.Scanned && entries.Count == 0)
        {
            GameProfilesPanel.Children.Add(new TextBlock
            {
                Text = L.T("Nenhum jogo encontrado. Adicione jogos na tela Biblioteca, ou abra um jogo: ele aparece aqui."),
                Foreground = ThemeService.Brush("Faint"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
            });
            return;
        }
        string allName = ProfileName(S.OverlayAllGamesProfile);
        foreach (var g in shown)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,260"), Margin = new Thickness(0, 2) };
            var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            name.Children.Add(new TextBlock { Text = g.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            if (g.Store.Length > 0)
                name.Children.Add(new TextBlock { Text = g.Store, FontSize = 11, Foreground = ThemeService.Brush("Faint") });
            row.Children.Add(name);

            var items = new List<ComboBoxItem> { new() { Content = L.F("Como todos os jogos ({0})", allName), Tag = null } };
            items.AddRange(ProfileItems());
            var cmb = new ComboBox { ItemsSource = items, HorizontalAlignment = HorizontalAlignment.Stretch };
            cmb.Classes.Add("nopersist");
            cmb.SelectedItem = S.OverlayGameProfiles.TryGetValue(g.Key, out var cur)
                ? items.FirstOrDefault(i => i.Tag as string == cur) ?? items[0]
                : items[0];
            string key = g.Key;
            cmb.SelectionChanged += (_, _) =>
            {
                if (cmb.SelectedItem is not ComboBoxItem it) return;
                if (it.Tag is string id) S.OverlayGameProfiles[key] = id;
                else S.OverlayGameProfiles.Remove(key);
                S.Save();
                GameProfilesCount.Text = L.F("{0} jogos · {1} com perfil próprio", entries.Count, S.OverlayGameProfiles.Count);
                UpdateOverlay();
            };
            Grid.SetColumn(cmb, 2);
            row.Children.Add(cmb);
            GameProfilesPanel.Children.Add(row);
        }
    }

    private string? _shownGameKey;

    /// <summary>"Agora: jogo → perfil", e a linha do jogo aberto aparece na lista assim que ele é detectado.</summary>
    private void UpdateActiveProfileText()
    {
        ActiveProfileText.Text = _gameKey == null
            ? L.F("Agora: fora de jogo · perfil {0}", ProfileName(_activeId))
            : L.F("Agora: {0} · perfil {1}", GameMatcher.DisplayName(_gameKey), ProfileName(_activeId));
        if (_gameKey != _shownGameKey)
        {
            _shownGameKey = _gameKey;
            if (_gameKey != null && _gameKey.StartsWith("exe:") && !S.OverlayGameProfiles.ContainsKey(_gameKey)) BuildGameRows();
        }
    }

    // ---------------- Cores e limites por item ----------------

    private bool _rulesFahrenheit;

    private void BuildRules()
    {
        _rulesFahrenheit = Units.Fahrenheit;
        RulesPanel.Children.Clear();
        foreach (var info in OverlayMetrics.Rules)
        {
            Ed.Rules.TryGetValue(info.Key, out var rule);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,Auto,24,Auto,24,Auto,*"), Margin = new Thickness(0, 3) };

            row.Children.Add(new TextBlock { Text = OverlayMetrics.LabelOf(info.Key), VerticalAlignment = VerticalAlignment.Center });

            var picker = new ColorField { HorizontalAlignment = HorizontalAlignment.Left };
            picker.Color = ParseColor(rule?.Color ?? Ed.ValueColor, "#F5F5F5");
            ToolTip.SetTip(picker, L.T("Cor normal deste item"));
            picker.ColorChanged += c =>
            {
                if (_loading) return;
                Rule(info).Color = Hex(c);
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

    /// <summary>Uma cor por rótulo do overlay (FPS, 1% low, GPU...). Sem cor própria, mostra a geral dos rótulos.</summary>
    private void BuildLabelColors()
    {
        LabelColorsPanel.Children.Clear();
        foreach (var (key, text) in OverlayStyle.Labels)
        {
            var field = new ColorField { Color = ParseColor(Ed.LabelColorOf(key), "#8C8C8C") };
            field.ColorChanged += c =>
            {
                if (_loading) return;
                Ed.LabelColors[key] = Hex(c);
                RulesChanged();
            };
            LabelColorsPanel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 28, 8),
                Children = { new TextBlock { Text = L.T(text), MinWidth = 64, VerticalAlignment = VerticalAlignment.Center }, field },
            });
        }
    }

    /// <summary>Regra do usuário para o item (criada com os limites sugeridos na primeira mudança).</summary>
    private OverlayColorRule Rule(OverlayRuleInfo info)
    {
        if (!Ed.Rules.TryGetValue(info.Key, out var r))
            Ed.Rules[info.Key] = r = new OverlayColorRule { Warn = info.Warn, Crit = info.Crit };
        return r;
    }

    private void RulesChanged()
    {
        SaveSoon();
        Preview.ApplyStyle(Ed);
        _overlay?.ApplySettings();
        UpdateOverlay();
    }

    private void ResetColors_Click(object? sender, RoutedEventArgs e)
    {
        Ed.Rules.Clear();
        Ed.LabelColors.Clear();
        Ed.Colorize = true;
        Ed.LabelColor = "#8C8C8C"; Ed.ValueColor = "#F5F5F5";
        Ed.WarnColor = "#FFC24B"; Ed.CritColor = "#FF5A5A";
        LoadOptions();
        _loading = true;
        BuildRules();
        BuildLabelColors();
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
            if (group.Key == "Disco")
            {
                // Qual disco: todos (o mais ocupado e a soma) ou um só. Vale para este perfil.
                var picker = DiskPicker.Create(Ed.Disk, key =>
                {
                    if (_loading) return;
                    Ed.Disk = key;
                    SaveOverlayItems();
                });
                OvItemsPanel.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 2, 0, 6),
                    Children = { new TextBlock { Text = L.T("Disco mostrado"), VerticalAlignment = VerticalAlignment.Center }, picker },
                });
            }
        }
    }

    private void SaveOverlayItems()
    {
        Ed.Items = OverlayMetrics.All.Select(m => m.Key).Where(OvShow.Contains).ToList();
        Hub.Settings.Save();
        if (_overlay != null && ReferenceEquals(_overlay.Style, Ed)) _overlay.ApplySettings();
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
    private List<OverlayLine> BuildOverlayLines(FrameStats? f, ISet<string> show, string? diskKey)
    {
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
        var (total, availB) = Optimizer.MemoryStatus();
        if (show.Contains("ram_used")) ram.Add(Seg("ram_used", total > 0 ? $"{(total - availB) / 1073741824.0:0.0} GB" : "—"));
        if (show.Contains("ram_pct")) ram.Add(P("ram_pct", s.RamPct));
        Line("RAM", ram);

        // Disco escolhido no perfil: "DISCO D:  12%  L ...  E ...". Todos: tempo ativo do mais ocupado com a letra dele
        // ("C: 12%", largura fixa para o overlay não pular) e leitura/escrita somadas (como no Gerenciador de Tarefas).
        if (show.Contains("disk_active") || show.Contains("disk_read") || show.Contains("disk_write"))
        {
            var d = DiskActivity.Read(diskKey);
            var disk = new List<OverlaySegment>();
            if (show.Contains("disk_active"))
            {
                var pct = P("disk_active", d.ActivePct);
                if (diskKey == null && d.Disk != null)
                {
                    int w = DiskActivity.Disks().Select(k => DiskActivity.DisplayName(k).Length).DefaultIfEmpty(0).Max();
                    pct = pct with { Text = DiskActivity.DisplayName(d.Disk).PadRight(w) + " " + pct.Text };
                }
                disk.Add(pct);
            }
            if (show.Contains("disk_read")) disk.Add(Seg("disk_read", L.F("L {0}", DiskActivity.FormatRate(d.ReadBps)), d.ReadBps / 1048576));
            if (show.Contains("disk_write")) disk.Add(Seg("disk_write", L.F("E {0}", DiskActivity.FormatRate(d.WriteBps)), d.WriteBps / 1048576));
            string label = diskKey == null ? L.T("DISCO") : L.T("DISCO") + " " + DiskActivity.DisplayName(diskKey);
            if (disk.Count > 0) lines.Add(new OverlayLine(label, disk, "disk"));
        }

        // Upscaling ligado: FPS do jogo (capturado) e o que chega na tela (o dobro com geração de quadros).
        if (UpscaleService.Running && UpscaleService.Stats is { } up && up.CaptureFps > 0)
            Line("SCALE", new List<OverlaySegment> { Seg("upscale", $"{up.CaptureFps:0} → {up.OutputFps:0} FPS") });
        return lines;
    }

    // ---------------- Win32 (só Windows) ----------------

    private const uint MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
