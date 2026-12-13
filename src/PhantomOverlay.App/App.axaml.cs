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
            ThemeService.Apply(Hub.Settings.LightTheme);
            Resources["Mono"] = new Avalonia.Media.FontFamily(OperatingSystem.IsWindows() ? "Consolas" : "DejaVu Sans Mono");
            Hub.Start();

            _main = new MainWindow();
            desktop.MainWindow = _main;
            CreateTray();
            DeviceWatcher.Start();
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
            var open = new NativeMenuItem("Abrir o PhantomOverlay");
            open.Click += (_, _) => ShowMain();
            var exit = new NativeMenuItem("Sair");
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
            if (_main != null)
            {
                var size = new PixelSize((int)_main.Bounds.Width, (int)_main.Bounds.Height);
                using var bmp = new RenderTargetBitmap(size);
                bmp.Render(_main);
                bmp.Save(path);
            }
        }
        catch (Exception ex) { File.WriteAllText(path + ".err.txt", ex.ToString()); }
        Exit();
    }
}
