using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PhantomOverlay.Services;
using PhantomOverlay.Views;

namespace PhantomOverlay;

public partial class App : Application
{
    private MainWindow? _main;
    private TrayIcon? _tray;

    /// <summary>Há ícone na bandeja (fechar pode só esconder a janela).</summary>
    public static bool TrayAvailable { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Captura de desenvolvimento: PHANTOM_SHOT_LANG=en|es|pt e PHANTOM_SHOT_FAHRENHEIT=1 (sem salvar).
            bool dev = AppSettings.ReadOnly;
            L.Init(dev && Environment.GetEnvironmentVariable("PHANTOM_SHOT_LANG") is { Length: > 0 } lang ? lang : Hub.Settings.Language);
            Units.Fahrenheit = dev && Environment.GetEnvironmentVariable("PHANTOM_SHOT_FAHRENHEIT") == "1" || Hub.Settings.Fahrenheit;
            UiTranslator.Install(); // traduz também itens de listas e o que aparece depois
            Dispatcher.UIThread.UnhandledException += (_, e) => AppLog.Error("App", "Exceção não tratada na interface", e.Exception);
            ThemeService.Apply(Hub.Settings.LightTheme);
            Resources["Mono"] = new Avalonia.Media.FontFamily(OperatingSystem.IsWindows() ? "Consolas" : "DejaVu Sans Mono");
            Hub.Start();

            // Captura de desenvolvimento: PHANTOM_SHOT_HORIZONTAL=1 põe o overlay em linha (sem salvar).
            if (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_HORIZONTAL") == "1")
                Hub.Settings.Overlay.Horizontal = true;
            _main = new MainWindow();
            CreateTray();
            // --minimized (iniciar com o sistema): só na bandeja. O lifetime do Avalonia mostra sozinho a MainWindow
            // registrada ao iniciar, então ela só é registrada quando abre visível (o app fecha por Exit, não pela janela).
            // Sem área de notificação, abre a janela mesmo assim: senão o app ficaria rodando sem como ser aberto.
            bool minimized = desktop.Args?.Contains("--minimized") == true && TrayAvailable;
            if (!minimized) desktop.MainWindow = _main;
            DeviceWatcher.Start();
            // Captura de desenvolvimento: PHANTOM_SHOT_TRAY=cpu.load,gpu.temp liga essas leituras (sem salvar).
            if (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_TRAY") is { Length: > 0 } tr)
                Hub.Settings.TrayReadouts = tr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            TrayReadouts.Start();
            UpdateService.Start();
            SoundpadService.Start();
            WallpaperService.Start();

            if (!minimized) _main.Show();
            else if (AppSettings.ReadOnly && desktop.Args?.Contains("--screenshot") == true)
            {
                // Captura de desenvolvimento com --minimized: a janela precisa existir para ser desenhada, mas fora da tela,
                // sem foco e sem botão na barra de tarefas (não aparece por cima do que o usuário estiver fazendo).
                _main.ShowActivated = false;
                _main.ShowInTaskbar = false;
                _main.WindowStartupLocation = WindowStartupLocation.Manual;
                _main.Position = new PixelPoint(-32000, -32000);
                _main.Show();
            }

            SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(ShowMain);
            SingleInstance.LinkRequested += link => Dispatcher.UIThread.Post(() => { ShowMain(); ShareService.OpenLink(link); });
            // Instâncias de desenvolvimento (capturas, testes do compartilhamento) não escutam: no Linux o canal é um
            // arquivo de socket em /tmp e tomaria o lugar do da instância instalada que estiver aberta.
            if (!AppSettings.ReadOnly) SingleInstance.StartListening();

            desktop.ShutdownRequested += (_, _) => Shutdown();

            // Ferramenta de desenvolvimento: --screenshot arquivo.png [Tela] salva a janela e sai.
            int si = Array.IndexOf(desktop.Args ?? Array.Empty<string>(), "--screenshot");
            if (si >= 0 && desktop.Args!.Length > si + 1)
                _ = DevScreenshot(desktop.Args[si + 1], desktop.Args.Length > si + 2 ? desktop.Args[si + 2] : null);
            DevShare(desktop.Args ?? Array.Empty<string>());
            if (!AppSettings.ReadOnly)
            {
                _ = Task.Run(LinkProtocol.Register);
                if (Program.StartupLink is { } link)
                    Dispatcher.UIThread.Post(() => { ShowMain(); ShareService.OpenLink(link); }, DispatcherPriority.Background);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTray()
    {
        try
        {
            var menu = new NativeMenu();
            var open = new NativeMenuItem(L.T("Abrir o PhantomOverlay"));
            open.Click += (_, _) => ShowMain();
            var exit = new NativeMenuItem(L.T("Sair"));
            exit.Click += (_, _) => Exit();
            menu.Items.Add(open);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exit);

            _tray = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://PhantomOverlay/Assets/app.ico"))),
                ToolTipText = "PhantomOverlay",
                Menu = menu,
                IsVisible = true,
            };
            _tray.Clicked += (_, _) => ShowMain();
            TrayIcon.SetIcons(this, new TrayIcons { _tray });
            TrayAvailable = true;
        }
        catch
        {
            TrayAvailable = false; // Linux sem área de notificação: fechar encerra o app
        }
    }

    /// <summary>Mostra ou esconde o ícone principal da bandeja (no Linux, o rótulo do painel o substitui).</summary>
    public static void SetMainTrayVisible(bool visible)
    {
        if ((Current as App)?._tray is { } t) t.IsVisible = visible;
    }

    public void ShowMain()
    {
        if (_main == null) return;
        if (!_main.IsVisible) _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    /// <summary>Encerra de verdade (menu Sair da bandeja).</summary>
    public void Exit()
    {
        if (_main != null) { _main.ReallyClose = true; _main.Close(); }
        Shutdown();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>Fecha e abre o app de novo (ex.: depois de restaurar padrões).</summary>
    public static void Restart()
    {
        try
        {
            if (Environment.ProcessPath is string exe)
            {
                SingleInstance.Release();
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
            }
        }
        catch { }
        (Current as App)?.Exit();
    }

    /// <summary>
    /// Testes do compartilhamento de tela: --share-host (abre a sala ao iniciar), --share-join código (abre a janela de
    /// quem assiste) e --share-test-window (janela com animação e carimbo de tempo, para medir o atraso com captura de
    /// verdade). Detalhes em ShareService.DevHost/DevJoin.
    /// </summary>
    private static void DevShare(string[] args)
    {
        if (args.Contains("--share-test-window")) new Views.ShareTestWindow().Show();
        if (args.Contains("--share-host"))
            DispatcherTimer.RunOnce(ShareService.DevHost, TimeSpan.FromSeconds(1.5));
        int ji = Array.IndexOf(args, "--share-join");
        if (ji >= 0 && args.Length > ji + 1)
        {
            string code = args[ji + 1];
            DispatcherTimer.RunOnce(() => ShareService.DevJoin(code), TimeSpan.FromSeconds(1.5));
        }
    }

    private bool _shut;
    private void Shutdown()
    {
        if (_shut) return;
        _shut = true;
        if (_tray != null) _tray.IsVisible = false;
        try { ShareService.Shutdown(); } catch { }
        // Testes: PHANTOM_LOG_EXPORT=arquivo grava o mesmo texto do "Copiar log" do Compartilhar tela ao sair.
        if (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_LOG_EXPORT") is { Length: > 0 } export)
            try { File.WriteAllText(export, AppLog.Export(e => e.Area == "Share" || e.Level == LogLevel.Error)); } catch { }
        AppLog.Info("App", "Fechando");
        AppLog.Flush();
        TrayReadouts.Stop();
        SoundpadService.Shutdown();
        // Antes de fechar: destrói as janelas do papel de parede (o fundo original volta; no Windows, é redesenhado).
        try { WallpaperService.Shutdown(); } catch { }
        Hub.Stop();
    }

    private async Task DevScreenshot(string path, string? page)
    {
        try
        {
            await Task.Delay(1500);
            if (page != null) Hub.Navigate?.Invoke(page);
            await Task.Delay(4000);
            // PHANTOM_SHOT_SELECT=<nome da lista>:<índice>: escolhe um item de uma lista da tela (ex.: InfoCategories:5 =
            // Armazenamento na tela Sistema) antes de capturar.
            if (_main != null && Environment.GetEnvironmentVariable("PHANTOM_SHOT_SELECT") is { Length: > 0 } sel &&
                sel.Split(':') is [var listName, var idxText] && int.TryParse(idxText, out int idx) &&
                _main.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.SelectingItemsControl>().FirstOrDefault(l => l.Name == listName) is { } list)
            {
                list.SelectedIndex = idx;
                await Task.Delay(1500);
            }
            // PHANTOM_SHOT_SCROLL=<px>: rola a tela aberta antes de capturar (para ver o fim de telas longas).
            if (_main != null && double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHOT_SCROLL"), out double dy))
            {
                var sv = _main.GetVisualDescendants().OfType<ScrollViewer>()
                              .FirstOrDefault(s => s.IsEffectivelyVisible && s.Extent.Height > s.Viewport.Height + 1 && s.Viewport.Width > 600);
                if (sv != null) { sv.Offset = new Vector(0, dy); await Task.Delay(500); }
            }
            // PHANTOM_SHOT_OVERLAY=fx,fy,v|h: liga o overlay nessa posição/disposição (só na memória) e salva a janela dele
            // em <arquivo>.overlay.png, com posição e monitor em <arquivo>.overlay.txt.
            if (_main != null && Environment.GetEnvironmentVariable("PHANTOM_SHOT_OVERLAY") is { Length: > 0 } ov)
            {
                var p = ov.Split(',');
                Views.OverlayWindow.DevInvisible = true;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                Hub.Settings.Overlay.PosX = double.Parse(p[0], inv);
                Hub.Settings.Overlay.PosY = double.Parse(p[1], inv);
                Hub.Settings.Overlay.Horizontal = p.Length > 2 && p[2] == "h";
                var chk = _main.GetLogicalDescendants().OfType<CheckBox>().FirstOrDefault(c => c.Name == "ChkOverlay");
                if (chk != null) chk.IsChecked = true;
                await Task.Delay(1500);
                // 4º campo "e": entra e sai do modo de posicionar antes de medir (a janela precisa voltar ao tamanho do conteúdo).
                if (p.Length > 3 && p[3] == "e" &&
                    _main.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "BtnEditOnScreen") is { } edit)
                {
                    edit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(1500);
                    edit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(1500);
                }
                // 4º campo "s": o conteúdo fica bem mais largo por um momento e depois volta (a janela precisa encolher).
                // 4º campo "r": a janela é esticada por fora; mede logo depois (stretch.txt) e de novo no fim.
                if (p.Length > 3 && p[3] == "r" && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime dl &&
                    dl.Windows.OfType<Views.OverlayWindow>().FirstOrDefault() is { } sw)
                {
                    sw.DevStretch(300);
                    await Task.Delay(100);
                    File.WriteAllText(path + ".stretch.txt", $"logo depois de esticar: client={sw.ClientSize} sizeToContent={sw.SizeToContent}");
                    await Task.Delay(1500);
                }
                if (p.Length > 3 && p[3] == "s")
                {
                    Environment.SetEnvironmentVariable("PHANTOM_SHOT_GAMENAME", "um_jogo_com_nome_bem_comprido_mesmo.exe");
                    await Task.Delay(1500);
                    Environment.SetEnvironmentVariable("PHANTOM_SHOT_GAMENAME", "cs2");
                    await Task.Delay(1500);
                }
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d &&
                    d.Windows.OfType<Views.OverlayWindow>().FirstOrDefault() is { } ow)
                {
                    ow.ApplySettings();
                    await Task.Delay(1200);
                    var osz = new PixelSize(Math.Max(1, (int)ow.Bounds.Width), Math.Max(1, (int)ow.Bounds.Height));
                    using (var ob = new RenderTargetBitmap(osz)) { ob.Render(ow); ob.Save(path + ".overlay.png"); }
                    var scr = ow.Screens.ScreenFromWindow(ow);
                    File.WriteAllText(path + ".overlay.txt",
                        $"pos={ow.Position} size={ow.Bounds.Size} client={ow.ClientSize} content={(ow.Content is Control c ? c.DesiredSize : default)} " +
                        $"box={(ow.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "Box")?.Bounds.Size)} " +
                        $"scaling={ow.RenderScaling} visible={ow.IsVisible} screen={scr?.Bounds}");
                }
            }
            // PHANTOM_SHOT_DUMP=1: grava o overlay lido das configurações em <arquivo>.settings.txt (conferir a migração).
            if (Environment.GetEnvironmentVariable("PHANTOM_SHOT_DUMP") == "1")
                File.WriteAllText(path + ".settings.txt",
                    $"ShowMode={Hub.Settings.OverlayShowMode} Legacy={string.Join(",", Hub.Settings.Legacy?.Keys ?? Enumerable.Empty<string>())}\n" +
                    System.Text.Json.JsonSerializer.Serialize(Hub.Settings.Overlay));
            if (_main != null)
            {
                var size = new PixelSize((int)_main.Bounds.Width, (int)_main.Bounds.Height);
                using var bmp = new RenderTargetBitmap(size);
                bmp.Render(_main);
                bmp.Save(path);
            }
        }
        catch (Exception ex) { File.WriteAllText(path + ".err.txt", ex.ToString()); }
        // PHANTOM_SHOT_HOLD=<s>: fica aberto mais um pouco (para conferir a faixa da barra de tarefas, a bandeja...).
        if (double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHOT_HOLD"), out double hold))
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(hold, 0, 120)));
        Exit();
    }
}
