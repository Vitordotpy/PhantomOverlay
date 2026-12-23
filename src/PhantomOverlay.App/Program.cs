using Avalonia;
using PhantomOverlay.Services;

namespace PhantomOverlay;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Uma única instância: abrir de novo só traz a janela que já está aberta para a frente.
        // Captura de desenvolvimento e testes do compartilhamento de tela: rodam ao lado de uma instância aberta.
        bool devShot = args.Contains("--screenshot") || args.Contains("--share-host") || args.Contains("--share-join")
                       || args.Contains("--share-test-window");
        AppSettings.ReadOnly = devShot; // e não grava nas configurações reais
        // Log: as instâncias de desenvolvimento só gravam arquivo com PHANTOM_LOG_DIR (não misturam no log de quem usa).
        AppLog.Start(devInstance: devShot);
        // Só as opções (--minimized...): um argumento solto pode ser um código de sala com a chave.
        AppLog.Info("App", "Iniciando" + (args.Length > 0 ? " (" + string.Join(' ', args.Where(a => a.StartsWith("--", StringComparison.Ordinal))) + ")" : ""));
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
