using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PhantomOverlay.Share.Capture;
using PhantomOverlay.Share.Codec;
using PhantomOverlay.Share.Net;
using SIPSorcery.Net;

namespace PhantomOverlay.Share;

/// <summary>
/// Quem assiste: conecta na sala (sinalização TCP cifrada com a chave), responde à oferta WebRTC, recebe o H.264 e
/// decodifica numa thread própria, entregando cada quadro em BGRA para a janela. Mede FPS, taxa, perdas e o atraso
/// (relógio do host estimado por ping no canal de dados; o carimbo de tempo do padrão de teste, se houver, dá o atraso
/// exato no mesmo PC).
/// Perdas: um quadro com buraco (número de sequência RTP pulado, pedaço de NAL faltando) ou que o decodificador recusa
/// não vai para a tela; tudo é descartado até o próximo quadro-chave, pedido ao host por RTCP PLI (no máximo um a cada
/// 300 ms, repetido enquanto não chega). Enquanto isso a janela continua mostrando o último quadro bom.
/// </summary>
public sealed class ShareClient : IDisposable
{
    public delegate void FrameHandler(nint bgra, int stride, int width, int height);

    private IShareSignal? _ch;
    private ShareCipher? _cipher;
    private RTCPeerConnection? _pc;
    private RTCDataChannel? _dc;
    private readonly CancellationTokenSource _cts = new();
    private readonly BlockingCollection<(byte[] Data, uint Ts, long ArrivalUs)> _queue = new(new ConcurrentQueue<(byte[], uint, long)>(), 120);
    private Thread? _decoder;
    private volatile bool _closed;
    private string? _closeReason;

    // Estado da recepção
    private volatile bool _needKey = true;
    private long _keyAskedAt;
    private readonly H264Depacketizer _depack = new();
    private readonly List<H264Depacketizer.Frame> _assembled = new();
    private readonly RtpNackBuffer _nack;
    private readonly LossyRelay? _relay;
    private uint _remoteSsrc;

    // Recuperação de perdas (acumulado desde a conexão)
    private long _keyRequests, _freezes, _recoveries;
    private double _recoverySumMs, _recoveryMaxMs, _frozenMs;
    private long _freezeStartUs; // 0 = sem congelamento em curso

    /// <summary>
    /// Só para testes: PHANTOM_SHARE_DROP=5 faz o vídeo passar por um repasse UDP local que perde 5% dos pacotes RTP antes
    /// do SRTP (como uma rede ruim), para medir a recuperação sem precisar de uma rede ruim. PHANTOM_SHARE_NACK=0 desliga
    /// o pedido de reenvio (para comparar só com o PLI).
    /// </summary>
    private static readonly double DropPercent =
        double.TryParse(Environment.GetEnvironmentVariable("PHANTOM_SHARE_DROP"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double d) ? Math.Clamp(d, 0, 100) : 0;

    public ShareClient()
    {
        _nack = new RtpNackBuffer(Environment.GetEnvironmentVariable("PHANTOM_SHARE_NACK") != "0", () => _rttMs, Deliver, SendNack);
        if (DropPercent > 0 || DropPlan.Count > 0) _relay = new LossyRelay(DropPercent);
        if (DropPlan.Count > 0 && _relay is { } lr)
            _ = Task.Run(async () =>
            {
                // PHANTOM_SHARE_DROP_PLAN="10:8,35:0": a partir do segundo 10, perde 8%; a partir do 35, nada (teste da
                // qualidade automática: ela tem de cair e depois voltar).
                var sw = Stopwatch.StartNew();
                foreach (var (at, pct) in DropPlan)
                {
                    var wait = TimeSpan.FromSeconds(at) - sw.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);
                    if (_closed) return;
                    lr.DropPercent = pct;
                    AppLog.Info("Share", $"Teste: a rede de mentira agora perde {pct}% dos pacotes de vídeo");
                }
            });
    }

    private static readonly List<(double At, double Pct)> DropPlan =
        (Environment.GetEnvironmentVariable("PHANTOM_SHARE_DROP_PLAN") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split(':')).Where(x => x.Length == 2)
        .Select(x => (double.Parse(x[0], System.Globalization.CultureInfo.InvariantCulture), double.Parse(x[1], System.Globalization.CultureInfo.InvariantCulture)))
        .OrderBy(x => x.Item1).ToList();
    private double _clockOffsetUs = double.NaN, _rttMs = double.NaN;

    // Medições (zeradas a cada segundo)
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _statAt;
    private int _statFrames, _w, _h;
    private long _statBytes, _frames, _received;
    private readonly object _statLock = new();
    private double _latSum, _stampSum, _decSum;
    private int _statsLogTick;
    private int _latN, _stampN;

    public string RoomName { get; private set; } = "";
    public string HostName { get; private set; } = "";
    public string Endpoint { get; private set; } = "";
    public ShareViewerStats? Stats { get; private set; }
    /// <summary>Por onde o vídeo chega (depois de conectar).</summary>
    public ShareRoute RouteKind { get; private set; }
    public string Route => RouteKind == ShareRoute.Relayed && RelayedBy.Length > 0
        ? L.F("repassado por {0}", RelayedBy) : ShareRoutes.Text(RouteKind);

    /// <summary>Quem está assistindo a sala (nomes), segundo o host; vazio com hosts antigos.</summary>
    public IReadOnlyList<string> Roster { get; private set; } = Array.Empty<string>();
    public bool Connected { get; private set; }
    public string? DecoderName { get; private set; }

    /// <summary>Quadro decodificado (thread do decodificador; o ponteiro vale só durante a chamada).</summary>
    public event FrameHandler? Frame;
    /// <summary>A conexão terminou: motivo traduzido (expulso, sala fechada, queda). Qualquer thread.</summary>
    public event Action<string>? Closed;
    /// <summary>Estatística nova (a cada segundo) ou estado mudou. Qualquer thread.</summary>
    public event Action? Changed;

    /// <summary>Identidade deste app para o host (quem é expulso não volta com o mesmo app).</summary>
    public static string ClientId { get; } = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        Environment.MachineName + "|" + Environment.UserName + "|" + AppSettings.Folder)))[..16];

    /// <summary>
    /// Conecta e espera o vídeo começar (até ~20 s). Lança exceção com mensagem traduzida. Conecta fora da thread de quem chamou (em geral, a da interface): assim nenhum await do SIPSorcery ou daqui continua
    /// no contexto da interface, e a recepção dos pacotes nunca disputa a thread com o desenho da janela.
    /// </summary>
    public Task ConnectAsync(string host, int port, string key, string viewerName, CancellationToken ct = default) =>
        Task.Run(() => ConnectCoreAsync(host, port, key, viewerName, ct), CancellationToken.None);

    private async Task ConnectCoreAsync(string host, int port, string key, string viewerName, CancellationToken ct)
    {
        Endpoint = $"{host}:{port}";
        AppLog.Secret(key);
        AppLog.Info("Share", $"Assistir: conectando em {AppLog.Ip(host)}:{port} como \"{viewerName}\"" +
                             (_relay != null ? $" (teste: perdendo {DropPercent}% dos pacotes de vídeo)" : ""));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(20));
        var token = linked.Token;
        var tcp = await ConnectTcp(host, port, token);
        var lan = new SignalingChannel(tcp);
        _ch = lan;
        Via = "lan";
        try
        {
            var hello = await lan.ReceiveAsync(token, plain: true);
            if (hello == null) throw new InvalidOperationException(L.T("A sala fechou a conexão."));
            if (hello.Str("t") == "denied") throw Denied(hello.Str("reason"));
            if (hello.Str("t") != "hello" || hello.Str("app") != "PhantomOverlay")
                throw new InvalidOperationException(L.F("{0} não é uma sala do PhantomOverlay.", Endpoint));
            RoomName = hello.Str("room");
            _cipher = new ShareCipher(key);
            lan.StartCipher(_cipher, isHost: false);
            await lan.SendAsync(Json.Msg("join", ("name", viewerName), ("id", ClientId), ("nonce", hello.Str("nonce"))), token);
            var welcome = await lan.ReceiveAsync(token, false, allowPlainDenied: true);
            if (welcome == null) throw new InvalidOperationException(L.T("A sala fechou a conexão."));
            if (welcome.Str("t") == "denied") throw Denied(welcome.Str("reason"));
            if (welcome.Str("t") != "welcome") throw new InvalidOperationException(L.T("Resposta inesperada da sala."));
            HostName = welcome.Str("host");
            AppLog.Info("Share", $"Assistir: entrou na sala \"{RoomName}\" de {HostName}; negociando o vídeo (WebRTC)");

            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pc = ShareRtc.Create(sender: false);
            SetupPc(pc, connected, trickle: _relay == null);
            _decoder = new Thread(DecodeMain) { IsBackground = true, Name = "Compartilhar tela (decodificação)" };
            _decoder.Start();
            _ = Task.Run(() => SignalingLoop(pc, connected));
            await connected.Task.WaitAsync(token);
            Connected = true;
            _ = Task.Run(PingLoop);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLog.Warn("Share", "Assistir: a sala não respondeu em 20 s");
            Dispose();
            throw new InvalidOperationException(L.T("A sala não respondeu a tempo."));
        }
        catch (CryptographicException)
        {
            AppLog.Warn("Share", "Assistir: chave errada");
            Dispose();
            throw new ShareJoinException(ShareJoinFailure.WrongKey, L.T("Chave errada: confira o código com quem hospeda."));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Share", "Assistir: não conectou: " + ex.Message);
            Dispose();
            throw;
        }
    }

    /// <summary>Eventos da conexão WebRTC comuns a todos os caminhos (rede local, Nostr, troca manual).</summary>
    private void SetupPc(RTCPeerConnection pc, TaskCompletionSource connected, bool trickle)
    {
        _pc = pc;
        pc.onicecandidate += c =>
        {
            if (c == null || !ShareNet.CandidateAllowed(c.candidate)) return;
            var msg = ShareRtc.Candidate(c);
            lock (_gathered) _gathered.Add(msg);
            if (trickle && _sendCandidates) _ = SafeSend(msg);
        };
        pc.onicegatheringstatechange += st => { if (st == RTCIceGatheringState.complete) _gatherDone.TrySetResult(); };
        pc.onconnectionstatechange += s =>
        {
            AppLog.Info("Share", $"Assistir: WebRTC {s}");
            if (s == RTCPeerConnectionState.connected)
            {
                NoteRoute(pc);
                connected.TrySetResult();
            }
            else if (s is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
            {
                connected.TrySetException(new InvalidOperationException(L.T("A conexão de vídeo falhou (ICE/DTLS).")));
                if (Connected) Close(L.T("A conexão com a sala caiu."));
            }
        };
        pc.oniceconnectionstatechange += s => AppLog.Info("Share", $"Assistir: ICE {s}");
        pc.ondatachannel += UseDataChannel;
        // A remontagem é nossa (H264Depacketizer), para saber quando um quadro chegou com buraco.
        pc.OnRtpPacketReceived += (_, media, pkt) =>
        {
            if (media == SDPMediaTypesEnum.audio && pkt.Header.PayloadType == Audio.ShareAudioFormat.PayloadType)
            {
                OnAudioPacket(pkt.Header.SequenceNumber, pkt.Header.Timestamp, pkt.Payload);
                return;
            }
            if (media != SDPMediaTypesEnum.video || pkt.Header.PayloadType != ShareRtc.PayloadType) return;
            _remoteSsrc = pkt.Header.SyncSource;
            CountArrival(pkt.Header.SequenceNumber);
            _nack.Push(pkt.Header.SequenceNumber, pkt.Header.Timestamp, pkt.Header.MarkerBit != 0, pkt.Payload);
        };
    }

    private void UseDataChannel(RTCDataChannel dc)
    {
        _dc = dc;
        dc.onmessage += (_, _, data) => OnControl(data);
        dc.onopen += () => { Ping(); UpdateSensorsWant(); };
        if (dc.readyState == RTCDataChannelState.open) { Ping(); UpdateSensorsWant(); }
    }

    // ---------------- Som, sensores e perda na chegada (#31) ----------------

    private Audio.ShareAudioPlayer? _player;
    private readonly object _audioLock = new();
    private double _audLatSum;
    private int _audLatN;
    private long _audioPackets, _lastAudioUs;
    private long _toneQuietUntilUs;
    private bool _audioOn = true, _muted;
    private double _volume = 1;

    /// <summary>Tocar o som da sala (desligado: nem decodifica).</summary>
    public bool AudioOn
    {
        get => _audioOn;
        set
        {
            _audioOn = value;
            if (!value) lock (_audioLock) { _player?.Dispose(); _player = null; }
        }
    }
    public bool Muted { get => _muted; set { _muted = value; if (_player is { } p) p.Muted = value; } }
    /// <summary>0 a 1.</summary>
    public double Volume { get => _volume; set { _volume = Math.Clamp(value, 0, 1); if (_player is { } p) p.Volume = _volume; } }
    /// <summary>A sala está mandando som (pacote nos últimos 2 s).</summary>
    public bool AudioActive => _lastAudioUs != 0 && ShareCaptures.NowUs() - _lastAudioUs < 2_000_000;
    public long AudioPackets => Interlocked.Read(ref _audioPackets);
    /// <summary>Atraso do som (da captura na sala até sair na caixa daqui, estimado) e o desvio para o vídeo (som − vídeo; positivo = som atrasado).</summary>
    public double AudioLatencyMs { get; private set; } = double.NaN;
    public double AvSyncMs { get; private set; } = double.NaN;
    /// <summary>Teste (PHANTOM_SHARE_TONE=1 nos dois lados): quanto depois do segundo cheio da sala o bip começou a tocar aqui.</summary>
    public double ToneOnsetMs { get; private set; } = double.NaN;
    private static readonly bool ToneCheck = Environment.GetEnvironmentVariable("PHANTOM_SHARE_TONE") == "1";

    private void OnAudioPacket(ushort seq, uint ts, byte[] payload)
    {
        Interlocked.Increment(ref _audioPackets);
        _lastAudioUs = ShareCaptures.NowUs();
        // Repasse: o som vai junto, igual.
        List<RelayOut> outs;
        lock (_outs) outs = _outs.Count == 0 ? new() : _outs.Where(x => x.Live && !x.WaitKey).ToList();
        foreach (var o in outs)
            try { o.Pc.SendAudioAt(ts, Audio.ShareAudioFormat.FrameSamples, payload); } catch { }
        if (!_audioOn || _closed) return;
        lock (_audioLock)
        {
            if (_player == null)
            {
                _player = new Audio.ShareAudioPlayer { Volume = _volume, Muted = _muted };
                _player.Played += OnAudioPlayed;
                AppLog.Info("Share", "Assistir: som chegando, tocando por " + _player.Describe());
            }
            _player.Push(seq, ts, payload);
        }
    }

    private void OnAudioPlayed(long playAtUs, uint ts, short[] pcm, int count)
    {
        if (double.IsNaN(_clockOffsetUs)) return;
        double hostPlay = playAtUs + _clockOffsetUs;
        int diff = unchecked((int)(Audio.ShareAudioFormat.RtpTs((long)hostPlay) - ts));
        double lat = diff / 48.0;
        if (lat > -50 && lat < 10_000) lock (_statLock) { _audLatSum += lat; _audLatN++; }
        if (!ToneCheck) return;
        // Início do bip: primeira amostra forte depois de pelo menos 300 ms de silêncio.
        for (int i = 0; i < count; i += 2)
        {
            long us = (long)hostPlay + i / 2 * 1_000_000L / Audio.ShareAudioFormat.Rate;
            if (Math.Abs((int)pcm[i]) < 2000) continue;
            if (us >= _toneQuietUntilUs)
            {
                double ms = (us % 1_000_000) / 1000.0;
                if (ms > 500) ms -= 1000;
                ToneOnsetMs = double.IsNaN(ToneOnsetMs) ? ms : ToneOnsetMs * 0.8 + ms * 0.2;
            }
            _toneQuietUntilUs = us + 300_000;
            break;
        }
    }

    // Perda na chegada: pacotes de vídeo que faltaram na sequência (antes de qualquer reenvio), zerada a cada relatório.
    private int _hiSeq = -1;
    private long _arrived, _gaps;

    private void CountArrival(ushort seq)
    {
        lock (_statLock)
        {
            if (_hiSeq < 0) { _hiSeq = seq; _arrived++; return; }
            int d = (seq - _hiSeq) & 0xFFFF;
            if (d == 0 || d >= 0x8000) return; // repetido, fora de ordem ou reenviado
            if (d > 1 && d < 1000) _gaps += d - 1;
            _hiSeq = seq;
            _arrived++;
        }
    }

    private double TakeLossPct()
    {
        lock (_statLock)
        {
            long total = _arrived + _gaps;
            double pct = total > 0 ? _gaps * 100.0 / total : 0;
            _arrived = 0; _gaps = 0;
            return pct;
        }
    }

    private bool _sensorsOn;
    private bool _sensorsSent;
    /// <summary>Overlay de sensores do PC da sala: ligar pede as leituras (uma vez por segundo) pelo canal de dados.</summary>
    public bool SensorsOn { get => _sensorsOn; set { _sensorsOn = value; if (!value) Sensors = null; UpdateSensorsWant(); SensorsChanged?.Invoke(); } }
    public IReadOnlyList<KeyValuePair<string, string>>? Sensors { get; private set; }
    public event Action? SensorsChanged;

    /// <summary>Pede (ou para) as leituras: se este PC quer, ou se alguém que recebe o repasse daqui quer.</summary>
    private void UpdateSensorsWant()
    {
        bool want = _sensorsOn;
        lock (_outs) want |= _outs.Any(o => o.Live && o.WantsSensors);
        if (_dc?.readyState != RTCDataChannelState.open) return;
        if (want == _sensorsSent && !want) return;
        _sensorsSent = want;
        SendControl(Json.Msg("sensors", ("on", want ? 1 : 0)));
    }

    private readonly List<JsonObject> _gathered = new();
    private readonly TaskCompletionSource _gatherDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _sendCandidates;
    /// <summary>Rede de quem hospeda, como a sala contou ("ok", "cgnat", "symmetric", "unknown").</summary>
    private string _hostNat = "unknown";

    /// <summary>Por onde a sinalização foi: "lan", "nostr" ou "manual".</summary>
    public string Via { get; private set; } = "";

    /// <summary>
    /// Entra pela internet (#29): acha a sala pelos relays do Nostr só com a chave, faz a oferta WebRTC (com STUN, para
    /// ter o endereço visto de fora) e espera a resposta. Lança <see cref="ShareJoinException"/> com o motivo:
    /// RelaysDown (nenhum relay: use a troca manual), RoomSilent (relays ok, sala não respondeu), DirectFailed (sem caminho).
    /// </summary>
    public Task ConnectInternetAsync(string key, string viewerName, string? roomHint = null, CancellationToken ct = default) =>
        Task.Run(() => ConnectInternetCoreAsync(key, viewerName, roomHint, ct), CancellationToken.None);

    private async Task ConnectInternetCoreAsync(string key, string viewerName, string? roomHint, CancellationToken ct)
    {
        AppLog.Secret(key);
        Via = "nostr";
        Endpoint = L.T("pela internet");
        RoomName = roomHint ?? "";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var token = linked.Token;
        try
        {
            _cipher = new ShareCipher(key);
            var sig = new NostrViewerSignaling(key, _cipher);
            _ch = sig;
            AppLog.Info("Share", $"Assistir: procurando a sala pelos relays do Nostr como \"{viewerName}\"");
            int relays = await sig.StartAsync();
            AppLog.Info("Share", $"Assistir: {relays} de {sig.Total} relays do Nostr ouvindo ({sig.Describe()})");
            if (relays == 0)
                throw new ShareJoinException(ShareJoinFailure.RelaysDown,
                    L.T("Nenhum relay do Nostr respondeu (internet fora ou bloqueada). Use a troca manual de códigos."));
            var join = await PrepareOfferAsync(viewerName, token);
            var welcome = await WaitWelcomeAsync(sig, join, token);
            await AcceptWelcomeAsync(welcome, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Dispose();
            throw new InvalidOperationException(L.T("A sala não respondeu a tempo."));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Share", "Assistir (internet): não conectou: " + ex.Message);
            Dispose();
            throw;
        }
    }

    /// <summary>Cria a conexão, a oferta e espera juntar os candidatos (até 5 s). Devolve a mensagem "join".</summary>
    private async Task<JsonObject> PrepareOfferAsync(string viewerName, CancellationToken token)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connected = connected;
        var pc = ShareRtc.Create(sender: false, internet: true);
        SetupPc(pc, connected, trickle: true);
        UseDataChannel(await pc.createDataChannel("ctl"));
        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);
        await Task.WhenAny(_gatherDone.Task, Task.Delay(5000, token));
        JsonArray cands;
        lock (_gathered) cands = new JsonArray(_gathered.Select(x => (JsonNode)x.DeepClone()).ToArray());
        AppLog.Info("Share", $"Assistir: oferta pronta com {cands.Count} candidato(s): " +
                             string.Join(", ", cands.Select(c => ShareNet.CandidateType(c?["candidate"]?.GetValue<string>() ?? ""))));
        string sdp = ShareNet.FilterSdp(pc.localDescription.sdp.ToString());
        if (NoDirect)
        {
            // Teste: a sala não fica sabendo de nenhum endereço deste PC (nem este dos dela), então o direto não fecha.
            cands = new JsonArray();
            sdp = string.Join('\n', sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:", StringComparison.Ordinal)));
        }
        return Json.Msg("join", ("name", viewerName), ("id", ClientId), ("sdp", sdp), ("cands", cands));
    }
    private TaskCompletionSource? _connected;

    /// <summary>Manda o pedido de entrada pelos relays (repetido a cada 3 s, já que eventos efêmeros podem se perder) até a resposta.</summary>
    private async Task<JsonObject> WaitWelcomeAsync(IShareSignal sig, JsonObject join, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await sig.SendAsync((JsonObject)join.DeepClone(), token);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(3000);
            try
            {
                while (true)
                {
                    var m = await sig.ReceiveAsync(wait.Token);
                    if (m == null) throw new InvalidOperationException(L.T("A sala fechou a conexão."));
                    if (m.Str("t") == "denied") throw Denied(m.Str("reason"));
                    if (m.Str("t") == "welcome") return m;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        AppLog.Warn("Share", "Assistir: os relays funcionam, mas a sala não respondeu em 20 s");
        throw new ShareJoinException(ShareJoinFailure.RoomSilent,
            L.T("A sala não respondeu pelos relays do Nostr: confira se a sala está aberta e se a chave está certa (com a chave errada, a sala nem vê o pedido)."));
    }

    /// <summary>Aplica a resposta de quem hospeda (SDP e candidatos) e espera o vídeo conectar.</summary>
    private async Task AcceptWelcomeAsync(JsonObject welcome, CancellationToken token)
    {
        var pc = _pc!;
        HostName = welcome.Str("host");
        if (welcome.Str("room") is { Length: > 0 } room) RoomName = room;
        _hostNat = welcome.Str("nat") is { Length: > 0 } nat ? nat : "unknown";
        AppLog.Info("Share", $"Assistir: a sala \"{RoomName}\" de {HostName} respondeu ({Via}; rede de lá: {_hostNat}); negociando o vídeo");
        string answerSdp = ShareNet.FilterSdp(welcome.Str("sdp"));
        if (NoDirect) answerSdp = string.Join('\n', answerSdp.Split('\n').Where(l => !l.StartsWith("a=candidate:", StringComparison.Ordinal)));
        var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = answerSdp });
        if (r != SetDescriptionResultEnum.OK) throw new InvalidDataException($"answer: {r}");
        if (welcome["cands"] is JsonArray cands && !NoDirect)
            foreach (var c in cands.OfType<JsonObject>()) ShareRtc.AddCandidate(pc, c);
        _sendCandidates = !NoDirect;
        // Candidatos que chegaram depois do pedido (raro: o pedido espera juntar todos).
        _decoder = new Thread(DecodeMain) { IsBackground = true, Name = "Compartilhar tela (decodificação)" };
        _decoder.Start();
        _ = Task.Run(() => SignalingLoop(pc, _connected!));
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(NoDirect ? 6 : 25));
        try { await _connected!.Task.WaitAsync(wait.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException && !token.IsCancellationRequested)
        {
            AppLog.Warn("Share", $"Assistir: o vídeo não achou caminho (ICE; rede de quem hospeda: {_hostNat}; candidatos deste PC: " +
                                 $"{string.Join(", ", _gathered.Select(c => ShareNet.CandidateType(c.Str("candidate"))))})" +
                                 (NoDirect ? " [teste: PHANTOM_SHARE_NO_DIRECT]" : ""));
            bool relayed = Via == "nostr" && welcome["relay"]?.GetValue<bool>() == true && _ch is { } sig && await TryRelayInAsync(sig, token);
            if (!relayed)
                throw new ShareJoinException(ShareJoinFailure.DirectFailed, DirectFailedMessage() +
                    (Via == "nostr" && welcome["relay"]?.GetValue<bool>() == true ? " " + L.T("Nenhum outro espectador conseguiu repassar o vídeo.") : ""));
        }
        Connected = true;
        _ = Task.Run(PingLoop);
        Changed?.Invoke();
    }

    private string DirectFailedMessage() => _hostNat switch
    {
        "cgnat" => L.T("A sala respondeu, mas não houve caminho direto: a internet de quem hospeda está atrás de CGNAT (a operadora divide o mesmo IP entre vários clientes), e daqui também não deu. Tente com quem tem a internet sem CGNAT hospedando, ou peça IP público (ou IPv6) à operadora."),
        "symmetric" => L.T("A sala respondeu, mas não houve caminho direto: o roteador de quem hospeda muda a porta para cada destino (NAT simétrico). Tente com o outro PC hospedando, ou ligue o UPnP no roteador de lá."),
        _ => L.T("A sala respondeu, mas não houve caminho direto entre os dois PCs (firewall ou NAT dos dois lados). Tente com o outro PC hospedando, ou ligue o UPnP no roteador."),
    };

    // ---------------- Repasse (#30) ----------------
    //
    // Quem não conectou direto com a sala pede um repasse; a sala escolhe um espectador que assiste direto e passa a
    // negociação entre os dois pela sinalização que já existe (canal de dados de quem repassa, relays do Nostr de quem
    // recebe). Quem repassa manda os mesmos quadros H.264 que já recebe para assistir (sem decodificar de novo nem
    // recodificar), numa conexão WebRTC própria com quem recebe: a criptografia DTLS-SRTP é a dessa conexão, e quem
    // repassa não vê nada além do vídeo que ele mesmo assiste. Pedidos de quadro-chave de quem recebe sobem para a sala.

    /// <summary>Teste: PHANTOM_SHARE_NO_DIRECT=1 faz a conexão direta com a sala falhar (não troca candidatos com ela).</summary>
    private static readonly bool NoDirect = Environment.GetEnvironmentVariable("PHANTOM_SHARE_NO_DIRECT") == "1";
    /// <summary>Teste: PHANTOM_SHARE_NO_RELAY_OUT=1 faz este espectador não se oferecer para repassar.</summary>
    private static readonly bool NoRelayOut = Environment.GetEnvironmentVariable("PHANTOM_SHARE_NO_RELAY_OUT") == "1";

    private sealed class RelayOut
    {
        public required string Rid;
        public required string Name;
        public required RTCPeerConnection Pc;
        public RTCDataChannel? Dc;
        public volatile bool Live;
        public volatile bool WaitKey = true;
        public long Frames, Bytes;
        public volatile bool WantsSensors;
    }

    private readonly List<RelayOut> _outs = new();
    private JsonObject? _lastRoster;
    /// <summary>Quem repassa o vídeo para este PC (vazio = direto da sala).</summary>
    public string RelayedBy { get; private set; } = "";
    /// <summary>Para quem este PC está repassando agora.</summary>
    public IReadOnlyList<string> RelayingTo { get { lock (_outs) return _outs.Where(o => o.Live).Select(o => o.Name).ToList(); } }

    private async Task OpenRelayOut(string rid, string name)
    {
        if (NoRelayOut || _closed || rid.Length == 0) return;
        RelayOut? o = null;
        try
        {
            var pc = ShareRtc.Create(sender: true, internet: true);
            o = new RelayOut { Rid = rid, Name = name.Length > 40 ? name[..40] : name, Pc = pc };
            var gathered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cands = new List<JsonObject>();
            bool sentOffer = false;
            pc.onicegatheringstatechange += st => { if (st == RTCIceGatheringState.complete) gathered.TrySetResult(); };
            pc.onicecandidate += c =>
            {
                if (c == null || !ShareNet.CandidateAllowed(c.candidate)) return;
                var msg = ShareRtc.Candidate(c);
                lock (cands)
                {
                    if (!sentOffer) { cands.Add(msg); return; }
                }
                msg["t"] = "relay-ice"; msg["rid"] = rid;
                SendControl(msg);
            };
            var self = o;
            pc.onconnectionstatechange += st =>
            {
                AppLog.Info("Share", $"Repasse para \"{self.Name}\": WebRTC {st}");
                if (st == RTCPeerConnectionState.connected)
                {
                    self.Live = true;
                    self.WaitKey = true;
                    string pair = ShareRtc.SelectedPair(pc) is { } p ? ShareRtc.Describe(p.Local, p.Remote) : "";
                    AppLog.Info("Share", $"Assistir: repassando o vídeo para \"{self.Name}\" ({pair})");
                    SendControl(Json.Msg("relay-up", ("rid", rid), ("pair", pair)));
                    _keyAskedAt = 0;
                    AskKey();
                    Changed?.Invoke();
                }
                else if (st is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
                    CloseRelayOut(self, st.ToString());
            };
            pc.OnReceiveReport += (_, media, report) =>
            {
                if (media != SDPMediaTypesEnum.video || report?.FeedbackMessages == null) return;
                foreach (var fb in report.FeedbackMessages)
                    if (fb?.Header.PacketType == RTCPReportTypesEnum.PSFB &&
                        fb.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR)
                    {
                        self.WaitKey = true;
                        AskKey();
                        break;
                    }
            };
            var dc = await pc.createDataChannel("ctl");
            o.Dc = dc;
            dc.onmessage += (_, _, data) => OnRelayDownControl(self, data);
            // Quem recebe ainda não tem a lista de quem assiste (ela chegou antes de o canal abrir).
            dc.onopen += () => { if (_lastRoster is { } lr) SendDown(self, lr); };
            lock (_outs) _outs.Add(o);
            var offer = pc.createOffer(null);
            await pc.setLocalDescription(offer);
            await Task.WhenAny(gathered.Task, Task.Delay(4000));
            JsonArray arr;
            lock (cands) { sentOffer = true; arr = new JsonArray(cands.Select(x => (JsonNode)x).ToArray()); }
            AppLog.Info("Share", $"Assistir: a sala pediu para repassar o vídeo para \"{o.Name}\" (repasse {rid}); oferta com {arr.Count} candidato(s)");
            SendControl(Json.Msg("relay-offer", ("rid", rid), ("sdp", ShareNet.FilterSdp(pc.localDescription.sdp.ToString())), ("cands", arr)));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Share", $"Assistir: repasse {rid} falhou: {ex.Message}");
            if (o != null) CloseRelayOut(o, ex.Message);
        }
    }

    private void OnRelayOutControl(JsonObject m)
    {
        RelayOut? o;
        lock (_outs) o = _outs.FirstOrDefault(x => x.Rid == m.Str("rid"));
        if (o == null) return;
        switch (m.Str("t"))
        {
            case "relay-answer":
                var r = o.Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = ShareNet.FilterSdp(m.Str("sdp")) });
                if (r != SetDescriptionResultEnum.OK) { CloseRelayOut(o, "answer " + r); return; }
                if (m["cands"] is JsonArray cands)
                    foreach (var c in cands.OfType<JsonObject>()) ShareRtc.AddCandidate(o.Pc, c);
                break;
            case "relay-ice":
                ShareRtc.AddCandidate(o.Pc, m);
                break;
            case "relay-close":
                CloseRelayOut(o, "a sala fechou o repasse");
                break;
        }
    }

    /// <summary>Canal de dados de quem recebe o repasse: relógio (com a hora da sala estimada) e pedidos de quadro-chave.</summary>
    private void OnRelayDownControl(RelayOut o, byte[] data)
    {
        JsonObject? m;
        try { m = JsonNode.Parse(data) as JsonObject; } catch { return; }
        if (m == null) return;
        switch (m.Str("t"))
        {
            case "ping":
                long hostNow = ShareCaptures.NowUs() + (long)(double.IsNaN(_clockOffsetUs) ? 0 : _clockOffsetUs);
                SendDown(o, Json.Msg("pong", ("c", m.Long("c")), ("h", hostNow)));
                break;
            case "key":
                o.WaitKey = true;
                AskKey();
                break;
            case "sensors":
                o.WantsSensors = m["on"]?.GetValue<int>() == 1;
                UpdateSensorsWant();
                break;
        }
    }

    private static void SendDown(RelayOut o, JsonObject m)
    {
        try { if (o.Dc?.readyState == RTCDataChannelState.open) o.Dc.send(m.ToJsonString()); } catch { }
    }

    /// <summary>Repassa para baixo o que a sala manda a todos (lista de quem assiste, fim da sala).</summary>
    private void ForwardDown(JsonObject m)
    {
        List<RelayOut> outs;
        lock (_outs) outs = _outs.Where(x => x.Live).ToList();
        foreach (var o in outs) SendDown(o, m);
    }

    /// <summary>Quadro completo vindo da sala: vai igual para quem recebe o repasse (a partir de um quadro-chave).</summary>
    private void ForwardFrame(byte[] frame, uint ts, bool key)
    {
        List<RelayOut> outs;
        lock (_outs) outs = _outs.Where(x => x.Live).ToList();
        foreach (var o in outs)
        {
            if (o.WaitKey && !key) continue;
            o.WaitKey = false;
            try
            {
                o.Pc.SendVideoAt(ts, frame);
                o.Bytes += frame.Length;
            }
            catch (Exception ex) { AppLog.Warn("Share", $"Repasse para \"{o.Name}\": envio falhou: {ex.Message}"); }
        }
    }

    private void CloseRelayOut(RelayOut o, string reason)
    {
        bool removed;
        lock (_outs) removed = _outs.Remove(o);
        if (!removed) return;
        AppLog.Info("Share", $"Assistir: repasse para \"{o.Name}\" terminou ({reason}; {o.Bytes / 1024} KB repassados)");
        SendControl(Json.Msg("relay-down", ("rid", o.Rid), ("reason", reason)));
        try { o.Pc.close(); } catch { }
        Changed?.Invoke();
    }

    /// <summary>
    /// Lado de quem recebe: a conexão direta falhou; pede um repasse à sala e conecta em quem ela indicar.
    /// true = conectado pelo repasse.
    /// </summary>
    private async Task<bool> TryRelayInAsync(IShareSignal sig, CancellationToken token)
    {
        AppLog.Info("Share", "Assistir: a conexão direta não deu; pedindo um repasse à sala");
        Changed?.Invoke();
        try { _pc?.close(); } catch { }
        await sig.SendAsync(Json.Msg("relay-ask"), token);
        JsonObject? offer = null;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                while (offer == null)
                {
                    var m = await _relayInbox.Reader.ReadAsync(wait.Token);
                    if (m.Str("t") == "relay-none")
                    {
                        AppLog.Info("Share", $"Assistir: a sala não tem quem repasse ({m.Str("reason")})");
                        return false;
                    }
                    if (m.Str("t") == "relay-offer") offer = m;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                AppLog.Info("Share", "Assistir: o repasse não chegou em 15 s");
                return false;
            }
        }
        RelayedBy = offer.Str("by");
        AppLog.Info("Share", $"Assistir: \"{RelayedBy}\" vai repassar o vídeo; negociando");
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connected = connected;
        lock (_gathered) _gathered.Clear();
        _relayIn = true;
        var pc = ShareRtc.Create(sender: false, internet: true);
        var gatherDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pc.onicegatheringstatechange += st => { if (st == RTCIceGatheringState.complete) gatherDone.TrySetResult(); };
        _sendCandidates = false;
        SetupPc(pc, connected, trickle: false);
        var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = ShareNet.FilterSdp(offer.Str("sdp")) });
        if (r != SetDescriptionResultEnum.OK) throw new InvalidDataException($"relay offer: {r}");
        if (offer["cands"] is JsonArray oc)
            foreach (var c in oc.OfType<JsonObject>()) ShareRtc.AddCandidate(pc, c);
        var answer = pc.createAnswer(null);
        await pc.setLocalDescription(answer);
        await Task.WhenAny(gatherDone.Task, Task.Delay(4000, token));
        JsonArray mine;
        lock (_gathered) mine = new JsonArray(_gathered.Select(x => (JsonNode)x.DeepClone()).ToArray());
        await sig.SendAsync(Json.Msg("relay-answer", ("sdp", ShareNet.FilterSdp(answer.sdp)), ("cands", mine)), token);
        _ = Task.Run(async () =>
        {
            // Candidatos de quem repassa que chegarem depois.
            try
            {
                while (!token.IsCancellationRequested && !_closed)
                {
                    var m = await _relayInbox.Reader.ReadAsync(_cts.Token);
                    if (m.Str("t") == "relay-ice") ShareRtc.AddCandidate(pc, m);
                }
            }
            catch { }
        });
        using var w2 = CancellationTokenSource.CreateLinkedTokenSource(token);
        w2.CancelAfter(TimeSpan.FromSeconds(20));
        try { await connected.Task.WaitAsync(w2.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException && !token.IsCancellationRequested)
        {
            AppLog.Warn("Share", $"Assistir: o repasse de \"{RelayedBy}\" também não conectou");
            RelayedBy = "";
            return false;
        }
        return true;
    }

    private readonly System.Threading.Channels.Channel<JsonObject> _relayInbox = System.Threading.Channels.Channel.CreateUnbounded<JsonObject>();
    private volatile bool _relayIn;

    // ---------------- Troca manual de códigos ----------------

    /// <summary>Passo 1 da troca manual: monta o código de pedido (com todos os candidatos) para mandar a quem hospeda.</summary>
    public Task<string> CreateManualRequestAsync(string key, string viewerName) => Task.Run(async () =>
    {
        AppLog.Secret(key);
        Via = "manual";
        Endpoint = L.T("troca manual");
        _cipher = new ShareCipher(key);
        _ch = new ManualSignal();
        var join = await PrepareOfferAsync(viewerName, _cts.Token);
        string code = ShareManualCode.Pack(join, _cipher, fromHost: false);
        AppLog.Info("Share", $"Assistir: código de pedido pronto ({code.Length} caracteres)");
        return code;
    });

    /// <summary>Passo 2 da troca manual: aplica o código de resposta e espera o vídeo.</summary>
    public Task AcceptManualAnswerAsync(string answerCode, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (_cipher == null || _pc == null) throw new InvalidOperationException(L.T("Gere o código de pedido primeiro."));
        var welcome = ShareManualCode.Unpack(answerCode, _cipher, fromHost: true);
        if (welcome == null) throw new ShareJoinException(ShareJoinFailure.WrongKey, L.T("Esse código de resposta não é desta sala (ou veio incompleto)."));
        if (welcome.Str("t") == "denied") throw Denied(welcome.Str("reason"));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        try { await AcceptWelcomeAsync(welcome, linked.Token); }
        catch (Exception ex) { AppLog.Warn("Share", "Assistir (troca manual): não conectou: " + ex.Message); Dispose(); throw; }
    }, CancellationToken.None);

    /// <summary>
    /// Abre o TCP da sinalização separando os casos para a mensagem: ninguém respondeu (tempo esgotado, sem rota:
    /// em geral outra rede), recusado (o PC existe, mas nada escuta nessa porta, ou o firewall recusa).
    /// </summary>
    private async Task<TcpClient> ConnectTcp(string host, int port, CancellationToken token)
    {
        var tcp = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token);
            return tcp;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            tcp.Dispose();
            if (ex is OperationCanceledException && token.IsCancellationRequested && !_cts.IsCancellationRequested) throw;
            var code = (ex as SocketException)?.SocketErrorCode ?? SocketError.TimedOut;
            AppLog.Warn("Share", $"Assistir: TCP para {AppLog.Ip(host)}:{port} falhou: {code} ({ex.Message})");
            if (code == SocketError.ConnectionRefused)
                throw new ShareJoinException(ShareJoinFailure.Refused,
                    L.F("{0} respondeu, mas recusou a conexão: a sala não está aberta nessa porta (ou o firewall de lá recusou).", Endpoint), ex);
            bool otherLan = System.Net.IPAddress.TryParse(host, out var ip) && ShareNet.IsPrivate(ip) && !ShareNet.OnLocalSubnet(ip);
            throw new ShareJoinException(ShareJoinFailure.NoAnswer, otherLan
                ? L.F("Ninguém respondeu em {0}: esse endereço é de outra rede local, então vocês não estão na mesma rede.", Endpoint)
                : L.F("Ninguém respondeu em {0}: provavelmente vocês não estão na mesma rede (ou o PC de lá está desligado).", Endpoint), ex);
        }
    }

    private void NoteRoute(RTCPeerConnection pc)
    {
        if (ShareRtc.SelectedPair(pc) is not { } pair) return;
        RouteKind = _relayIn ? ShareRoute.Relayed : ShareRtc.Route(pair.Local, pair.Remote);
        AppLog.Info("Share", $"Assistir: conectado ({ShareRoutes.Id(RouteKind)}): {ShareRtc.Describe(pair.Local, pair.Remote)}");
    }

    private static InvalidOperationException Denied(string reason) => new ShareJoinException(reason == "key" ? ShareJoinFailure.WrongKey : ShareJoinFailure.Denied, reason switch
    {
        "key" => L.T("Chave errada: confira o código com quem hospeda."),
        "kicked" => L.T("Quem hospeda tirou você desta sala."),
        "full" => L.F("A sala está cheia (máximo de {0} espectadores).", ShareHost.MaxViewers),
        "blocked" => L.T("Muitas tentativas com a chave errada: espere um minuto."),
        "error" => L.T("A sala teve um erro ao aceitar a entrada (o log de quem hospeda mostra o motivo)."),
        _ => L.T("A sala recusou a entrada."),
    });

    private async Task SignalingLoop(RTCPeerConnection pc, TaskCompletionSource connected)
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var m = await _ch!.ReceiveAsync(ct);
                if (m == null) { Close(L.T("A sala foi fechada.")); break; }
                switch (m.Str("t"))
                {
                    case "offer":
                        string offer = m.Str("sdp");
                        if (_relay != null) offer = _relay.Rewrite(offer);
                        var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offer });
                        if (r != SetDescriptionResultEnum.OK) throw new InvalidDataException($"offer: {r}");
                        var answer = pc.createAnswer(null);
                        await pc.setLocalDescription(answer);
                        await _ch.SendAsync(Json.Msg("answer", ("sdp", _relay != null ? LossyRelay.StripCandidates(answer.sdp) : answer.sdp)), ct);
                        break;
                    case "ice":
                        if (NoDirect || _relayIn) break;
                        if (_relay != null) m["candidate"] = _relay.Rewrite(m.Str("candidate"));
                        ShareRtc.AddCandidate(pc, m);
                        break;
                    case "relay-offer":
                    case "relay-ice":
                    case "relay-none":
                        _relayInbox.Writer.TryWrite(m);
                        break;
                    case "bye":
                        Close(m.Str("reason") switch
                        {
                            "kicked" => L.T("Quem hospeda tirou você desta sala."),
                            "relay" => L.T("Quem repassava o vídeo para você saiu da sala. Entre de novo para tentar outro caminho."),
                            _ => L.T("Quem hospeda encerrou a sala."),
                        });
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            connected.TrySetException(ex);
            Close(L.T("A conexão com a sala caiu."));
        }
    }

    private Task SafeSend(JsonObject m)
    {
        try { return _ch?.SendAsync(m, CancellationToken.None) ?? Task.CompletedTask; }
        catch { return Task.CompletedTask; }
    }

    // ---------------- Canal de dados ----------------

    private void SendControl(JsonObject m)
    {
        try
        {
            if (_dc?.readyState == RTCDataChannelState.open) _dc.send(m.ToJsonString());
        }
        catch { }
    }

    private void Ping() => SendControl(Json.Msg("ping", ("c", ShareCaptures.NowUs())));

    private async Task PingLoop()
    {
        while (!_closed)
        {
            Ping();
            SendControl(Json.Msg("stats", ("rtt", double.IsNaN(_rttMs) ? 0 : Math.Round(_rttMs, 2)), ("route", ShareRoutes.Id(RouteKind)),
                                 ("relay", RouteKind != ShareRoute.Relayed && !NoRelayOut ? 1 : 0),
                                 ("loss", Math.Round(TakeLossPct(), 2)),
                                 ("lat", Stats is { LatencyMs: var lt } && double.IsFinite(lt) ? Math.Round(lt, 1) : -1)));
            // As estatísticas também andam sem quadro decodificado (ex.: esperando quadro-chave com perdas na rede).
            lock (_statLock) Tick();
            try { await Task.Delay(1000, _cts.Token); } catch { break; }
        }
    }

    private void OnControl(byte[] data)
    {
        JsonObject? m;
        try { m = JsonNode.Parse(data) as JsonObject; } catch { return; }
        if (m == null) return;
        switch (m.Str("t"))
        {
            case "pong":
                long now = ShareCaptures.NowUs(), sent = m.Long("c"), hostUs = m.Long("h");
                double rtt = now - sent;
                if (rtt < 0 || rtt > 5_000_000) return;
                double offset = hostUs - (sent + rtt / 2);
                // Filtro: guarda a medição com o menor RTT recente (a mais precisa).
                if (double.IsNaN(_rttMs) || rtt / 1000 <= _rttMs * 1.5) _clockOffsetUs = double.IsNaN(_clockOffsetUs) ? offset : _clockOffsetUs * 0.7 + offset * 0.3;
                _rttMs = double.IsNaN(_rttMs) ? rtt / 1000 : _rttMs * 0.8 + rtt / 1000 * 0.2;
                break;
            case "bye":
                ForwardDown(m);
                Close(m.Str("reason") switch
                {
                    "kicked" => L.T("Quem hospeda tirou você desta sala."),
                    "relay" => L.T("Quem repassava o vídeo para você saiu da sala. Entre de novo para tentar outro caminho."),
                    _ => L.T("Quem hospeda encerrou a sala."),
                });
                break;
            case "relay-open":
                _ = Task.Run(() => OpenRelayOut(m.Str("rid"), m.Str("name")));
                break;
            case "relay-answer":
            case "relay-ice":
            case "relay-close":
                OnRelayOutControl(m);
                break;
            case "sensors":
                if (m["v"] is JsonArray sv)
                {
                    Sensors = sv.OfType<JsonArray>().Where(x => x.Count == 2)
                        .Select(x => new KeyValuePair<string, string>(x[0]?.ToString() ?? "", x[1]?.ToString() ?? "")).Take(16).ToList();
                    SensorsChanged?.Invoke();
                }
                ForwardDown(m);
                break;
            case "viewers":
                _lastRoster = m;
                ForwardDown(m);
                if (m["list"] is JsonArray list)
                    Roster = list.Select(x => x is JsonValue jv && jv.TryGetValue(out string? n) ? n : null).OfType<string>().Take(32).ToList();
                if (m.Str("host") is { Length: > 0 } hn) HostName = hn;
                if (m.Str("room") is { Length: > 0 } rn) RoomName = rn;
                Changed?.Invoke();
                break;
        }
    }

    // ---------------- Recepção e decodificação ----------------

    // Pacotes já em ordem (ou com o buraco dado como perdido), sob o lock do RtpNackBuffer.
    private void Deliver(ushort seq, uint ts, bool marker, byte[] payload)
    {
        _assembled.Clear();
        _depack.Push(seq, ts, marker, payload, _assembled);
        foreach (var f in _assembled) OnFrame(f.Data, f.Timestamp, f.Complete);
    }

    /// <summary>NACK genérico (RFC 4585 6.2.1): um PID e a máscara dos 16 seguintes por grupo.</summary>
    private void SendNack(IReadOnlyList<ushort> seqs)
    {
        var pc = _pc;
        if (pc == null || _remoteSsrc == 0 || seqs.Count == 0) return;
        try
        {
            var sorted = seqs.OrderBy(q => (q - seqs[0]) & 0xFFFF).ToList();
            var fci = new List<(ushort Pid, ushort Blp)>();
            foreach (var q in sorted)
            {
                if (fci.Count > 0 && ((q - fci[^1].Pid) & 0xFFFF) is int off and >= 1 and <= 16)
                    fci[^1] = (fci[^1].Pid, (ushort)(fci[^1].Blp | (1 << (off - 1))));
                else fci.Add((q, 0));
            }
            uint local = pc.VideoLocalTrack?.Ssrc ?? 0;
            foreach (var (pid, blp) in fci)
            {
                // O construtor de NACK do SIPSorcery não serializa; monta o pacote e lê de volta.
                byte[] raw = { 0x81, 205, 0, 3, (byte)(local >> 24), (byte)(local >> 16), (byte)(local >> 8), (byte)local,
                    (byte)(_remoteSsrc >> 24), (byte)(_remoteSsrc >> 16), (byte)(_remoteSsrc >> 8), (byte)_remoteSsrc,
                    (byte)(pid >> 8), (byte)pid, (byte)(blp >> 8), (byte)blp };
                pc.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(raw));
            }
        }
        catch (Exception ex) { AppLog.Warn("Share", "Assistir: envio de NACK falhou: " + ex.Message); }
    }

    private void OnFrame(byte[] frame, uint ts, bool complete)
    {
        if (_closed) return;
        _statBytes += frame.Length;
        _received++;
        if (!complete)
        {
            LostPicture();
            return;
        }
        bool key = ShareRtc.IsKeyFrame(frame);
        if (_outs.Count > 0) ForwardFrame(frame, ts, key);
        if (_needKey && !key)
        {
            AskKey();
            return;
        }
        if (key) _needKey = false;
        // Fila cheia (decodificação atrasada): joga fora e recomeça do próximo quadro-chave.
        if (!_queue.TryAdd((frame, ts, ShareCaptures.NowUs())))
        {
            while (_queue.TryTake(out _)) { }
            LostPicture();
        }
    }

    /// <summary>A sequência de quadros quebrou: congela no último quadro bom e pede um quadro-chave.</summary>
    private void LostPicture()
    {
        if (!_needKey && Interlocked.CompareExchange(ref _freezeStartUs, ShareCaptures.NowUs(), 0) == 0)
            Interlocked.Increment(ref _freezes);
        _needKey = true;
        AskKey();
    }

    private void AskKey()
    {
        long now = Environment.TickCount64;
        if (now - _keyAskedAt < 300) return;
        _keyAskedAt = now;
        var pc = _pc;
        if (pc == null || _remoteSsrc == 0) return;
        try
        {
            // PLI (RFC 4585): "perdi a imagem, manda um quadro-chave".
            pc.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(pc.VideoLocalTrack?.Ssrc ?? 0, _remoteSsrc, PSFBFeedbackTypesEnum.PLI));
            long n = Interlocked.Increment(ref _keyRequests);
            if (n <= 3 || n % 20 == 0) AppLog.Info("Share", $"Assistir: imagem quebrada, pedindo quadro-chave (PLI nº {n}, {_depack.Lost} pacotes perdidos até agora)");
        }
        catch (Exception ex) { AppLog.Warn("Share", "Assistir: envio de PLI falhou: " + ex.Message); }
    }

    private unsafe void DecodeMain()
    {
        H264Decoder? dec = null;
        try
        {
            // Software por padrão: a imagem precisa voltar para a memória do PC para ir à tela, e em 1080p60 o caminho
            // por software teve menos atraso e menos CPU que a NVDEC (1,5 ms contra 5 ms por quadro, 7,5 contra 10 ms
            // de ponta a ponta). PHANTOM_SHARE_HWDEC=1 tenta a placa de vídeo (D3D11VA/NVDEC/DXVA2/VAAPI).
            dec = new H264Decoder(tryHardware: Environment.GetEnvironmentVariable("PHANTOM_SHARE_HWDEC") == "1");
            DecoderName = dec.HwName ?? L.T("software");
            AppLog.Info("Share", $"Assistir: decodificador {dec.HwName ?? "software (FFmpeg)"}");
            Changed?.Invoke();
            foreach (var (data, ts, _) in _queue.GetConsumingEnumerable(_cts.Token))
            {
                double t0 = _clock.Elapsed.TotalMilliseconds;
                bool ok = dec.Decode(data, data.Length, (bgra, stride, w, h) =>
                {
                    long now = ShareCaptures.NowUs();
                    _w = w; _h = h;
                    _statFrames++;
                    _frames++;
                    long fz = Interlocked.Exchange(ref _freezeStartUs, 0);
                    if (fz != 0)
                    {
                        double ms = (now - fz) / 1000.0;
                        lock (_statLock) { _recoveries++; _recoverySumMs += ms; _recoveryMaxMs = Math.Max(_recoveryMaxMs, ms); _frozenMs += ms; }
                    }
                    if (!double.IsNaN(_clockOffsetUs))
                    {
                        double hostNow = now + _clockOffsetUs;
                        uint expected = (uint)((long)hostNow * 9 / 100);
                        int diff = unchecked((int)(expected - ts));
                        double lat = diff / 90.0;
                        if (lat > -50 && lat < 10_000) { _latSum += Math.Max(0, lat); _latN++; }
                    }
                    var stamp = ShareStamp.Read((byte*)bgra, stride, w, h);
                    if (stamp is long s && now - s is > 0 and < 10_000_000) { _stampSum += (now - s) / 1000.0; _stampN++; }
                    Frame?.Invoke(bgra, stride, w, h);
                });
                lock (_statLock) _decSum += _clock.Elapsed.TotalMilliseconds - t0;
                if (!ok) LostPicture();
                lock (_statLock) Tick();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Share", "Assistir: a decodificação parou", ex);
            Close(ex is InvalidOperationException ? ex.Message : L.F("A decodificação do vídeo falhou: {0}", ex.Message));
        }
        finally { dec?.Dispose(); }
    }

    private double OngoingFreezeMs()
    {
        long fz = Interlocked.Read(ref _freezeStartUs);
        return fz == 0 ? 0 : (ShareCaptures.NowUs() - fz) / 1000.0;
    }

    private void Tick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _statAt < 1) return;
        double secs = now - _statAt;
        Stats = new ShareViewerStats(_w, _h, _statFrames / secs, _statBytes * 8 / 1000.0 / secs,
            _latN > 0 ? _latSum / _latN : double.NaN, _stampN > 0 ? _stampSum / _stampN : double.NaN,
            _statFrames > 0 ? _decSum / _statFrames : 0, _rttMs, (int)_depack.Lost, DecoderName ?? "", _frames, _received, _needKey,
            Interlocked.Read(ref _keyRequests), Interlocked.Read(ref _freezes), _recoveries,
            _recoveries > 0 ? _recoverySumMs / _recoveries : 0, _recoveryMaxMs, _frozenMs + OngoingFreezeMs(), _relay?.Dropped ?? 0,
            _nack.NacksSent, _nack.Recovered, _nack.GivenUp);
        if (_audLatN > 0)
        {
            AudioLatencyMs = _audLatSum / _audLatN;
            AvSyncMs = double.IsFinite(Stats.LatencyMs) ? AudioLatencyMs - Stats.LatencyMs : double.NaN;
        }
        else if (!AudioActive) { AudioLatencyMs = double.NaN; AvSyncMs = double.NaN; }
        _audLatSum = 0; _audLatN = 0;
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_DEBUG") == "1") Console.Error.WriteLine("share-client: " + Stats);
        if (++_statsLogTick % 10 == 0)
        {
            var s = Stats;
            AppLog.Info("Share", $"Recepção: {s.Width}x{s.Height} {s.Fps:F0} FPS, {s.Kbps / 1000:F1} Mbit/s, atraso {s.LatencyMs:F0} ms, " +
                                 $"ida e volta {s.RttMs:F0} ms, decodificação {s.DecodeMs:F1} ms; perdidos {s.Lost} pacotes, " +
                                 $"NACK {s.NacksSent} (recuperados {s.PacketsRecovered}), PLI {s.KeyRequests}, congelou {s.Freezes}x " +
                                 $"(volta em {s.RecoveryAvgMs:F0} ms em média)");
            if (AudioActive)
                AppLog.Info("Share", $"Recepção do som: {AudioPackets} pacotes, atraso {AudioLatencyMs:F0} ms, desvio para o vídeo {AvSyncMs:+0;-0;0} ms" +
                                     (double.IsFinite(ToneOnsetMs) ? $", bip começou {ToneOnsetMs:F0} ms depois do segundo cheio da sala" : ""));
        }
        _statAt = now;
        _statFrames = 0; _statBytes = 0; _latSum = 0; _latN = 0; _stampSum = 0; _stampN = 0; _decSum = 0;
        Changed?.Invoke();
    }

    // ---------------- Fim ----------------

    private void Close(string reason)
    {
        if (_closed) return;
        _closed = true;
        _closeReason = reason;
        Connected = false;
        AppLog.Info("Share", $"Assistir: desconectado: {reason} (perdidos {_depack.Lost} pacotes, {Interlocked.Read(ref _keyRequests)} PLI, " +
                             $"{_nack.Recovered} pacotes recuperados por NACK)");
        try { _cts.Cancel(); } catch { }
        lock (_audioLock) { try { _player?.Dispose(); } catch { } _player = null; }
        try { _pc?.close(); } catch { }
        try { _ch?.Dispose(); } catch { }
        try { Closed?.Invoke(reason); } catch { }
    }

    public string? CloseReason => _closeReason;

    public void Dispose()
    {
        if (!_closed)
        {
            List<RelayOut> outs;
            lock (_outs) outs = _outs.ToList();
            foreach (var o in outs) { SendDown(o, Json.Msg("bye", ("reason", "relay"))); CloseRelayOut(o, "saiu da sala"); }
            try { _ch?.SendAsync(Json.Msg("bye"), CancellationToken.None).Wait(300); } catch { }
            _closed = true;
            Connected = false;
            try { _cts.Cancel(); } catch { }
            try { _pc?.close(); } catch { }
            try { _ch?.Dispose(); } catch { }
            _nack.Dispose();
            _relay?.Dispose();
        }
        _decoder?.Join(TimeSpan.FromSeconds(2));
        _cipher?.Dispose();
    }
}
