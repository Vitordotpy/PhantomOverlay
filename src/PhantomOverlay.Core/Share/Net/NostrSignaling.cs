using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Sinalização pela internet (#29) sobre relays públicos do Nostr, sem servidor próprio.
/// - Tópico: um rótulo derivado da chave da sala (HKDF, 128 bits) vai na tag "t" dos eventos; os relays só veem esse
///   rótulo, que não revela a chave nem permite entrar.
/// - Conteúdo: a mensagem JSON cifrada com a chave da sala (AES-256-GCM, a mesma caixa da LAN, com rótulos próprios por
///   direção), com o id da sessão do espectador e a hora (mensagens com mais de 10 min de diferença são descartadas, e as
///   repetidas, pelo id do evento).
/// - Eventos efêmeros (tipo 25050): o relay repassa a quem está escutando naquele momento e não guarda. Chaves Nostr
///   descartáveis (uma por sala e uma por espectador).
/// Quem tem a chave da sala (os espectadores) consegue ler a sinalização dos outros espectadores da mesma sala (os
/// endereços de rede deles): o vídeo de cada um continua com a sua própria criptografia DTLS-SRTP.
/// </summary>
internal static class NostrRoom
{
    public const int Kind = 25050;
    private const long MaxSkewMs = 10 * 60_000;

    public static string Topic(string roomKey) => Convert.ToHexStringLower(HKDF.DeriveKey(HashAlgorithmName.SHA256,
        ShareCode.KeyBytes(roomKey), 16, Encoding.ASCII.GetBytes("PhantomOverlay share v2"), Encoding.ASCII.GetBytes("nostr topic")));

    public static JsonObject Filter(string topic) => new()
    {
        ["kinds"] = new JsonArray(Kind),
        ["#t"] = new JsonArray(topic),
        ["since"] = NostrEvent.Now() - 30,
    };

    /// <summary>Monta o evento: mensagem com a hora, cifrada, assinada com a chave Nostr descartável.</summary>
    public static JsonObject Event(byte[] secret, string topic, ShareCipher cipher, JsonObject msg, bool fromHost)
    {
        msg["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        byte[] sealedMsg = cipher.Seal(Encoding.UTF8.GetBytes(msg.ToJsonString()), fromHost ? "nostr-h2v" : "nostr-v2h");
        long now = NostrEvent.Now();
        return NostrEvent.Create(secret, Kind, new[] { new[] { "t", topic }, new[] { "expiration", (now + 120).ToString() } },
                                 Convert.ToBase64String(sealedMsg), now);
    }

    /// <summary>Abre o conteúdo de um evento (null se não for desta sala/direção ou estiver velho).</summary>
    public static JsonObject? Open(JsonObject ev, ShareCipher cipher, bool fromHost)
    {
        try
        {
            if (ev["kind"]?.GetValue<int>() != Kind) return null;
            byte[] raw = Convert.FromBase64String(ev["content"]?.GetValue<string>() ?? "");
            var plain = cipher.Open(raw, fromHost ? "nostr-h2v" : "nostr-v2h");
            if (plain == null) return null;
            if (JsonNode.Parse(plain) is not JsonObject m) return null;
            long ts = m.Long("ts");
            if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) > MaxSkewMs) return null;
            return m;
        }
        catch { return null; }
    }
}

/// <summary>Lado de quem hospeda: escuta o tópico da sala e abre uma sessão por espectador que manda "join".</summary>
internal sealed class NostrHostSignaling : IDisposable
{
    private readonly NostrRelayPool _pool;
    private readonly ShareCipher _cipher;
    private readonly byte[] _secret = Bip340.NewPrivateKey();
    private readonly string _topic;
    private readonly object _lock = new();
    private readonly Dictionary<string, NostrSession> _sessions = new();
    private readonly HashSet<string> _ended = new();

    /// <summary>Um espectador novo pediu para entrar (sessão e a mensagem "join"). Thread do relay.</summary>
    public event Action<NostrSession, JsonObject>? Joined;
    public event Action? Changed;

    public NostrHostSignaling(string roomKey, ShareCipher cipher)
    {
        _cipher = cipher;
        _topic = NostrRoom.Topic(roomKey);
        _pool = new NostrRelayPool(NostrRelayPool.Configured, "Nostr (sala)");
        _pool.EventReceived += OnEvent;
        _pool.Changed += () => Changed?.Invoke();
    }

    public int Listening => _pool.Listening;
    public int Total => _pool.Total;
    public string Describe() => _pool.Describe();

    public Task<int> StartAsync() => _pool.StartAsync(NostrRoom.Filter(_topic), TimeSpan.FromSeconds(10));

    private void OnEvent(JsonObject ev)
    {
        var m = NostrRoom.Open(ev, _cipher, fromHost: false);
        if (m == null) return;
        string sid = m.Str("s");
        if (sid.Length is < 8 or > 64) return;
        NostrSession? session;
        bool isNew = false;
        lock (_lock)
        {
            if (_ended.Contains(sid)) return;
            if (!_sessions.TryGetValue(sid, out session))
            {
                if (m.Str("t") != "join") return;
                session = new NostrSession(this, sid);
                _sessions[sid] = session;
                isNew = true;
            }
        }
        if (isNew) Joined?.Invoke(session, m);
        else if (m.Str("t") != "join") session.Deliver(m); // "join" repetido (quem assiste reenvia até ter resposta)
    }

    internal async Task Publish(string sid, JsonObject msg)
    {
        msg["s"] = sid;
        var ev = NostrRoom.Event(_secret, _topic, _cipher, msg, fromHost: true);
        int n = await _pool.PublishAsync(ev);
        if (n == 0) throw new IOException("nenhum relay do Nostr conectado");
    }

    internal void End(string sid)
    {
        lock (_lock)
        {
            _sessions.Remove(sid);
            _ended.Add(sid);
        }
    }

    public void Dispose() => _pool.Dispose();
}

/// <summary>Uma sessão (um espectador) dentro da sinalização Nostr de quem hospeda.</summary>
internal sealed class NostrSession : IShareSignal
{
    private readonly NostrHostSignaling _owner;
    private readonly Channel<JsonObject> _in = Channel.CreateUnbounded<JsonObject>();
    public string Sid { get; }
    public string RemoteAddress => "";

    public NostrSession(NostrHostSignaling owner, string sid) { _owner = owner; Sid = sid; }

    internal void Deliver(JsonObject m) => _in.Writer.TryWrite(m);

    public Task SendAsync(JsonObject msg, CancellationToken ct) => _owner.Publish(Sid, msg);

    public async Task<JsonObject?> ReceiveAsync(CancellationToken ct)
    {
        try { return await _in.Reader.ReadAsync(ct); }
        catch (ChannelClosedException) { return null; }
    }

    public void Dispose()
    {
        _in.Writer.TryComplete();
        _owner.End(Sid);
    }
}

/// <summary>Lado de quem assiste: a própria conexão com os relays e uma sessão com o host.</summary>
internal sealed class NostrViewerSignaling : IShareSignal
{
    private readonly NostrRelayPool _pool;
    private readonly ShareCipher _cipher;
    private readonly byte[] _secret = Bip340.NewPrivateKey();
    private readonly string _topic;
    private readonly Channel<JsonObject> _in = Channel.CreateUnbounded<JsonObject>();
    public string Sid { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    public string RemoteAddress => "";

    public NostrViewerSignaling(string roomKey, ShareCipher cipher)
    {
        _cipher = cipher;
        _topic = NostrRoom.Topic(roomKey);
        _pool = new NostrRelayPool(NostrRelayPool.Configured, "Nostr (assistir)");
        _pool.EventReceived += ev =>
        {
            var m = NostrRoom.Open(ev, _cipher, fromHost: true);
            if (m != null && m.Str("s") == Sid) _in.Writer.TryWrite(m);
        };
    }

    public int Listening => _pool.Listening;
    public int Total => _pool.Total;
    public string Describe() => _pool.Describe();

    public Task<int> StartAsync() => _pool.StartAsync(NostrRoom.Filter(_topic), TimeSpan.FromSeconds(10));

    public async Task SendAsync(JsonObject msg, CancellationToken ct)
    {
        msg["s"] = Sid;
        int n = await _pool.PublishAsync(NostrRoom.Event(_secret, _topic, _cipher, msg, fromHost: false));
        if (n == 0) throw new IOException("nenhum relay do Nostr conectado");
    }

    public async Task<JsonObject?> ReceiveAsync(CancellationToken ct)
    {
        try { return await _in.Reader.ReadAsync(ct); }
        catch (ChannelClosedException) { return null; }
    }

    public void Dispose()
    {
        _in.Writer.TryComplete();
        _pool.Dispose();
    }
}
