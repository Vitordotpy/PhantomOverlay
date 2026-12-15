using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhantomOverlay.DiskInfo;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Discos: resumo da saúde de cada disco. A verificação de setores fica em Benchmark → Disco; o S.M.A.R.T. completo em Disk Info.</summary>
public partial class DisksPage : PageBase
{
    private bool _diskHealthBusy;

    public DisksPage()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux())
            DiskFooter.Text = L.T("No Linux, os dados vêm do kernel (/sys/block) e do smartctl (pacote smartmontools). Pendrives e alguns HDs externos não informam saúde. O veredito é uma estimativa: faça backup de qualquer disco com aviso, não só dos críticos.");
    }

    public override void OnShown()
    {
        RefreshDiskHealth();
    }

    // ================= Saúde dos discos =================

    /// <param name="admin">Linux: relê com "pkexec smartctl" (pede a senha uma vez).</param>
    private async void RefreshDiskHealth(bool admin = false)
    {
        if (_diskHealthBusy) return;
        _diskHealthBusy = true;
        BtnDiskRefresh.IsEnabled = false;
        BtnDiskAdmin.IsEnabled = false;
        DiskHealthStatus.Text = admin ? L.T("Aguardando a senha de administrador…") : L.T("Lendo os discos…");
        try
        {
            List<DiskHealthCard> cards;
            if (OperatingSystem.IsLinux())
            {
                // Mesma leitura do Disk Info (sysfs + smartctl); sem smartctl ou sem root, mostra o que der e avisa.
                DiskInfoSnapshot snap;
                try { snap = await Task.Run(() => admin ? DiskInfoReader.ReadAllElevated() : DiskInfoReader.ReadAll()); }
                catch (Exception ex) when (admin)
                {
                    DiskHealthStatus.Text = L.F("Leitura como administrador não concluída: {0}", ex.Message);
                    return;
                }
                cards = DiskHealth.FromSnapshot(snap);
                DiskNoteBox.IsVisible = !string.IsNullOrEmpty(snap.Note);
                DiskNoteText.Text = snap.Note ?? "";
                BtnDiskAdmin.IsVisible = snap.CanElevate;
            }
            else
            {
                var sensors = Hub.Monitor.Rows.ToList();
                cards = await Task.Run(() => DiskHealth.Read(sensors));
            }
            DiskCards.ItemsSource = cards;
            int bad = cards.Count(c => c.Verdict is DiskVerdict.Warning or DiskVerdict.Critical);
            // Sem nenhum dado de saúde (ex.: Linux sem smartctl ou sem root), "nenhum problema" seria enganoso.
            bool noData = cards.All(c => c.Verdict == DiskVerdict.Unknown);
            DiskHealthStatus.Text = cards.Count == 0
                ? L.T("Nenhum disco encontrado.")
                : bad > 0
                    ? L.F("{0} disco(s) · {1} precisa(m) de atenção · lido às {2:HH:mm:ss}", cards.Count, bad, DateTime.Now)
                    : noData
                        ? L.F("{0} disco(s) · sem dados de saúde · lido às {1:HH:mm:ss}", cards.Count, DateTime.Now)
                        : L.F("{0} disco(s) · nenhum problema encontrado · lido às {1:HH:mm:ss}", cards.Count, DateTime.Now);
        }
        catch (Exception ex) { DiskHealthStatus.Text = L.F("Falhou: {0}", ex.Message); }
        finally
        {
            _diskHealthBusy = false;
            BtnDiskRefresh.IsEnabled = true;
            BtnDiskAdmin.IsEnabled = true;
        }
    }

    private void BtnDiskRefresh_Click(object? sender, RoutedEventArgs e) => RefreshDiskHealth();

    private void BtnDiskAdmin_Click(object? sender, RoutedEventArgs e) => RefreshDiskHealth(admin: true);
}
