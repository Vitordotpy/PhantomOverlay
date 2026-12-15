using Avalonia.Interactivity;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Energia: bateria, fonte de energia e consumo.</summary>
public partial class EnergyPage : PageBase
{
    private bool _energyBusy;

    public EnergyPage()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux())
            EnergyFooter.Text = L.T("No Linux, os dados vêm do kernel (/sys/class/power_supply). Alguns notebooks não informam ciclos de carga ou a capacidade de projeto. O consumo mostrado vem dos sensores de CPU e GPU, não da fonte (PSU) do PC.");
    }

    public override void OnShown() => RefreshEnergy();

    private async void RefreshEnergy()
    {
        if (_energyBusy) return;
        _energyBusy = true;
        BtnEnergyRefresh.IsEnabled = false;
        EnergyStatus.Text = L.T("Lendo bateria e energia…");
        try
        {
            var sensors = Hub.Monitor.Rows.ToList();
            var cards = await Task.Run(() => BatteryInfo.Read(sensors));
            EnergyCards.ItemsSource = cards;
            bool hasBattery = cards.Count > 1;
            EnergyStatus.Text = hasBattery
                ? L.F("Bateria detectada · lido às {0:HH:mm:ss}", DateTime.Now)
                : L.F("Nenhuma bateria (PC de mesa) · lido às {0:HH:mm:ss}", DateTime.Now);
        }
        catch (Exception ex) { EnergyStatus.Text = L.F("Falhou: {0}", ex.Message); }
        finally
        {
            _energyBusy = false;
            BtnEnergyRefresh.IsEnabled = true;
        }
    }

    private void BtnEnergyRefresh_Click(object? sender, RoutedEventArgs e) => RefreshEnergy();
}
