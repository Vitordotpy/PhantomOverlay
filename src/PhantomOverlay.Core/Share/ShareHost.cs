using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PhantomOverlay.Share.Capture;
using PhantomOverlay.Share.Codec;
using PhantomOverlay.Share.Net;
using SIPSorcery.Net;

namespace PhantomOverlay.Share;

/// <summary>
/// Quem hospeda: abre a sala (sinalização TCP, anúncio na LAN), aceita quem tem a chave, cria uma conexão WebRTC por
/// espectador e manda para todos o mesmo vídeo (uma captura e uma codificação só; cada espectador tem a sua conexão e a sua
/// criptografia). A captura e a codificação rodam numa thread própria, no ritmo do FPS escolhido, e param enquanto
/// ninguém está assistindo.
///
/// Segurança: só entra quem prova ter a chave (a primeira mensagem já vem cifrada com ela, sobre um desafio aleatório).
/// Chave errada: recusa; 5 erros em 1 minuto bloqueiam o endereço por 1 minuto. Expulsar fecha a conexão e impede o
/// mesmo app/endereço de voltar enquanto a sala existir.
/// </summary>
public sealed class ShareHost : IDisposable
{
    public const int DefaultPort = 47810;
    public const int MaxViewers = 8;

    private sealed class Viewer
    {
        public required string Id;
        public required string ClientId;
        public required string Name;
        public required string Address;
        public required IShareSignal Channel;
        /// <summary>Porta UDP local aberta no roteador para este espectador (0 = nenhuma).</summary>
        public int MappedPort;
        /// <summary>Este espectador sabe repassar o vídeo (versão nova, mandou "relay":1 nas estatísticas).</summary>
        public bool CanRelay;
        /// <summary>Assiste pelo repasse de outro espectador (não recebe vídeo direto daqui).</summary>
        public Viewer? RelayedBy;
        /// <summary>Repasse em negociação/ativo: id do repasse.</summary>
        public string? RelayId;
        public RTCPeerConnection? Pc;
        public RTCDataChannel? Dc;
        public volatile bool Watching;
        public DateTime JoinedUtc = DateTime.UtcNow;
        public long BytesSent, BytesAtTick;
        public double Kbps, RttMs;
        /// <summary>Pedidos de quadro-chave (RTCP PLI/FIR) atendidos e os ignorados pelo limite de 1 a cada 300 ms.</summary>
        public long KeyRequests, KeyRequestsIgnored, LastKeyRequestMs = long.MinValue / 2;
        public int SendErrors;
        public ShareRoute Route;
        /// <summary>Pediu as leituras de sensores (overlay), para si ou para quem ele repassa.</summary>
        public volatile bool WantsSensors;
        /// <summary>Por onde a sinalização chegou (para a tela e o log): "lan", "nostr", "manual".</summary>
        public string Via = "lan";
        public readonly CancellationTokenSource Cts = new();
    }

    private readonly object _lock = new();
    // Qualidade automática e som (#31).
    private readonly object _autoLock = new();
    private ShareAutoQuality? _auto;
    private readonly Stopwatch _autoClock = Stopwatch.StartNew();
    private Audio.IShareAudioSource? _audioSrc;
    private Audio.ShareOpusEncoder? _opus;
    private long _audioPackets;
    private readonly List<Viewer> _viewers = new();
    private readonly HashSet<string> _banned = new();
    private readonly Dictionary<string, (int Count, DateTime Since)> _failures = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private ShareCipher? _cipher;
    private Thread? _sender;
    private volatile bool _stop, _forceKey;
    private long _keyFramesForced;
    private int _statsLogTick;
    /// <summary>Intervalo mínimo entre quadros-chave pedidos por um espectador (e entre os forçados por pedidos).</summary>
    private const int KeyRequestIntervalMs = 300;
    private long _lastRequestedKeyMs = long.MinValue / 2;
    private volatile ShareSource? _pendingSource;
    private volatile ShareQuality? _pendingQuality;
    private ShareSource _source = new(ShareSourceKind.TestPattern);
    private ShareQuality _quality = new();

    // Prévia para a tela de quem hospeda: o quadro capturado reduzido (até 480 px de largura), no máximo 4 por segundo.
    // Custa uma amostragem de ~130 mil pixels a cada 250 ms; sem a tela aberta (PreviewWanted false), nada.
    private readonly object _pvLock = new();
    private byte[]? _pv;
    private int _pvW, _pvH;
    private long _pvVersion;
    private double _pvAt = double.MinValue;
    private const int PreviewMaxWidth = 480;
    private const double PreviewInterval = 0.25;

    /// <summary>A tela de quem hospeda está aberta e quer a prévia (mesmo sem ninguém assistindo).</summary>
    public volatile bool PreviewWanted;

    /// <summary>
    /// Copia a prévia mais nova (BGRA, sem folga entre linhas) se ela mudou desde <paramref name="version"/>. O delegate
    /// roda com a prévia travada: copie e solte rápido.
    /// </summary>
    public bool ReadPreview(ref long version, Action<byte[], int, int> use)
    {
        lock (_pvLock)
        {
            if (_pv == null || _pvVersion == version) return false;
            version = _pvVersion;
            use(_pv, _pvW, _pvH);
            return true;
        }
    }

    private unsafe void UpdatePreview(in BgraFrame f, double now)
    {
        if (!PreviewWanted || now - _pvAt < PreviewInterval || f.Width <= 0 || f.Height <= 0) return;
        _pvAt = now;
        int w = Math.Min(PreviewMaxWidth, f.Width), h = Math.Max(1, (int)((long)f.Height * w / f.Width));
        lock (_pvLock)
        {
            if (_pv == null || _pvW != w || _pvH != h) { _pv = new byte[w * h * 4]; _pvW = w; _pvH = h; }
            fixed (byte* dst = _pv)
            {
                uint* d = (uint*)dst;
                for (int y = 0; y < h; y++)
                {
                    uint* src = (uint*)(f.Data + (long)(y * f.Height / h) * f.Stride);
                    for (int x = 0; x < w; x++) d[y * w + x] = src[x * f.Width / w] | 0xFF000000;
                }
            }
            _pvVersion++;
        }
    }

    public bool Running { get; private set; }
    public string RoomId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
    public string RoomName { get; private set; } = "";
    public string Key { get; private set; } = "";
    public int Port { get; private set; }
    public ShareHostStats? Stats { get; private set; }
    /// <summary>Codificadores que falharam antes do escolhido (diagnóstico).</summary>
    public string? EncoderNotes { get; private set; }
    public ShareSource Source => _pendingSource ?? _source;
    public ShareQuality Quality => _pendingQuality ?? _quality;

    /// <summary>Espectadores mudaram ou o estado mudou (qualquer thread).</summary>
    public event Action? Changed;
    /// <summary>A transmissão parou sozinha (janela fechou, codificador falhou...). Mensagem traduzida; qualquer thread.</summary>
    public event Action<string>? Failed;

    /// <summary>Abre a sala. Lança exceção com mensagem traduzida se a porta não abrir.</summary>
    public void Start(ShareSource source, ShareQuality quality, string roomName, int port = DefaultPort, string? key = null, bool internet = true)
    {
        if (Running) throw new InvalidOperationException("sala já aberta");
        _source = source;
        _quality = quality.Clone();
        RoomName = roomName;
        Key = ShareCode.NormalizeKey(key) ?? ShareCode.NewKey();
        AppLog.Secret(Key);
        _cipher = new ShareCipher(Key);
        _listener = null;
        SocketException? last = null;
        // Porta padrão ou a próxima livre (outro app na mesma máquina, ou duas instâncias nos testes).
        for (int p = port; p < port + 10 && _listener == null; p++)
        {
            try
            {
                var l = new TcpListener(IPAddress.Any, p);
                l.Start();
                _listener = l;
                Port = p;
            }
            catch (SocketException ex) { last = ex; }
        }
        if (_listener == null)
        {
            AppLog.Error("Share", $"Sala: nenhuma porta TCP livre de {port} a {port + 9}: {last?.SocketErrorCode} {last?.Message}");
            throw new InvalidOperationException(L.F("Não foi possível abrir a porta {0} para a sala: {1}", port, last?.Message ?? ""));
        }
        AppLog.Info("Share", $"Sala \"{roomName}\" aberta na porta TCP {Port}{(Port != port ? $" (a {port} estava ocupada)" : "")}; " +
                             $"fonte {Describe(source)}, {quality.Describe()}; endereços {DescribeAddresses()}");
        _cts = new CancellationTokenSource();
        _stop = false;
        Running = true;
        _ = Task.Run(() => AcceptLoop(_listener, _cts.Token));
        Internet = internet;
        if (internet) _ = Task.Run(() => StartInternetAsync(_cts.Token));
        _sender = new Thread(SenderMain) { IsBackground = true, Name = "Compartilhar tela (envio)" };
        _sender.Start();
        Changed?.Invoke();
    }

    /// <summary>Dados do anúncio na rede local (sem a chave).</summary>
    public JsonObject Announcement() => new()
    {
        ["id"] = RoomId,
        ["name"] = RoomName,
        ["host"] = Environment.MachineName,
        ["port"] = Port,
        ["v"] = 2,
        // Rótulo derivado da chave: quem tem só a chave (ou o link) acha esta sala na rede local sem precisar do endereço.
        ["kt"] = ShareCode.LanTag(Key),
    };

    private static string DescribeAddresses()
    {
        var a = ShareNet.LocalAddresses().Select(x => AppLog.Ip(x.Ip) + (x.Virtual ? $" (rede virtual {x.VirtualName})" : "")).ToList();
        var ex = ShareNet.ExcludedAddresses();
        return (a.Count > 0 ? string.Join(", ", a) : "nenhum") + (ex.Count > 0 ? $"; ignorados (pontes de contêiner/VM): {string.Join(", ", ex)}" : "");
    }

    public void UpdateQuality(ShareQuality q) => _pendingQuality = q.Clone();
    public void UpdateSource(ShareSource s) => _pendingSource = s;

    public List<ShareViewerInfo> Viewers
    {
        get
        {
            lock (_lock)
                return _viewers.Select(v => new ShareViewerInfo(v.Id, v.Name, v.Address,
                    v.Watching ? "watching" : "connecting", v.JoinedUtc, v.Kbps, v.RttMs, v.KeyRequests, v.KeyRequestsIgnored,
                    v.Pc?.VideoStream?.RetransmissionMetrics?.NacksReceived ?? 0,
                    v.Pc?.VideoStream?.RetransmissionMetrics?.PacketsRetransmitted ?? 0, v.Route, v.Via, v.RelayedBy?.Name ?? "")).ToList();
        }
    }

    // ---------------- Entrada dos espectadores ----------------

    private async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                AppLog.Warn("Share", $"Sala: erro ao aceitar uma conexão TCP: {ex.SocketErrorCode} {ex.Message}");
                continue;
            }
            // Toda tentativa entra no log com o endereço de origem, antes de qualquer conferência (chave, bloqueio).
            AppLog.Info("Share", $"Tentativa de conexão TCP de {AppLog.Ip(tcp.Client.RemoteEndPoint)}");
            _ = Task.Run(() => HandleViewer(tcp, ct));
        }
    }

    private bool Blocked(string address)
    {
        lock (_lock)
        {
            if (_failures.TryGetValue(address, out var f) && f.Count >= 5 && DateTime.UtcNow - f.Since < TimeSpan.FromMinutes(1)) return true;
            if (_failures.TryGetValue(address, out f) && DateTime.UtcNow - f.Since >= TimeSpan.FromMinutes(1)) _failures.Remove(address);
            return false;
        }
    }

    private void CountFailure(string address)
    {
        lock (_lock)
        {
            var f = _failures.TryGetValue(address, out var old) && DateTime.UtcNow - old.Since < TimeSpan.FromMinutes(1) ? old : (0, DateTime.UtcNow);
            _failures[address] = (f.Item1 + 1, f.Item2);
        }
    }

    private async Task HandleViewer(TcpClient tcp, CancellationToken roomCt)
    {
        var ch = new SignalingChannel(tcp);
        Viewer? v = null;
        try
        {
            if (Blocked(ch.RemoteAddress))
            {
                AppLog.Warn("Share", $"Recusado {AppLog.Ip(ch.RemoteAddress)}: bloqueado por 1 minuto (5 tentativas com a chave errada)");
                await ch.SendAsync(Json.Msg("denied", ("reason", "blocked")), roomCt, plain: true);
                return;
            }
            using var hs = CancellationTokenSource.CreateLinkedTokenSource(roomCt);
            hs.CancelAfter(TimeSpan.FromSeconds(10));
            string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            await ch.SendAsync(new JsonObject { ["t"] = "hello", ["app"] = "PhantomOverlay", ["v"] = 1, ["room"] = RoomName, ["nonce"] = nonce },
                               hs.Token, plain: true);
            ch.StartCipher(_cipher!, isHost: true);
            JsonObject? join;
            try
            {
                join = await ch.ReceiveAsync(hs.Token);
                if (join == null)
                {
                    AppLog.Warn("Share", $"{AppLog.Ip(ch.RemoteAddress)} fechou a conexão antes de mandar a chave");
                    return;
                }
            }
            catch (OperationCanceledException) when (!roomCt.IsCancellationRequested)
            {
                AppLog.Warn("Share", $"{AppLog.Ip(ch.RemoteAddress)} não mandou a chave em 10 s (não é o PhantomOverlay ou a rede parou)");
                return;
            }
            catch (InvalidDataException ex)
            {
                AppLog.Warn("Share", $"{AppLog.Ip(ch.RemoteAddress)} mandou algo fora do protocolo antes da chave ({ex.Message})");
                return;
            }
            catch (CryptographicException)
            {
                CountFailure(ch.RemoteAddress);
                AppLog.Warn("Share", $"Chave errada de {AppLog.Ip(ch.RemoteAddress)}" + (Blocked(ch.RemoteAddress) ? "; endereço bloqueado por 1 minuto" : ""));
                await ch.SendAsync(Json.Msg("denied", ("reason", "key")), roomCt, plain: true);
                return;
            }
            if (join == null || join.Str("t") != "join" || join.Str("nonce") != nonce)
            {
                AppLog.Warn("Share", $"Entrada inválida de {AppLog.Ip(ch.RemoteAddress)} (mensagem fora do protocolo)");
                return;
            }
            string clientId = join.Str("id");
            string name = join.Str("name").Trim();
            if (name.Length == 0) name = ch.RemoteAddress;
            if (name.Length > 40) name = name[..40];
            lock (_lock)
            {
                if (_banned.Contains("id:" + clientId) || _banned.Contains("ip:" + ch.RemoteAddress)) v = null;
                else if (_viewers.Count >= MaxViewers) v = null;
                else
                {
                    v = new Viewer { Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)), ClientId = clientId, Name = name, Address = ch.RemoteAddress, Channel = ch };
                    _viewers.Add(v);
                }
            }
            if (v == null)
            {
                bool banned;
                lock (_lock) banned = _banned.Contains("id:" + clientId) || _banned.Contains("ip:" + ch.RemoteAddress);
                AppLog.Warn("Share", banned ? $"Recusado \"{name}\" ({AppLog.Ip(ch.RemoteAddress)}): foi expulso desta sala"
                                            : $"Recusado \"{name}\" ({AppLog.Ip(ch.RemoteAddress)}): sala cheia ({MaxViewers})");
                await ch.SendAsync(Json.Msg("denied", ("reason", banned ? "kicked" : "full")), roomCt);
                return;
            }
            AppLog.Info("Share", $"Espectador \"{v.Name}\" ({AppLog.Ip(v.Address)}) entrou [{v.Id}]");
            Changed?.Invoke();
            await ch.SendAsync(Json.Msg("welcome", ("id", v.Id), ("room", RoomName), ("host", Environment.MachineName)), roomCt);
            await RunPeer(v, roomCt);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or InvalidDataException)
        {
            if (v != null) AppLog.Info("Share", $"{Who(v, ch.RemoteAddress)} desconectou ({ex.GetType().Name}: {ex.Message})");
            else if (ex is not OperationCanceledException)
                AppLog.Warn("Share", $"{AppLog.Ip(ch.RemoteAddress)} caiu antes de mandar a chave ({ex.GetType().Name}: {ex.Message})");
        }
        catch (Exception ex) { AppLog.Error("Share", $"Erro com {Who(v, ch.RemoteAddress)}", ex); }
        finally
        {
            if (v != null) Remove(v);
            ch.Dispose();
        }
    }

    /// <summary>Eventos comuns da conexão de um espectador (estado, caminho escolhido, pedidos de quadro-chave).</summary>
    private void SetupPeer(Viewer v, RTCPeerConnection pc, List<JsonObject>? collect)
    {
        v.Pc = pc;
        pc.onicecandidate += c =>
        {
            if (c == null || !ShareNet.CandidateAllowed(c.candidate)) return;
            var msg = ShareRtc.Candidate(c);
            if (collect != null) { lock (collect) collect.Add(msg); }
            else _ = SafeSend(v, msg);
        };
        pc.onconnectionstatechange += s =>
        {
            AppLog.Info("Share", $"WebRTC \"{v.Name}\": {s}");
            if (s == RTCPeerConnectionState.connected)
            {
                if (ShareRtc.SelectedPair(pc) is { } pair)
                {
                    if (v.Route == ShareRoute.Unknown) v.Route = ShareRtc.Route(pair.Local, pair.Remote);
                    if (v.Address.Length == 0) v.Address = pair.Remote.address ?? "";
                    AppLog.Info("Share", $"\"{v.Name}\" conectou ({ShareRoutes.Id(v.Route)}, sinalização {v.Via}): {ShareRtc.Describe(pair.Local, pair.Remote)}");
                }
                v.Watching = true; _forceKey = true; Changed?.Invoke(); BroadcastRoster();
            }
            else if (s is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
            {
                if (s == RTCPeerConnectionState.failed && !v.Watching)
                    AppLog.Warn("Share", $"\"{v.Name}\": o vídeo não achou caminho (ICE falhou; sinalização {v.Via}, rede deste PC: {Nat?.Kind ?? "?"})");
                // Pela internet, quem não conectou direto ainda pode pedir um repasse: a sinalização continua aberta.
                if (s == RTCPeerConnectionState.failed && !v.Watching && v.Via == "nostr" && ShareConfig.Current().AllowRelay) return;
                if (v.RelayedBy != null) return;
                v.Cts.Cancel();
            }
        };
        pc.oniceconnectionstatechange += s => AppLog.Info("Share", $"ICE \"{v.Name}\": {s}");
        // Recuperação de perdas: quem assiste pede um quadro-chave por RTCP (PLI, ou FIR de outros clientes).
        pc.OnReceiveReport += (_, media, report) =>
        {
            if (media != SDPMediaTypesEnum.video || report?.FeedbackMessages == null) return;
            foreach (var fb in report.FeedbackMessages)
                if (fb?.Header.PacketType == RTCPReportTypesEnum.PSFB &&
                    fb.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
                {
                    RequestKey(v);
                    break;
                }
        };
    }

    private void UseDataChannel(Viewer v, RTCDataChannel dc)
    {
        v.Dc = dc;
        dc.onmessage += (_, _, data) => OnControl(v, data);
        dc.onopen += () => BroadcastRoster(force: true);
        if (dc.readyState == RTCDataChannelState.open) BroadcastRoster(force: true);
    }

    /// <summary>Rede local (TCP): quem hospeda faz a oferta (protocolo da fase 1, compatível com a v0.30).</summary>
    private async Task RunPeer(Viewer v, CancellationToken roomCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(roomCt, v.Cts.Token);
        var ct = linked.Token;
        var pc = ShareRtc.Create(sender: true);
        SetupPeer(v, pc, null);
        UseDataChannel(v, await pc.createDataChannel("ctl"));

        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);
        await v.Channel.SendAsync(Json.Msg("offer", ("sdp", ShareNet.FilterSdp(offer.sdp))), ct);
        await SignalLoop(v, pc, ct);
    }

    private async Task SignalLoop(Viewer v, RTCPeerConnection pc, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var m = await v.Channel.ReceiveAsync(ct);
            if (m == null) break;
            switch (m.Str("t"))
            {
                case "answer":
                    var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = ShareNet.FilterSdp(m.Str("sdp")) });
                    if (r != SetDescriptionResultEnum.OK)
                    {
                        AppLog.Error("Share", $"Resposta WebRTC de \"{v.Name}\" recusada: {r}");
                        throw new InvalidDataException($"answer: {r}");
                    }
                    break;
                case "ice":
                    ShareRtc.AddCandidate(pc, m);
                    break;
                case "bye":
                    AppLog.Info("Share", $"\"{v.Name}\" saiu da sala");
                    return;
                case "relay-ask":
                    StartRelay(v);
                    break;
                case "relay-answer":
                case "relay-ice":
                    if (v.RelayId is { } rid && FindRelayer(v) is { } relayer)
                    {
                        m["rid"] = rid;
                        m.Remove("s"); m.Remove("ts");
                        SendControl(relayer, m);
                    }
                    break;
            }
        }
    }

    // ---------------- Repasse (#30) ----------------

    // Repasses em negociação ou ativos: id → (quem repassa, quem recebe).
    private readonly Dictionary<string, (Viewer Relayer, Viewer Target)> _relays = new();
    public const int MaxRelaysPerViewer = 2;

    private Viewer? FindRelayer(Viewer target)
    {
        lock (_lock) return target.RelayId != null && _relays.TryGetValue(target.RelayId, out var r) ? r.Relayer : null;
    }

    /// <summary>
    /// Quem não conectou direto pede um repasse: escolhe um espectador que assiste direto, sabe repassar e ainda tem
    /// vaga, e passa a negociação entre os dois (o vídeo vai de um para o outro, com a criptografia da conexão deles).
    /// </summary>
    private void StartRelay(Viewer target)
    {
        if (!ShareConfig.Current().AllowRelay)
        {
            AppLog.Info("Share", $"\"{target.Name}\" pediu repasse, mas a sala não permite");
            _ = SafeSend(target, Json.Msg("relay-none", ("reason", "off")));
            return;
        }
        Viewer? relayer;
        string rid = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        lock (_lock)
        {
            relayer = _viewers
                .Where(x => x != target && x.Watching && x.RelayedBy == null && x.CanRelay && x.Dc?.readyState == RTCDataChannelState.open
                            && _relays.Values.Count(r => r.Relayer == x) < MaxRelaysPerViewer)
                .OrderBy(x => _relays.Values.Count(r => r.Relayer == x)).ThenBy(x => x.RttMs).FirstOrDefault();
            if (relayer != null)
            {
                if (target.RelayId != null) _relays.Remove(target.RelayId);
                target.RelayId = rid;
                _relays[rid] = (relayer, target);
            }
        }
        if (relayer == null)
        {
            AppLog.Info("Share", $"\"{target.Name}\" pediu repasse, mas nenhum espectador pode repassar agora");
            _ = SafeSend(target, Json.Msg("relay-none", ("reason", "nobody")));
            return;
        }
        AppLog.Info("Share", $"Repasse {rid}: \"{relayer.Name}\" vai repassar o vídeo para \"{target.Name}\"");
        SendControl(relayer, Json.Msg("relay-open", ("rid", rid), ("name", target.Name)));
    }

    /// <summary>Mensagens do repasse vindas de quem repassa (canal de dados), levadas a quem recebe.</summary>
    private void OnRelayControl(Viewer relayer, JsonObject m)
    {
        string rid = m.Str("rid");
        Viewer? target;
        lock (_lock) target = _relays.TryGetValue(rid, out var r) && r.Relayer == relayer ? r.Target : null;
        if (target == null) return;
        switch (m.Str("t"))
        {
            case "relay-offer":
            case "relay-ice":
                m.Remove("rid");
                if (m.Str("t") == "relay-offer") m["by"] = relayer.Name;
                _ = SafeSend(target, m);
                break;
            case "relay-up":
                target.RelayedBy = relayer;
                target.Route = ShareRoute.Relayed;
                target.Watching = true;
                AppLog.Info("Share", $"\"{target.Name}\" assiste pelo repasse de \"{relayer.Name}\" (repasse {rid}): {m.Str("pair")}");
                Changed?.Invoke();
                BroadcastRoster();
                break;
            case "relay-down":
                AppLog.Info("Share", $"Repasse {rid} para \"{target.Name}\" terminou: {m.Str("reason")}");
                if (target.RelayedBy == relayer) { try { target.Cts.Cancel(); } catch { } }
                break;
        }
    }

    /// <summary>Fecha os repasses em que o espectador repassa ou recebe.</summary>
    private void EndRelays(Viewer v)
    {
        List<(string Rid, Viewer Relayer, Viewer Target)> gone;
        lock (_lock)
        {
            gone = _relays.Where(kv => kv.Value.Relayer == v || kv.Value.Target == v).Select(kv => (kv.Key, kv.Value.Relayer, kv.Value.Target)).ToList();
            foreach (var g in gone) _relays.Remove(g.Rid);
        }
        foreach (var (rid, relayer, target) in gone)
        {
            if (relayer != v) SendControl(relayer, Json.Msg("relay-close", ("rid", rid)));
            if (target != v && target.RelayedBy == relayer)
            {
                // Quem recebia perdeu quem repassava: avisa e libera a vaga (pode entrar de novo e pedir outro).
                _ = SafeSend(target, Json.Msg("bye", ("reason", "relay")));
                try { target.Cts.Cancel(); } catch { }
            }
        }
    }

    // ---------------- Pela internet (#29): Nostr e troca manual ----------------

    private static readonly bool ForceMap = Environment.GetEnvironmentVariable("PHANTOM_SHARE_FORCE_MAP") == "1";
    private NostrHostSignaling? _nostr;
    private PortMapper? _mapper;

    /// <summary>A sala também aceita entrada pela internet (relays do Nostr).</summary>
    public bool Internet { get; private set; }
    /// <summary>Rede de quem hospeda (STUN, roteador, CGNAT); null enquanto descobre.</summary>
    public ShareNatInfo? Nat { get; private set; }
    /// <summary>Relays do Nostr ouvindo a sala / total.</summary>
    public (int Listening, int Total) Relays => _nostr is { } n ? (n.Listening, n.Total) : (0, 0);
    /// <summary>A procura de relays terminou (com ou sem sucesso).</summary>
    public bool RelaysReady { get; private set; }

    private async Task StartInternetAsync(CancellationToken ct)
    {
        try
        {
            var nostr = new NostrHostSignaling(Key, _cipher!);
            _nostr = nostr;
            nostr.Joined += (session, join) => _ = Task.Run(() => HandleSignaled(session, join, "nostr", null, ct));
            nostr.Changed += () => Changed?.Invoke();
            var tRelays = nostr.StartAsync();
            var tStun = StunProbe.ProbeAsync(ct);
            var tMap = PortMapper.DiscoverAsync(ct);
            int listening = await tRelays;
            RelaysReady = true;
            AppLog.Info("Share", listening > 0
                ? $"Sala pela internet: {listening} de {nostr.Total} relays do Nostr ouvindo ({nostr.Describe()})"
                : $"Sala pela internet: nenhum relay do Nostr respondeu ({nostr.Describe()}); só a troca manual de códigos");
            Changed?.Invoke();
            var (a, b) = await tStun;
            var mapper = await tMap;
            if (ct.IsCancellationRequested) { mapper?.Dispose(); return; }
            _mapper = mapper;
            string? routerExt = mapper?.ExternalIp?.ToString();
            bool cgnat = routerExt != null && a != null && routerExt != a.Address.ToString() &&
                         IPAddress.TryParse(routerExt, out var rip) && (ShareNet.IsCgnat(rip) || ShareNet.IsPrivate(rip));
            Nat = new ShareNatInfo(a?.Address.ToString(), a != null && b != null ? a.Port == b.Port : null, routerExt, mapper?.Method, cgnat);
            AppLog.Info("Share", $"Rede deste PC: IP público {AppLog.Ip(Nat.PublicIp)} pelo STUN" +
                                 (a != null && b != null ? $" (porta {(a.Port == b.Port ? "igual" : "diferente")} para dois servidores: NAT {(a.Port == b.Port ? "cone, bom para conexão direta" : "simétrico")})" : "") +
                                 $"; roteador {(mapper != null ? $"abre portas por {mapper.Method}, IP de fora {AppLog.Ip(routerExt)}" : "não abre portas (UPnP/NAT-PMP/PCP)")}" +
                                 (cgnat ? "; CGNAT: o IP de fora do roteador não é o público (a operadora divide o IP)" : ""));
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Error("Share", "Sala pela internet: erro ao preparar", ex); RelaysReady = true; Changed?.Invoke(); }
    }

    /// <summary>
    /// Espectador pela internet: a sinalização (Nostr ou troca manual) já provou a chave (a mensagem abriu com ela).
    /// Quem assiste faz a oferta (com a entrada, para gastar uma ida e volta a menos pelos relays) e quem hospeda responde.
    /// <paramref name="manual"/> junta os candidatos na resposta (não há canal depois do código).
    /// </summary>
    private async Task HandleSignaled(IShareSignal sig, JsonObject join, string via, List<JsonObject>? manual, CancellationToken roomCt)
    {
        Viewer? v = null;
        try
        {
            string clientId = join.Str("id");
            string name = join.Str("name").Trim();
            if (name.Length == 0) name = L.T("Espectador");
            if (name.Length > 40) name = name[..40];
            bool banned = false;
            lock (_lock)
            {
                banned = _banned.Contains("id:" + clientId);
                if (!banned && _viewers.Count < MaxViewers)
                {
                    v = new Viewer { Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)), ClientId = clientId, Name = name, Address = "", Channel = sig, Via = via };
                    _viewers.Add(v);
                }
            }
            if (v == null)
            {
                AppLog.Warn("Share", banned ? $"Recusado \"{name}\" (pela internet, {via}): foi expulso desta sala" : $"Recusado \"{name}\" ({via}): sala cheia ({MaxViewers})");
                await sig.SendAsync(Json.Msg("denied", ("reason", banned ? "kicked" : "full")), roomCt);
                return;
            }
            AppLog.Info("Share", $"Espectador \"{v.Name}\" pediu para entrar pela internet ({via}) [{v.Id}]");
            Changed?.Invoke();

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(roomCt, v.Cts.Token);
            var ct = linked.Token;
            // Porta fixa para poder abrir no roteador; sem roteador que abra, qualquer uma.
            // Com CGNAT a porta aberta no roteador só é alcançável de dentro da operadora: não abre (PHANTOM_SHARE_FORCE_MAP=1
            // abre mesmo assim, para testar no roteador de verdade).
            bool canMap = _mapper != null && (ForceMap || Nat is { Cgnat: false } && _mapper.ExternalIp is { } eip && ShareNet.IsPublic(eip));
            int port = canMap ? ShareRtc.FreeUdpPort(DefaultPort + 1) : 0;
            var pc = ShareRtc.Create(sender: true, internet: true, bindPort: port);
            var gathered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pc.onicegatheringstatechange += st => { if (st == RTCIceGatheringState.complete) gathered.TrySetResult(); };
            SetupPeer(v, pc, manual);
            pc.ondatachannel += dc => UseDataChannel(v, dc);

            var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = ShareNet.FilterSdp(join.Str("sdp")) });
            if (r != SetDescriptionResultEnum.OK) throw new InvalidDataException($"offer: {r}");
            if (join["cands"] is JsonArray cands)
                foreach (var c in cands.OfType<JsonObject>()) ShareRtc.AddCandidate(pc, c);
            var answer = pc.createAnswer(null);
            await pc.setLocalDescription(answer);

            Task<IPEndPoint?> mapTask = Task.FromResult<IPEndPoint?>(null);
            if (canMap)
            {
                int local = pc.GetRtpChannel().RTPPort;
                v.MappedPort = local;
                mapTask = _mapper!.MapUdpAsync(local, ct);
            }
            var welcome = Json.Msg("welcome", ("id", v.Id), ("room", RoomName), ("host", Environment.MachineName),
                                   ("sdp", ShareNet.FilterSdp(answer.sdp)), ("nat", Nat?.Kind ?? "unknown"),
                                   ("relay", manual == null && ShareConfig.Current().AllowRelay));
            if (manual != null)
            {
                // Troca manual: espera juntar os candidatos (rede local, STUN, porta aberta) antes de montar o código.
                await Task.WhenAny(gathered.Task, Task.Delay(5000, ct));
                if (await mapTask is { } ext && ShareRtc.MappedCandidate(ext, v.MappedPort) is var mc && ShareNet.CandidateAllowed(mc.Str("candidate")))
                    lock (manual) manual.Add(mc);
                lock (manual) welcome["cands"] = new JsonArray(manual.Select(x => (JsonNode)x.DeepClone()).ToArray());
                await sig.SendAsync(welcome, ct);
            }
            else
            {
                await sig.SendAsync(welcome, ct);
                if (await mapTask is { } ext && ShareRtc.MappedCandidate(ext, v.MappedPort) is var mc && ShareNet.CandidateAllowed(mc.Str("candidate")))
                    await SafeSend(v, mc);
            }
            // Sem vídeo em pouco tempo (o outro lado sumiu, ou nunca colou o código), a vaga é liberada.
            _ = Task.Delay(TimeSpan.FromSeconds(manual != null ? 180 : 45), ct).ContinueWith(_ =>
            {
                if (!v.Watching && !ct.IsCancellationRequested)
                {
                    AppLog.Warn("Share", $"\"{v.Name}\" não conectou o vídeo a tempo ({via}); vaga liberada");
                    try { v.Cts.Cancel(); } catch { }
                }
            }, TaskScheduler.Default);
            await SignalLoop(v, pc, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidDataException)
        {
            if (v != null && ex is not OperationCanceledException) AppLog.Info("Share", $"\"{v.Name}\" ({via}) desconectou ({ex.GetType().Name}: {ex.Message})");
        }
        catch (Exception ex)
        {
            AppLog.Error("Share", $"Erro com \"{v?.Name}\" ({via})", ex);
            try { await sig.SendAsync(Json.Msg("denied", ("reason", "error")), CancellationToken.None); } catch { }
        }
        finally
        {
            if (v != null)
            {
                // Pela troca manual o canal fica aberto até a conexão acabar.
                if (manual != null) { try { await Task.Delay(Timeout.Infinite, v.Cts.Token); } catch { } }
                Remove(v);
            }
            sig.Dispose();
        }
    }

    /// <summary>
    /// Troca manual (nenhum relay respondeu): recebe o código de pedido de quem quer assistir e devolve o código de resposta.
    /// Lança <see cref="ShareJoinException"/> com a mensagem traduzida se o código não for desta sala.
    /// </summary>
    public async Task<string> AnswerManualAsync(string requestCode)
    {
        if (!Running || _cipher == null) throw new InvalidOperationException(L.T("Abra a sala primeiro."));
        var join = ShareManualCode.Unpack(requestCode, _cipher, fromHost: false);
        if (join == null || join.Str("t") != "join")
            throw new ShareJoinException(ShareJoinFailure.WrongKey, L.T("Esse código de pedido não é desta sala (ou veio incompleto)."));
        var sig = new ManualSignal();
        var collect = new List<JsonObject>();
        _ = Task.Run(() => HandleSignaled(sig, join, "manual", collect, _cts!.Token));
        for (int i = 0; i < 200; i++)
        {
            JsonObject? reply;
            lock (sig.Sent) reply = sig.Sent.FirstOrDefault(m => m.Str("t") is "welcome" or "denied");
            if (reply != null) return ShareManualCode.Pack(reply, _cipher, fromHost: true);
            await Task.Delay(50);
        }
        throw new InvalidOperationException(L.T("A resposta não ficou pronta a tempo."));
    }

    private static string Who(Viewer? v, string address) => v != null ? $"\"{v.Name}\" ({AppLog.Ip(address)})" : AppLog.Ip(address);

    private static string Describe(ShareSource s) => s.Kind switch
    {
        ShareSourceKind.Window => "janela",
        ShareSourceKind.Screen => $"monitor {s.Monitor + 1}",
        _ => "padrão de teste",
    };

    private void OnControl(Viewer v, byte[] data)
    {
        JsonObject? m;
        try { m = JsonNode.Parse(data) as JsonObject; } catch { return; }
        if (m == null) return;
        switch (m.Str("t"))
        {
            case "key":
                RequestKey(v);
                break;
            case "ping":
                SendControl(v, Json.Msg("pong", ("c", m.Long("c")), ("h", ShareCaptures.NowUs())));
                break;
            case "relay-offer":
            case "relay-ice":
            case "relay-up":
            case "relay-down":
                OnRelayControl(v, m);
                break;
            case "sensors":
                bool want = m["on"]?.GetValue<int>() == 1;
                if (want != v.WantsSensors) AppLog.Info("Share", $"\"{v.Name}\" {(want ? "ligou" : "desligou")} o overlay de sensores");
                v.WantsSensors = want;
                if (want) SendSensors();
                break;
            case "stats":
                v.RttMs = m["rtt"]?.GetValue<double>() ?? 0;
                v.CanRelay = m["relay"]?.GetValue<int>() == 1;
                // Perda na chegada e atraso (versões novas): a qualidade automática olha o pior espectador direto.
                if (v.RelayedBy == null && m["loss"] is { } lossN)
                {
                    double loss = lossN.GetValue<double>(), lat = m["lat"]?.GetValue<double>() ?? double.NaN;
                    lock (_autoLock) _auto?.Report(v.Id, v.Name, loss, lat < 0 ? double.NaN : lat, _autoClock.Elapsed.TotalSeconds);
                }
                // Quem assiste sabe melhor por onde chegou (ex.: pela porta que este PC abriu no roteador).
                if (ShareRoutes.Parse(m.Str("route")) is var r and not ShareRoute.Unknown && r != v.Route)
                {
                    AppLog.Info("Share", $"\"{v.Name}\": caminho do vídeo {ShareRoutes.Id(r)}");
                    v.Route = r;
                    Changed?.Invoke();
                }
                break;
        }
    }

    /// <summary>
    /// Pedido de quadro-chave de um espectador: no máximo um a cada 300 ms por espectador. A codificação é uma só para
    /// todos (uma por espectador custaria uma sessão de NVENC/CPU por pessoa), então o IDR chega a todos; pedidos de
    /// vários espectadores dentro da mesma janela de 300 ms viram um IDR só.
    /// </summary>
    private void RequestKey(Viewer v)
    {
        long now = Environment.TickCount64;
        lock (v)
        {
            if (now - v.LastKeyRequestMs < KeyRequestIntervalMs) { v.KeyRequestsIgnored++; return; }
            v.LastKeyRequestMs = now;
            v.KeyRequests++;
            // Os primeiros de cada espectador, depois um a cada 20 (perda contínua daria uma linha a cada 300 ms).
            if (v.KeyRequests <= 3 || v.KeyRequests % 20 == 0)
                AppLog.Info("Share", $"\"{v.Name}\" pediu quadro-chave (PLI nº {v.KeyRequests}, {v.KeyRequestsIgnored} ignorados pelo limite de 300 ms)");
        }
        if (now - Interlocked.Read(ref _lastRequestedKeyMs) < KeyRequestIntervalMs) return;
        Interlocked.Exchange(ref _lastRequestedKeyMs, now);
        _forceKey = true;
    }

    private static void SendControl(Viewer v, JsonObject m)
    {
        try
        {
            if (v.Dc?.readyState == RTCDataChannelState.open) v.Dc.send(m.ToJsonString());
        }
        catch { }
    }

    private static async Task SafeSend(Viewer v, JsonObject m)
    {
        try { await v.Channel.SendAsync(m, CancellationToken.None); } catch { }
    }

    private void Remove(Viewer v)
    {
        bool removed;
        lock (_lock) removed = _viewers.Remove(v);
        if (v.MappedPort != 0 && _mapper is { } mp) { int port = v.MappedPort; v.MappedPort = 0; _ = mp.UnmapAsync(port); }
        EndRelays(v);
        lock (_autoLock) _auto?.Forget(v.Id);
        v.Watching = false;
        try { v.Cts.Cancel(); } catch { }
        try { v.Pc?.close(); } catch { }
        try { v.Channel.Dispose(); } catch { }
        if (removed) { Changed?.Invoke(); BroadcastRoster(); }
    }

    private string _rosterSig = "";

    /// <summary>
    /// Manda a quem assiste a lista de quem está na sala (só os nomes) e o nome do host, pelo canal de dados, quando muda
    /// (ou para todos de novo, quando o canal de alguém acaba de abrir). Versões antigas ignoram a mensagem.
    /// </summary>
    private void BroadcastRoster(bool force = false)
    {
        List<Viewer> vs;
        lock (_lock) vs = _viewers.ToList();
        var names = vs.Where(x => x.Watching).Select(x => x.Name).ToList();
        string sig = string.Join("\n", names);
        lock (_lock)
        {
            if (!force && sig == _rosterSig) return;
            _rosterSig = sig;
        }
        var msg = Json.Msg("viewers", ("host", Environment.MachineName), ("room", RoomName),
                           ("list", new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray())));
        foreach (var v in vs) SendControl(v, msg);
    }

    /// <summary>Expulsa e não deixa voltar (mesmo app ou endereço) enquanto a sala existir.</summary>
    public void Kick(string viewerId)
    {
        Viewer? v;
        lock (_lock)
        {
            v = _viewers.FirstOrDefault(x => x.Id == viewerId);
            if (v == null) return;
            if (!string.IsNullOrEmpty(v.ClientId)) _banned.Add("id:" + v.ClientId);
            _banned.Add("ip:" + v.Address);
        }
        AppLog.Info("Share", $"Expulso \"{v.Name}\" ({AppLog.Ip(v.Address)}); não volta enquanto a sala existir");
        SendControl(v, Json.Msg("bye", ("reason", "kicked")));
        _ = Task.Run(async () =>
        {
            try { await v.Channel.SendAsync(Json.Msg("bye", ("reason", "kicked")), CancellationToken.None); } catch { }
            await Task.Delay(200);
            Remove(v);
        });
    }

    // ---------------- Captura, codificação e envio ----------------

    private void SenderMain()
    {
        int ro = -1;
        if (OperatingSystem.IsWindows())
        {
            try { ro = Upscale.WinGpu.Native.RoInitialize(1); } catch { }
            try { Upscale.WinGpu.Native.timeBeginPeriod(1); } catch { }
        }
        IShareCapture? cap = null;
        IH264Encoder? enc = null;
        int encW = 0, encH = 0, encFps = 0, srcW = 0, srcH = 0;
        string? failure = null;
        var clock = Stopwatch.StartNew();
        double next = 0;
        int frames = 0, statFrames = 0;
        long statBytes = 0;
        double encodeSum = 0;
        double statAt = clock.Elapsed.TotalSeconds;
        try
        {
            while (!_stop)
            {
                if (_pendingSource is { } ns)
                {
                    _pendingSource = null;
                    _source = ns;
                    cap?.Dispose();
                    cap = null;
                    _forceKey = true;
                }
                if (_pendingQuality is { } nq)
                {
                    _pendingQuality = null;
                    _quality = nq;
                    lock (_autoLock) _auto = null;
                    enc?.Dispose();
                    enc = null;
                }
                ShareQuality eq;
                lock (_autoLock)
                {
                    if (_quality.Auto) { _auto ??= new ShareAutoQuality(_quality); eq = _auto.Apply(_quality); }
                    else { _auto = null; eq = _quality; }
                }
                bool anyone;
                lock (_lock) anyone = _viewers.Any(v => v.Watching);
                double now = clock.Elapsed.TotalSeconds;
                if (now - statAt >= 1)
                {
                    bool changed = false;
                    string? why = null;
                    lock (_autoLock)
                        if (_auto != null && anyone && _auto.Evaluate(_autoClock.Elapsed.TotalSeconds)) { changed = true; why = _auto.Reason; eq = _auto.Apply(_quality); }
                    if (changed)
                    {
                        // Só a taxa mudou: o NVENC troca sem reabrir (sem buraco no vídeo); o resto reabre o codificador.
                        bool live = enc != null && eq.Fps == encFps && srcW > 0 && eq.OutputSize(srcW, srcH) == (encW, encH) && enc.TrySetBitrate(eq.BitrateKbps);
                        AppLog.Info("Share", $"Qualidade automática: {eq.BitrateKbps} kbit/s, até {(eq.MaxHeight <= 0 ? "a fonte" : eq.MaxHeight + "p")}, {eq.Fps} FPS ({why})" +
                                             (live ? ", sem reabrir o codificador" : ""));
                        if (!live)
                        {
                            enc?.Dispose();
                            enc = null;
                        }
                    }
                    UpdateAudio(anyone);
                    SendSensors();
                    PublishStats(now - statAt, statFrames, statBytes, encodeSum, enc, encW, encH);
                    statAt = now; statFrames = 0; statBytes = 0; encodeSum = 0;
                }
                if (!anyone)
                {
                    // Ninguém assistindo: não codifica nada; só a prévia, se a tela de quem hospeda estiver aberta.
                    if (PreviewWanted && now - _pvAt >= PreviewInterval)
                    {
                        cap ??= ShareCaptures.Open(_source);
                        if (cap.Grab(out var idle)) UpdatePreview(idle, now);
                    }
                    Thread.Sleep(50);
                    next = clock.Elapsed.TotalSeconds;
                    continue;
                }

                cap ??= ShareCaptures.Open(_source);
                int fps = Math.Clamp(eq.Fps, 1, 120);
                if (cap.Grab(out var frame))
                {
                    UpdatePreview(frame, now);
                    (srcW, srcH) = (frame.Width, frame.Height);
                    var (w, h) = eq.OutputSize(frame.Width, frame.Height);
                    if (enc == null || w != encW || h != encH || fps != encFps)
                    {
                        enc?.Dispose();
                        enc = null;
                        var fails = new List<string>();
                        enc = H264Encoders.Open(_quality.Encoder, w, h, fps, Math.Clamp(eq.BitrateKbps, ShareAutoQuality.MinKbps, 100_000), fails, allowDownload: true);
                        EncoderNotes = fails.Count > 0 ? string.Join("; ", fails) : null;
                        AppLog.Info("Share", $"Codificador {enc.Id}{(enc.Hardware ? " (placa de vídeo)" : " (processador)")} para {w}x{h} a {fps} FPS, " +
                                             $"{eq.BitrateKbps} kbit/s; pedido: {_quality.Encoder}" +
                                             (fails.Count > 0 ? $"; antes falharam: {EncoderNotes}" : ""));
                        (encW, encH, encFps) = (w, h, fps);
                        _forceKey = true;
                        Changed?.Invoke();
                    }
                    bool key = _forceKey;
                    _forceKey = false;
                    if (key) Interlocked.Increment(ref _keyFramesForced);
                    uint rtpTs = (uint)(frame.CaptureUnixUs * 9 / 100);
                    double t0 = clock.Elapsed.TotalMilliseconds;
                    enc.Encode(frame, key, (au, isKey) =>
                    {
                        statBytes += au.Length;
                        List<Viewer> targets;
                        lock (_lock) targets = _viewers.Where(x => x.Watching && x.RelayedBy == null).ToList();
                        foreach (var v in targets)
                        {
                            try
                            {
                                v.Pc!.SendVideoAt(rtpTs, au);
                                v.BytesSent += au.Length;
                            }
                            catch (Exception ex)
                            {
                                if (Interlocked.Increment(ref v.SendErrors) <= 3) AppLog.Warn("Share", $"Envio para \"{v.Name}\" falhou: {ex.Message}");
                            }
                        }
                    });
                    encodeSum += clock.Elapsed.TotalMilliseconds - t0;
                    frames++;
                    statFrames++;
                }
                // Ritmo: um quadro a cada 1/fps; atrasou mais de um quadro, recomeça a contagem (sem rajada).
                next += 1.0 / fps;
                double wait = next - clock.Elapsed.TotalSeconds;
                if (wait < -1.0 / fps) next = clock.Elapsed.TotalSeconds;
                else if (wait > 0) SleepPrecise(wait, clock);
            }
        }
        catch (ShareCaptureGone ex)
        {
            failure = ex.Message;
            AppLog.Warn("Share", "Captura terminou: " + ex.Message);
        }
        catch (Exception ex)
        {
            failure = ex is InvalidOperationException ? ex.Message : L.F("A transmissão parou por um erro: {0}", ex.Message);
            AppLog.Error("Share", "A transmissão parou (captura/codificação)", ex);
        }
        finally
        {
            UpdateAudio(false);
            try { enc?.Dispose(); } catch { }
            try { cap?.Dispose(); } catch { }
            if (OperatingSystem.IsWindows())
            {
                try { Upscale.WinGpu.Native.timeEndPeriod(1); } catch { }
                if (ro >= 0) try { Upscale.WinGpu.Native.RoUninitialize(); } catch { }
            }
        }
        if (failure != null && !_stop)
        {
            try { Failed?.Invoke(failure); } catch { }
        }
    }

    private static void SleepPrecise(double seconds, Stopwatch clock)
    {
        double until = clock.Elapsed.TotalSeconds + seconds;
        if (seconds > 0.002) Thread.Sleep((int)((seconds - 0.0015) * 1000));
        while (clock.Elapsed.TotalSeconds < until) Thread.SpinWait(200);
    }

    // ---------------- Som e sensores (#31) ----------------

    /// <summary>Liga a captura do som quando alguém assiste (e a opção está ligada); desliga quando ninguém assiste.</summary>
    private void UpdateAudio(bool anyone)
    {
        bool want = anyone && _quality.Audio && !_stop;
        if (want && _audioSrc == null)
        {
            try
            {
                var src = Audio.ShareAudioSources.Open();
                _opus = new Audio.ShareOpusEncoder();
                src.Frame += OnAudioFrame;
                src.Start();
                _audioSrc = src;
                AppLog.Info("Share", "Som: capturando " + src.Describe() + ", Opus 48 kHz estéreo a 128 kbit/s");
            }
            catch (Exception ex)
            {
                AppLog.Warn("Share", "Som: a captura não abriu, a sala segue só com vídeo: " + ex.Message);
                _quality.Audio = false; // não tenta de novo a cada segundo
            }
        }
        else if (!want && _audioSrc is { } old)
        {
            _audioSrc = null;
            old.Frame -= OnAudioFrame;
            old.Dispose();
            AppLog.Info("Share", $"Som: captura parada ({Interlocked.Read(ref _audioPackets)} pacotes enviados)");
        }
    }

    private void OnAudioFrame(short[] pcm, long captureUs)
    {
        var opus = _opus;
        if (opus == null) return;
        byte[] pkt;
        try { pkt = opus.Encode(pcm); } catch (Exception ex) { AppLog.Warn("Share", "Som: Opus falhou: " + ex.Message); return; }
        uint ts = Audio.ShareAudioFormat.RtpTs(captureUs);
        List<Viewer> targets;
        lock (_lock) targets = _viewers.Where(x => x.Watching && x.RelayedBy == null).ToList();
        foreach (var v in targets)
        {
            try { v.Pc!.SendAudioAt(ts, Audio.ShareAudioFormat.FrameSamples, pkt); } catch { }
        }
        Interlocked.Increment(ref _audioPackets);
    }

    /// <summary>Leituras do PC para quem ligou o overlay de sensores (uma vez por segundo).</summary>
    private void SendSensors()
    {
        if (ShareConfig.Sensors is not { } read) return;
        List<Viewer> targets;
        lock (_lock) targets = _viewers.Where(x => x.Watching && x.WantsSensors && x.Dc != null).ToList();
        if (targets.Count == 0) return;
        JsonObject m;
        try
        {
            var arr = new JsonArray();
            foreach (var (k, val) in read()) arr.Add(new JsonArray(k, val));
            m = Json.Msg("sensors", ("v", arr), ("at", ShareCaptures.NowUs()));
        }
        catch (Exception ex) { AppLog.Warn("Share", "Sensores: leitura falhou: " + ex.Message); return; }
        foreach (var v in targets) SendControl(v, m);
    }

    private void PublishStats(double secs, int frames, long bytes, double encodeSum, IH264Encoder? enc, int w, int h)
    {
        List<Viewer> vs;
        lock (_lock) vs = _viewers.ToList();
        foreach (var v in vs)
        {
            long b = v.BytesSent;
            v.Kbps = (b - v.BytesAtTick) * 8 / 1000.0 / secs;
            v.BytesAtTick = b;
        }
        int autoKbps;
        string? autoWhy, autoKind, autoWho;
        double autoVal;
        lock (_autoLock) { autoKbps = _auto?.TargetKbps ?? 0; autoWhy = _auto?.Reason; autoKind = _auto?.ReasonKind; autoWho = _auto?.ReasonViewer; autoVal = _auto?.ReasonValue ?? 0; }
        Stats = new ShareHostStats(w, h, frames / secs, frames > 0 ? encodeSum / frames : 0, bytes * 8 / 1000.0 / secs,
            enc?.Id ?? "", enc?.Hardware ?? false, vs.Count(v => v.Watching), Interlocked.Read(ref _keyFramesForced),
            autoKbps, autoWhy, _audioSrc?.Describe(), autoKind, autoWho, autoVal);
        if (Stats.Viewers > 0 && ++_statsLogTick % 10 == 0)
        {
            var s = Stats;
            AppLog.Info("Share", $"Envio: {s.Width}x{s.Height} {s.CaptureFps:F0} FPS, {s.Kbps / 1000:F1} Mbit/s, codificação {s.EncodeMs:F1} ms ({s.Encoder}), " +
                                 $"{s.KeyFramesForced} quadros-chave forçados");
            foreach (var i in Viewers.Where(x => x.State == "watching"))
                AppLog.Info("Share", $"  \"{i.Name}\": {i.Kbps / 1000:F1} Mbit/s, ida e volta {i.RttMs:F0} ms, PLI {i.KeyRequests} " +
                                     $"(+{i.KeyRequestsIgnored} ignorados), NACK {i.NacksReceived}, pacotes reenviados {i.PacketsResent}");
        }
        Changed?.Invoke();
    }

    // ---------------- Fim ----------------

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        _stop = true;
        List<Viewer> vs;
        lock (_lock) vs = _viewers.ToList();
        foreach (var v in vs)
        {
            SendControl(v, Json.Msg("bye", ("reason", "stopped")));
            try { v.Channel.SendAsync(Json.Msg("bye", ("reason", "stopped")), CancellationToken.None).Wait(300); } catch { }
            Remove(v);
        }
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _nostr?.Dispose(); } catch { }
        _nostr = null;
        // Fecha no roteador tudo o que esta sala abriu (cada espectador já fecha o seu ao sair).
        try { _mapper?.Dispose(); } catch { }
        _mapper = null;
        Nat = null;
        RelaysReady = false;
        _sender?.Join(TimeSpan.FromSeconds(3));
        _sender = null;
        _cipher?.Dispose();
        _cipher = null;
        Stats = null;
        lock (_lock) { _banned.Clear(); _failures.Clear(); }
        AppLog.Info("Share", $"Sala \"{RoomName}\" encerrada ({Interlocked.Read(ref _keyFramesForced)} quadros-chave forçados)");
        Changed?.Invoke();
    }

    public void Dispose() => Stop();

    /// <summary>Código de convite com o endereço mais provável desta máquina na rede local.</summary>
    public string InviteCode(string? address = null) =>
        ShareCode.Format(address ?? LanDiscovery.LocalAddresses().FirstOrDefault() ?? "127.0.0.1", Port, Key);

    /// <summary>Convite da fase 2: link com a chave, o endereço na rede local e o nome da sala.</summary>
    public ShareInvite Invite(string? address = null) =>
        new(Key, address ?? LanDiscovery.LocalAddresses().FirstOrDefault(), Port, RoomName);

    internal static string Describe(string state) => state == "watching" ? L.T("assistindo") : L.T("conectando");

    // Para o Trace: nada de chave no log.
    public override string ToString() => $"Sala {RoomName} porta {Port} ({_viewers.Count} espectadores)";
}
