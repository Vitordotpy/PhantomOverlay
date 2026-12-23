using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using LibreHardwareMonitor.Hardware;

namespace PhantomOverlay.Services;

/// <summary>Evento recente mostrado na Visão geral (dispositivo conectado, teste concluído...). Icon = MaterialIconKind em texto.</summary>
public sealed record DashEvent(string Icon, string Title, string Detail, string Value, DateTime At)
{
    public string When => At.Date == DateTime.Today ? L.F("hoje {0:HH:mm}", At) : At.ToString("dd/MM HH:mm");
}

/// <summary>Mensagem de janela do Windows (WndProc) repassada às telas: globais como atalho de teclado e WM_DEVICECHANGE.</summary>
public delegate IntPtr WndProcHandler(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled);

/// <summary>
/// Estado compartilhado entre as telas (o que no WPF ficava espalhado na MainWindow): configurações, sensores,
/// placas de vídeo, nome da CPU, monitor de FPS, eventos recentes e o relógio de 1 s.
/// Tudo aqui é acessado só na thread da interface, exceto onde indicado.
/// </summary>
public static class Hub
{
    public static AppSettings Settings { get; } = AppSettings.Load();
    public static SensorMonitor Monitor { get; } = new();
    public static FrameMonitor Frames { get; } = new();

    public static List<GpuInfo> Gpus { get; private set; } = new();
    public static string CpuName { get; private set; } = "";
    public static string GpuName => Gpus.Count > 0 ? Gpus[0].Name : "";

    /// <summary>Informações do sistema (categorias da tela Sistema), lidas na abertura. Vazio até SystemInfoLoaded.</summary>
    public static List<InfoNode> SystemInfo { get; private set; } = new();
    /// <summary>Último diagnóstico da tela Rede (vai no relatório exportado).</summary>
    public static List<DiskHealthCard>? LastNet { get; set; }

    public static bool SensorsReady { get; private set; }
    public static bool GpusReady { get; private set; }

    /// <summary>Durante a cena de GPU do benchmark as leituras ficam pausadas (consultas ao driver geram engasgos no 1% low).</summary>
    public static bool PauseSensors { get; set; }
    /// <summary>Algum benchmark/teste longo em andamento (o AnyBenchRunning || TestRunning do WPF). Quem roda teste liga e desliga.</summary>
    public static bool BenchBusy { get; set; }
    /// <summary>Esconde o overlay enquanto true (benchmarks de GPU: as consultas ao driver geram engasgos no frametime).</summary>
    public static bool OverlayPaused { get; set; }
    /// <summary>Motivo da falha ao abrir os sensores (null se abriram).</summary>
    public static string? SensorsError { get; private set; }

    /// <summary>Texto curto do teste em andamento para o rodapé do menu ("parado", "rodando"...).</summary>
    public static string TestStatus { get; set; } = "parado";

    /// <summary>A cada 1 s, depois de atualizar os sensores (thread da interface).</summary>
    public static event Action? Tick;
    /// <summary>Sensores abertos (thread da interface).</summary>
    public static event Action? SensorsLoaded;
    /// <summary>Placas de vídeo e nome da CPU lidos (thread da interface).</summary>
    public static event Action? GpusLoaded;
    /// <summary>Informações do sistema lidas (ou falharam: SystemInfoError).</summary>
    public static event Action? SystemInfoLoaded;
    public static string? SystemInfoError { get; private set; }
    /// <summary>Lista de eventos recentes mudou.</summary>
    public static event Action? EventsChanged;
    /// <summary>Mensagens da janela principal no Windows (WM_HOTKEY, WM_DEVICECHANGE...).</summary>
    public static event WndProcHandler? WndProc;

    public static ObservableCollection<DashEvent> Events { get; } = new();

    /// <summary>Janela principal (dona dos diálogos). Definida pela MainWindow.</summary>
    public static Window? MainWindow { get; set; }
    /// <summary>Navega para uma página pelo nome ("Bench", "Sensors"...). Definida pela MainWindow.</summary>
    public static Action<string>? Navigate { get; set; }

    private static DispatcherTimer? _timer;

    public static void Start()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            if (PauseSensors) return;
            if (SensorsReady)
            {
                try { Monitor.Refresh(); }
                catch (Exception ex) { if (++_refreshErrors <= 3) AppLog.Warn("Sensores", "Leitura falhou", ex); }
            }
            Tick?.Invoke();
        };
        _timer.Start();
        _ = LoadAsync();
    }

    private static int _refreshErrors;

    /// <summary>Coletas lentas da abertura, em paralelo e fora da thread da janela.</summary>
    private static async Task LoadAsync()
    {
        async Task LoadSensors()
        {
            try { await Monitor.OpenAsync(); Monitor.Refresh(); SensorsReady = true; }
            catch (Exception ex) { SensorsReady = false; SensorsError = ex.Message; AppLog.Error("Sensores", "Não abriram", ex); }
            SensorsLoaded?.Invoke();
        }

        async Task LoadGpu()
        {
            try
            {
                Gpus = OperatingSystem.IsWindows() ? await Task.Run(GpuInfoCollector.Collect)
                     : OperatingSystem.IsLinux() ? await Task.Run(GpuInfoCollector.CollectLinux)
                     : new();
            }
            catch (Exception ex) { Gpus = new(); AppLog.Warn("Sensores", "Coleta das placas de vídeo falhou", ex); }
            CpuName = await Task.Run(ReadCpuName);
            GpusReady = true;
            if (OperatingSystem.IsWindows()) Frames.Start(); // FPS via ETW (Gargalo, Overlay, bandeja)
            GpusLoaded?.Invoke();
        }

        async Task LoadInfo()
        {
            try { SystemInfo = await Task.Run(SystemInfoCollector.Collect); }
            catch (Exception ex) { SystemInfoError = ex.Message; AppLog.Warn("App", "Coleta das informações do sistema falhou", ex); }
            SystemInfoLoaded?.Invoke();
        }

        await Task.WhenAll(LoadInfo(), LoadSensors(), LoadGpu());
    }

    private static string ReadCpuName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var s = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
                foreach (System.Management.ManagementObject mo in s.Get()) return mo["Name"]?.ToString()?.Trim() ?? "";
            }
            else if (File.Exists("/proc/cpuinfo"))
            {
                var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"));
                if (line != null) return line[(line.IndexOf(':') + 1)..].Trim();
            }
        }
        catch { }
        return "";
    }

    public static void Stop()
    {
        _timer?.Stop();
        try { Frames.Dispose(); } catch { }
        try { Monitor.Dispose(); } catch { }
    }

    // ---------------- Leituras usadas por várias telas ----------------

    /// <summary>Temperatura do núcleo da GPU principal (dedicada = primeira da lista).</summary>
    public static float? MainGpuTemp()
    {
        if (Gpus.Count == 0) return null;
        var temps = Monitor.Rows.Where(r => r.Hardware == Gpus[0].Name && r.Type == SensorType.Temperature).ToList();
        return (temps.FirstOrDefault(r => r.Name == "GPU Core") ?? temps.FirstOrDefault())?.RawValue;
    }

    public static float? MainGpuLoad()
    {
        if (Gpus.Count == 0) return null;
        return Monitor.Rows.FirstOrDefault(r => r.Hardware == Gpus[0].Name && r.Type == SensorType.Load && r.Name == "GPU Core")?.RawValue;
    }

    /// <summary>Consumo da GPU principal: NVML quando disponível, senão LibreHardwareMonitor.</summary>
    public static float? MainGpuPower()
    {
        if (Gpus.Count == 0) return null;
        var g = Gpus[0];
        if (g.NvmlHandle != IntPtr.Zero && Nvml.PowerUsageMw(g.NvmlHandle) is uint mw) return mw / 1000f;
        return Monitor.Rows.FirstOrDefault(r => r.Hardware == g.Name && r.Type == SensorType.Power)?.RawValue;
    }

    public static string MainGpuPerfCap()
    {
        if (Gpus.Count == 0) return "";
        return Gpus[0].LiveExtras().FirstOrDefault(kv => kv.Key.StartsWith("PerfCap")).Value ?? "";
    }

    // ---------------- Eventos e avisos ----------------

    public static void AddEvent(string icon, string title, string detail, string value = "")
    {
        Events.Insert(0, new DashEvent(icon, title, detail, value, DateTime.Now));
        while (Events.Count > 30) Events.RemoveAt(Events.Count - 1);
        EventsChanged?.Invoke();
    }

    private static Views.ToastWindow? _toast;

    /// <summary>
    /// Aviso no canto da tela (e registro nos eventos recentes). Icon = MaterialIconKind em texto. onClick: o que um clique
    /// no aviso faz (ex.: abrir uma tela); sem ele, o clique não faz nada.
    /// </summary>
    public static void Toast(string title, string text, string icon, Action? onClick = null)
    {
        AddEvent(icon, title, text.Split('\n')[0]);
        _toast ??= new Views.ToastWindow();
        _toast.Notify(title, text, icon, onClick);
    }

    internal static IntPtr RaiseWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (WndProc == null) return IntPtr.Zero;
        foreach (WndProcHandler h in WndProc.GetInvocationList())
        {
            var r = h(hwnd, msg, wParam, lParam, ref handled);
            if (handled) return r;
        }
        return IntPtr.Zero;
    }
}
