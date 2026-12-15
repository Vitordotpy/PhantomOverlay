using System.Diagnostics.Eventing.Reader;
using System.Management;

namespace PhantomOverlay;

/// <summary>Apoio da aba OVERCLOCK: procura erros de hardware no registro do Windows e identifica a placa-mãe.</summary>
public static class OcCheck
{
    /// <summary>Conta erros WHEA (CPU/RAM/PCIe) e reinícios do driver de vídeo desde o instante informado.</summary>
    public static HardwareErrors ErrorsSince(DateTime since)
    {
        string t = since.ToUniversalTime().ToString("o");
        try
        {
            int whea = Count($"*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[@SystemTime>='{t}']]]", out string? lastWhea);
            int gpu = Count($"*[System[((Provider[@Name='nvlddmkm'] and (EventID=13 or EventID=153)) or (Provider[@Name='Display'] and EventID=4101) or Provider[@Name='amdkmdag']) and TimeCreated[@SystemTime>='{t}']]]", out string? lastGpu);
            return new HardwareErrors(whea, gpu, lastWhea ?? lastGpu, null);
        }
        catch (Exception ex)
        {
            return new HardwareErrors(0, 0, null, ex.Message);
        }
    }

    private static int Count(string xpath, out string? last)
    {
        last = null;
        int n = 0;
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true });
        for (EventRecord? rec = reader.ReadEvent(); rec != null; rec = reader.ReadEvent())
        {
            using (rec)
            {
                if (n == 0)
                {
                    string text;
                    try { text = rec.FormatDescription() ?? ""; } catch { text = ""; }
                    last = $"{rec.TimeCreated:dd/MM HH:mm} · {rec.ProviderName} {rec.Id}"
                         + (text.Length > 0 ? " · " + text.Split('\n')[0].Trim() : "");
                }
                n++;
            }
        }
        return n;
    }

    public static (string Maker, string Model) Motherboard()
    {
        if (OperatingSystem.IsLinux())
        {
            // DMI pelo sysfs (board_vendor/board_name são legíveis sem root). Placas genéricas trazem textos de preenchimento.
            static string Dmi(string f)
            {
                string v = LinuxHardware.ReadText("/sys/class/dmi/id/" + f) ?? "";
                return v is "To be filled by O.E.M." or "Default string" or "System manufacturer" or "System Product Name" or "Not Applicable" ? "" : v;
            }
            string maker = Dmi("board_vendor"), model = Dmi("board_name");
            if (maker.Length == 0) maker = Dmi("sys_vendor");
            if (model.Length == 0) model = Dmi("product_name");
            return (maker, model);
        }
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (ManagementObject mo in s.Get())
                return (mo["Manufacturer"]?.ToString()?.Trim() ?? "", mo["Product"]?.ToString()?.Trim() ?? "");
        }
        catch { }
        return ("", "");
    }
}
