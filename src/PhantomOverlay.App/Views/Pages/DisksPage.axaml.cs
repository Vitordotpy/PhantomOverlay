using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Discos: resumo da saúde de cada disco. A verificação de setores fica em Benchmark → Disco; o S.M.A.R.T. completo em Disk Info.</summary>
public partial class DisksPage : PageBase
{
    private bool _diskHealthBusy;

    public DisksPage()
    {
        InitializeComponent();
    }

    public override void OnShown()
    {
        RefreshDiskHealth();
    }

    // ================= Saúde dos discos =================

    private async void RefreshDiskHealth()
    {
        if (!OperatingSystem.IsWindows())
        {
            DiskHealthStatus.Text = L.T("Saúde dos discos disponível só no Windows por enquanto.");
            BtnDiskRefresh.IsEnabled = false;
            return;
        }
        if (_diskHealthBusy) return;
        _diskHealthBusy = true;
        BtnDiskRefresh.IsEnabled = false;
        DiskHealthStatus.Text = L.T("Lendo os discos…");
        try
        {
            var sensors = Hub.Monitor.Rows.ToList();
            var cards = await Task.Run(() => DiskHealth.Read(sensors));
            DiskCards.ItemsSource = cards;
            int bad = cards.Count(c => c.Verdict is DiskVerdict.Warning or DiskVerdict.Critical);
            DiskHealthStatus.Text = cards.Count == 0
                ? L.T("Nenhum disco encontrado.")
                : bad == 0
                    ? L.F("{0} disco(s) · nenhum problema encontrado · lido às {1:HH:mm:ss}", cards.Count, DateTime.Now)
                    : L.F("{0} disco(s) · {1} precisa(m) de atenção · lido às {2:HH:mm:ss}", cards.Count, bad, DateTime.Now);
        }
        catch (Exception ex) { DiskHealthStatus.Text = L.F("Falhou: {0}", ex.Message); }
        finally
        {
            _diskHealthBusy = false;
            BtnDiskRefresh.IsEnabled = true;
        }
    }

    private void BtnDiskRefresh_Click(object? sender, RoutedEventArgs e) => RefreshDiskHealth();
}
