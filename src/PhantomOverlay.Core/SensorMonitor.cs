using System.Collections.ObjectModel;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay;

/// <summary>
/// Mantém a lista de sensores atualizada: LibreHardwareMonitorLib no Windows, LinuxSensors (/proc, /sys, NVML) no Linux.
/// As linhas usam os mesmos nomes nos dois sistemas.
/// </summary>
public sealed class SensorMonitor : IDisposable
{
    private readonly Computer? _computer;
    private readonly LinuxSensors? _linux;
    private readonly Dictionary<string, SensorRow> _index = new();
    private readonly Dictionary<string, (float Min, float Max)> _linuxRange = new();
    private volatile bool _open;

    public ObservableCollection<SensorRow> Rows { get; } = new();
    public bool IsOpen => _open;

    public SensorMonitor()
    {
        if (OperatingSystem.IsLinux()) { _linux = new LinuxSensors(); return; }
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsNetworkEnabled = true,
            IsControllerEnabled = true
        };
    }

    /// <summary>Detecta o hardware (leva de 0,5 a alguns segundos) fora da thread da janela. Até terminar, Refresh não faz nada.</summary>
    public Task OpenAsync() => Task.Run(() =>
    {
        if (_linux != null) _linux.Open();
        else _computer?.Open();
        _open = true;
    });

    public void Refresh()
    {
        if (!_open) return;
        if (_linux != null) { RefreshLinux(); return; }
        if (_computer == null) return;
        foreach (var hw in _computer.Hardware)
            Walk(hw);
    }

    private void RefreshLinux()
    {
        foreach (var r in _linux!.Read())
        {
            if (!_index.TryGetValue(r.Id, out var row))
            {
                row = new SensorRow
                {
                    Id = r.Id,
                    Hardware = r.Hardware,
                    Category = SensorRow.CategoryName(r.Type),
                    Name = r.Name,
                    Type = r.Type,
                    HardwareType = r.HardwareType
                };
                _index[r.Id] = row;
                Rows.Add(row);
            }
            float? min = null, max = null;
            if (r.Value is float v)
            {
                var range = _linuxRange.TryGetValue(r.Id, out var old) ? (Math.Min(old.Min, v), Math.Max(old.Max, v)) : (v, v);
                _linuxRange[r.Id] = range;
                (min, max) = (range.Item1, range.Item2);
            }
            else if (_linuxRange.TryGetValue(r.Id, out var old)) (min, max) = (old.Min, old.Max);
            row.Update(r.Value, min, max);
        }
    }

    private void Walk(IHardware hw)
    {
        hw.Update();
        foreach (var s in hw.Sensors)
        {
            string id = s.Identifier.ToString();
            if (!_index.TryGetValue(id, out var row))
            {
                row = new SensorRow
                {
                    Id = id,
                    Hardware = hw.Name,
                    Category = SensorRow.CategoryName(s.SensorType),
                    Name = s.Name,
                    Type = s.SensorType,
                    HardwareType = hw.HardwareType
                };
                _index[id] = row;
                Rows.Add(row);
            }
            row.Update(s.Value, s.Min, s.Max);
        }
        foreach (var sub in hw.SubHardware)
            Walk(sub);
    }

    /// <summary>Temperatura principal da CPU: Package (Intel) / Tctl-Tdie (AMD), senão a maior entre os núcleos.</summary>
    public float? CpuTemperature
    {
        get
        {
            var temps = Rows.Where(r => r.HardwareType == HardwareType.Cpu
                                     && r.Type == SensorType.Temperature
                                     && r.RawValue is > 0).ToList();
            var main = temps.FirstOrDefault(r => r.Name.Contains("Package") || r.Name.Contains("Tctl") || r.Name.Contains("Tdie"));
            return main?.RawValue ?? temps.Max(r => r.RawValue);
        }
    }

    /// <summary>Carga total da CPU em %.</summary>
    public float? CpuLoad => Rows.FirstOrDefault(r => r.HardwareType == HardwareType.Cpu
                                                   && r.Type == SensorType.Load
                                                   && r.Name == "CPU Total")?.RawValue;

    /// <summary>Consumo do pacote da CPU em W.</summary>
    public float? CpuPower => Rows.FirstOrDefault(r => r.HardwareType == HardwareType.Cpu
                                                    && r.Type == SensorType.Power
                                                    && r.Name.Contains("Package"))?.RawValue;

    /// <summary>
    /// Driver PawnIO (necessário para temperatura/consumo da CPU via MSR/SMN).
    /// A biblioteca procura exatamente esta chave de desinstalação.
    /// </summary>
    public static bool IsPawnIOInstalled
    {
        get
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
                                                                     Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            return key != null;
        }
    }

    public static bool IsElevated =>
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    public enum CpuSensorProblem { None, NotElevated, PawnIOMissing, ReadFailed, LinuxNoTempSensor }

    /// <summary>Por que a temperatura/consumo da CPU não aparecem (o motivo mais provável primeiro).</summary>
    public CpuSensorProblem DiagnoseCpuSensors()
    {
        if (CpuTemperature != null) return CpuSensorProblem.None;
        if (OperatingSystem.IsLinux()) return CpuSensorProblem.LinuxNoTempSensor;
        if (!IsElevated) return CpuSensorProblem.NotElevated;
        if (!IsPawnIOInstalled) return CpuSensorProblem.PawnIOMissing;
        return CpuSensorProblem.ReadFailed;
    }

    public static string Explain(CpuSensorProblem p) => p switch
    {
        CpuSensorProblem.NotElevated => L.T(
            "O PhantomOverlay não está rodando como administrador, e o Windows só libera os sensores internos da CPU nesse modo. Feche e abra de novo aceitando o pedido de administrador."),
        CpuSensorProblem.PawnIOMissing => L.T(
            "Falta o driver PawnIO, que lê a temperatura e o consumo da CPU. Ele é gratuito, assinado e usado também pelo LibreHardwareMonitor e pelo FanControl. Depois de instalar, feche e abra o PhantomOverlay."),
        CpuSensorProblem.ReadFailed => L.T(
            "O PawnIO está instalado, mas a leitura falhou. Se acabou de instalar, reinicie o PC. Se continuar, confira se o antivírus não bloqueou o driver ou se a CPU é muito antiga/recente para a biblioteca de sensores."),
        CpuSensorProblem.LinuxNoTempSensor => L.F(
            "O Linux não mostra nenhum sensor de temperatura da CPU. Falta carregar o módulo do kernel que lê o processador ({0}). Depois de carregado, a temperatura aparece em poucos segundos.",
            LinuxCpuTempModule),
        _ => ""
    };

    /// <summary>Módulo do kernel com a temperatura da CPU: coretemp (Intel) ou k10temp (AMD).</summary>
    public static string LinuxCpuTempModule
    {
        get
        {
            try
            {
                var vendor = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("vendor_id"));
                if (vendor != null && vendor.Contains("AuthenticAMD")) return "k10temp";
            }
            catch { }
            return "coretemp";
        }
    }

    public void Dispose()
    {
        if (_open) _computer?.Close();
    }
}
