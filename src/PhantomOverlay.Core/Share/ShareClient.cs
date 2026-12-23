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
/// exato no mesmo PC). Se um pacote se perde, descarta até o próximo quadro-chave e pede um ao host (sem imagem borrada).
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
    private volatile bool _needKey = true, _gap;
    private int _lastSeq = -1;
    private long _keyAskedAt;
    private double _clockOffsetUs = double.NaN, _rttMs = double.NaN;

    // Medições (zeradas a cada segundo)
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _statAt;
    private int _statFrames, _lost, _w, _h;
    private long _statBytes, _frames, _received;
    private readonly object _statLock = new();
    private double _latSum, _stampSum, _decSum;
    private int _latN, _stampN;

    public string RoomName { get; private set; } = "";
    public string HostName { get; private set; } = "";
    public string Endpoint { get; private set; } = "";
    public ShareViewerStats? Stats { get; private set; }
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

    /// <summary>Conecta e espera o vídeo começar (até ~15 s). Lança exceção com mensagem traduzida.</summary>
    /// <summary>
    /// Conecta fora da thread de quem chamou (em geral, a da interface): assim nenhum await do SIPSorcery ou daqui continua
    /// no contexto da interface, e a recepção dos pacotes nunca disputa a thread com o desenho da janela.
    /// </summary>
    public Task ConnectAsync(string host, int port, string key, string viewerName, CancellationToken ct = default) =>
        Task.Run(() => ConnectCoreAsync(host, port, key, viewerName, ct), CancellationToken.None);

    private async Task ConnectCoreAsync(string host, int port, string key, string viewerName, CancellationToken ct)
    {
        Endpoint = $"{host}:{port}";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(20));
        var token = linked.Token;
        var tcp = new TcpClient();
        try { await tcp.ConnectAsync(host, port, token); }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            tcp.Dispose();
            throw new InvalidOperationException(L.F("Não foi possível conectar em {0}: a sala está aberta e na mesma rede?", Endpoint), ex);
        }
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

            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pc = ShareRtc.Create(sender: false);
            _pc = pc;
            pc.onicecandidate += c =>
            {
                if (c != null) _ = SafeSend(ShareRtc.Candidate(c));
            };
            pc.onconnectionstatechange += s =>
            {
                Trace.WriteLine($"Compartilhar tela (assistir): {s}");
                if (s == RTCPeerConnectionState.connected) connected.TrySetResult();
                else if (s is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
                {
                    connected.TrySetException(new InvalidOperationException(L.T("A conexão de vídeo falhou (ICE/DTLS).")));
                    Close(L.T("A conexão com a sala caiu."));
                }
            };
            pc.ondatachannel += dc =>
            {
                _dc = dc;
                dc.onmessage += (_, _, data) => OnControl(data);
                dc.onopen += () => { SendControl(Json.Msg("key")); Ping(); };
                if (dc.readyState == RTCDataChannelState.open) { SendControl(Json.Msg("key")); Ping(); }
            };
            pc.OnRtpPacketReceived += (_, media, pkt) =>
            {
                if (media != SDPMediaTypesEnum.video) return;
                int seq = pkt.Header.SequenceNumber;
                if (_lastSeq >= 0)
                {
                    int expected = (_lastSeq + 1) & 0xFFFF;
                    if (seq != expected)
                    {
                        int diff = (seq - expected) & 0xFFFF;
                        if (diff < 0x8000) { _lost += diff; _gap = true; }
                        else return; // atrasado/duplicado
                    }
                }
                _lastSeq = seq;
            };
            pc.OnVideoFrameReceived += (_, ts, frame, _) => OnFrame(frame, ts);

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
            Dispose();
            throw new InvalidOperationException(L.T("A sala não respondeu a tempo."));
        }
        catch (CryptographicException)
        {
            Dispose();
            throw new InvalidOperationException(L.T("Chave errada: confira o código com quem hospeda."));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static InvalidOperationException Denied(string reason) => new(reason switch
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
                        var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = m.Str("sdp") });
                        if (r != SetDescriptionResultEnum.OK) throw new InvalidDataException($"offer: {r}");
                        var answer = pc.createAnswer(null);
                        await pc.setLocalDescription(answer);
                        await _ch.SendAsync(Json.Msg("answer", ("sdp", answer.sdp)), ct);
                        break;
                    case "ice":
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
            SendControl(Json.Msg("stats", ("rtt", double.IsNaN(_rttMs) ? 0 : Math.Round(_rttMs, 2))));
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
        }
    }

    // ---------------- Recepção e decodificação ----------------

    private void OnFrame(byte[] frame, uint ts)
    {
        if (_closed) return;
        _statBytes += frame.Length;
        _received++;
        bool gap = _gap;
        _gap = false;
        bool key = ShareRtc.IsKeyFrame(frame);
        if (gap && !key) _needKey = true;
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
            _needKey = true;
            AskKey();
        }
    }

    private void AskKey()
    {
        long now = Environment.TickCount64;
        if (now - _keyAskedAt < 300) return;
        _keyAskedAt = now;
        SendControl(Json.Msg("key"));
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
                if (!ok)
                {
                    _needKey = true;
                    AskKey();
                }
                lock (_statLock) Tick();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.WriteLine("Compartilhar tela (decodificação): " + ex);
            Close(ex is InvalidOperationException ? ex.Message : L.F("A decodificação do vídeo falhou: {0}", ex.Message));
        }
        finally { dec?.Dispose(); }
    }

    private void Tick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _statAt < 1) return;
        double secs = now - _statAt;
        Stats = new ShareViewerStats(_w, _h, _statFrames / secs, _statBytes * 8 / 1000.0 / secs,
            _latN > 0 ? _latSum / _latN : double.NaN, _stampN > 0 ? _stampSum / _stampN : double.NaN,
            _statFrames > 0 ? _decSum / _statFrames : 0, _rttMs, _lost, DecoderName ?? "", _frames, _received, _needKey);
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_DEBUG") == "1") Console.Error.WriteLine("share-client: " + Stats);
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
        }
        _decoder?.Join(TimeSpan.FromSeconds(2));
        _cipher?.Dispose();
    }
}
