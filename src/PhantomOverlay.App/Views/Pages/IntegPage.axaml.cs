using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibreHardwareMonitor.Hardware;
using PhantomOverlay.Services;

namespace PhantomOverlay.Views.Pages;

/// <summary>
/// INTEGRAÇÃO: controle de iluminação e efeitos. Pontes: Corsair iCUE (SDK, só Windows), OpenRGB (MSI Mystic Light,
/// Gigabyte RGB Fusion, ASUS Aura e outras marcas) e Razer Chroma. Todos os dispositivos aparecem numa lista só e recebem o mesmo efeito.
/// </summary>
public partial class IntegPage : PageBase
{
    /// <summary>Item da lista de dispositivos de iluminação (caixa de seleção + nome).</summary>
    public sealed class LightDeviceVm
    {
        public LightDevice Device { get; init; } = null!;
        public string Name => Device.Name;
        public string Detail => Device.Detail;
        public bool Selected { get; set; } = true;
    }

    private CorsairSdk? _cue;
    private CorsairBackend? _corsair;
    private OpenRgbBackend? _orgb;
    private RazerChromaBackend? _razer;
    private readonly Dictionary<string, List<LightDevice>> _devsByBackend = new();
    private List<LightDeviceVm> _lightVms = new();
    private DispatcherTimer? _lightTimer;
    private bool _lightRunning, _lightBusy, _lightInited;
    private string _effect = "static";
    private (byte R, byte G, byte B) _lightColor = (255, 255, 255);
    private readonly Stopwatch _lightClock = Stopwatch.StartNew();
    private readonly Dictionary<string, ((byte, byte, byte)[] Colors, long At)> _lightLast = new();
    private float _smoothValue = float.NaN;
    private int _lastLightError;
    private readonly Dictionary<string, int> _lightErrByDevice = new();
    private readonly Queue<string> _diag = new();
    private bool _ready;

    private static readonly (string Name, byte R, byte G, byte B)[] Swatches =
    {
        ("Branco", 255, 255, 255), ("Vermelho", 255, 0, 0), ("Laranja", 255, 110, 0), ("Amarelo", 255, 210, 0),
        ("Verde", 0, 255, 60), ("Ciano", 0, 220, 255), ("Azul", 0, 80, 255), ("Roxo", 150, 0, 255), ("Rosa", 255, 0, 160),
    };

    public IntegPage()
    {
        InitializeComponent();
        _ready = true;
    }

    public override void OnShown() => InitInteg();

    public override void OnAppClosing()
    {
        try { StopLighting(true); } catch { }
        try { _cue?.Dispose(); } catch { }
        try { _orgb?.Shutdown(); } catch { }
        try { _razer?.Shutdown(); } catch { }
    }

    /// <summary>Linha do painel de diagnóstico da aba (últimas 80 linhas).</summary>
    private void Diag(string line)
    {
        _diag.Enqueue($"{DateTime.Now:HH:mm:ss}  {line}");
        while (_diag.Count > 80) _diag.Dequeue();
        LightDiag.Text = string.Join("\n", _diag);
        // Rola só o quadro até o fim (mexer no CaretIndex rolaria a página inteira até ele).
        Dispatcher.UIThread.Post(() => LightDiag.FindDescendantOfType<ScrollViewer>()?.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void InitInteg()
    {
        if (_lightInited) return;
        _lightInited = true;
        foreach (var (name, r, g, b) in Swatches)
        {
            var btn = new Button { Background = new SolidColorBrush(Color.FromRgb(r, g, b)) };
            btn.Classes.Add("swatch");
            ToolTip.SetTip(btn, L.T(name));
            btn.Click += (_, _) => { LightR.Value = r; LightG.Value = g; LightB.Value = b; };
            LightSwatches.Children.Add(btn);
        }
        _lightTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _lightTimer.Tick += LightTick;
        LightColor_Changed(null, null);
        BtnOrgbOpen.Content = FindOpenRgb() != null ? L.T("ABRIR O OPENRGB") : L.T("BAIXAR O OPENRGB");
        _ = ConnectAllAsync(); // primeira abertura da aba: tenta conectar em tudo
    }

    // ---------------- Conexões ----------------

    private async Task ConnectAllAsync()
    {
        if (_lightBusy) return;
        _lightBusy = true;
        BtnLightConnect.IsEnabled = false;
        try
        {
            await Task.WhenAll(ConnectCorsairAsync(), ConnectOrgbAsync(), ConnectRazerAsync());
            RebuildLightList();
        }
        catch (Exception ex) { Diag("Falha geral: " + ex.Message); }
        finally { _lightBusy = false; BtnLightConnect.IsEnabled = true; }
    }

    private void RebuildLightList()
    {
        var keep = _lightVms.Where(v => !v.Selected).Select(v => v.Device.Key).ToHashSet();
        _lightVms = _devsByBackend.Values.SelectMany(x => x)
            .Select(d => new LightDeviceVm { Device = d, Selected = !keep.Contains(d.Key) }).ToList();
        LightDevices.ItemsSource = _lightVms;
        LightDevicesHint.Text = _lightVms.Count == 0
            ? L.T("Nenhum dispositivo encontrado ainda. Conecte pelo menos uma integração acima.")
            : L.F("{0} dispositivo(s), {1} LEDs no total. Desmarque o que não quer controlar.", _lightVms.Count, _lightVms.Sum(v => v.Device.LedCount));
    }

    private async Task ConnectCorsairAsync()
    {
        // O SDK do iCUE é uma DLL do Windows.
        if (!OperatingSystem.IsWindows())
        {
            LightStatus.Text = L.T("O iCUE da Corsair só existe no Windows. Use o OpenRGB para dispositivos Corsair no Linux.");
            return;
        }
        try
        {
            if (_cue == null)
            {
                _cue = new CorsairSdk();
                _corsair = new CorsairBackend(_cue);
                _cue.StateChanged += s => Dispatcher.UIThread.Post(() =>
                {
                    if (s != 6 && _lightRunning) { StopLighting(false); LightStatus.Text = L.F("O iCUE desconectou ({0}). Clique em CONECTAR TUDO.", CorsairSdk.StateText(s)); }
                });
            }
            _devsByBackend.Remove(_corsair!.Name);
            string? dllProblem = _cue.LoadDll();
            BtnLightSdk.IsVisible = dllProblem != null;
            if (dllProblem != null)
            {
                LightStatus.Text = L.T("O SDK da Corsair (iCUESDK.x64_2019.dll) ainda não está instalado. Clique em BAIXAR O SDK DA CORSAIR: o programa baixa só essa DLL do repositório oficial da Corsair e a instala para você.");
                return;
            }

            if (_cue.State != 6)
            {
                LightStatus.Text = L.T("Conectando ao iCUE…");
                var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnState(int s) { if (s == 6 || s == 3 || s == 4) tcs.TrySetResult(s); }
                _cue.StateChanged += OnState;
                int err = _cue.Connect();
                if (err != 0 || _cue.State == 6) tcs.TrySetResult(_cue.State);
                await Task.WhenAny(tcs.Task, Task.Delay(6000));
                _cue.StateChanged -= OnState;
                if (_cue.State != 6)
                {
                    LightStatus.Text = L.F("Não consegui conectar ao iCUE ({0}). Abra o iCUE, vá em Configurações e ative o SDK (Enable SDK). Se o iCUE estiver em outra conta do Windows ou com permissão maior que a do PhantomOverlay, a conexão também falha.",
                        err != 0 ? CorsairSdk.ErrorText(err) : CorsairSdk.StateText(_cue.State));
                    return;
                }
            }

            string? prob = null;
            var cue = _cue;
            var devs = await Task.Run(() => cue.ReadDevices(out prob));
            if (prob != null) { LightStatus.Text = prob; return; }
            _devsByBackend[_corsair.Name] = _corsair.Wrap(devs);

            Diag($"iCUE · DLL: {_cue.LoadedFrom} · sessão: {CorsairSdk.StateText(_cue.State)} · {devs.Count} dispositivo(s)");
            foreach (var d in devs)
            {
                string idShort = d.Id.Length > 14 ? d.Id[..14] + "…" : d.Id;
                string first = d.LedCount > 0 ? $"LED[0]=#{d.LedIds[0]} x={d.LedX[0]:0.00}" : "sem LEDs lidos";
                first += " · " + d.LedReadInfo;
                Diag($"  {d.TypeName} \"{d.Model}\" id={idShort} leds(ficha)={d.InfoLedCount} leds(posições)={d.LedCount} canais={d.ChannelCount} {first}");
            }
            LightStatus.Text = devs.Count == 0
                ? L.T("Conectado ao iCUE, mas nenhum dispositivo foi listado. Confira se o iCUE LINK System Hub aparece no iCUE.")
                : L.F("Conectado ao iCUE · {0} dispositivo(s), {1} LEDs.", devs.Count, devs.Sum(d => d.LedCount));
        }
        catch (Exception ex) { LightStatus.Text = L.F("Falhou: {0}", ex.Message); }
    }

    private async Task ConnectOrgbAsync()
    {
        try
        {
            _orgb ??= new OpenRgbBackend();
            _devsByBackend.Remove(_orgb.Name);
            var orgb = _orgb;
            var (devs, status) = await Task.Run(() => orgb.Connect("127.0.0.1", 6742));
            if (devs.Count > 0)
            {
                _devsByBackend[_orgb.Name] = devs;
                OrgbStatus.Text = "OpenRGB: " + status;
            }
            else
            {
                OrgbStatus.Text = "OpenRGB: " + status + " " + L.T("Ele cobre MSI Mystic Light, Gigabyte RGB Fusion, ASUS Aura e outras marcas: abra o OpenRGB e ligue o servidor (aba SDK Server → Start Server), ou use o botão ao lado. Feche antes o MSI Center, o Armoury Crate e o RGB Fusion, que disputam os mesmos controladores.");
            }
            Diag("OpenRGB · " + status);
            foreach (var d in devs) Diag($"  {d.Name} · {d.Detail}");
        }
        catch (Exception ex) { OrgbStatus.Text = "OpenRGB: " + L.F("falhou: {0}", ex.Message); }
    }

    private async Task ConnectRazerAsync()
    {
        try
        {
            _razer ??= new RazerChromaBackend();
            _razer.EndSession();
            _devsByBackend.Remove(_razer.Name);
            var (devs, status) = await _razer.ConnectAsync();
            if (devs.Count > 0) _devsByBackend[_razer.Name] = devs;
            RazerStatus.Text = "Razer Chroma: " + status;
            Diag("Razer Chroma · " + status);
        }
        catch (Exception ex) { RazerStatus.Text = "Razer Chroma: " + L.F("falhou: {0}", ex.Message); }
    }

    private async void BtnLightConnect_Click(object? sender, RoutedEventArgs e)
    {
        if (_lightRunning) StopLighting(true);
        await ConnectAllAsync();
    }

    /// <summary>Como abrir o OpenRGB: programa, argumentos antes de "--server" e pasta de trabalho (null = a atual).</summary>
    private sealed record OrgbLaunch(string File, string Prefix, string? WorkDir);

    private const string OrgbFlatpakId = "org.openrgb.OpenRGB";
    private const string OrgbServerArgs = "--server --startminimized";

    /// <summary>
    /// Procura o OpenRGB. Windows: pastas de instalação e Downloads/Área de trabalho. Linux: PATH e /usr/(local/)bin,
    /// Flatpak (atalhos em exports/bin do usuário e do sistema, ou a pasta do app) e AppImage solto em Downloads/Área de trabalho.
    /// slow = true também pergunta ao "flatpak info" (abre um processo: só no clique, não ao montar a tela).
    /// </summary>
    private static OrgbLaunch? FindOpenRgb(bool slow = false)
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dirs = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenRGB"));
                dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenRGB"));
                dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenRGB"));
            }
            else
            {
                // Pacote da distro ou compilado: qualquer "openrgb" no PATH.
                dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries));
                dirs.AddRange(new[] { "/usr/bin", "/usr/local/bin" });
                foreach (var d in dirs.Distinct())
                    foreach (var name in new[] { "openrgb", "OpenRGB" })
                    {
                        string exe = Path.Combine(d, name);
                        if (File.Exists(exe)) return new OrgbLaunch(exe, "", null);
                    }
                dirs.Clear();

                // Flatpak: o atalho em exports/bin já roda "flatpak run"; sem ele, chama o flatpak direto.
                string userFlatpak = Path.Combine(home, ".local", "share", "flatpak");
                foreach (var root in new[] { userFlatpak, "/var/lib/flatpak" })
                {
                    string export = Path.Combine(root, "exports", "bin", OrgbFlatpakId);
                    if (File.Exists(export)) return new OrgbLaunch(export, "", null);
                }
                foreach (var root in new[] { userFlatpak, "/var/lib/flatpak" })
                    if (Directory.Exists(Path.Combine(root, "app", OrgbFlatpakId, "current")))
                        return new OrgbLaunch("flatpak", $"run {OrgbFlatpakId}", null);
            }
            foreach (var baseDir in new[] { Path.Combine(home, "Downloads"),
                                            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) })
            {
                if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) continue;
                foreach (var sub in Directory.GetDirectories(baseDir, "OpenRGB*"))
                {
                    dirs.Add(sub);
                    dirs.AddRange(Directory.GetDirectories(sub));
                }
                // Linux: AppImage solto em Downloads/Área de trabalho
                if (!OperatingSystem.IsWindows())
                    foreach (var img in Directory.GetFiles(baseDir, "OpenRGB*.AppImage")) return new OrgbLaunch(img, "", Path.GetDirectoryName(img));
            }
            string exeName = OperatingSystem.IsWindows() ? "OpenRGB.exe" : "openrgb";
            foreach (var d in dirs)
            {
                string exe = Path.Combine(d, exeName);
                if (File.Exists(exe)) return new OrgbLaunch(exe, "", Path.GetDirectoryName(exe));
            }
            // Flatpak em outra instalação (ex.: /etc/flatpak/installations.d): só o próprio flatpak sabe.
            if (slow && OperatingSystem.IsLinux() && FlatpakHas(OrgbFlatpakId))
                return new OrgbLaunch("flatpak", $"run {OrgbFlatpakId}", null);
        }
        catch { }
        return null;
    }

    /// <summary>"flatpak info &lt;id&gt;" termina com 0 se o app estiver instalado em qualquer instalação.</summary>
    private static bool FlatpakHas(string id)
    {
        try
        {
            var psi = new ProcessStartInfo("flatpak", $"info {id}")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p == null) return false;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private async void BtnOrgbOpen_Click(object? sender, RoutedEventArgs e)
    {
        var orgb = await Task.Run(() => FindOpenRgb(slow: true));
        if (orgb == null)
        {
            Dialogs.OpenUrl("https://openrgb.org/");
            OrgbStatus.Text = "OpenRGB: " + L.T("abri o site openrgb.org no navegador. Baixe, descompacte (pode ser em Downloads ou Documentos), e volte aqui.");
            return;
        }
        BtnOrgbOpen.Content = L.T("ABRIR O OPENRGB");
        try
        {
            string args = (orgb.Prefix + " " + OrgbServerArgs).Trim();
            // Windows: como antes (ShellExecute). Linux: execução direta, sem passar pelo xdg-open.
            var psi = new ProcessStartInfo(orgb.File, args) { UseShellExecute = OperatingSystem.IsWindows() };
            if (orgb.WorkDir != null) psi.WorkingDirectory = orgb.WorkDir;
            Process.Start(psi);
            OrgbStatus.Text = "OpenRGB: " + L.T("abrindo o servidor…");
            await Task.Delay(4000);
            await ConnectAllAsync();
        }
        catch (Exception ex) { OrgbStatus.Text = "OpenRGB: " + L.F("não consegui abrir: {0}", ex.Message); }
    }

    private async void BtnLightSdk_Click(object? sender, RoutedEventArgs e)
    {
        if (_lightBusy || !OperatingSystem.IsWindows()) return;
        if (!await Dialogs.Confirm(
                L.F("O PhantomOverlay vai baixar o SDK oficial da Corsair (github.com/CorsairOfficial/cue-sdk), extrair somente o arquivo iCUESDK.x64_2019.dll para a pasta\n{0}\ne conferir a assinatura digital dele.\n\nContinuar?", CorsairSdkInstaller.TargetPath),
                L.T("PhantomOverlay · SDK da Corsair"))) return;

        _lightBusy = true;
        BtnLightSdk.IsEnabled = false;
        BtnLightConnect.IsEnabled = false;
        try
        {
            string msg = await CorsairSdkInstaller.InstallAsync(t => Dispatcher.UIThread.Post(() => LightStatus.Text = t));
            LightStatus.Text = msg;
            BtnLightSdk.IsVisible = false;
        }
        catch (Exception ex) { LightStatus.Text = L.F("Não foi possível instalar o SDK: {0}", ex.Message); return; }
        finally
        {
            _lightBusy = false;
            BtnLightSdk.IsEnabled = true;
            BtnLightConnect.IsEnabled = true;
        }
        await ConnectAllAsync();
    }

    // ---------------- Controle ----------------

    private void BtnLightRun_Click(object? sender, RoutedEventArgs e)
    {
        if (_lightRunning) { StopLighting(true); return; }
        var sel = _lightVms.Where(v => v.Selected && v.Device.LedCount > 0).ToList();
        if (sel.Count == 0) { LightRunHint.Text = L.T("Conecte e marque pelo menos um dispositivo com LEDs."); return; }
        LightRunHint.Text = "";

        var problems = new List<string>();
        bool exclusive = LightExclusive.IsChecked == true;
        if (_cue != null && _cue.State == 6 && sel.Any(v => v.Device.Backend == _corsair))
        {
            int pr = _cue.SetLayerPriority(255);
            Diag($"iCUE · prioridade da camada 255: {(pr == -1 ? "função ausente nesta versão do SDK" : CorsairSdk.ErrorText(pr))} · modo {(exclusive ? "exclusivo" : "compartilhado")}");
        }
        _lightErrByDevice.Clear();
        foreach (var v in sel)
        {
            int err = v.Device.Backend.Acquire(v.Device, exclusive);
            Diag($"Pedido de controle de \"{v.Name}\" ({v.Device.Backend.Name}): {v.Device.Backend.ErrorText(err)}");
            if (err != 0) problems.Add($"{v.Name}: {v.Device.Backend.ErrorText(err)}");
        }
        _lightLast.Clear();
        _smoothValue = float.NaN;
        _lightRunning = true;
        BtnLightRun.Content = L.T("DEVOLVER AO ORIGINAL");
        LightRunHint.Text = problems.Count == 0
            ? L.F("Controlando {0} dispositivo(s).", sel.Count)
            : L.F("Controle ativo, mas com avisos: {0}", string.Join("; ", problems));
        _lightTimer!.Start();
    }

    private void StopLighting(bool release)
    {
        _lightTimer?.Stop();
        _lightRunning = false;
        BtnLightRun.Content = L.T("ATIVAR CONTROLE");
        LightLive.Text = "";
        if (!release) return;
        var backends = new HashSet<ILightBackend>();
        foreach (var v in _lightVms.Where(v => v.Selected))
        {
            try { v.Device.Backend.Release(v.Device); backends.Add(v.Device.Backend); } catch { }
        }
        foreach (var b in backends) { try { b.EndSession(); } catch { } }
        LightRunHint.Text = L.T("Controle devolvido: o iCUE, o OpenRGB e o Synapse reassumem as luzes.");
    }

    private void LightFx_Checked(object? sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton { IsChecked: true, Tag: string tag }) return;
        _effect = tag;
        _smoothValue = float.NaN;
        _lightLast.Clear();
    }

    private void LightColor_Changed(object? sender, RangeBaseValueChangedEventArgs? e)
    {
        if (!_ready) return;
        _lightColor = ((byte)LightR.Value, (byte)LightG.Value, (byte)LightB.Value);
        LightPreview.Background = new SolidColorBrush(Color.FromRgb(_lightColor.R, _lightColor.G, _lightColor.B));
        LightBrightText.Text = $"{LightBright.Value:0}%";
        LightSpeedText.Text = $"{LightSpeed.Value:0}";
        _lightLast.Clear();
    }

    // ---------------- Efeitos ----------------

    private static (byte, byte, byte) Hsv(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x)
        };
        return ((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    private static float? GpuTemperature()
    {
        var r = Hub.Monitor.Rows.Where(x => (x.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                                            && x.Type == SensorType.Temperature && x.RawValue is > 0).ToList();
        return (r.FirstOrDefault(x => x.Name.Contains("Core")) ?? r.FirstOrDefault())?.RawValue;
    }

    /// <summary>Valor ao vivo que dirige o efeito (temperatura ou carga), já suavizado. Null se o sensor não responde.</summary>
    private float? LiveValue()
    {
        float? raw = _effect switch
        {
            "cpu" => Hub.Monitor.CpuTemperature,
            "gpu" => GpuTemperature(),
            "load" => Hub.Monitor.CpuLoad,
            _ => null
        };
        if (raw == null) return null;
        _smoothValue = float.IsNaN(_smoothValue) ? raw.Value : _smoothValue + (raw.Value - _smoothValue) * 0.08f;
        return _smoothValue;
    }

    private void LightTick(object? sender, EventArgs e)
    {
        double t = _lightClock.Elapsed.TotalSeconds;
        double bright = LightBright.Value / 100.0;
        double speed = LightSpeed.Value;
        var (cr, cg, cb) = _lightColor;

        (byte, byte, byte)? live = null;
        if (_effect is "cpu" or "gpu" or "load")
        {
            float? v = LiveValue();
            if (v == null) { LightLive.Text = L.T("Sensor indisponível."); live = (0, 0, 40); }
            else
            {
                double hue;
                if (_effect == "load") { hue = 120 * (1 - Math.Clamp(v.Value / 100.0, 0, 1)); LightLive.Text = L.F("CPU {0:0}% de carga", v); }
                else { hue = 240 * (1 - Math.Clamp((v.Value - 35) / 50.0, 0, 1)); LightLive.Text = $"{(_effect == "cpu" ? "CPU" : "GPU")} {Units.FormatTemp(v, "0")}"; }
                live = Hsv(hue, 1, 1);
            }
        }
        else LightLive.Text = "";

        long now = Environment.TickCount64;
        foreach (var vm in _lightVms)
        {
            if (!vm.Selected || vm.Device.LedCount == 0) continue;
            var d = vm.Device;
            if (d.Backend == _corsair && (_cue == null || _cue.State != 6)) continue;

            bool have = _lightLast.TryGetValue(d.Key, out var last);
            if (have && now - last.At < d.Backend.MinIntervalMs) continue;

            var cols = new (byte, byte, byte)[d.LedCount];
            for (int i = 0; i < cols.Length; i++)
            {
                (byte R, byte G, byte B) c;
                switch (_effect)
                {
                    case "breath":
                        double k = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (0.1 * speed) * t);
                        k = 0.04 + 0.96 * k;
                        c = ((byte)(cr * k), (byte)(cg * k), (byte)(cb * k));
                        break;
                    case "rainbow":
                        c = Hsv(d.LedX[i] * 360 + t * speed * 36, 1, 1);
                        break;
                    case "cpu": case "gpu": case "load":
                        c = live ?? (0, 0, 0);
                        break;
                    case "off":
                        c = (0, 0, 0);
                        break;
                    default:
                        c = (cr, cg, cb);
                        break;
                }
                cols[i] = ((byte)(c.R * bright), (byte)(c.G * bright), (byte)(c.B * bright));
            }

            // só reenvia se mudou (ou a cada 2 s, para o fabricante não retomar as luzes)
            if (have && now - last.At < 2000 && last.Colors.AsSpan().SequenceEqual(cols)) continue;
            int err = d.Backend.Send(d, cols);
            _lightLast[d.Key] = (cols, now);
            if (!_lightErrByDevice.TryGetValue(d.Key, out int prevErr) || prevErr != err)
            {
                _lightErrByDevice[d.Key] = err;
                Diag($"Cores enviadas a \"{vm.Name}\" ({d.Backend.Name}, {cols.Length} LEDs, primeiro = {cols[0].Item1},{cols[0].Item2},{cols[0].Item3}): {d.Backend.ErrorText(err)}");
            }
            if (err != 0 && err != _lastLightError) LightRunHint.Text = $"{vm.Name}: {d.Backend.ErrorText(err)}";
            _lastLightError = err;
        }
    }
}
