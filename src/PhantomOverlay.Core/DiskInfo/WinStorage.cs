using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PhantomOverlay.DiskInfo;

/// <summary>
/// Chamadas diretas ao driver de disco do Windows (DeviceIoControl). Só leitura: nenhum comando aqui grava no disco.
/// Handle com acesso 0 (consulta) funciona sem administrador para descritores de armazenamento; ATA pass-through,
/// SMART_RCV_DRIVE_DATA e SCSI pass-through exigem GENERIC_READ|GENERIC_WRITE, ou seja, administrador.
/// </summary>
internal static class WinStorage
{
    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

    public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    public const uint IOCTL_STORAGE_PREDICT_FAILURE = 0x002D1100;
    public const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
    public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
    public const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;
    public const uint IOCTL_SCSI_PASS_THROUGH = 0x0004D004;
    public const uint SMART_GET_VERSION = 0x00074080;
    public const uint SMART_RCV_DRIVE_DATA = 0x0007C088;

    // STORAGE_PROPERTY_ID
    public const int StorageDeviceProperty = 0, StorageAdapterProperty = 1, StorageDeviceWriteCacheProperty = 4,
                     StorageDeviceSeekPenaltyProperty = 7, StorageDeviceTrimProperty = 8,
                     StorageAdapterProtocolSpecificProperty = 49, StorageDeviceProtocolSpecificProperty = 50,
                     StorageDeviceTemperatureProperty = 52;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inSize, byte[]? outBuf, int outSize,
                                               out int returned, IntPtr overlapped);

    /// <summary>Abre \\.\PhysicalDriveN. access = 0 só consulta; GENERIC_READ|GENERIC_WRITE para comandos (admin).</summary>
    public static SafeFileHandle? Open(string path, uint access, out int error)
    {
        var h = CreateFileW(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }

    public static bool Ioctl(SafeFileHandle h, uint code, byte[]? input, byte[] output, out int returned, out int error)
    {
        bool ok = DeviceIoControl(h, code, input, input?.Length ?? 0, output, output.Length, out returned, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public static string ErrorText(int error) => error switch
    {
        5 => L.T("acesso negado (precisa de administrador)"),
        1 or 50 => L.T("o driver não suporta este comando"),
        87 => L.T("parâmetro recusado pelo driver"),
        1117 => L.T("erro de E/S no dispositivo"),
        2 or 3 => L.T("dispositivo não encontrado"),
        _ => $"{new Win32Exception(error).Message.TrimEnd('.', '\r', '\n')} ({error})",
    };

    // ---------------- IOCTL_STORAGE_QUERY_PROPERTY ----------------

    public static byte[]? QueryProperty(SafeFileHandle h, int propertyId, int outSize = 1024)
    {
        var q = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(q, propertyId); // QueryType = 0 (PropertyStandardQuery)
        var outBuf = new byte[outSize];
        return Ioctl(h, IOCTL_STORAGE_QUERY_PROPERTY, q, outBuf, out int ret, out _) && ret >= 8 ? outBuf : null;
    }

    public sealed record DeviceDescriptor(string Vendor, string Product, string Revision, string Serial, int BusType, bool Removable, bool CommandQueueing);

    public static DeviceDescriptor? GetDevice(SafeFileHandle h)
    {
        var b = QueryProperty(h, StorageDeviceProperty);
        if (b == null) return null;
        string Str(int offsetField)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(offsetField, 4));
            if (off <= 0 || off >= b.Length) return "";
            int end = Array.IndexOf(b, (byte)0, off);
            if (end < 0) end = b.Length;
            return SmartParser.Clean(Encoding.ASCII.GetString(b, off, end - off));
        }
        return new DeviceDescriptor(Str(12), Str(16), Str(20), Str(24), BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(28, 4)),
                                    b[10] != 0, b[11] != 0);
    }

    public static (int BusType, int Major, int Minor)? GetAdapter(SafeFileHandle h)
    {
        var b = QueryProperty(h, StorageAdapterProperty);
        if (b == null) return null;
        return (b[24], BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(26, 2)), BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(28, 2)));
    }

    public static bool? IncursSeekPenalty(SafeFileHandle h)
    {
        var b = QueryProperty(h, StorageDeviceSeekPenaltyProperty, 16);
        return b == null ? null : b[8] != 0;
    }

    public static bool? TrimEnabled(SafeFileHandle h)
    {
        var b = QueryProperty(h, StorageDeviceTrimProperty, 16);
        return b == null ? null : b[8] != 0;
    }

    /// <summary>Cache de gravação: (presente, ativado). WriteCacheType 2/3 = existe; WriteCacheEnabled 2 = ligado.</summary>
    public static (bool? Present, bool? Enabled)? WriteCache(SafeFileHandle h)
    {
        var b = QueryProperty(h, StorageDeviceWriteCacheProperty, 32);
        if (b == null) return null;
        int type = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(8, 4));
        int enabled = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(12, 4));
        bool? present = type switch { 1 => false, 2 or 3 => true, _ => null };
        bool? on = enabled switch { 1 => false, 2 => true, _ => null };
        return (present, on);
    }

    /// <summary>STORAGE_TEMPERATURE_DATA_DESCRIPTOR: temperatura atual e limites de aviso/crítico (°C).</summary>
    public static (double? Current, double? Warning, double? Critical)? Temperature(SafeFileHandle h)
    {
        var b = QueryProperty(h, StorageDeviceTemperatureProperty, 512);
        if (b == null) return null;
        short crit = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(8, 2));
        short warn = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(10, 2));
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(12, 2));
        double? cur = null;
        if (count > 0 && b.Length >= 24 + 16)
        {
            short t = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(24 + 2, 2));
            if (t is > -40 and < 150) cur = t;
        }
        return (cur, warn is > 0 and < 150 ? warn : null, crit is > 0 and < 150 ? crit : null);
    }

    public static long? DiskSize(SafeFileHandle h)
    {
        var b = new byte[256];
        if (!Ioctl(h, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, b, out int ret, out _) || ret < 32) return null;
        long size = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(24, 8));
        return size > 0 ? size : null;
    }

    /// <summary>IOCTL_STORAGE_PREDICT_FAILURE: falha prevista + 512 bytes "vendor specific" (= tabela SMART em discos ATA).</summary>
    public static (bool Predict, byte[] Data)? PredictFailure(SafeFileHandle h, out int error)
    {
        var b = new byte[4 + 512];
        if (!Ioctl(h, IOCTL_STORAGE_PREDICT_FAILURE, null, b, out int ret, out error) || ret < 4) return null;
        return (BinaryPrimitives.ReadUInt32LittleEndian(b) != 0, b[4..]);
    }

    /// <summary>Número do disco físico de uma letra (\\.\C:), ou null se a unidade ocupa vários discos.</summary>
    public static int? DiskNumberOfVolume(string letter)
    {
        using var h = Open($@"\\.\{letter.TrimEnd('\\')}", 0, out _);
        if (h == null) return null;
        var b = new byte[12];
        if (!Ioctl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, null, b, out int ret, out _) || ret < 8) return null;
        return BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4, 4));
    }

    // ---------------- NVMe (protocol specific) ----------------

    private const int ProtocolTypeNvme = 3, NVMeDataTypeIdentify = 1, NVMeDataTypeLogPage = 2;

    /// <summary>
    /// Comando NVMe via IOCTL_STORAGE_QUERY_PROPERTY (driver stornvme da Microsoft e a maioria dos drivers de fabricante).
    /// dataType 1 = Identify (value = CNS), 2 = Log page (value = ID da página).
    /// </summary>
    public static byte[]? NvmeQuery(SafeFileHandle h, int propertyId, int dataType, int value, int subValue, int length, out int error)
    {
        const int header = 8, specific = 40;
        var b = new byte[header + specific + length];
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0), propertyId);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 0);                 // PropertyStandardQuery
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), ProtocolTypeNvme);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), dataType);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), value);            // ProtocolDataRequestValue
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20), subValue);         // ProtocolDataRequestSubValue
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), specific);         // ProtocolDataOffset
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), length);           // ProtocolDataLength
        if (!Ioctl(h, IOCTL_STORAGE_QUERY_PROPERTY, b, b, out int ret, out error)) return null;
        // Saída: STORAGE_PROTOCOL_DATA_DESCRIPTOR { Version, Size, STORAGE_PROTOCOL_SPECIFIC_DATA }
        int off = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(header + 16, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(header + 20, 4));
        if (off <= 0 || len <= 0 || header + off + Math.Min(len, length) > b.Length) { error = 87; return null; }
        return b.AsSpan(header + off, Math.Min(len, length)).ToArray();
    }

    // ---------------- ATA pass-through ----------------

    /// <summary>ATA_PASS_THROUGH_EX com 512 bytes de dados de entrada (IDENTIFY / SMART READ DATA / THRESHOLDS).</summary>
    public static byte[]? AtaCommand(SafeFileHandle h, byte command, byte features, byte sectorCount, byte lbaLow, byte lbaMid, byte lbaHigh,
                                     out int error)
    {
        bool x64 = IntPtr.Size == 8;
        int structSize = x64 ? 48 : 40;
        int dataOffsetField = x64 ? 24 : 20;
        int taskFile = x64 ? 40 : 32; // CurrentTaskFile
        var b = new byte[structSize + 512];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0), (ushort)structSize);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), 0x0001 | 0x0002); // ATA_FLAGS_DRDY_REQUIRED | ATA_FLAGS_DATA_IN
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 512);             // DataTransferLength
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), 5);              // TimeOutValue (s)
        if (x64) BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(dataOffsetField), (ulong)structSize);
        else BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(dataOffsetField), (uint)structSize);
        b[taskFile + 0] = features;
        b[taskFile + 1] = sectorCount;
        b[taskFile + 2] = lbaLow;
        b[taskFile + 3] = lbaMid;
        b[taskFile + 4] = lbaHigh;
        b[taskFile + 5] = 0xA0;
        b[taskFile + 6] = command;
        if (!Ioctl(h, IOCTL_ATA_PASS_THROUGH, b, b, out int ret, out error)) return null;
        byte status = b[taskFile + 6];
        if ((status & 0x01) != 0) { error = 1117; return null; } // bit ERR no registrador de status
        return b.AsSpan(structSize, 512).ToArray();
    }

    // ---------------- SMART_RCV_DRIVE_DATA (interface antiga, ainda aceita por muitos drivers) ----------------

    public static byte[]? SmartRcv(SafeFileHandle h, byte command, byte features, byte cylLow, byte cylHigh, int driveNumber, out int error)
    {
        var input = new byte[32 + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0), 512); // cBufferSize
        input[4] = features;
        input[5] = 1;                        // sector count
        input[6] = 1;                        // sector number
        input[7] = cylLow;
        input[8] = cylHigh;
        input[9] = (byte)(0xA0 | ((driveNumber & 1) << 4));
        input[10] = command;
        input[12] = (byte)driveNumber;
        var output = new byte[16 + 512];
        if (!Ioctl(h, SMART_RCV_DRIVE_DATA, input, output, out int ret, out error) || ret < 16 + 362) return null;
        if (output[4] != 0) { error = 1117; return null; } // bDriverError
        return output.AsSpan(16, 512).ToArray();
    }

    // ---------------- SAT: ATA PASS-THROUGH(12) dentro de um comando SCSI (pontes USB) ----------------

    public static byte[]? SatCommand(SafeFileHandle h, byte command, byte features, byte sectorCount, byte lbaLow, byte lbaMid, byte lbaHigh,
                                     out int error)
    {
        bool x64 = IntPtr.Size == 8;
        int sptSize = x64 ? 56 : 44;
        int dataOffsetField = x64 ? 24 : 20, senseOffsetField = x64 ? 32 : 24, cdbField = x64 ? 36 : 28;
        const int senseLen = 32;
        int senseAt = sptSize, dataAt = sptSize + senseLen;
        var b = new byte[dataAt + 512];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0), (ushort)sptSize);
        b[6] = 12;                                                       // CdbLength
        b[7] = senseLen;                                                 // SenseInfoLength
        b[8] = 1;                                                        // SCSI_IOCTL_DATA_IN
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), 512);     // DataTransferLength
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), 5);       // TimeOutValue
        if (x64) BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(dataOffsetField), (ulong)dataAt);
        else BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(dataOffsetField), (uint)dataAt);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(senseOffsetField), (uint)senseAt);
        var cdb = b.AsSpan(cdbField, 12);
        cdb[0] = 0xA1;          // ATA PASS-THROUGH(12)
        cdb[1] = 4 << 1;        // protocolo PIO Data-In
        cdb[2] = 0x0E;          // T_DIR=1 (entrada), BYT_BLOK=1, T_LENGTH=2 (no campo sector count)
        cdb[3] = features;
        cdb[4] = sectorCount;
        cdb[5] = lbaLow;
        cdb[6] = lbaMid;
        cdb[7] = lbaHigh;
        cdb[8] = 0xA0;
        cdb[9] = command;
        if (!Ioctl(h, IOCTL_SCSI_PASS_THROUGH, b, b, out int ret, out error)) return null;
        if (b[2] != 0) { error = 1117; return null; } // ScsiStatus != GOOD
        var data = b.AsSpan(dataAt, 512).ToArray();
        return data.Any(x => x != 0) ? data : null;
    }

    // ---------------- Árvore de dispositivos: velocidade do link PCIe do controlador NVMe ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, byte[]? buffer, ref uint size, uint flags);

    private static readonly Guid PciDeviceProps = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");

    private static uint? DevPropUInt(uint devInst, uint pid)
    {
        var key = new DEVPROPKEY { fmtid = PciDeviceProps, pid = pid };
        var buf = new byte[4];
        uint size = 4;
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0) != 0 || size != 4) return null;
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    /// <summary>(geração atual, largura atual, geração máxima, largura máxima) do primeiro ancestral PCIe do disco.</summary>
    public static (int CurGen, int CurWidth, int MaxGen, int MaxWidth)? PcieLink(string pnpDeviceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out uint node, pnpDeviceId, 0) != 0) return null;
            for (int depth = 0; depth < 5; depth++)
            {
                // DEVPKEY_PciDevice_CurrentLinkSpeed (9), CurrentLinkWidth (10), MaxLinkSpeed (11), MaxLinkWidth (12)
                uint? cs = DevPropUInt(node, 9), cw = DevPropUInt(node, 10), ms = DevPropUInt(node, 11), mw = DevPropUInt(node, 12);
                if (cs != null || cw != null)
                    return ((int)(cs ?? 0), (int)(cw ?? 0), (int)(ms ?? 0), (int)(mw ?? 0));
                if (CM_Get_Parent(out uint parent, node, 0) != 0) return null;
                node = parent;
            }
        }
        catch { }
        return null;
    }

    public static string PcieText(int gen, int width)
    {
        string g = gen switch { 1 => L.T("2,5 GT/s"), 2 => "5 GT/s", 3 => "8 GT/s", 4 => "16 GT/s", 5 => "32 GT/s", 6 => "64 GT/s", _ => "" };
        return (gen > 0 ? $"PCIe {gen}.0" : "PCIe") + (width > 0 ? $" ×{width}" : "") + (g.Length > 0 ? $" · {g}" : "");
    }

    /// <summary>Nome do barramento (fica em português; traduza ao mostrar com L.T, como DiskInfoReader.InterfaceText).</summary>
    public static string BusName(int bus) => bus switch
    {
        1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "IEEE 1394", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 9 => "iSCSI",
        10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "Virtual (arquivo)", 16 => "Espaços de armazenamento",
        17 => "NVMe", 18 => "SCM", 19 => "UFS", _ => "",
    };
}
