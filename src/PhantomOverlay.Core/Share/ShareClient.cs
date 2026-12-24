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

    private SignalingChannel? _ch;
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
        if (DropPercent > 0) _relay = new LossyRelay(DropPercent);
    }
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
    public string Route => ShareRoutes.Text(RouteKind);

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
        _ch = new SignalingChannel(tcp);
        try
        {
            var hello = await _ch.ReceiveAsync(token, plain: true);
            if (hello == null) throw new InvalidOperationException(L.T("A sala fechou a conexão."));
            if (hello.Str("t") == "denied") throw Denied(hello.Str("reason"));
            if (hello.Str("t") != "hello" || hello.Str("app") != "PhantomOverlay")
                throw new InvalidOperationException(L.F("{0} não é uma sala do PhantomOverlay.", Endpoint));
            RoomName = hello.Str("room");
            _cipher = new ShareCipher(key);
            _ch.StartCipher(_cipher, isHost: false);
            await _ch.SendAsync(Json.Msg("join", ("name", viewerName), ("id", ClientId), ("nonce", hello.Str("nonce"))), token);
            var welcome = await _ch.ReceiveAsync(token, allowPlainDenied: true);
            if (welcome == null) throw new InvalidOperationException(L.T("A sala fechou a conexão."));
            if (welcome.Str("t") == "denied") throw Denied(welcome.Str("reason"));
            if (welcome.Str("t") != "welcome") throw new InvalidOperationException(L.T("Resposta inesperada da sala."));
            HostName = welcome.Str("host");
            AppLog.Info("Share", $"Assistir: entrou na sala \"{RoomName}\" de {HostName}; negociando o vídeo (WebRTC)");

            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pc = ShareRtc.Create(sender: false);
            _pc = pc;
            pc.onicecandidate += c =>
            {
                if (c != null && _relay == null) _ = SafeSend(ShareRtc.Candidate(c));
            };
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
                    Close(L.T("A conexão com a sala caiu."));
                }
            };
            pc.oniceconnectionstatechange += s => AppLog.Info("Share", $"Assistir: ICE {s}");
            pc.ondatachannel += dc =>
            {
                _dc = dc;
                dc.onmessage += (_, _, data) => OnControl(data);
                dc.onopen += Ping;
                if (dc.readyState == RTCDataChannelState.open) Ping();
            };
            // A remontagem é nossa (H264Depacketizer), para saber quando um quadro chegou com buraco.
            pc.OnRtpPacketReceived += (_, media, pkt) =>
            {
                if (media != SDPMediaTypesEnum.video || pkt.Header.PayloadType != ShareRtc.PayloadType) return;
                _remoteSsrc = pkt.Header.SyncSource;
                _nack.Push(pkt.Header.SequenceNumber, pkt.Header.Timestamp, pkt.Header.MarkerBit != 0, pkt.Payload);
            };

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
        RouteKind = ShareRtc.Route(pair.Local, pair.Remote);
        AppLog.Info("Share", $"Assistir: conectado ({ShareRoutes.Id(RouteKind)}): {ShareRtc.Describe(pair.Local, pair.Remote)}");
    }

    private static InvalidOperationException Denied(string reason) => new ShareJoinException(reason == "key" ? ShareJoinFailure.WrongKey : ShareJoinFailure.Denied, reason switch
    {
        "key" => L.T("Chave errada: confira o código com quem hospeda."),
        "kicked" => L.T("Quem hospeda tirou você desta sala."),
        "full" => L.F("A sala está cheia (máximo de {0} espectadores).", ShareHost.MaxViewers),
        "blocked" => L.T("Muitas tentativas com a chave errada: espere um minuto."),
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
                        if (_relay != null) m["candidate"] = _relay.Rewrite(m.Str("candidate"));
                        ShareRtc.AddCandidate(pc, m);
                        break;
                    case "bye":
                        Close(m.Str("reason") == "kicked" ? L.T("Quem hospeda tirou você desta sala.") : L.T("Quem hospeda encerrou a sala."));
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
            SendControl(Json.Msg("stats", ("rtt", double.IsNaN(_rttMs) ? 0 : Math.Round(_rttMs, 2)), ("route", ShareRoutes.Id(RouteKind))));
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
                Close(m.Str("reason") == "kicked" ? L.T("Quem hospeda tirou você desta sala.") : L.T("Quem hospeda encerrou a sala."));
                break;
            case "viewers":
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
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_DEBUG") == "1") Console.Error.WriteLine("share-client: " + Stats);
        if (++_statsLogTick % 10 == 0)
        {
            var s = Stats;
            AppLog.Info("Share", $"Recepção: {s.Width}x{s.Height} {s.Fps:F0} FPS, {s.Kbps / 1000:F1} Mbit/s, atraso {s.LatencyMs:F0} ms, " +
                                 $"ida e volta {s.RttMs:F0} ms, decodificação {s.DecodeMs:F1} ms; perdidos {s.Lost} pacotes, " +
                                 $"NACK {s.NacksSent} (recuperados {s.PacketsRecovered}), PLI {s.KeyRequests}, congelou {s.Freezes}x " +
                                 $"(volta em {s.RecoveryAvgMs:F0} ms em média)");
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
        try { _pc?.close(); } catch { }
        try { _ch?.Dispose(); } catch { }
        try { Closed?.Invoke(reason); } catch { }
    }

    public string? CloseReason => _closeReason;

    public void Dispose()
    {
        if (!_closed)
        {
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
