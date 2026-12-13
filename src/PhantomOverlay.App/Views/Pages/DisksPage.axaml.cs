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
            DiskHealthStatus.Text = "Saúde dos discos disponível só no Windows por enquanto.";
            BtnDiskRefresh.IsEnabled = false;
            return;
        }
        if (_diskHealthBusy) return;
        _diskHealthBusy = true;
        BtnDiskRefresh.IsEnabled = false;
        DiskHealthStatus.Text = "Lendo os discos…";
        try
        {
            var sensors = Hub.Monitor.Rows.ToList();
            var cards = await Task.Run(() => DiskHealth.Read(sensors));
            DiskCards.ItemsSource = cards;
            int bad = cards.Count(c => c.Verdict is DiskVerdict.Warning or DiskVerdict.Critical);
            DiskHealthStatus.Text = cards.Count == 0
                ? "Nenhum disco encontrado."
                : bad == 0
                    ? $"{cards.Count} disco(s) · nenhum problema encontrado · lido às {DateTime.Now:HH:mm:ss}"
                    : $"{cards.Count} disco(s) · {bad} precisa(m) de atenção · lido às {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex) { DiskHealthStatus.Text = "Falhou: " + ex.Message; }
        finally
        {
            _diskHealthBusy = false;
            BtnDiskRefresh.IsEnabled = true;
        }
    }

    private void BtnDiskRefresh_Click(object? sender, RoutedEventArgs e) => RefreshDiskHealth();
}
