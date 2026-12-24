using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Cliente mínimo do Nostr (NIP-01) para a sinalização pela internet (#29): conecta em vários relays públicos ao mesmo
/// tempo por WebSocket, assina um filtro e publica eventos efêmeros (tipo 20000-29999: o relay repassa a quem está
/// escutando e não guarda). Basta um relay funcionando; os eventos repetidos (o mesmo evento chega por vários relays)
/// são descartados pelo id. Quem cai é reconectado enquanto a sala existir.
/// O conteúdo dos eventos já vem cifrado com a chave da sala (NostrSignaling); aqui só transporte.
/// </summary>
internal sealed class NostrRelayPool : IDisposable
{
    /// <summary>Relays públicos gratuitos que aceitam eventos efêmeros sem cadastro (conferidos em 12/2026).</summary>
    public static readonly string[] DefaultRelays =
    {
        "wss://relay.damus.io",
        "wss://nos.lol",
        "wss://relay.primal.net",
        "wss://nostr.mom",
        "wss://offchain.pub",
        "wss://relay.nostr.net",
    };

    /// <summary>Relays em uso: PHANTOM_SHARE_RELAYS (separados por vírgula) troca a lista, para testes.</summary>
    public static string[] Configured =>
        Environment.GetEnvironmentVariable("PHANTOM_SHARE_RELAYS") is { Length: > 0 } env
            ? env.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : DefaultRelays;

    private sealed class Relay
    {
        public required string Url;
        public ClientWebSocket? Ws;
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public volatile bool Open, Eose;
        public int Failures;
        public string? LastError;
        public long Received, Published, Accepted, Rejected;
    }

    private readonly List<Relay> _relays;
    private readonly string _tag;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, long> _seen = new();
    private readonly string _subId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    private JsonObject? _filter;
    private TaskCompletionSource _firstEose = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _closedAll;

    /// <summary>Evento novo (já sem repetidos), na thread do relay que entregou primeiro.</summary>
    public event Action<JsonObject>? EventReceived;
    /// <summary>Relays conectados mudou (qualquer thread).</summary>
    public event Action? Changed;

    public NostrRelayPool(IEnumerable<string> urls, string logTag)
    {
        _relays = urls.Select(u => new Relay { Url = u }).ToList();
        _tag = logTag;
    }

    public int Total => _relays.Count;
    public int Connected => _relays.Count(r => r.Open);
    /// <summary>Relays que já responderam à assinatura (EOSE): estão ouvindo de verdade.</summary>
    public int Listening => _relays.Count(r => r.Open && r.Eose);

    /// <summary>Resumo para o log, sem nada da sala: "damus.io ok, nos.lol erro (...)".</summary>
    public string Describe() => string.Join(", ", _relays.Select(r =>
        $"{Host(r.Url)} {(r.Open ? (r.Eose ? "ouvindo" : "conectado") : "fora" + (r.LastError != null ? $" ({r.LastError})" : ""))}" +
        (r.Published > 0 ? $" {r.Accepted}/{r.Published} aceitos" : "")));

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    /// <summary>
    /// Conecta em todos e assina o filtro. Termina quando o primeiro relay confirma a assinatura (EOSE) ou, se nenhum
    /// confirmar, depois de <paramref name="timeout"/>. Devolve quantos estão ouvindo.
    /// </summary>
    public async Task<int> StartAsync(JsonObject filter, TimeSpan timeout)
    {
        _filter = filter;
        foreach (var r in _relays) _ = Task.Run(() => RelayLoop(r));
        try { await _firstEose.Task.WaitAsync(timeout, _cts.Token); } catch { }
        // Um pouco mais para os outros relays confirmarem também (publicar em mais de um ajuda).
        try { await Task.Delay(300, _cts.Token); } catch { }
        return Listening;
    }

    private async Task RelayLoop(Relay r)
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws.Options.SetRequestHeader("User-Agent", "PhantomOverlay");
            try
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(8));
                    await ws.ConnectAsync(new Uri(r.Url), connectCts.Token);
                }
                r.Ws = ws;
                r.Open = true;
                r.Failures = 0;
                r.LastError = null;
                Changed?.Invoke();
                if (_filter != null) await SendRaw(r, new JsonArray("REQ", _subId, _filter.DeepClone()).ToJsonString());
                await ReceiveLoop(r, ws, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                r.LastError = ex is OperationCanceledException ? "tempo esgotado" : Short(ex);
            }
            catch (OperationCanceledException) { }
            finally
            {
                bool was = r.Open;
                r.Open = false;
                r.Eose = false;
                try { ws.Dispose(); } catch { }
                if (was) Changed?.Invoke();
            }
            if (ct.IsCancellationRequested) break;
            r.Failures++;
            if (r.Failures == 1 || r.Failures % 10 == 0)
                AppLog.Info("Share", $"{_tag}: relay {Host(r.Url)} fora ({r.LastError ?? "conexão fechada"}); tentando de novo");
            // Todos fora e nenhum chegou a ouvir: libera quem espera em StartAsync.
            if (_relays.All(x => !x.Open && x.Failures > 0) && Interlocked.Exchange(ref _closedAll, 1) == 0)
                AppLog.Warn("Share", $"{_tag}: nenhum relay conectou ({Describe()})");
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(5, r.Failures))), ct); } catch { break; }
        }
    }

    private static string Short(Exception ex)
    {
        var e = ex;
        while (e.InnerException != null) e = e.InnerException;
        string m = e.Message;
        return m.Length > 80 ? m[..80] : m;
    }

    private async Task ReceiveLoop(Relay r, ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        var msg = new MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) { r.LastError = "relay fechou"; break; }
            msg.Write(buf, 0, res.Count);
            if (msg.Length > 512 * 1024) { r.LastError = "mensagem grande demais"; break; }
            if (!res.EndOfMessage) continue;
            JsonArray? a = null;
            try { a = JsonNode.Parse(msg.GetBuffer().AsSpan(0, (int)msg.Length)) as JsonArray; } catch { }
            msg.SetLength(0);
            if (a == null || a.Count < 2) continue;
            switch ((string?)a[0])
            {
                case "EVENT" when a.Count >= 3 && a[2] is JsonObject ev:
                    Interlocked.Increment(ref r.Received);
                    string id = ev["id"]?.GetValue<string>() ?? "";
                    if (id.Length != 64 || !_seen.TryAdd(id, Environment.TickCount64)) break;
                    if (_seen.Count > 4000) Trim();
                    try { EventReceived?.Invoke(ev); }
                    catch (Exception ex) { AppLog.Warn("Share", $"{_tag}: erro ao tratar evento: {ex.Message}"); }
                    break;
                case "EOSE":
                    if (!r.Eose)
                    {
                        r.Eose = true;
                        _firstEose.TrySetResult();
                        Changed?.Invoke();
                    }
                    break;
                case "OK" when a.Count >= 3:
                    bool ok = a[2] is JsonValue v && v.TryGetValue(out bool b) && b;
                    if (ok) Interlocked.Increment(ref r.Accepted);
                    else
                    {
                        if (Interlocked.Increment(ref r.Rejected) <= 2)
                            AppLog.Warn("Share", $"{_tag}: relay {Host(r.Url)} recusou um evento: {Clip(a.Count > 3 ? (string?)a[3] : "")}");
                    }
                    break;
                case "CLOSED":
                    r.Eose = false;
                    AppLog.Warn("Share", $"{_tag}: relay {Host(r.Url)} encerrou a assinatura: {Clip(a.Count > 2 ? (string?)a[2] : "")}");
                    break;
                case "NOTICE":
                    AppLog.Info("Share", $"{_tag}: aviso do relay {Host(r.Url)}: {Clip((string?)a[1])}");
                    break;
            }
        }
    }

    private static string Clip(string? s) => s == null ? "" : s.Length > 120 ? s[..120] : s;

    private void Trim()
    {
        long cut = Environment.TickCount64 - 10 * 60_000;
        foreach (var kv in _seen) if (kv.Value < cut) _seen.TryRemove(kv.Key, out _);
    }

    private static async Task SendRaw(Relay r, string text)
    {
        var ws = r.Ws;
        if (ws == null || ws.State != WebSocketState.Open) throw new WebSocketException("relay fechado");
        byte[] data = Encoding.UTF8.GetBytes(text);
        await r.SendLock.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ws.SendAsync(data, WebSocketMessageType.Text, true, cts.Token);
        }
        finally { r.SendLock.Release(); }
    }

    /// <summary>Publica em todos os relays abertos. Devolve em quantos o envio saiu (a confirmação "OK" chega depois).</summary>
    public async Task<int> PublishAsync(JsonObject ev)
    {
        string id = ev["id"]?.GetValue<string>() ?? "";
        _seen.TryAdd(id, Environment.TickCount64); // o próprio evento volta pela assinatura: ignora
        string text = new JsonArray("EVENT", ev.DeepClone()).ToJsonString();
        var open = _relays.Where(r => r.Open).ToList();
        var results = await Task.WhenAll(open.Select(async r =>
        {
            try
            {
                await SendRaw(r, text);
                Interlocked.Increment(ref r.Published);
                return 1;
            }
            catch { return 0; }
        }));
        return results.Sum();
    }

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        foreach (var r in _relays)
        {
            var ws = r.Ws;
            if (ws == null) continue;
            // Fecha educadamente (CLOSE da assinatura), sem esperar muito.
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    byte[] close = Encoding.UTF8.GetBytes(new JsonArray("CLOSE", _subId).ToJsonString());
                    ws.SendAsync(close, WebSocketMessageType.Text, true, CancellationToken.None).Wait(300);
                    ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(300);
                }
            }
            catch { }
            try { ws.Dispose(); } catch { }
        }
    }
}

/// <summary>Eventos do Nostr: id (SHA-256 da serialização do NIP-01) e assinatura BIP-340.</summary>
internal static class NostrEvent
{
    public static JsonObject Create(byte[] secret, int kind, IEnumerable<string[]> tags, string content, long createdAt)
    {
        string pub = Convert.ToHexStringLower(Bip340.PublicKey(secret));
        var tagArr = new JsonArray(tags.Select(t => (JsonNode)new JsonArray(t.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())).ToArray());
        // Serialização exata do NIP-01: [0,pubkey,created_at,kind,tags,content], sem espaços, só os escapes mínimos.
        var sb = new StringBuilder();
        sb.Append("[0,\"").Append(pub).Append("\",").Append(createdAt).Append(',').Append(kind).Append(",[");
        bool firstTag = true;
        foreach (var t in tags)
        {
            if (!firstTag) sb.Append(',');
            firstTag = false;
            sb.Append('[').Append(string.Join(',', t.Select(Quote))).Append(']');
        }
        sb.Append("],").Append(Quote(content)).Append(']');
        byte[] id = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        byte[] sig = Bip340.Sign(id, secret);
        return new JsonObject
        {
            ["id"] = Convert.ToHexStringLower(id),
            ["pubkey"] = pub,
            ["created_at"] = createdAt,
            ["kind"] = kind,
            ["tags"] = tagArr,
            ["content"] = content,
            ["sig"] = Convert.ToHexStringLower(sig),
        };
    }

    /// <summary>Escape de string do NIP-01: \" \\ \n \r \t \b \f e o resto dos controles como \u00XX.</summary>
    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
