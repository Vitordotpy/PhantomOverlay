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
            ThemeService.Apply(Hub.Settings.LightTheme);
            Resources["Mono"] = new Avalonia.Media.FontFamily(OperatingSystem.IsWindows() ? "Consolas" : "DejaVu Sans Mono");
            Hub.Start();

            _main = new MainWindow();
            desktop.MainWindow = _main;
            CreateTray();
            DeviceWatcher.Start();
            // Captura de desenvolvimento: PHANTOM_SHOT_TRAY=cpu.load,gpu.temp liga essas leituras (sem salvar).
            if (AppSettings.ReadOnly && Environment.GetEnvironmentVariable("PHANTOM_SHOT_TRAY") is { Length: > 0 } tr)
                Hub.Settings.TrayReadouts = tr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            TrayReadouts.Start();
            UpdateService.Start();

            bool minimized = desktop.Args?.Contains("--minimized") == true;
            if (!minimized) _main.Show();

            SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(ShowMain);
            SingleInstance.StartListening();

            desktop.ShutdownRequested += (_, _) => Shutdown();

            // Ferramenta de desenvolvimento: --screenshot arquivo.png [Tela] salva a janela e sai.
            int si = Array.IndexOf(desktop.Args ?? Array.Empty<string>(), "--screenshot");
            if (si >= 0 && desktop.Args!.Length > si + 1)
                _ = DevScreenshot(desktop.Args[si + 1], desktop.Args.Length > si + 2 ? desktop.Args[si + 2] : null);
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

    private bool _shut;
    private void Shutdown()
    {
        if (_shut) return;
        _shut = true;
        if (_tray != null) _tray.IsVisible = false;
        TrayReadouts.Stop();
        Hub.Stop();
    }

    private async Task DevScreenshot(string path, string? page)
    {
        try
        {
            await Task.Delay(1500);
            if (page != null) Hub.Navigate?.Invoke(page);
            await Task.Delay(4000);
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
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                Hub.Settings.OverlayPosX = double.Parse(p[0], inv);
                Hub.Settings.OverlayPosY = double.Parse(p[1], inv);
                Hub.Settings.OverlayHorizontal = p.Length > 2 && p[2] == "h";
                var chk = _main.GetLogicalDescendants().OfType<CheckBox>().FirstOrDefault(c => c.Name == "ChkOverlay");
                if (chk != null) chk.IsChecked = true;
                await Task.Delay(1500);
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d &&
                    d.Windows.OfType<Views.OverlayWindow>().FirstOrDefault() is { } ow)
                {
                    ow.ApplySettings();
                    await Task.Delay(1200);
                    var osz = new PixelSize(Math.Max(1, (int)ow.Bounds.Width), Math.Max(1, (int)ow.Bounds.Height));
                    using (var ob = new RenderTargetBitmap(osz)) { ob.Render(ow); ob.Save(path + ".overlay.png"); }
                    var scr = ow.Screens.ScreenFromWindow(ow);
                    File.WriteAllText(path + ".overlay.txt",
                        $"pos={ow.Position} size={ow.Bounds.Size} scaling={ow.RenderScaling} visible={ow.IsVisible} screen={scr?.Bounds}");
                }
            }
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
