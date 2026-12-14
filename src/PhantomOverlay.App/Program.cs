using Avalonia;
using PhantomOverlay.Services;

namespace PhantomOverlay;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Uma única instância: abrir de novo só traz a janela que já está aberta para a frente.
        bool devShot = args.Contains("--screenshot"); // captura de desenvolvimento: roda ao lado de uma instância aberta
        AppSettings.ReadOnly = devShot; // e não grava nas configurações reais
        if (!devShot && !SingleInstance.TryAcquire())
        {
            SingleInstance.SignalExisting();
            return 0;
        }

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            SingleInstance.Release();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
