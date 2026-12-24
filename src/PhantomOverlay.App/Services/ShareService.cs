using System.Text.Json;
using Avalonia.Threading;
using PhantomOverlay.Share;
using PhantomOverlay.Share.Net;
using PhantomOverlay.Views;

namespace PhantomOverlay.Services;

/// <summary>Sala que este app está assistindo (uma por vez), dentro da página ou destacada numa janela.</summary>
public sealed class ShareWatch
{
    public ShareClient Client { get; internal set; } = null!;
    /// <summary>O que foi pedido (endereço ou nome da sala), para o título enquanto conecta.</summary>
    public required string Target { get; init; }
    /// <summary>Mensagem no meio do vídeo: conectando, erro ou o motivo do fim; vazia com o vídeo na tela.</summary>
    public string Status { get; internal set; } = "";
    /// <summary>A entrada falhou ou a sala terminou: a vista mostra o motivo e o botão de voltar.</summary>
    public bool Ended { get; internal set; }
    public ShareJoinFailure? Failure { get; internal set; }
    /// <summary>Tenta entrar de novo do mesmo jeito (botão TENTAR DE NOVO).</summary>
    public Action? Retry { get; internal set; }
    public string Title => !string.IsNullOrEmpty(Client.RoomName) ? Client.RoomName : Target;
    /// <summary>Troca manual: código de pedido para mandar a quem hospeda (null = não é troca manual ou ainda montando).</summary>
    public string? ManualRequest { get; internal set; }
    /// <summary>Troca manual: esperando o código de resposta.</summary>
    public bool AwaitingAnswer { get; internal set; }
    /// <summary>Chave da sala (para oferecer a troca manual depois de uma falha). Nunca vai para o log.</summary>
    internal string Key { get; init; } = "";
    internal string ViewerName { get; init; } = "";
}

/// <summary>
/// Dono do compartilhamento de tela no app: a sala aberta (ShareHost), a procura de salas na rede (LanDiscovery) e a sala
/// que se está assistindo (<see cref="Watch"/>), mostrada na própria página ou destacada numa janela. A transmissão
/// continua quando se navega para outra página. Eventos das threads de rede e de vídeo chegam aqui e saem na thread da
/// interface por <see cref="StateChanged"/>.
/// </summary>
public static class ShareService
{
    private static LanDiscovery? _discovery;

    static ShareService()
    {
        // Ajustes avançados (TURN, repasse) vêm do perfil. Testes: PHANTOM_SHARE_TURN_URL/_USER/_PASS usam esse servidor
        // TURN e PHANTOM_SHARE_NO_RELAY=1 desliga o repasse (sem gravar no perfil).
        ShareConfig.Current = () =>
        {
            var s = Hub.Settings.ScreenShare;
            string? E(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : null;
            if (E("PHANTOM_SHARE_TURN_URL") is null && E("PHANTOM_SHARE_NO_RELAY") is null) return s;
            return new ShareSettings
            {
                TurnMode = E("PHANTOM_SHARE_TURN_URL") != null ? "custom" : s.TurnMode,
                TurnUrl = E("PHANTOM_SHARE_TURN_URL") ?? s.TurnUrl, TurnUser = E("PHANTOM_SHARE_TURN_USER") ?? s.TurnUser,
                TurnPassword = E("PHANTOM_SHARE_TURN_PASS") ?? s.TurnPassword, AllowRelay = E("PHANTOM_SHARE_NO_RELAY") == null && s.AllowRelay,
            };
        };
        // Overlay de sensores (#31): a sala lê a última leitura feita aqui na thread da interface (os sensores do app
        // andam nela, uma vez por segundo); a thread do vídeo só pega a lista pronta.
        ShareConfig.Sensors = () => _sensorSnapshot;
        Hub.Tick += () => { if (Hosting) _sensorSnapshot = ReadSensors(); };
    }

    private static IReadOnlyList<KeyValuePair<string, string>> _sensorSnapshot = Array.Empty<KeyValuePair<string, string>>();

    private static IReadOnlyList<KeyValuePair<string, string>> ReadSensors()
    {
        var list = new List<KeyValuePair<string, string>>();
        var inv = System.Globalization.CultureInfo.CurrentCulture;
        void Add(string k, string v) => list.Add(new(k, v));
        string Pair(float? temp, float? load) => string.Join(" · ", new[]
        {
            temp is float t ? Units.FormatTemp(t) : null,
            load is float l ? l.ToString("0", inv) + " %" : null,
        }.Where(x => x != null));
        try
        {
            if (Hub.Frames.Running && Hub.Frames.GetForegroundStats() is { HasFps: true } f)
                Add("FPS", f.Fps.ToString("0", inv) + (f.Low1Fps > 0 ? " · 1% " + f.Low1Fps.ToString("0", inv) : ""));
        }
        catch { }
        try
        {
            if (Pair(Hub.Monitor.CpuTemperature, Hub.Monitor.CpuLoad) is { Length: > 0 } cpu) Add("CPU", cpu);
            if (Pair(Hub.MainGpuTemp(), Hub.MainGpuLoad()) is { Length: > 0 } gpu) Add("GPU", gpu);
            var ram = Hub.Monitor.Rows.FirstOrDefault(r => r.HardwareType == LibreHardwareMonitor.Hardware.HardwareType.Memory &&
                                                          r.Type == LibreHardwareMonitor.Hardware.SensorType.Load && r.Name == "Memory")?.RawValue;
            if (ram is float rv) Add("RAM", rv.ToString("0", inv) + " %");
        }
        catch { }
        return list;
    }

    /// <summary>Quem assiste: overlay de sensores ligado (vale para esta sala e as próximas).</summary>
    public static bool SensorsOn { get; private set; }
    public static bool AudioMuted { get; private set; }
    public static double AudioVolume { get; private set; } = 1;

    public static void SetSensors(bool on)
    {
        SensorsOn = on;
        if (Watch?.Client is { } c) c.SensorsOn = on;
    }

    public static void SetAudio(bool muted, double volume)
    {
        AudioMuted = muted;
        AudioVolume = volume;
        if (Watch?.Client is { } c) { c.Muted = muted; c.Volume = volume; }
    }

    public static ShareHost? Host { get; private set; }
    public static bool Hosting => Host?.Running == true;
    /// <summary>Último erro da sala (traduzido); null depois de abrir com sucesso.</summary>
    public static string? LastError { get; private set; }
    /// <summary>Resultado da regra do firewall do Windows (null no Linux ou antes de tentar).</summary>
    public static string? FirewallNote { get; private set; }
    /// <summary>Sala que se está assistindo (null = nenhuma).</summary>
    public static ShareWatch? Watch { get; private set; }
    /// <summary>Janela destacada com o vídeo (null = o vídeo está na página).</summary>
    public static ShareViewerWindow? Detached { get; private set; }

    /// <summary>Sala abriu/fechou, espectadores mudaram, salas da rede mudaram (thread da interface).</summary>
    public static event Action? StateChanged;

    private static void Raise() => Dispatcher.UIThread.Post(() => StateChanged?.Invoke());

    // ---------------- Procurar salas ----------------

    public static List<ShareRoomInfo> Rooms => _discovery?.Rooms ?? new();

    /// <summary>Começa a escutar os anúncios da rede (uma vez). Erro de porta fica em <paramref name="error"/>.</summary>
    public static bool StartBrowsing(out string? error)
    {
        error = null;
        EnsureFirewall();
        try
        {
            if (_discovery == null)
            {
                _discovery = new LanDiscovery();
                _discovery.Changed += Raise;
            }
            _discovery.Start();
            return true;
        }
        catch (Exception ex)
        {
            error = L.F("A procura de salas na rede não começou: {0}", ex.Message);
            return false;
        }
    }

    private static void EnsureFirewall()
    {
        if (!OperatingSystem.IsWindows() || FirewallNote != null) return;
        FirewallNote = ShareFirewall.Ensure(out var detail) switch
        {
            ShareFirewall.Result.Created => L.T("Liberado no firewall do Windows para redes privadas."),
            ShareFirewall.Result.AlreadyAllowed => L.T("Liberado no firewall do Windows para redes privadas."),
            ShareFirewall.Result.Failed => L.F("Não deu para liberar no firewall do Windows ({0}): se o Windows perguntar, permita em redes privadas.", detail ?? "?"),
            _ => null,
        };
        if (FirewallNote != null) AppLog.Info("Share", "Firewall: " + FirewallNote);
    }

    // ---------------- Hospedar ----------------

    public static bool StartHost(ShareSource source, ShareQuality quality, string roomName, out string? error, int port = ShareHost.DefaultPort, string? key = null)
    {
        error = null;
        StopHost();
        var host = new ShareHost();
        host.Changed += Raise;
        host.Failed += msg => Dispatcher.UIThread.Post(() =>
        {
            AppLog.Error("Share", "A transmissão parou: " + msg);
            LastError = msg;
            StopHost();
            Hub.AddEvent("MonitorShare", L.T("Compartilhar tela"), msg);
        });
        try
        {
            host.Start(source, quality, roomName, port, key);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = error;
            Raise();
            return false;
        }
        Host = host;
        LastError = null;
        if (StartBrowsing(out var be))
        {
            _discovery!.OwnRoomId = host.RoomId;
            _discovery.Start(host.Announcement);
        }
        else error = be;
        Raise();
        return true;
    }

    public static void StopHost()
    {
        var h = Host;
        if (h == null) return;
        Host = null;
        _discovery?.StopAnnouncing();
        // Fecha as conexões fora da thread da interface (cada uma espera o recado de saída por um instante).
        Task.Run(h.Stop).Wait(4000);
        Raise();
    }

    // ---------------- Assistir ----------------

    /// <summary>Entra pelo código antigo (endereço:porta/chave): rede local primeiro, internet se ninguém responder.</summary>
    public static ShareWatch Join(string host, int port, string key, string viewerName) =>
        JoinInvite(new ShareInvite(key, host, port), viewerName);

    /// <summary>Teste: PHANTOM_SHARE_NO_LAN=1 pula a rede local e vai direto pela internet.</summary>
    private static readonly bool NoLan = Environment.GetEnvironmentVariable("PHANTOM_SHARE_NO_LAN") == "1";

    /// <summary>
    /// Entra pelo convite (#29) e mostra o vídeo na página Compartilhar tela (o erro também aparece lá):
    /// 1. rede local: pelo endereço do convite ou pela sala anunciada na rede com o rótulo desta chave;
    /// 2. internet: relays do Nostr (só com a chave), se a rede local não respondeu ou não há endereço.
    /// Chave recusada, expulso ou sala cheia param na hora. Sai da sala anterior, se houver.
    /// </summary>
    public static ShareWatch JoinInvite(ShareInvite inv, string viewerName)
    {
        var w = Begin(inv.RoomName is { Length: > 0 } n ? n : inv.LanHost != null ? $"{inv.LanHost}:{inv.LanPort}" : L.T("sala do convite"),
                      L.T("Procurando a sala..."), inv.Key, viewerName);
        w.Retry = () => JoinInvite(inv, viewerName);
        Run(w, async () =>
        {
            string? host = inv.LanHost;
            int port = inv.LanPort;
            string tag = ShareCode.LanTag(inv.Key);
            // A sala anunciada na rede com esta chave vale mais que o endereço do convite (o IP pode ter mudado).
            if (!NoLan && StartBrowsing(out _))
            {
                for (int i = 0; i < 8 && !Rooms.Any(r => r.KeyTag == tag); i++)
                {
                    await Task.Delay(150);
                }
                if (Rooms.FirstOrDefault(r => r.KeyTag == tag) is { } seen) { host = seen.Address; port = seen.Port; }
            }
            string? lanError = null;
            if (!NoLan && host != null)
            {
                SetStatus(w, L.F("Conectando em {0} (rede local)...", $"{host}:{port}"));
                try
                {
                    await w.Client.ConnectAsync(host, port, inv.Key, viewerName);
                    return;
                }
                catch (ShareJoinException ex) when (ex.Kind is ShareJoinFailure.Denied) { throw; }
                catch (Exception ex)
                {
                    if (Watch != w) return;
                    AppLog.Info("Share", $"Assistir: a rede local não deu ({ex.Message}); tentando pela internet");
                    lanError = ex.Message;
                    NewClient(w);
                }
            }
            SetStatus(w, L.T("Procurando a sala pela internet (relays do Nostr)..."));
            try { await w.Client.ConnectInternetAsync(inv.Key, viewerName, inv.RoomName); }
            catch (Exception ex) when (lanError != null)
            {
                // As duas tentativas falharam: mostra as duas (a da rede local costuma explicar mais).
                throw new ShareJoinException((ex as ShareJoinException)?.Kind ?? ShareJoinFailure.Other,
                    L.F("Na rede local: {0}", lanError) + "\n" + L.F("Pela internet: {0}", ex.Message), ex);
            }
        });
        return w;
    }

    /// <summary>
    /// Troca manual de códigos (nenhum relay respondeu): passo 1, monta o código de pedido. A vista mostra o código e o
    /// campo para a resposta.
    /// </summary>
    public static ShareWatch StartManual(string key, string viewerName)
    {
        var w = Begin(L.T("troca manual"), L.T("Montando o código de pedido..."), key, viewerName);
        w.Retry = () => StartManual(key, viewerName);
        _ = Task.Run(async () =>
        {
            try
            {
                string code = await w.Client.CreateManualRequestAsync(key, viewerName);
                Dispatcher.UIThread.Post(() =>
                {
                    if (Watch != w) return;
                    w.ManualRequest = code;
                    w.AwaitingAnswer = true;
                    w.Status = L.T("Mande o código de pedido para quem hospeda e cole aqui o código de resposta.");
                    Raise();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Watch != w) return;
                    w.Status = ex.Message; w.Ended = true; w.Failure = ShareJoinFailure.Other; Raise();
                });
            }
        });
        return w;
    }

    /// <summary>Troca manual, passo 2: cola o código de resposta de quem hospeda.</summary>
    public static bool SubmitManualAnswer(string code, out string? error)
    {
        error = null;
        if (Watch is not { AwaitingAnswer: true } w) return false;
        if (!ShareManualCode.LooksLikeAnswer(code))
        {
            error = L.T("Cole o código de resposta (começa com PO-RESPOSTA-).");
            return false;
        }
        w.AwaitingAnswer = false;
        w.Status = L.T("Conectando pela troca manual...");
        Run(w, () => w.Client.AcceptManualAnswerAsync(code));
        Raise();
        return true;
    }

    /// <summary>Abre um link phantomoverlay:// (vindo do sistema ou de outra instância).</summary>
    public static void OpenLink(string link)
    {
        if (!ShareInvite.TryParse(link, out var inv, out var err))
        {
            AppLog.Warn("Share", "Link do convite inválido: " + err);
            Hub.Navigate?.Invoke("Share");
            Hub.AddEvent("MonitorShare", L.T("Compartilhar tela"), err ?? "");
            return;
        }
        if (Watch is { Ended: false } cur && cur.Key == inv.Key)
        {
            AppLog.Info("Share", "Link do convite da sala que já está aberta: só mostrando");
            Hub.Navigate?.Invoke("Share");
            return;
        }
        AppLog.Info("Share", "Abrindo o link do convite" + (inv.RoomName is { Length: > 0 } n ? $" da sala \"{n}\"" : ""));
        JoinInvite(inv, SavedViewerName ?? DefaultViewerName());
    }

    /// <summary>Nome que a pessoa escolheu na página (a página atualiza; o link usa).</summary>
    public static string? SavedViewerName { get; set; }

    private static void SetStatus(ShareWatch w, string status) => Dispatcher.UIThread.Post(() =>
    {
        if (Watch != w || w.Ended) return;
        w.Status = status;
        Raise();
    });

    private static ShareWatch Begin(string target, string status, string key = "", string viewerName = "")
    {
        Leave();
        var w = new ShareWatch { Client = new ShareClient(), Target = target, Status = status, Key = key, ViewerName = viewerName };
        Watch = w;
        Hook(w);
        Hub.Navigate?.Invoke("Share");
        Raise();
        return w;
    }

    private static void Hook(ShareWatch w)
    {
        var c = w.Client;
        c.SensorsOn = SensorsOn;
        c.Muted = AudioMuted;
        c.Volume = AudioVolume;
        c.Closed += reason => Dispatcher.UIThread.Post(() =>
        {
            if (Watch != w || w.Client != c) return;
            w.Status = reason;
            w.Ended = true;
            Raise();
        });
        c.Changed += () => { if (Watch == w && w.Client == c) Raise(); };
    }

    /// <summary>Troca o cliente da sala por um novo (o anterior falhou e já foi descartado).</summary>
    private static void NewClient(ShareWatch w)
    {
        w.Client = new ShareClient();
        Hook(w);
        Raise();
    }

    private static async void Run(ShareWatch w, Func<Task> connect)
    {
        try
        {
            await connect();
            if (Watch != w) return;
            w.Status = L.T("Conectado. Esperando o primeiro quadro...");
        }
        catch (Exception ex)
        {
            if (Watch != w) return;
            w.Status = ex.Message;
            w.Ended = true;
            w.Failure = (ex as ShareJoinException)?.Kind ?? ShareJoinFailure.Other;
        }
        Raise();
    }

    /// <summary>Sai da sala que está assistindo (fecha a janela destacada, se houver).</summary>
    public static void Leave()
    {
        var w = Watch;
        if (w == null) return;
        Watch = null;
        var d = Detached;
        Detached = null;
        if (d != null) { d.Video.Attach(null); try { d.Close(); } catch { } }
        Task.Run(w.Client.Dispose);
        Raise();
    }

    /// <summary>Destaca o vídeo numa janela própria; fechar a janela devolve para a página.</summary>
    public static void Detach()
    {
        if (Watch is not { } w || Detached != null) return;
        var win = new ShareViewerWindow(w.Title);
        Detached = win;
        win.Video.Attach(w.Client);
        win.Video.Status = w.Status;
        // O aviso "esperando o primeiro quadro" sai quando o vídeo chega na janela.
        win.Video.FirstFrame += Raise;
        win.Closed += (_, _) =>
        {
            win.Video.Attach(null);
            if (Detached == win) { Detached = null; Raise(); }
        };
        win.Show();
        Raise();
    }

    public static string DefaultViewerName()
    {
        string user = Environment.UserName;
        return string.IsNullOrWhiteSpace(user) ? Environment.MachineName : $"{user} ({Environment.MachineName})";
    }

    public static void Shutdown()
    {
        Leave();
        StopHost();
        _discovery?.Dispose();
        _discovery = null;
    }

    // ---------------- Testes (linha de comando) ----------------

    /// <summary>
    /// --share-host: abre a sala ao iniciar, com a fonte e a qualidade das variáveis PHANTOM_SHARE_SOURCE (screen:N,
    /// window:XID em hexa, pattern), PHANTOM_SHARE_RES (720/1080/0), PHANTOM_SHARE_FPS, PHANTOM_SHARE_KBPS,
    /// PHANTOM_SHARE_ENCODER, PHANTOM_SHARE_KEY, PHANTOM_SHARE_PORT. PHANTOM_SHARE_STATS=arquivo grava uma linha JSON por
    /// segundo; PHANTOM_SHARE_KICK_AT=s expulsa o primeiro espectador nesse segundo; PHANTOM_SHARE_EXIT=s fecha o app.
    /// </summary>
    public static void DevHost()
    {
        string E(string n, string d) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : d;
        var src = E("PHANTOM_SHARE_SOURCE", "pattern");
        ShareSource source = src.StartsWith("screen:") ? new ShareSource(ShareSourceKind.Screen, int.Parse(src[7..]))
            : src.StartsWith("window:") ? new ShareSource(ShareSourceKind.Window, 0, (nint)Convert.ToInt64(src[7..], 16), src)
            : new ShareSource(ShareSourceKind.TestPattern);
        var q = new ShareQuality
        {
            MaxHeight = int.Parse(E("PHANTOM_SHARE_RES", "1080")),
            Fps = int.Parse(E("PHANTOM_SHARE_FPS", "60")),
            BitrateKbps = int.Parse(E("PHANTOM_SHARE_KBPS", "12000")),
            Encoder = E("PHANTOM_SHARE_ENCODER", "auto"),
            Audio = E("PHANTOM_SHARE_AUDIO", "1") == "1",
            Auto = E("PHANTOM_SHARE_AUTO", "1") == "1",
        };
        Hub.Navigate?.Invoke("Share");
        if (!StartHost(source, q, E("PHANTOM_SHARE_ROOM", "Sala de teste"), out var err, int.Parse(E("PHANTOM_SHARE_PORT", ShareHost.DefaultPort.ToString())),
                       Environment.GetEnvironmentVariable("PHANTOM_SHARE_KEY")))
            Console.Error.WriteLine("share-host: " + err);
        else
        {
            Console.WriteLine($"share-host: {Host!.InviteCode()}");
            Console.WriteLine($"share-host-link: {Host.Invite().Link}");
        }
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_MANUAL_DIR") is { Length: > 0 } mdir && Host != null)
            _ = Task.Run(async () =>
            {
                string req = Path.Combine(mdir, "pedido.txt");
                while (!File.Exists(req)) await Task.Delay(200);
                await Task.Delay(200);
                try
                {
                    string ans = await Host!.AnswerManualAsync(File.ReadAllText(req));
                    File.WriteAllText(Path.Combine(mdir, "resposta.txt"), ans);
                    Console.WriteLine($"share-host: resposta manual com {ans.Length} caracteres");
                }
                catch (Exception ex) { Console.Error.WriteLine("share-host manual: " + ex.Message); }
            });
        DevTimers(() => Host?.Stats is { } s ? JsonSerializer.Serialize<object>(new
        {
            t = DateTime.UtcNow.ToString("O"), s.Width, s.Height, s.CaptureFps, s.EncodeMs, s.Kbps, s.Encoder, s.Hardware, s.Viewers,
            s.KeyFramesForced, s.AutoKbps, s.AutoReason, audio = s.Audio,
            viewers = Host?.Viewers.Select(v => new { v.Name, v.Address, v.State, v.Kbps, v.RttMs, v.KeyRequests, v.KeyRequestsIgnored, v.NacksReceived, v.PacketsResent, route = ShareRoutes.Id(v.Route), v.Via, v.RelayedBy }),
            relays = Host?.Relays.Listening, nat = Host?.Nat?.Kind,
            cpu = CpuPercent(),
        }, DevJson) : null);
        // PHANTOM_SHARE_HOST_SHOT=arquivo.png e PHANTOM_SHARE_HOST_SHOT_AT=s: salva a janela principal (na tela da sala).
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_HOST_SHOT") is { Length: > 0 } shot &&
            double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_HOST_SHOT_AT") ?? "10", System.Globalization.CultureInfo.InvariantCulture, out double shotAt))
            DispatcherTimer.RunOnce(() => DevShotMainWindow(shot), TimeSpan.FromSeconds(shotAt));
        if (double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_KICK_AT"), System.Globalization.CultureInfo.InvariantCulture, out double kickAt))
            DispatcherTimer.RunOnce(() =>
            {
                var v = Host?.Viewers.FirstOrDefault();
                Console.WriteLine($"share-host: expulsando {v?.Name}");
                if (v != null) Host!.Kick(v.Id);
            }, TimeSpan.FromSeconds(kickAt));
    }

    /// <summary>Teste: salva a janela principal num PNG (erro em arquivo.err.txt).</summary>
    public static void DevShotMainWindow(string path)
    {
        try
        {
            var main = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (main == null) return;
            using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)main.Bounds.Width, (int)main.Bounds.Height));
            rtb.Render(main);
            rtb.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
        catch (Exception ex) { File.WriteAllText(path + ".err.txt", ex.ToString()); }
    }

    /// <summary>
    /// --share-join código: entra pela página (nome em PHANTOM_SHARE_NAME). Aceita o link novo, o código antigo ou só a
    /// chave. PHANTOM_SHARE_MANUAL_DIR=pasta faz a troca manual por arquivos (pedido.txt/resposta.txt) com um
    /// --share-host que tenha a mesma variável.
    /// </summary>
    public static void DevJoin(string code)
    {
        if (!ShareInvite.TryParse(code, out var inv, out var err))
        {
            Console.Error.WriteLine("share-join: " + err);
            return;
        }
        string name = Environment.GetEnvironmentVariable("PHANTOM_SHARE_NAME") ?? DefaultViewerName();
        // PHANTOM_SHARE_SENSORS=1 liga o overlay de sensores; PHANTOM_SHARE_VOLUME=0..100 e PHANTOM_SHARE_MUTE=1, o som.
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_SENSORS") == "1") SensorsOn = true;
        if (int.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_VOLUME"), out int vol)) AudioVolume = Math.Clamp(vol, 0, 100) / 100.0;
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_MUTE") == "1") AudioMuted = true;
        ShareWatch w;
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_MANUAL_DIR") is { Length: > 0 } dir)
        {
            w = StartManual(inv.Key, name);
            _ = Task.Run(async () =>
            {
                while (w.ManualRequest == null && !w.Ended) await Task.Delay(100);
                if (w.ManualRequest == null) return;
                File.WriteAllText(Path.Combine(dir, "pedido.txt"), w.ManualRequest);
                string ans = Path.Combine(dir, "resposta.txt");
                while (!File.Exists(ans)) await Task.Delay(200);
                await Task.Delay(200);
                string text = File.ReadAllText(ans);
                Dispatcher.UIThread.Post(() => SubmitManualAnswer(text, out _));
            });
        }
        else w = JoinInvite(inv, name);
        // PHANTOM_SHARE_JOIN_SHOT=arquivo.png e PHANTOM_SHARE_JOIN_SHOT_AT=s: salva a janela nesse segundo (sem esperar o vídeo).
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_JOIN_SHOT") is { Length: > 0 } shot &&
            double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_JOIN_SHOT_AT") ?? "10", System.Globalization.CultureInfo.InvariantCulture, out double shotAt))
            DispatcherTimer.RunOnce(() => DevShotMainWindow(shot), TimeSpan.FromSeconds(shotAt));
        DevTimers(() => w.Client?.Stats is { } s ? JsonSerializer.Serialize<object>(new
        {
            t = DateTime.UtcNow.ToString("O"), s.Width, s.Height, s.Fps, s.Kbps, s.LatencyMs, s.StampLatencyMs, s.DecodeMs, s.RttMs, s.Lost,
            s.Decoder, s.Frames, s.Received, s.WaitingKey, s.KeyRequests, s.Freezes, s.Recoveries, s.RecoveryAvgMs, s.RecoveryMaxMs,
            s.FrozenMs, s.Dropped, s.NacksSent, s.PacketsRecovered, s.PacketsGivenUp, cpu = CpuPercent(), closed = w.Client?.CloseReason,
            route = w.Client?.Route, via = w.Client?.Via, roster = w.Client?.Roster, relayedBy = w.Client?.RelayedBy, relayingTo = w.Client?.RelayingTo,
            audioPackets = w.Client?.AudioPackets, audioLatencyMs = w.Client?.AudioLatencyMs, avSyncMs = w.Client?.AvSyncMs, toneOnsetMs = w.Client?.ToneOnsetMs,
            sensors = w.Client?.Sensors?.Select(x => x.Key + "=" + x.Value),
        }, DevJson) : JsonSerializer.Serialize<object>(new { closed = w.Client?.CloseReason, status = w.Status, failure = w.Failure?.ToString(), via = w.Client?.Via }, DevJson));
    }

    // Sem carimbo de tempo (captura de tela de verdade), o atraso medido por ele é NaN, que o JSON padrão recusa.
    private static readonly JsonSerializerOptions DevJson = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private static TimeSpan _cpuLast;
    private static DateTime _cpuAt;

    /// <summary>CPU do processo desde a última chamada, em % de um núcleo.</summary>
    private static double CpuPercent()
    {
        var p = System.Diagnostics.Process.GetCurrentProcess();
        var now = DateTime.UtcNow;
        var cpu = p.TotalProcessorTime;
        double r = _cpuAt == default ? 0 : (cpu - _cpuLast).TotalSeconds / Math.Max(0.001, (now - _cpuAt).TotalSeconds) * 100;
        _cpuLast = cpu;
        _cpuAt = now;
        return Math.Round(r, 1);
    }

    private static void DevTimers(Func<string?> line)
    {
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_STATS") is { Length: > 0 } file)
        {
            var t = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
            t.Tick += (_, _) =>
            {
                try { if (line() is { } l) File.AppendAllText(file, l + "\n"); } catch { }
            };
            t.Start();
        }
        if (double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_EXIT"), System.Globalization.CultureInfo.InvariantCulture, out double exit))
            DispatcherTimer.RunOnce(() => (Avalonia.Application.Current as App)?.Exit(), TimeSpan.FromSeconds(exit), DispatcherPriority.Normal);
    }
}
