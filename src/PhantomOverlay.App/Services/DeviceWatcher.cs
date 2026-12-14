using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace PhantomOverlay.Services;

/// <summary>
/// Avisos de dispositivo (Windows): pendrive/HD externo e qualquer USB conectado ou removido, via WM_DEVICECHANGE
/// (sem ficar consultando). Mostra o aviso no canto da tela e avisa as telas interessadas.
/// </summary>
public static class DeviceWatcher
{
    /// <summary>Unidades (letras) mudaram: a lista nova já está em Drives.</summary>
    public static event Action? DrivesChanged;
    /// <summary>Lista de USB presentes mudou (Portas COM, Drivers seriais).</summary>
    public static event Action? UsbChanged;

    public static List<DriveCard> Drives { get; private set; } = new();

    private static Dictionary<string, UsbDevice> _usbPresent = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _lastVolumeEvent = DateTime.MinValue;
    private static DispatcherTimer? _usbDebounce;

    public static void Start()
    {
        if (!OperatingSystem.IsWindows()) { _ = RefreshDrivesAsync(); return; }
        SnapshotUsb();
        _ = RefreshDrivesAsync();
        Hub.WndProc += OnWndProc;
    }

    public static async Task RefreshDrivesAsync()
    {
        try { Drives = await Task.Run(DriveMap.Read); } catch { }
        DrivesChanged?.Invoke();
    }

    private static async void SnapshotUsb()
    {
        try
        {
            var list = await Task.Run(UsbCleaner.List);
            _usbPresent = list.Where(d => d.Present).GroupBy(d => d.InstanceId)
                              .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch { }
    }

    private static IntPtr OnWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const uint WM_DEVICECHANGE = 0x0219;
        if (msg == WM_DEVICECHANGE) OnDeviceChange((int)wParam, lParam);
        return IntPtr.Zero;
    }

    private static void OnDeviceChange(int ev, IntPtr lParam)
    {
        const int DBT_DEVNODES_CHANGED = 0x0007, DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004, DBT_DEVTYP_VOLUME = 2;
        if ((ev == DBT_DEVICEARRIVAL || ev == DBT_DEVICEREMOVECOMPLETE) && lParam != IntPtr.Zero &&
            Marshal.ReadInt32(lParam, 4) == DBT_DEVTYP_VOLUME)
        {
            int mask = Marshal.ReadInt32(lParam, 12); // DEV_BROADCAST_VOLUME.dbcv_unitmask: bit 0 = A:
            var letters = Enumerable.Range(0, 26).Where(i => (mask & (1 << i)) != 0).Select(i => $"{(char)('A' + i)}:").ToList();
            _lastVolumeEvent = DateTime.Now;
            OnVolumes(letters, ev == DBT_DEVICEARRIVAL);
        }
        else if (ev == DBT_DEVNODES_CHANGED)
        {
            // Chega várias vezes seguidas por dispositivo: espera assentar e compara com a lista anterior.
            if (_usbDebounce == null)
            {
                _usbDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                _usbDebounce.Tick += (_, _) => { _usbDebounce!.Stop(); DiffUsb(); };
            }
            _usbDebounce.Stop();
            _usbDebounce.Start();
        }
    }

    private static async void OnVolumes(List<string> letters, bool arrived)
    {
        if (arrived) await Task.Delay(800); // o sistema de arquivos leva um instante para montar
        var before = Drives;
        List<DriveCard> now;
        try { now = await Task.Run(DriveMap.Read); } catch { return; }
        foreach (var l in letters)
        {
            if (arrived && now.FirstOrDefault(d => d.Letter.Equals(l, StringComparison.OrdinalIgnoreCase)) is { } d)
                Hub.Toast(d.Removable ? L.T("Pendrive conectado") : L.T("Unidade conectada"),
                          L.F("{0} · {1} livres de {2}", d.Title, DriveCard.Fmt(d.Free), DriveCard.Fmt(d.Total)) + (d.Disk.Length > 0 ? $"\n{d.Disk}" : ""),
                          "UsbFlashDrive");
            else if (!arrived)
            {
                var old = before.FirstOrDefault(x => x.Letter.Equals(l, StringComparison.OrdinalIgnoreCase));
                Hub.Toast(L.T("Unidade removida"), old != null ? L.F("{0} pode ser desconectada.", old.Title) : L.F("{0} removida.", l), "Eject");
            }
        }
        Drives = now;

        // Discos físicos (lista da tela Sistema) também mudam com pendrive/HD externo.
        if (Hub.SystemInfo.FirstOrDefault(c => c.Key == SystemInfoCollector.StorageKey) is { } storage)
            try { await Task.Run(() => SystemInfoCollector.RefreshDisks(storage)); } catch { }
        DrivesChanged?.Invoke();
    }

    private static async void DiffUsb()
    {
        List<UsbDevice> list;
        try { list = await Task.Run(UsbCleaner.List); } catch { return; }
        var present = list.Where(d => d.Present).GroupBy(d => d.InstanceId)
                          .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var added = present.Values.Where(d => !_usbPresent.ContainsKey(d.InstanceId)).ToList();
        var removed = _usbPresent.Values.Where(d => !present.ContainsKey(d.InstanceId)).ToList();
        _usbPresent = present;
        UsbChanged?.Invoke();

        // Pendrives já geram aviso de unidade: não repete com o nome genérico "armazenamento em massa".
        bool volumeJustNow = (DateTime.Now - _lastVolumeEvent).TotalSeconds < 4;
        static bool Storage(UsbDevice d) => d.Name.Contains("Mass Storage", StringComparison.OrdinalIgnoreCase) ||
                                            d.Name.Contains("Armazenamento", StringComparison.OrdinalIgnoreCase);
        // Um dispositivo composto (ex.: Arduino Leonardo) gera vários registros: anuncia o mais descritivo.
        static UsbDevice? Best(List<UsbDevice> l) =>
            l.FirstOrDefault(d => d.Port != null) ?? l.FirstOrDefault(d => d.Maker != null) ??
            l.FirstOrDefault(d => !d.Name.Contains("Composite", StringComparison.OrdinalIgnoreCase) &&
                                  !d.Name.Contains("Hub", StringComparison.OrdinalIgnoreCase)) ?? l.FirstOrDefault();

        added = added.Where(d => !Storage(d)).ToList();
        removed = removed.Where(d => !Storage(d)).ToList();
        if (!volumeJustNow && Best(added) is { } a)
            Hub.Toast(L.T("Dispositivo USB conectado"), a.Name + (a.Maker != null && !a.Name.Contains(a.Maker) ? $" · {a.Maker}" : ""), "Usb");
        else if (!volumeJustNow && Best(removed) is { } r)
            Hub.Toast(L.T("Dispositivo USB desconectado"), r.Name, "UsbPort");
    }
}
