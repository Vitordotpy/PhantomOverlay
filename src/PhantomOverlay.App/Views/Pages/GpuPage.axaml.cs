using System.ComponentModel;
using Avalonia.Collections;
using Avalonia.Controls;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Placa de vídeo: especificações no estilo GPU-Z (seções em cartões) e sensores ao vivo da placa escolhida.</summary>
public partial class GpuPage : PageBase
{
    private GpuInfo? _gpu;

    public GpuPage()
    {
        InitializeComponent();
        Hub.GpusLoaded += OnGpusLoaded;
        // Placas e sensores carregam em paralelo: com os sensores prontos, refaz a lista ao vivo da placa escolhida.
        Hub.SensorsLoaded += () => { if (_gpu != null) ShowGpu(_gpu); };
        Hub.Tick += OnTick;
        if (Hub.GpusReady) OnGpusLoaded();
    }

    private void OnGpusLoaded()
    {
        var gpus = Hub.Gpus;
        GpuChips.Children.Clear();
        for (int i = 0; i < gpus.Count && gpus.Count > 1; i++)
        {
            var g = gpus[i];
            var chip = new RadioButton { Content = g.Name, GroupName = "Gpu", IsChecked = i == 0 };
            chip.Classes.Add("chip");
            chip.IsCheckedChanged += (_, _) => { if (chip.IsChecked == true) ShowGpu(g); };
            GpuChips.Children.Add(chip);
        }
        if (gpus.Count > 0) ShowGpu(gpus[0]);
    }

    private void ShowGpu(GpuInfo g)
    {
        _gpu = g;
        GpuName.Text = g.Name;
        GpuSubtitle.Text = g.Subtitle;
        GpuVendor.Text = g.Vendor;
        GpuSections.ItemsSource = g.Sections;

        // Sensores do LibreHardwareMonitor deste hardware, em ordem fixa (clock, temperatura, carga...).
        var live = new DataGridCollectionView(Hub.Monitor.Rows)
        {
            Filter = o => ((SensorRow)o).Hardware == g.Name
        };
        live.SortDescriptions.Add(DataGridSortDescription.FromPath(nameof(SensorRow.Order), ListSortDirection.Ascending));
        live.SortDescriptions.Add(DataGridSortDescription.FromPath(nameof(SensorRow.Name), ListSortDirection.Ascending));
        GpuLive.ItemsSource = live;
        GpuExtras.ItemsSource = g.LiveExtras();
    }

    private void OnTick()
    {
        if (_gpu != null && IsVisible) GpuExtras.ItemsSource = _gpu.LiveExtras();
    }
}
