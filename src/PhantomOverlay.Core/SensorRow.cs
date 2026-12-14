using System.ComponentModel;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay;

/// <summary>Linha do painel de sensores, com notificação de mudança para a UI.</summary>
public class SensorRow : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Hardware { get; init; } = "";
    public string Category { get; init; } = "";
    public string Name { get; init; } = "";
    public SensorType Type { get; init; }
    public HardwareType HardwareType { get; init; }

    private float? _value, _min, _max;
    public float? RawValue => _value;

    /// <summary>Ordem de exibição por tipo (clocks e temperaturas primeiro, como no GPU-Z).</summary>
    public int Order => Type switch
    {
        SensorType.Clock => 0, SensorType.Temperature => 1, SensorType.Load => 2, SensorType.Fan => 3,
        SensorType.Control => 4, SensorType.Power => 5, SensorType.Voltage => 6, SensorType.Current => 7,
        SensorType.SmallData => 8, SensorType.Data => 9, SensorType.Throughput => 10, _ => 11
    };
    public string Value => Format(_value);
    public string Min => Format(_min);
    public string Max => Format(_max);

    public void Update(float? value, float? min, float? max)
    {
        _value = value; _min = min; _max = max;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Min)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Max)));
    }

    private string Format(float? v)
    {
        if (v == null) return "—";
        return Type switch
        {
            SensorType.Temperature => Units.FormatTemp(v, "0.#"),
            SensorType.Load or SensorType.Control or SensorType.Level or SensorType.Humidity => $"{v:0.#} %",
            SensorType.Clock => $"{v:0} MHz",
            SensorType.Power => $"{v:0.#} W",
            SensorType.Voltage => $"{v:0.###} V",
            SensorType.Current => $"{v:0.###} A",
            SensorType.Fan => $"{v:0} RPM",
            SensorType.Flow => $"{v:0.#} L/h",
            SensorType.Frequency => $"{v:0.#} Hz",
            SensorType.Data => $"{v:0.##} GB",
            SensorType.SmallData => $"{v:0.#} MB",
            SensorType.Throughput => $"{v / 1048576f:0.##} MB/s",
            SensorType.Energy => $"{v:0.#} mWh",
            _ => $"{v:0.##}"
        };
    }

    /// <summary>Nome da categoria já traduzido (as linhas são criadas depois de L.Init).</summary>
    public static string CategoryName(SensorType t) => t switch
    {
        SensorType.Temperature => L.T("Temperatura"),
        SensorType.Load => L.T("Carga"),
        SensorType.Clock => L.T("Clock"),
        SensorType.Power => L.T("Consumo"),
        SensorType.Voltage => L.T("Tensão"),
        SensorType.Current => L.T("Corrente"),
        SensorType.Fan => L.T("Ventoinhas"),
        SensorType.Control => L.T("Controle"),
        SensorType.Level => L.T("Nível"),
        SensorType.Data or SensorType.SmallData => L.T("Dados"),
        SensorType.Throughput => L.T("Taxa"),
        SensorType.Frequency => L.T("Frequência"),
        SensorType.Energy => L.T("Energia"),
        SensorType.Flow => L.T("Fluxo"),
        SensorType.Humidity => L.T("Umidade"),
        SensorType.Factor => L.T("Fator"),
        _ => t.ToString()
    };

    public event PropertyChangedEventHandler? PropertyChanged;
}
