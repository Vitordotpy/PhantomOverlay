using System.Management;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay.DiskInfo;

/// <summary>
/// Leitura completa no Windows. Ordem: identificação básica (WMI + descritores de armazenamento, sem admin) →
/// comandos diretos ao disco (NVMe Identify/log de saúde, ATA IDENTIFY + SMART READ DATA/THRESHOLDS, SMART_RCV_DRIVE_DATA,
/// SAT para pontes USB; exigem admin) → complementos (contadores de confiabilidade do Windows, sensores do LibreHardwareMonitor).
/// </summary>
internal static class WinDiskReader
{
    private sealed class WmiDisk
    {
        public int Index;
        public string Model = "", Serial = "", Firmware = "", Interface = "", Pnp = "";
        public long Size;
        public int? Health, MediaType, BusType;
        public long? Spindle;
        public double? RcTemp, RcWear;
        public long? RcPoh, RcStartStop;
        public bool? PredictFail;
    }

    public static DiskInfoSnapshot Read(IEnumerable<SensorRow>? sensors)
    {
        var snap = new DiskInfoSnapshot { Elevated = Environment.IsPrivilegedProcess };
        var wmi = ReadWmi();

        // Discos que o WMI não listou (raro): sonda \\.\PhysicalDrive0..31
        if (wmi.Count == 0)
            for (int i = 0; i < 32; i++)
            {
                using var h = WinStorage.Open($@"\\.\PhysicalDrive{i}", 0, out _);
                if (h != null) wmi[i] = new WmiDisk { Index = i, Model = L.F("Disco {0}", i) };
            }

        var mounts = VolumeMap();
        var storageSensors = sensors?.Where(s => s.HardwareType == HardwareType.Storage).ToList() ?? new();

        foreach (var w in wmi.Values.OrderBy(x => x.Index))
        {
            var r = new DriveReport
            {
                Index = w.Index,
                Device = $@"\\.\PhysicalDrive{w.Index}",
                Model = w.Model,
                Serial = w.Serial,
                Firmware = w.Firmware,
                CapacityBytes = w.Size,
            };
            try { ReadDrive(r, w, snap.Elevated); }
            catch (Exception ex) { r.Notes.Add(L.F("Falha na leitura: {0}", ex.Message)); }

            if (mounts.TryGetValue(w.Index, out var letters)) r.Mounts.AddRange(letters);
            FillFromWindows(r, w);
            FillFromSensors(r, storageSensors);
            SmartParser.Evaluate(r, w.Health, w.PredictFail);
            snap.Drives.Add(r);
        }

        if (!snap.Elevated)
            snap.Note = L.T("Sem administrador: os atributos vêm pelo Windows, sem os limites (thresholds), o modo SATA e os recursos ATA. Abra o PhantomOverlay como administrador para a leitura completa direto do disco.");
        return snap;
    }

    private static void ReadDrive(DriveReport r, WmiDisk w, bool elevated)
    {
        using var q = WinStorage.Open(r.Device, 0, out int openErr);
        if (q == null) { r.Notes.Add(L.F("Não foi possível abrir o disco: {0}", WinStorage.ErrorText(openErr))); return; }

        var dev = WinStorage.GetDevice(q);
        int bus = dev?.BusType ?? 0;
        if (dev != null)
        {
            string prod = string.Join(" ", new[] { dev.Vendor, dev.Product }.Where(s => s.Length > 0 && !s.Equals("ATA", StringComparison.OrdinalIgnoreCase)));
            if (string.IsNullOrWhiteSpace(r.Model) && prod.Length > 0) r.Model = prod;
            if (r.Firmware.Length == 0) r.Firmware = dev.Revision;
            if (r.Serial.Length == 0) r.Serial = dev.Serial;
            r.Sources.Add("descritor de armazenamento");
        }
        if (bus == 0 && w.BusType is int wb) bus = wb;
        r.Interface = WinStorage.BusName(bus);
        if (r.Interface.Length == 0) r.Interface = w.Interface;
        if (WinStorage.DiskSize(q) is long size) r.CapacityBytes = size;

        bool? seek = WinStorage.IncursSeekPenalty(q);
        if (seek == false) r.IsSsd = true; else if (seek == true) r.IsSsd = false;
        bool? trim = WinStorage.TrimEnabled(q);
        var cache = WinStorage.WriteCache(q);
        if (WinStorage.Temperature(q) is { } temp)
        {
            r.Temperature = temp.Current;
            r.TempWarning = temp.Warning;
            r.TempCritical = temp.Critical;
        }

        // Comandos com handle de leitura/gravação (exigem administrador)
        using var rw = WinStorage.Open(r.Device, WinStorage.GENERIC_READ | WinStorage.GENERIC_WRITE, out int rwErr);
        if (rw == null && rwErr != 5) r.Notes.Add(L.F("Acesso direto: {0}", WinStorage.ErrorText(rwErr)));

        if (bus == 17) ReadNvme(r, q, rw, w);
        else ReadAta(r, q, rw, bus, elevated);

        // Recursos informados pelo Windows quando o IDENTIFY não veio
        if (r.Features.Count == 0)
        {
            r.Features.Add(new("S.M.A.R.T.", r.SmartRead ? true : null, null, L.T("Autodiagnóstico do disco")));
            if (dev != null) r.Features.Add(new("NCQ", dev.CommandQueueing, null, L.T("Fila de comandos")));
            r.Features.Add(new("TRIM", trim, trim, L.T("Avisa o SSD sobre blocos apagados")));
            if (cache is { } c) r.Features.Add(new("Cache de gravação", c.Present, c.Enabled, L.T("Cache volátil de gravação")));
        }
        else
        {
            // O Windows sabe se o TRIM e o cache estão realmente ligados
            for (int i = 0; i < r.Features.Count; i++)
            {
                var f = r.Features[i];
                if (f.Name == "TRIM" && trim != null) r.Features[i] = f with { Enabled = trim, Supported = f.Supported == true || trim == true };
                if (f.Name == "Cache de gravação" && cache?.Enabled != null) r.Features[i] = f with { Enabled = cache.Value.Enabled };
            }
        }
    }

    private static void ReadNvme(DriveReport r, Microsoft.Win32.SafeHandles.SafeFileHandle q,
                                 Microsoft.Win32.SafeHandles.SafeFileHandle? rw, WmiDisk w)
    {
        r.Protocol = "NVMe";
        r.Interface = "NVMe";
        r.IsSsd = true;

        byte[]? Try(int dataType, int value, int sub, int len, out int err)
        {
            err = 0;
            foreach (var h in new[] { q, rw })
            {
                if (h == null) continue;
                foreach (int prop in dataType == 1
                             ? new[] { WinStorage.StorageAdapterProtocolSpecificProperty, WinStorage.StorageDeviceProtocolSpecificProperty }
                             : new[] { WinStorage.StorageDeviceProtocolSpecificProperty, WinStorage.StorageAdapterProtocolSpecificProperty })
                {
                    var b = WinStorage.NvmeQuery(h, prop, dataType, value, sub, len, out err);
                    if (b != null) return b;
                }
            }
            return null;
        }

        var id = Try(1, 1, 0, 4096, out int idErr);
        if (id != null) { SmartParser.ParseNvmeIdentify(id, r); r.Sources.Add("NVMe Identify"); }
        else r.Notes.Add(L.F("NVMe Identify: {0}", WinStorage.ErrorText(idErr)));

        var log = Try(2, 2, 0, 512, out int logErr);
        if (log == null) log = Try(2, 2, unchecked((int)0xFFFFFFFF), 512, out logErr);
        if (log != null && log.Length >= 512)
        {
            SmartParser.ApplyNvmeHealth(NvmeHealth.FromLog(log), r);
            r.Sources.Add("log de saúde NVMe");
        }
        else r.Notes.Add(L.F("Log de saúde NVMe: {0}", WinStorage.ErrorText(logErr)));

        if (w.Pnp.Length > 0 && WinStorage.PcieLink(w.Pnp) is { } link)
        {
            if (link.CurGen > 0 || link.CurWidth > 0) r.TransferCurrent = WinStorage.PcieText(link.CurGen, link.CurWidth);
            if (link.MaxGen > 0 || link.MaxWidth > 0) r.TransferSupported = WinStorage.PcieText(link.MaxGen, link.MaxWidth);
        }
    }

    private static void ReadAta(DriveReport r, Microsoft.Win32.SafeHandles.SafeFileHandle q,
                                Microsoft.Win32.SafeHandles.SafeFileHandle? rw, int bus, bool elevated)
    {
        bool usb = bus == 7;
        bool scsiLike = bus is 1 or 10 or 8 or 9;
        r.Protocol = scsiLike ? "SCSI" : "ATA";

        byte[]? identify = null, smart = null, thresholds = null;
        string? path = null;
        int lastErr = 0;

        if (rw != null)
        {
            // 1) IOCTL_ATA_PASS_THROUGH (SATA/AHCI e a maioria dos controladores)
            identify = WinStorage.AtaCommand(rw, 0xEC, 0, 1, 0, 0, 0, out lastErr);
            if (identify != null)
            {
                path = "ATA pass-through";
                smart = WinStorage.AtaCommand(rw, 0xB0, 0xD0, 1, 0, 0x4F, 0xC2, out _);
                thresholds = WinStorage.AtaCommand(rw, 0xB0, 0xD1, 1, 0, 0x4F, 0xC2, out _);
            }
            // 2) SMART_RCV_DRIVE_DATA (drivers antigos/IDE)
            if (identify == null)
            {
                identify = WinStorage.SmartRcv(rw, 0xEC, 0, 0, 0, 0, out lastErr);
                smart = WinStorage.SmartRcv(rw, 0xB0, 0xD0, 0x4F, 0xC2, 0, out int e2);
                if (smart != null || identify != null)
                {
                    path = "SMART_RCV_DRIVE_DATA";
                    thresholds = WinStorage.SmartRcv(rw, 0xB0, 0xD1, 0x4F, 0xC2, 0, out _);
                }
                else lastErr = e2 != 0 ? e2 : lastErr;
            }
            // 3) SAT: comando ATA dentro de SCSI (pontes USB-SATA compatíveis)
            if (identify == null && smart == null && (usb || scsiLike))
            {
                identify = WinStorage.SatCommand(rw, 0xEC, 0, 1, 0, 0, 0, out lastErr);
                if (identify != null)
                {
                    path = "SAT (ponte USB)";
                    smart = WinStorage.SatCommand(rw, 0xB0, 0xD0, 1, 0, 0x4F, 0xC2, out _);
                    thresholds = WinStorage.SatCommand(rw, 0xB0, 0xD1, 1, 0, 0x4F, 0xC2, out _);
                }
            }
        }

        if (identify != null)
        {
            string wmiModel = r.Model;
            SmartParser.ParseAtaIdentify(identify, r);
            if (r.Model.Length == 0) r.Model = wmiModel;
            if (usb) r.Interface = "USB";
        }
        if (smart != null)
        {
            SmartParser.ParseAtaSmart(smart, thresholds, r);
            if (thresholds == null) r.Notes.Add(L.T("Os limites (thresholds) não puderam ser lidos."));
        }
        if (path != null) r.Sources.Add(path);

        // Sem acesso direto: IOCTL_STORAGE_PREDICT_FAILURE devolve a tabela de atributos (sem limites) em muitos discos ATA
        if (!r.SmartRead)
        {
            var pf = WinStorage.PredictFailure(q, out int pfErr) ?? (rw != null ? WinStorage.PredictFailure(rw, out pfErr) : null);
            if (pf is { } p && p.Data.Skip(2).Take(360).Any(b => b != 0) && LooksLikeSmartTable(p.Data))
            {
                SmartParser.ParseAtaSmart(p.Data, null, r);
                if (r.SmartRead)
                {
                    r.Sources.Add("IOCTL_STORAGE_PREDICT_FAILURE");
                    var wmiTh = WmiThresholds(r.Index);
                    if (wmiTh != null) { SmartParser.ParseAtaSmart(p.Data, wmiTh, r); r.Sources.Add("limites via WMI"); }
                    else r.Notes.Add(L.T("Atributos lidos sem os limites (thresholds): o estado \"Ruim\" por limite não pode ser avaliado."));
                }
            }
            if (!r.SmartRead)
            {
                if (rw == null && !elevated) r.Notes.Add(L.T("Tabela S.M.A.R.T.: precisa de administrador."));
                else if (rw != null) r.Notes.Add(L.F("Tabela S.M.A.R.T.: {0}", WinStorage.ErrorText(lastErr != 0 ? lastErr : pfErr)) +
                                                 (usb ? L.T(" (muitas pontes USB não repassam comandos ATA)") : ""));
            }
        }
    }

    /// <summary>Confere se os 512 bytes "vendor specific" têm cara de tabela SMART ATA (IDs plausíveis em blocos de 12 bytes).</summary>
    private static bool LooksLikeSmartTable(byte[] d)
    {
        int valid = 0;
        for (int i = 0; i < 30; i++)
        {
            int o = 2 + i * 12;
            if (d[o] == 0) continue;
            if (d[o + 3] > 0 && d[o + 3] <= 253) valid++;
        }
        return valid >= 3;
    }

    // ======================= WMI =======================

    private static Dictionary<int, WmiDisk> ReadWmi()
    {
        var map = new Dictionary<int, WmiDisk>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Index, Model, SerialNumber, FirmwareRevision, InterfaceType, Size, PNPDeviceID FROM Win32_DiskDrive");
            foreach (ManagementObject d in s.Get())
            {
                int idx = Convert.ToInt32(d["Index"] ?? 0);
                string pnp = d["PNPDeviceID"]?.ToString() ?? "";
                map[idx] = new WmiDisk
                {
                    Index = idx,
                    Model = d["Model"]?.ToString()?.Trim() ?? L.F("Disco {0}", idx),
                    Serial = d["SerialNumber"]?.ToString()?.Trim() ?? "",
                    Firmware = d["FirmwareRevision"]?.ToString()?.Trim() ?? "",
                    Interface = pnp.StartsWith("USBSTOR", StringComparison.OrdinalIgnoreCase) ? "USB" : d["InterfaceType"]?.ToString() ?? "",
                    Size = Convert.ToInt64(d["Size"] ?? 0L),
                    Pnp = pnp,
                };
            }
        }
        catch { }

        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            var byDevId = new Dictionary<string, WmiDisk>();
            using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceId, HealthStatus, MediaType, BusType, SpindleSpeed FROM MSFT_PhysicalDisk")))
                foreach (ManagementObject d in s.Get())
                {
                    string devId = d["DeviceId"]?.ToString() ?? "";
                    if (!int.TryParse(devId, out int idx) || !map.TryGetValue(idx, out var w)) continue;
                    byDevId[devId] = w;
                    w.Health = ToInt(d["HealthStatus"]);
                    w.MediaType = ToInt(d["MediaType"]);
                    w.BusType = ToInt(d["BusType"]);
                    if (d["SpindleSpeed"] != null) w.Spindle = Convert.ToInt64(d["SpindleSpeed"]);
                }
            try
            {
                using var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceId, Temperature, Wear, PowerOnHours, StartStopCycleCount FROM MSFT_StorageReliabilityCounter"));
                foreach (ManagementObject c in s.Get())
                {
                    if (!byDevId.TryGetValue(c["DeviceId"]?.ToString() ?? "", out var w)) continue;
                    w.RcTemp = Num(c["Temperature"]);
                    w.RcWear = Num(c["Wear"]);
                    w.RcPoh = (long?)Num(c["PowerOnHours"]);
                    w.RcStartStop = (long?)Num(c["StartStopCycleCount"]);
                }
            }
            catch { /* contadores de confiabilidade exigem administrador em muitas versões */ }
        }
        catch { }

        try
        {
            using var s = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, PredictFailure FROM MSStorageDriver_FailurePredictStatus");
            foreach (ManagementObject p in s.Get())
            {
                string inst = p["InstanceName"]?.ToString() ?? "";
                bool fail = p["PredictFailure"] is bool b && b;
                foreach (var w in map.Values)
                    if (w.Pnp.Length > 0 && inst.StartsWith(w.Pnp, StringComparison.OrdinalIgnoreCase))
                        w.PredictFail = (w.PredictFail ?? false) || fail;
            }
        }
        catch { }
        return map;
    }

    private static byte[]? WmiThresholds(int index)
    {
        try
        {
            string? pnp = null;
            using (var s = new ManagementObjectSearcher($"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE Index = {index}"))
                foreach (ManagementObject d in s.Get()) pnp = d["PNPDeviceID"]?.ToString();
            if (string.IsNullOrEmpty(pnp)) return null;
            using var t = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_FailurePredictThresholds");
            foreach (ManagementObject o in t.Get())
                if ((o["InstanceName"]?.ToString() ?? "").StartsWith(pnp, StringComparison.OrdinalIgnoreCase) && o["VendorSpecific"] is byte[] b && b.Length >= 362)
                    return b;
        }
        catch { }
        return null;
    }

    private static int? ToInt(object? v) { try { return v == null ? null : Convert.ToInt32(v); } catch { return null; } }

    private static double? Num(object? v)
    {
        if (v == null) return null;
        try { double d = Convert.ToDouble(v); return d < 0 || d > 1e12 ? null : d; } catch { return null; }
    }

    /// <summary>Disco físico → letras ("C:", "D:").</summary>
    private static Dictionary<int, List<string>> VolumeMap()
    {
        var map = new Dictionary<int, List<string>>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                string letter = d.Name.TrimEnd('\\');
                if (WinStorage.DiskNumberOfVolume(letter) is int n)
                {
                    if (!map.TryGetValue(n, out var l)) map[n] = l = new();
                    l.Add(letter);
                }
            }
            catch { }
        }
        return map;
    }

    private static void FillFromWindows(DriveReport r, WmiDisk w)
    {
        if (r.IsSsd == null && w.MediaType is int mt) r.IsSsd = mt switch { 4 => true, 3 => false, _ => null };
        if (r.Rpm == null && r.IsSsd != true && w.Spindle is long sp && sp > 0 && sp < uint.MaxValue) r.Rpm = (int)sp;
        if (r.Temperature == null && w.RcTemp is double t && t > 0) r.Temperature = t;
        if (r.PowerOnHours == null && w.RcPoh is long poh) { r.PowerOnHours = poh; r.Sources.Add("contadores do Windows"); }
        if (r.PowerOnCount == null && w.RcStartStop is long ss) r.PowerOnCount = ss;
        if (r.HealthPercent == null && r.IsSsd == true && w.RcWear is double wear) r.HealthPercent = (int)Math.Max(0, 100 - wear);
        if (string.IsNullOrEmpty(r.Interface)) r.Interface = w.Interface;
        if (r.Sources.Count == 0) r.Sources.Add("WMI");
    }

    private static void FillFromSensors(DriveReport r, List<SensorRow> sensors)
    {
        if (sensors.Count == 0 || r.Model.Length == 0) return;
        var mine = sensors.Where(x => x.Hardware.Contains(r.Model, StringComparison.OrdinalIgnoreCase) ||
                                      r.Model.Contains(x.Hardware, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0) return;
        if (r.Temperature == null)
            r.Temperature = mine.FirstOrDefault(x => x.Type == SensorType.Temperature && x.RawValue is > 0)?.RawValue;
        if (r.HostWritesBytes == null &&
            mine.FirstOrDefault(x => x.Name.Contains("Data Written", StringComparison.OrdinalIgnoreCase))?.RawValue is float gbw && gbw > 0)
            r.HostWritesBytes = gbw * 1e9;
        if (r.HostReadsBytes == null &&
            mine.FirstOrDefault(x => x.Name.Contains("Data Read", StringComparison.OrdinalIgnoreCase))?.RawValue is float gbr && gbr > 0)
            r.HostReadsBytes = gbr * 1e9;
        if (r.HealthPercent == null && mine.FirstOrDefault(x => x.Name.Contains("Remaining Life", StringComparison.OrdinalIgnoreCase))?.RawValue is float life)
            r.HealthPercent = (int)life;
    }
}
