using Avalonia.Collections;
using Avalonia.Controls;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>Sensores: todos os sensores do LibreHardwareMonitor agrupados por hardware, com filtro por tipo e busca.</summary>
public partial class SensorsPage : PageBase
{
    private DataGridCollectionView? _view;
    private string? _category;
    private string _search = "";

    public SensorsPage()
    {
        InitializeComponent();
        Hub.SensorsLoaded += OnSensorsLoaded;
        Hub.Tick += OnTick;
        if (Hub.SensorsReady) OnSensorsLoaded();
    }

    private void OnSensorsLoaded()
    {
        if (!Hub.SensorsReady) { StatusText.Text = Hub.SensorsError is string err ? L.F("Sensores indisponíveis: {0}", err) : L.T("Sensores indisponíveis."); return; }
        if (_view != null) return;

        // Criada só com a lista já preenchida (o agrupamento não monta os grupos a partir de uma lista vazia);
        // os valores mudam ao vivo (SensorRow implementa INotifyPropertyChanged).
        _view = new DataGridCollectionView(Hub.Monitor.Rows);
        _view.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(SensorRow.Hardware)));
        SensorGrid.ItemsSource = _view;
        SensorGrid.SelectedItem = null; // a vista começa com a 1ª linha como atual; no WPF nada vinha selecionado

        AddChip(L.T("Todos"), null, isChecked: true);
        // Category é o nome do tipo em português (SensorRow.CategoryName): usado no filtro, traduzido só no rótulo.
        foreach (var c in Hub.Monitor.Rows.Select(r => r.Category).Distinct().OrderBy(x => L.T(x)))
            AddChip(L.T(c), c);
        OnTick();
    }

    private void OnTick()
    {
        if (Hub.Monitor.IsOpen) StatusText.Text = L.F("{0} sensores · atualizado {1:HH:mm:ss}", Hub.Monitor.Rows.Count, DateTime.Now);
    }

    private void AddChip(string label, string? category, bool isChecked = false)
    {
        var chip = new RadioButton { Content = label, GroupName = "Category", IsChecked = isChecked };
        chip.Classes.Add("chip");
        chip.IsCheckedChanged += (_, _) =>
        {
            if (chip.IsChecked != true) return;
            _category = category;
            ApplySensorFilter();
        };
        CategoryChips.Children.Add(chip);
    }

    private void SensorSearch_Changed(object? sender, TextChangedEventArgs e)
    {
        _search = SensorSearch.Text?.Trim() ?? "";
        ApplySensorFilter();
    }

    private void ApplySensorFilter()
    {
        if (_view == null) return;
        if (_category == null && _search.Length == 0) { _view.Filter = null; return; }
        string? category = _category;
        string search = _search;
        _view.Filter = o =>
        {
            var r = (SensorRow)o;
            return (category == null || r.Category == category)
                && (search.Length == 0
                    || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || r.Hardware.Contains(search, StringComparison.OrdinalIgnoreCase));
        };
    }
}
