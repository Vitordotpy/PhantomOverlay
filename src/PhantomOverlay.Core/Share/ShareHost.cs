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
        public required SignalingChannel Channel;
        public RTCPeerConnection? Pc;
        public RTCDataChannel? Dc;
        public volatile bool Watching;
        public DateTime JoinedUtc = DateTime.UtcNow;
        public long BytesSent, BytesAtTick;
        public double Kbps, RttMs;
        public readonly CancellationTokenSource Cts = new();
    }

    private readonly object _lock = new();
    private readonly List<Viewer> _viewers = new();
    private readonly HashSet<string> _banned = new();
    private readonly Dictionary<string, (int Count, DateTime Since)> _failures = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private ShareCipher? _cipher;
    private Thread? _sender;
    private volatile bool _stop, _forceKey;
    private volatile ShareSource? _pendingSource;
    private volatile ShareQuality? _pendingQuality;
    private ShareSource _source = new(ShareSourceKind.TestPattern);
    private ShareQuality _quality = new();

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
    public void Start(ShareSource source, ShareQuality quality, string roomName, int port = DefaultPort, string? key = null)
    {
        if (Running) throw new InvalidOperationException("sala já aberta");
        _source = source;
        _quality = quality.Clone();
        RoomName = roomName;
        Key = ShareCode.NormalizeKey(key) ?? ShareCode.NewKey();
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
            throw new InvalidOperationException(L.F("Não foi possível abrir a porta {0} para a sala: {1}", port, last?.Message ?? ""));
        _cts = new CancellationTokenSource();
        _stop = false;
        Running = true;
        _ = Task.Run(() => AcceptLoop(_listener, _cts.Token));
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
        ["v"] = 1,
    };

    public void UpdateQuality(ShareQuality q) => _pendingQuality = q.Clone();
    public void UpdateSource(ShareSource s) => _pendingSource = s;

    public List<ShareViewerInfo> Viewers
    {
        get
        {
            lock (_lock)
                return _viewers.Select(v => new ShareViewerInfo(v.Id, v.Name, v.Address,
                    v.Watching ? "watching" : "connecting", v.JoinedUtc, v.Kbps, v.RttMs)).ToList();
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
            catch (SocketException) { continue; }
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
            try { join = await ch.ReceiveAsync(hs.Token); }
            catch (CryptographicException)
            {
                CountFailure(ch.RemoteAddress);
                Trace.WriteLine($"Compartilhar tela: chave errada de {ch.RemoteAddress}");
                await ch.SendAsync(Json.Msg("denied", ("reason", "key")), roomCt, plain: true);
                return;
            }
            if (join == null || join.Str("t") != "join" || join.Str("nonce") != nonce) return;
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
                await ch.SendAsync(Json.Msg("denied", ("reason", banned ? "kicked" : "full")), roomCt);
                return;
            }
            Changed?.Invoke();
            await ch.SendAsync(Json.Msg("welcome", ("id", v.Id), ("room", RoomName), ("host", Environment.MachineName)), roomCt);
            await RunPeer(v, roomCt);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or InvalidDataException)
        {
            Trace.WriteLine($"Compartilhar tela: espectador {ch.RemoteAddress} saiu ({ex.GetType().Name}: {ex.Message})");
        }
        catch (Exception ex) { Trace.WriteLine($"Compartilhar tela: erro com {ch.RemoteAddress}: {ex}"); }
        finally
        {
            if (v != null) Remove(v);
            ch.Dispose();
        }
    }

    private async Task RunPeer(Viewer v, CancellationToken roomCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(roomCt, v.Cts.Token);
        var ct = linked.Token;
        var pc = ShareRtc.Create(sender: true);
        v.Pc = pc;
        pc.onicecandidate += c =>
        {
            if (c != null) _ = SafeSend(v, ShareRtc.Candidate(c));
        };
        pc.onconnectionstatechange += s =>
        {
            Trace.WriteLine($"Compartilhar tela: {v.Name} {s}");
            if (s == RTCPeerConnectionState.connected) { v.Watching = true; _forceKey = true; Changed?.Invoke(); }
            else if (s is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
                v.Cts.Cancel();
        };
        var dc = await pc.createDataChannel("ctl");
        v.Dc = dc;
        dc.onmessage += (_, _, data) => OnControl(v, data);

        var offer = pc.createOffer(null);
        await pc.setLocalDescription(offer);
        await v.Channel.SendAsync(Json.Msg("offer", ("sdp", offer.sdp)), ct);

        while (!ct.IsCancellationRequested)
        {
            var m = await v.Channel.ReceiveAsync(ct);
            if (m == null) break;
            switch (m.Str("t"))
            {
                case "answer":
                    var r = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = m.Str("sdp") });
                    if (r != SetDescriptionResultEnum.OK) throw new InvalidDataException($"answer: {r}");
                    break;
                case "ice":
                    ShareRtc.AddCandidate(pc, m);
                    break;
                case "bye":
                    return;
            }
        }
    }

    private void OnControl(Viewer v, byte[] data)
    {
        JsonObject? m;
        try { m = JsonNode.Parse(data) as JsonObject; } catch { return; }
        if (m == null) return;
        switch (m.Str("t"))
        {
            case "key":
                _forceKey = true;
                break;
            case "ping":
                SendControl(v, Json.Msg("pong", ("c", m.Long("c")), ("h", ShareCaptures.NowUs())));
                break;
            case "stats":
                v.RttMs = m["rtt"]?.GetValue<double>() ?? 0;
                break;
        }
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
        v.Watching = false;
        try { v.Cts.Cancel(); } catch { }
        try { v.Pc?.close(); } catch { }
        try { v.Channel.Dispose(); } catch { }
        if (removed) Changed?.Invoke();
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
        int encW = 0, encH = 0;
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
                    enc?.Dispose();
                    enc = null;
                }
                bool anyone;
                lock (_lock) anyone = _viewers.Any(v => v.Watching);
                double now = clock.Elapsed.TotalSeconds;
                if (now - statAt >= 1)
                {
                    PublishStats(now - statAt, statFrames, statBytes, encodeSum, enc, encW, encH);
                    statAt = now; statFrames = 0; statBytes = 0; encodeSum = 0;
                }
                if (!anyone)
                {
                    Thread.Sleep(50);
                    next = clock.Elapsed.TotalSeconds;
                    continue;
                }

                cap ??= ShareCaptures.Open(_source);
                int fps = Math.Clamp(_quality.Fps, 1, 120);
                if (cap.Grab(out var frame))
                {
                    var (w, h) = _quality.OutputSize(frame.Width, frame.Height);
                    if (enc == null || w != encW || h != encH)
                    {
                        enc?.Dispose();
                        enc = null;
                        var fails = new List<string>();
                        enc = H264Encoders.Open(_quality.Encoder, w, h, fps, Math.Clamp(_quality.BitrateKbps, 500, 100_000), fails, allowDownload: true);
                        EncoderNotes = fails.Count > 0 ? string.Join("; ", fails) : null;
                        (encW, encH) = (w, h);
                        _forceKey = true;
                        Changed?.Invoke();
                    }
                    bool key = _forceKey;
                    _forceKey = false;
                    uint rtpTs = (uint)(frame.CaptureUnixUs * 9 / 100);
                    double t0 = clock.Elapsed.TotalMilliseconds;
                    enc.Encode(frame, key, (au, isKey) =>
                    {
                        statBytes += au.Length;
                        List<Viewer> targets;
                        lock (_lock) targets = _viewers.Where(x => x.Watching).ToList();
                        foreach (var v in targets)
                        {
                            try
                            {
                                v.Pc!.SendVideoAt(rtpTs, au);
                                v.BytesSent += au.Length;
                            }
                            catch (Exception ex) { Trace.WriteLine($"Compartilhar tela: envio para {v.Name}: {ex.Message}"); }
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
        catch (ShareCaptureGone ex) { failure = ex.Message; }
        catch (Exception ex)
        {
            failure = ex is InvalidOperationException ? ex.Message : L.F("A transmissão parou por um erro: {0}", ex.Message);
            Trace.WriteLine("Compartilhar tela (envio): " + ex);
        }
        finally
        {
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
        Stats = new ShareHostStats(w, h, frames / secs, frames > 0 ? encodeSum / frames : 0, bytes * 8 / 1000.0 / secs,
            enc?.Id ?? "", enc?.Hardware ?? false, vs.Count(v => v.Watching));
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
        _sender?.Join(TimeSpan.FromSeconds(3));
        _sender = null;
        _cipher?.Dispose();
        _cipher = null;
        Stats = null;
        lock (_lock) { _banned.Clear(); _failures.Clear(); }
        Changed?.Invoke();
    }

    public void Dispose() => Stop();

    /// <summary>Código de convite com o endereço mais provável desta máquina na rede local.</summary>
    public string InviteCode(string? address = null) =>
        ShareCode.Format(address ?? LanDiscovery.LocalAddresses().FirstOrDefault() ?? "127.0.0.1", Port, Key);

    internal static string Describe(string state) => state == "watching" ? L.T("assistindo") : L.T("conectando");

    // Para o Trace: nada de chave no log.
    public override string ToString() => $"Sala {RoomName} porta {Port} ({_viewers.Count} espectadores)";
}
