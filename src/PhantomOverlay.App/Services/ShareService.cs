using System.Text.Json;
using Avalonia.Threading;
using PhantomOverlay.Share;
using PhantomOverlay.Share.Net;
using PhantomOverlay.Views;

namespace PhantomOverlay.Services;

/// <summary>Sala que este app está assistindo (uma por vez), dentro da página ou destacada numa janela.</summary>
public sealed class ShareWatch
{
    public required ShareClient Client { get; init; }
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

    /// <summary>
    /// Entra numa sala pelo endereço da rede local e mostra o vídeo na página Compartilhar tela (o erro também aparece
    /// lá). Sai da sala anterior, se houver.
    /// </summary>
    public static ShareWatch Join(string host, int port, string key, string viewerName)
    {
        var w = Begin($"{host}:{port}", L.F("Conectando em {0}...", $"{host}:{port}"));
        w.Retry = () => Join(host, port, key, viewerName);
        Run(w, () => w.Client.ConnectAsync(host, port, key, viewerName));
        return w;
    }

    private static ShareWatch Begin(string target, string status)
    {
        Leave();
        var c = new ShareClient();
        var w = new ShareWatch { Client = c, Target = target, Status = status };
        Watch = w;
        c.Closed += reason => Dispatcher.UIThread.Post(() =>
        {
            if (Watch != w) return;
            w.Status = reason;
            w.Ended = true;
            Raise();
        });
        c.Changed += () => { if (Watch == w) Raise(); };
        Hub.Navigate?.Invoke("Share");
        Raise();
        return w;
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
        };
        Hub.Navigate?.Invoke("Share");
        if (!StartHost(source, q, E("PHANTOM_SHARE_ROOM", "Sala de teste"), out var err, int.Parse(E("PHANTOM_SHARE_PORT", ShareHost.DefaultPort.ToString())),
                       Environment.GetEnvironmentVariable("PHANTOM_SHARE_KEY")))
            Console.Error.WriteLine("share-host: " + err);
        else Console.WriteLine($"share-host: {Host!.InviteCode()}");
        DevTimers(() => Host?.Stats is { } s ? JsonSerializer.Serialize<object>(new
        {
            t = DateTime.UtcNow.ToString("O"), s.Width, s.Height, s.CaptureFps, s.EncodeMs, s.Kbps, s.Encoder, s.Hardware, s.Viewers,
            s.KeyFramesForced,
            viewers = Host?.Viewers.Select(v => new { v.Name, v.Address, v.State, v.Kbps, v.RttMs, v.KeyRequests, v.KeyRequestsIgnored, v.NacksReceived, v.PacketsResent }),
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

    /// <summary>--share-join código: abre a janela de quem assiste (nome em PHANTOM_SHARE_NAME).</summary>
    public static void DevJoin(string code)
    {
        if (!ShareCode.TryParse(code, out var host, out int port, out var key, out var err))
        {
            Console.Error.WriteLine("share-join: " + err);
            return;
        }
        var w = Join(host, port, key, Environment.GetEnvironmentVariable("PHANTOM_SHARE_NAME") ?? DefaultViewerName());
        DevTimers(() => w.Client?.Stats is { } s ? JsonSerializer.Serialize<object>(new
        {
            t = DateTime.UtcNow.ToString("O"), s.Width, s.Height, s.Fps, s.Kbps, s.LatencyMs, s.StampLatencyMs, s.DecodeMs, s.RttMs, s.Lost,
            s.Decoder, s.Frames, s.Received, s.WaitingKey, s.KeyRequests, s.Freezes, s.Recoveries, s.RecoveryAvgMs, s.RecoveryMaxMs,
            s.FrozenMs, s.Dropped, s.NacksSent, s.PacketsRecovered, s.PacketsGivenUp, cpu = CpuPercent(), closed = w.Client?.CloseReason,
            route = w.Client?.Route, roster = w.Client?.Roster,
        }, DevJson) : JsonSerializer.Serialize<object>(new { closed = w.Client?.CloseReason, status = w.Status, route = w.Client?.Route }, DevJson));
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
