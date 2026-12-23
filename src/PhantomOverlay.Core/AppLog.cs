using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PhantomOverlay;

public enum LogLevel { Info, Warn, Error }

/// <summary>Uma linha do log.</summary>
public readonly record struct LogEntry(long Seq, DateTime Time, LogLevel Level, string Area, string Message)
{
    public string LevelText => Level switch { LogLevel.Warn => "WARN", LogLevel.Error => "ERRO", _ => "INFO" };

    public override string ToString()
    {
        string head = $"{Time:yyyy-MM-dd HH:mm:ss.fff} {LevelText,-4} [{Area}] ";
        // Linhas seguintes (pilha de exceção) recuadas, para cada registro ser fácil de separar.
        return head + Message.Replace("\r", "").Replace("\n", "\n    ");
    }
}

/// <summary>
/// Log do app, leve e seguro entre threads: as últimas 5000 linhas em memória (para a tela Logs e o "Copiar log") e um
/// arquivo com rotação (2 MB, 3 arquivos) em %LOCALAPPDATA%\PhantomOverlay\logs ou, no Linux,
/// $XDG_STATE_HOME/PhantomOverlay/logs (~/.local/state/PhantomOverlay/logs). Cada linha tem hora com milissegundos,
/// nível, área (Share, Overlay, Upscale, Sensores, App...) e a mensagem.
/// Privacidade: o que for registrado como segredo (chave e código da sala) vira *** em qualquer linha; IPs públicos vão
/// mascarados (<see cref="Ip(IPAddress?)"/>). Nada de senhas ou tokens no log.
/// As instâncias de desenvolvimento (capturas e testes, AppSettings.ReadOnly) só gravam arquivo se PHANTOM_LOG_DIR disser
/// onde, para não misturar no log de quem usa o app.
/// </summary>
public static class AppLog
{
    public const int Capacity = 5000;
    private const long MaxFileBytes = 2L << 20;
    private const int MaxFiles = 3;

    private static readonly object Gate = new();
    private static readonly LogEntry[] Ring = new LogEntry[Capacity];
    private static int _start, _count;
    private static long _seq;
    private static readonly List<string> Secrets = new();
    private static StreamWriter? _file;
    private static bool _started, _fileFailed;
    private static string _header = "";

    /// <summary>Linha nova (qualquer thread).</summary>
    public static event Action<LogEntry>? Added;
    /// <summary>O log da memória foi limpo.</summary>
    public static event Action? Cleared;

    /// <summary>Pasta dos arquivos de log (null = só memória, instância de desenvolvimento sem PHANTOM_LOG_DIR).</summary>
    public static string? Folder { get; private set; }
    public static string? FilePath => Folder == null ? null : Path.Combine(Folder, "PhantomOverlay.log");

    public static string DefaultFolder
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhantomOverlay", "logs");
            string? state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            if (string.IsNullOrEmpty(state) || !Path.IsPathRooted(state))
                state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
            return Path.Combine(state, "PhantomOverlay", "logs");
        }
    }

    /// <summary>Cabeçalho com versão, sistema, ambiente gráfico, GPU e .NET (vai no topo de todo "Copiar").</summary>
    public static string Header => _header;

    /// <summary>Liga o arquivo e os registros de exceções não tratadas e escreve o cabeçalho. Uma vez, no início.</summary>
    public static void Start(bool devInstance)
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
            string? dir = Environment.GetEnvironmentVariable("PHANTOM_LOG_DIR");
            Folder = !string.IsNullOrEmpty(dir) ? dir : devInstance ? null : DefaultFolder;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Error("App", "Exceção não tratada" + (e.IsTerminating ? " (o app vai fechar)" : ""), e.ExceptionObject as Exception);
            Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) => Warn("App", "Tarefa com exceção não observada", e.Exception);
        _header = BuildHeader();
        foreach (var line in _header.Split('\n')) Info("App", line);
    }

    public static void Info(string area, string message) => Write(LogLevel.Info, area, message);
    public static void Warn(string area, string message, Exception? ex = null) => Write(LogLevel.Warn, area, With(message, ex));
    public static void Error(string area, string message, Exception? ex = null) => Write(LogLevel.Error, area, With(message, ex));

    private static string With(string message, Exception? ex) => ex == null ? message : message + ": " + ex;

    /// <summary>Texto que nunca pode aparecer no log (chave, código de convite). Some de qualquer linha, mesmo de exceções.</summary>
    public static void Secret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 4) return;
        lock (Gate)
            if (!Secrets.Contains(value))
            {
                Secrets.Add(value);
                Secrets.Sort((a, b) => b.Length.CompareTo(a.Length)); // o código contém a chave: o maior primeiro
            }
    }

    public static void Write(LogLevel level, string area, string message)
    {
        LogEntry e;
        lock (Gate)
        {
            foreach (var s in Secrets)
                if (message.Contains(s, StringComparison.Ordinal)) message = message.Replace(s, "***", StringComparison.Ordinal);
            e = new LogEntry(++_seq, DateTime.Now, level, area, message);
            Ring[(_start + _count) % Capacity] = e;
            if (_count < Capacity) _count++;
            else _start = (_start + 1) % Capacity;
            WriteFile(e);
        }
        try { Added?.Invoke(e); } catch { }
    }

    /// <summary>As linhas em memória, da mais antiga para a mais nova.</summary>
    public static List<LogEntry> Snapshot()
    {
        lock (Gate)
        {
            var list = new List<LogEntry>(_count);
            for (int i = 0; i < _count; i++) list.Add(Ring[(_start + i) % Capacity]);
            return list;
        }
    }

    /// <summary>Texto para colar numa mensagem: cabeçalho e as linhas (todas ou só as do filtro).</summary>
    public static string Export(Func<LogEntry, bool>? filter = null)
    {
        var sb = new StringBuilder();
        sb.Append("==== PhantomOverlay log ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" ====\n");
        sb.Append(_header).Append("\n----\n");
        foreach (var e in Snapshot())
            if (filter == null || filter(e)) sb.Append(e).Append('\n');
        return sb.ToString();
    }

    /// <summary>Limpa as linhas em memória (o arquivo continua, para quem precisar dele depois).</summary>
    public static void Clear()
    {
        lock (Gate) { _start = 0; _count = 0; }
        try { Cleared?.Invoke(); } catch { }
    }

    public static void Flush()
    {
        lock (Gate) try { _file?.Flush(); } catch { }
    }

    // Sob Gate.
    private static void WriteFile(LogEntry e)
    {
        if (Folder == null || _fileFailed) return;
        try
        {
            if (_file == null)
            {
                Directory.CreateDirectory(Folder);
                _file = Open();
            }
            else if (_file.BaseStream.Length > MaxFileBytes)
            {
                _file.Dispose();
                _file = null;
                for (int i = MaxFiles - 1; i >= 1; i--)
                {
                    string from = i == 1 ? FilePath! : Path.Combine(Folder, $"PhantomOverlay.{i - 1}.log");
                    string to = Path.Combine(Folder, $"PhantomOverlay.{i}.log");
                    if (File.Exists(from)) File.Move(from, to, overwrite: true);
                }
                _file = Open();
            }
            _file.Write(e.ToString());
            _file.Write('\n');
            // Avisos e erros vão para o disco na hora (o app pode cair logo depois); o resto a cada linha também, é pouco.
            _file.Flush();
        }
        catch
        {
            // Sem pasta gravável: segue só na memória.
            _fileFailed = true;
            try { _file?.Dispose(); } catch { }
            _file = null;
        }
    }

    private static StreamWriter Open()
    {
        var fs = new FileStream(FilePath!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        return new StreamWriter(fs, new UTF8Encoding(false));
    }

    // ---------------- IPs ----------------

    /// <summary>IP para o log: os da rede local (e loopback, CGNAT/Tailscale, link-local) inteiros; os públicos com o fim mascarado.</summary>
    public static string Ip(IPAddress? ip)
    {
        if (ip == null) return "?";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IsPrivate(ip)) return ip.ToString();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return $"{b[0]}.{b[1]}.{b[2]}.x";
        }
        var parts = ip.ToString().Split(':');
        return string.Join(':', parts.Take(3)) + ":x:x";
    }

    public static string Ip(string? text) => IPAddress.TryParse(text, out var ip) ? Ip(ip) : text ?? "?";

    public static string Ip(EndPoint? ep) => ep is IPEndPoint ip ? $"{Ip(ip.Address)}:{ip.Port}" : ep?.ToString() ?? "?";

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] == 0;
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6Any);
    }

    // ---------------- Cabeçalho ----------------

    private static string BuildHeader()
    {
        var asm = Assembly.GetEntryAssembly();
        string version = asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? asm?.GetName().Version?.ToString(3) ?? "?";
        int plus = version.IndexOf('+');
        if (plus > 0 && version.Length > plus + 8) version = version[..(plus + 8)]; // versão+commit curto
        var lines = new List<string>
        {
            $"PhantomOverlay {version} ({RuntimeInformation.RuntimeIdentifier})",
            $"Sistema: {Try(OsName)} · {RuntimeInformation.OSArchitecture} · {Environment.ProcessorCount} núcleos",
            $"Gráfico: {Try(Graphics)}",
            $"GPU: {Try(Gpu)}",
            $".NET: {RuntimeInformation.FrameworkDescription} · idioma {CultureInfo.CurrentUICulture.Name}",
        };
        return string.Join('\n', lines);
    }

    private static string Try(Func<string> f)
    {
        try { var s = f(); return string.IsNullOrWhiteSpace(s) ? "?" : s; }
        catch (Exception ex) { return "? (" + ex.GetType().Name + ")"; }
    }

    private static string OsName()
    {
        if (OperatingSystem.IsLinux())
        {
            string pretty = "";
            if (File.Exists("/etc/os-release"))
                foreach (var l in File.ReadLines("/etc/os-release"))
                    if (l.StartsWith("PRETTY_NAME=", StringComparison.Ordinal)) pretty = l[12..].Trim('"');
            string kernel = File.Exists("/proc/sys/kernel/osrelease") ? File.ReadAllText("/proc/sys/kernel/osrelease").Trim() : "";
            return $"Linux {pretty} (kernel {kernel})";
        }
        if (OperatingSystem.IsWindows()) return WindowsName();
        return RuntimeInformation.OSDescription;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string WindowsName()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        string product = k?.GetValue("ProductName") as string ?? "Windows";
        var v = Environment.OSVersion.Version;
        // O registro ainda diz "Windows 10" no 11: o build decide.
        if (v.Build >= 22000) product = product.Replace("Windows 10", "Windows 11");
        string display = k?.GetValue("DisplayVersion") as string ?? "";
        object? ubr = k?.GetValue("UBR");
        return $"{product} {display} (build {v.Build}{(ubr != null ? "." + ubr : "")})".Replace("  ", " ");
    }

    private static string Graphics()
    {
        if (OperatingSystem.IsWindows()) return "Windows (DWM)";
        string session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "";
        bool wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        string display = Environment.GetEnvironmentVariable("DISPLAY") ?? "";
        string desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "";
        string kind = wayland ? (display.Length > 0 ? "Wayland (app via XWayland)" : "Wayland") : display.Length > 0 ? "X11" : "sem tela";
        return $"{kind}{(session.Length > 0 ? $", sessão {session}" : "")}{(desktop.Length > 0 ? $", {desktop}" : "")}";
    }

    private static string Gpu()
    {
        var found = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
                foreach (var name in cls.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
                {
                    using var k = cls.OpenSubKey(name);
                    if (k?.GetValue("DriverDesc") is string desc && !found.Contains(desc))
                        found.Add(desc + (k.GetValue("DriverVersion") is string dv ? $" (driver {dv})" : ""));
                }
            return string.Join("; ", found);
        }
        if (!Directory.Exists("/sys/class/drm")) return "";
        string? nvidiaModel = null;
        if (Directory.Exists("/proc/driver/nvidia/gpus"))
            foreach (var d in Directory.GetDirectories("/proc/driver/nvidia/gpus"))
            {
                var info = Path.Combine(d, "information");
                if (File.Exists(info))
                    nvidiaModel = File.ReadLines(info).FirstOrDefault(l => l.StartsWith("Model:", StringComparison.Ordinal))?[6..].Trim();
            }
        string? nvidiaDriver = File.Exists("/proc/driver/nvidia/version")
            ? File.ReadLines("/proc/driver/nvidia/version").FirstOrDefault()?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                  .FirstOrDefault(w => w.Count(c => c == '.') >= 1 && char.IsDigit(w[0]))
            : null;
        foreach (var card in Directory.GetDirectories("/sys/class/drm", "card*").Where(c => !Path.GetFileName(c).Contains('-')).OrderBy(c => c))
        {
            string dev = Path.Combine(card, "device");
            string vendor = ReadTrim(Path.Combine(dev, "vendor")), device = ReadTrim(Path.Combine(dev, "device"));
            if (vendor.Length == 0) continue;
            string driver = "";
            try { driver = Path.GetFileName(new DirectoryInfo(Path.Combine(dev, "driver")).ResolveLinkTarget(true)?.FullName ?? ""); } catch { }
            string name = vendor switch
            {
                "0x10de" => nvidiaModel ?? "NVIDIA " + device,
                "0x1002" => "AMD " + device,
                "0x8086" => "Intel " + device,
                _ => vendor + ":" + device,
            };
            if (vendor == "0x10de" && nvidiaDriver != null) driver += " " + nvidiaDriver;
            string s = driver.Length > 0 ? $"{name} ({driver.Trim()})" : name;
            if (!found.Contains(s)) found.Add(s);
        }
        return string.Join("; ", found);
    }

    private static string ReadTrim(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; } catch { return ""; }
    }
}
