using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhantomOverlay;

/// <summary>Programa (agrupado pelo nome do executável) que pode ser fechado para liberar recursos.</summary>
public sealed class BackgroundApp : INotifyPropertyChanged
{
    public string ProcessName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public long MemoryBytes { get; init; }
    public int Count { get; init; }
    public bool HasWindow { get; init; }
    public bool Suggested { get; init; }
    public string MemoryText => $"{MemoryBytes / 1048576.0:N0} MB";

    private bool _selected;
    public bool Selected
    {
        get => _selected;
        set { _selected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record CleanupResult(long FreedBytes, int Trimmed, bool StandbyPurged, string? StandbyError);
public sealed record CloseResult(List<string> Closed, List<string> NotClosed);

/// <summary>
/// Limpeza de memória e fechamento de programas em segundo plano. No Linux só o fechamento: o kernel já devolve o cache
/// sozinho quando falta RAM e não há equivalente à lista de espera do Windows.
/// </summary>
public static class Optimizer
{
    /// <summary>Processos que nunca aparecem na lista (sistema, segurança, drivers, o próprio app).</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost",
        "dwm", "explorer", "fontdrvhost", "sihost", "ctfmon", "taskhostw", "RuntimeBroker", "StartMenuExperienceHost",
        "ShellExperienceHost", "SearchHost", "SearchIndexer", "TextInputHost", "SecurityHealthService", "SecurityHealthSystray",
        "MsMpEng", "NisSrv", "SgrmBroker", "audiodg", "conhost", "dllhost", "spoolsv", "WmiPrvSE", "LockApp", "ApplicationFrameHost",
        "SystemSettings", "smartscreen", "MemCompression", "Secure System", "WUDFHost", "dasHost", "nvcontainer", "NVDisplay.Container",
        "atiesrxx", "atieclxx", "amdfendrsr", "RadeonSoftware", "igfxEM", "PawnIO", "PhantomOverlay", "cmd", "powershell", "WindowsTerminal",
        "OpenConsole", "devenv", "Code", "dotnet",
    };

    /// <summary>Processos de segundo plano seguros de fechar durante o jogo (pré-marcados).</summary>
    private static readonly Dictionary<string, string> SuggestedApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OneDrive"] = "Sincronização do OneDrive (pode usar disco e rede)",
        ["ms-teams"] = "Microsoft Teams",
        ["Teams"] = "Microsoft Teams (clássico)",
        ["Skype"] = "Skype",
        ["PhoneExperienceHost"] = "Vincular ao Celular",
        ["YourPhone"] = "Vincular ao Celular",
        ["Widgets"] = "Widgets do Windows",
        ["WidgetService"] = "Serviço de Widgets",
        ["AdobeARM"] = "Atualizador da Adobe",
        ["CCXProcess"] = "Adobe Creative Cloud",
        ["Creative Cloud"] = "Adobe Creative Cloud",
        ["AdobeIPCBroker"] = "Adobe (comunicação em segundo plano)",
        ["GoogleDriveFS"] = "Google Drive",
        ["Dropbox"] = "Dropbox",
        ["Cortana"] = "Cortana",
        ["OfficeClickToRun"] = "Atualizador do Office",
    };

    public static List<BackgroundApp> ListApps()
    {
        if (OperatingSystem.IsLinux()) return ListAppsLinux();
        int session = Process.GetCurrentProcess().SessionId;
        var groups = new Dictionary<string, List<Process>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.SessionId != session || Protected.Contains(p.ProcessName)) continue;
                if (!groups.TryGetValue(p.ProcessName, out var list)) groups[p.ProcessName] = list = new List<Process>();
                list.Add(p);
            }
            catch { }
        }

        var result = new List<BackgroundApp>();
        foreach (var (name, procs) in groups)
        {
            bool hasWindow = procs.Any(p => SafeWindow(p) != IntPtr.Zero);
            bool suggested = SuggestedApps.ContainsKey(name);
            if (!hasWindow && !suggested) continue; // processos auxiliares sem janela ficam de fora

            string title = name, detail;
            try { title = procs[0].MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } d ? d : name; } catch { }
            detail = suggested ? L.T(SuggestedApps[name]) : hasWindow ? L.T("Programa aberto") : "";
            if (procs.Count > 1) detail += " · " + L.F("{0} processos", procs.Count);
            long mem = procs.Sum(p => { try { return p.WorkingSet64; } catch { return 0L; } });

            result.Add(new BackgroundApp
            {
                ProcessName = name, Title = title, Detail = detail, MemoryBytes = mem, Count = procs.Count,
                HasWindow = hasWindow, Suggested = suggested, Selected = suggested
            });
        }
        return result.OrderByDescending(a => a.Suggested).ThenByDescending(a => a.MemoryBytes).ToList();
    }

    private static IntPtr SafeWindow(Process p) { try { return p.MainWindowHandle; } catch { return IntPtr.Zero; } }

    /// <summary>
    /// Fecha os programas: com janela → pede para fechar (como clicar no X), sem forçar, para não perder nada
    /// não salvo; sem janela (segundo plano) → encerra.
    /// </summary>
    public static CloseResult CloseApps(IEnumerable<BackgroundApp> apps)
    {
        if (OperatingSystem.IsLinux()) return CloseAppsLinux(apps);
        var closed = new List<string>();
        var notClosed = new List<string>();
        foreach (var app in apps)
        {
            var procs = Process.GetProcessesByName(app.ProcessName);
            foreach (var p in procs)
            {
                try
                {
                    if (SafeWindow(p) != IntPtr.Zero) p.CloseMainWindow();
                    else if (app.Suggested) p.Kill();
                }
                catch { }
            }
            // Dá até 4 s para fecharem sozinhos.
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 4 && Process.GetProcessesByName(app.ProcessName).Length > 0) Thread.Sleep(200);
            if (Process.GetProcessesByName(app.ProcessName).Length == 0) closed.Add(app.Title);
            else notClosed.Add(app.Title);
        }
        return new CloseResult(closed, notClosed);
    }

    // ---------------------------------------------------------------- Linux

    /// <summary>Linux: processos do sistema e da área de trabalho que nunca aparecem (fechar derrubaria a sessão, o som etc.).</summary>
    private static readonly HashSet<string> ProtectedLinux = new(StringComparer.Ordinal)
    {
        "systemd", "gnome-shell", "gnome-session-binary", "gnome-session-ctl", "Xorg", "Xwayland", "Xvfb", "pipewire",
        "pipewire-pulse", "wireplumber", "pulseaudio", "dbus-daemon", "dbus-broker", "gjs", "plasmashell", "kwin_x11",
        "kwin_wayland", "ksmserver", "krunner", "kded5", "kded6", "gnome-terminal-server", "konsole", "xfce4-terminal",
        "tilix", "bash", "zsh", "fish", "sh", "ssh-agent", "gpg-agent", "PhantomOverlay", "dotnet", "code", "steam",
        "steamwebhelper", "ibus-daemon", "mutter", "xfwm4", "xfce4-panel", "xfdesktop", "xfce4-session", "cinnamon",
        "muffin", "marco", "mate-panel", "budgie-wm", "budgie-panel", "orca", "gamemoded", "sunshine", "nvidia-settings",
        "bwrap", "flatpak-session-helper", "flatpak-portal", "node", "java", "perl", "ruby", "wine", "wineserver",
        "wine64-preloader", "wine-preloader",
    };
    // Interpretadores (python3.10, node...) rodam coisas diferentes com o mesmo nome; fechar pelo nome derrubaria todas.
    private static readonly string[] ProtectedLinuxPrefixes =
    {
        "gsd-", "gvfs", "ibus-", "at-spi", "xdg-", "evolution-", "tracker-", "goa-", "kwin", "polkit", "gnome-shell",
        "gnome-session", "gnome-terminal", "python", "Xorg",
    };

    /// <summary>Linux: programas de segundo plano seguros de fechar durante o jogo (pré-marcados).</summary>
    private static readonly Dictionary<string, string> SuggestedLinux = new(StringComparer.Ordinal)
    {
        ["dropbox"] = "Dropbox",
        ["insync"] = "Insync",
        ["megasync"] = "MEGAsync",
        ["onedrive"] = "OneDrive",
        ["zoom"] = "Zoom",
        ["teams-for-linux"] = "Microsoft Teams",
        ["skypeforlinux"] = "Skype",
    };

    /// <summary>Uso mínimo de RAM para um programa (sem ser sugerido) aparecer na lista no Linux.</summary>
    private const long LinuxMinBytes = 150L * 1048576;

    private static bool IsProtectedLinux(string name) =>
        ProtectedLinux.Contains(name) || ProtectedLinuxPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));

    /// <summary>
    /// Linux: os processos do próprio usuário, agrupados pelo nome, que usam bastante RAM (ou são sugeridos). Sem
    /// janela para conferir (X11 e Wayland não dizem a que processo uma janela pertence de forma confiável), a
    /// lista é por memória; nada é marcado além dos sugeridos.
    /// </summary>
    private static List<BackgroundApp> ListAppsLinux()
    {
        string? myUid = UidOf("self");
        var groups = new Dictionary<string, (long Mem, List<int> Pids)>(StringComparer.Ordinal);
        foreach (var dir in SafeDirs("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid) || pid == Environment.ProcessId) continue;
            var (comm, uid, rss) = ProcStatus(pid);
            if (comm == null || rss <= 0 || uid != myUid) continue;
            string name = ProcKey(pid, comm);
            if (IsProtectedLinux(name) || IsProtectedLinux(comm)) continue;
            if (!groups.TryGetValue(name, out var g)) g = (0, new List<int>());
            g.Pids.Add(pid);
            groups[name] = (g.Mem + rss, g.Pids);
        }

        var result = new List<BackgroundApp>();
        foreach (var (name, g) in groups)
        {
            bool suggested = SuggestedLinux.ContainsKey(name);
            if (!suggested && g.Mem < LinuxMinBytes) continue;
            string detail = suggested ? SuggestedLinux[name] : L.T("Programa do usuário");
            if (g.Pids.Count > 1) detail += " · " + L.F("{0} processos", g.Pids.Count);
            result.Add(new BackgroundApp
            {
                ProcessName = name, Title = name, Detail = detail, MemoryBytes = g.Mem, Count = g.Pids.Count,
                HasWindow = false, Suggested = suggested, Selected = suggested,
            });
        }
        return result.OrderByDescending(a => a.Suggested).ThenByDescending(a => a.MemoryBytes).ToList();
    }

    /// <summary>
    /// Linux: pede para cada processo do grupo terminar (SIGTERM, como o "Encerrar" do Monitor do Sistema), sem forçar
    /// (nada de SIGKILL): o programa pode salvar e fechar do jeito dele. Só processos do próprio usuário.
    /// </summary>
    private static CloseResult CloseAppsLinux(IEnumerable<BackgroundApp> apps)
    {
        const int SIGTERM = 15;
        string? myUid = UidOf("self");
        var closed = new List<string>();
        var notClosed = new List<string>();
        foreach (var app in apps)
        {
            List<int> Alive() => SafeDirs("/proc")
                .Select(d => int.TryParse(Path.GetFileName(d), out int pid) ? pid : -1)
                .Where(pid => pid > 0 && pid != Environment.ProcessId && ProcStatus(pid) is (string comm, var u, _) && u == myUid &&
                              ProcKey(pid, comm) == app.ProcessName)
                .ToList();
            foreach (var pid in Alive()) kill(pid, SIGTERM);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 4 && Alive().Count > 0) Thread.Sleep(200);
            (Alive().Count == 0 ? closed : notClosed).Add(app.Title);
        }
        return new CloseResult(closed, notClosed);
    }

    private static IEnumerable<string> SafeDirs(string path)
    {
        try { return Directory.GetDirectories(path); } catch { return Array.Empty<string>(); }
    }

    /// <summary>Nome, UID real e memória residente (bytes) de /proc/&lt;pid&gt;/status. Threads do kernel não têm VmRSS.</summary>
    private static (string? Name, string? Uid, long Rss) ProcStatus(int pid)
    {
        string? name = null, uid = null;
        long rss = 0;
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (line.StartsWith("Name:")) name = line[5..].Trim();
                else if (line.StartsWith("Uid:")) uid = line[4..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                else if (line.StartsWith("VmRSS:") && long.TryParse(line[6..].Trim().Split(' ')[0], out long kb)) rss = kb * 1024;
            }
        }
        catch { }
        return (name, uid, rss);
    }

    /// <summary>
    /// Nome do programa: o executável (/proc/&lt;pid&gt;/exe), que junta os processos filhos de navegadores e apps
    /// Electron (o Name do status muda por processo, ex.: "Isolated Web Co" no Firefox, e é cortado em 15 letras).
    /// </summary>
    private static string ProcKey(int pid, string comm)
    {
        try
        {
            if (new FileInfo($"/proc/{pid}/exe").LinkTarget is { Length: > 0 } exe)
            {
                string name = Path.GetFileName(exe.EndsWith(" (deleted)") ? exe[..^10] : exe);
                if (name.Any(char.IsLetter)) return name; // "2.1.347" (executável com nome de versão): fica o Name
            }
        }
        catch { }
        return comm;
    }

    private static string? UidOf(string pid)
    {
        try
        {
            return File.ReadLines($"/proc/{pid}/status").FirstOrDefault(l => l.StartsWith("Uid:"))?[4..]
                       .Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        }
        catch { return null; }
    }

    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);

    /// <summary>
    /// Esvazia a lista de espera (standby) da RAM, como o ISLC, e enxuga o working set dos processos.
    /// A lista de espera é cache que o Windows libera sozinho quando precisa; esvaziá-la antes de jogar
    /// ajuda quando a RAM está quase cheia e o jogo engasga ao carregar áreas novas.
    /// </summary>
    public static CleanupResult CleanMemory()
    {
        long before = AvailableBytes();
        int trimmed = 0;
        int self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == self || p.Id <= 4) continue;
                if (EmptyWorkingSet(p.Handle)) trimmed++;
            }
            catch { }
        }

        bool purged = false;
        string? error = null;
        try
        {
            EnablePrivilege("SeProfileSingleProcessPrivilege");
            int command = 4; // MemoryPurgeStandbyList
            int status = NtSetSystemInformation(80 /* SystemMemoryListInformation */, ref command, sizeof(int));
            purged = status == 0;
            if (!purged) error = L.F("o Windows recusou (0x{0:X8}); é preciso rodar como administrador", status);
        }
        catch (Exception ex) { error = ex.Message; }

        Thread.Sleep(300);
        return new CleanupResult(Math.Max(0, AvailableBytes() - before), trimmed, purged, error);
    }

    /// <summary>RAM total e disponível em bytes. Windows: GlobalMemoryStatusEx; Linux: /proc/meminfo.</summary>
    public static (long Total, long Available) MemoryStatus()
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                long total = 0, avail = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 || !long.TryParse(parts[1], out long kb)) continue;
                    if (parts[0] == "MemTotal:") total = kb * 1024;
                    else if (parts[0] == "MemAvailable:") avail = kb * 1024;
                }
                return (total, avail);
            }
            catch { return (0, 0); }
        }
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? ((long)m.ullTotalPhys, (long)m.ullAvailPhys) : (0, 0);
    }

    private static long AvailableBytes() => MemoryStatus().Available;

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0020 | 0x0008, out var token)) // ADJUST | QUERY
            throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValue(null, name, out long luid)) throw new Win32Exception();
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 2 }; // SE_PRIVILEGE_ENABLED
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public long Luid; public uint Attributes; }

    [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr hProcess);
    [DllImport("ntdll.dll")] private static extern int NtSetSystemInformation(int infoClass, ref int info, int length);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, uint len, IntPtr prev, IntPtr retLen);
}
