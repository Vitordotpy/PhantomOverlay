using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Rede: diagnóstico de lag (ping ao roteador e DNS públicos, download/upload). O resultado vai para o relatório (Hub.LastNet).</summary>
public partial class NetPage : PageBase
{
    private CancellationTokenSource? _netCts;
    private bool _netRunning;

    public NetPage()
    {
        InitializeComponent();
    }

    public override void OnAppClosing() => _netCts?.Cancel();

    private void SetProgress(double frac) => NetProgress.RenderTransform = new ScaleTransform(Math.Clamp(frac, 0, 1), 1);

    private async void BtnNetTest_Click(object? sender, RoutedEventArgs e)
    {
        if (_netRunning) { _netCts?.Cancel(); return; }
        if (Hub.BenchBusy) { NetStatus.Text = L.T("Termine o outro teste antes."); return; }

        _netRunning = true;
        _netCts = new CancellationTokenSource();
        var ct = _netCts.Token;
        BtnNetTest.Content = L.T("CANCELAR");
        NetCards.ItemsSource = null;
        SetProgress(0);
        try
        {
            // NetworkTest usa só APIs portáteis do .NET (Ping, NetworkInterface, HttpClient).
            var cards = await NetworkTest.Run((text, frac) => Dispatcher.UIThread.Post(() =>
            {
                NetStatus.Text = text;
                SetProgress(frac);
            }), ct);
            Hub.LastNet = cards;
            NetCards.ItemsSource = cards;
            NetStatus.Text = L.F("Concluído às {0:HH:mm:ss}. O resultado entra no relatório exportado.", DateTime.Now);
            SetProgress(1);
        }
        catch (OperationCanceledException) { NetStatus.Text = L.T("Teste cancelado."); SetProgress(0); }
        catch (Exception ex) { NetStatus.Text = L.F("Falhou: {0}", ex.Message); SetProgress(0); }
        finally
        {
            _netRunning = false;
            _netCts?.Dispose();
            _netCts = null;
            BtnNetTest.Content = L.T("TESTAR");
        }
    }
}
