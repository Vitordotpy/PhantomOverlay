using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Troca manual de dois códigos, quando nenhum relay do Nostr responde (#29): quem assiste manda o pedido (oferta WebRTC
/// com todos os candidatos), quem hospeda devolve a resposta. Cada código é a mensagem JSON comprimida (Deflate) e
/// cifrada com a chave da sala (AES-GCM, rótulo por direção), em base64url com um prefixo que diz o que é. Quem não tem a
/// chave não lê nem forja; nada da chave vai no código.
/// </summary>
internal static class ShareManualCode
{
    public const string RequestPrefix = "PO-PEDIDO-", AnswerPrefix = "PO-RESPOSTA-";

    public static string Pack(JsonObject msg, ShareCipher cipher, bool fromHost)
    {
        byte[] json = Encoding.UTF8.GetBytes(msg.ToJsonString());
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(json);
        byte[] sealedMsg = cipher.Seal(ms.ToArray(), fromHost ? "manual-h2v" : "manual-v2h");
        string b64 = Convert.ToBase64String(sealedMsg).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (fromHost ? AnswerPrefix : RequestPrefix) + b64;
    }

    /// <summary>null se não for um código do tipo esperado ou se a chave não confere.</summary>
    public static JsonObject? Unpack(string text, ShareCipher cipher, bool fromHost)
    {
        string prefix = fromHost ? AnswerPrefix : RequestPrefix;
        text = new string((text ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
        int at = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        string b64 = text[(at + prefix.Length)..].Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        byte[] raw;
        try { raw = Convert.FromBase64String(b64); } catch { return null; }
        var opened = cipher.Open(raw, fromHost ? "manual-h2v" : "manual-v2h");
        if (opened == null) return null;
        try
        {
            using var z = new DeflateStream(new MemoryStream(opened), CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            z.CopyTo(outMs);
            return JsonNode.Parse(outMs.ToArray()) as JsonObject;
        }
        catch { return null; }
    }

    public static bool LooksLikeRequest(string? text) => (text ?? "").Contains(RequestPrefix, StringComparison.OrdinalIgnoreCase);
    public static bool LooksLikeAnswer(string? text) => (text ?? "").Contains(AnswerPrefix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Canal de sinalização entre quem hospeda e um espectador, qualquer que seja o transporte (TCP, Nostr, manual).</summary>
internal interface IShareSignal : IDisposable
{
    /// <summary>Endereço do outro lado para o log e para bloqueios ("" quando o transporte não mostra, como no Nostr).</summary>
    string RemoteAddress { get; }
    Task SendAsync(JsonObject msg, CancellationToken ct);
    /// <summary>Próxima mensagem; null = o canal fechou.</summary>
    Task<JsonObject?> ReceiveAsync(CancellationToken ct);
}

/// <summary>
/// Sinalização da troca manual: não há canal depois dos códigos. O que se manda vai para uma lista (os candidatos que
/// chegam depois do código já não têm como ir) e a recepção espera até o fim da sessão.
/// </summary>
internal sealed class ManualSignal : IShareSignal
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string RemoteAddress => "";
    public List<JsonObject> Sent { get; } = new();
    public Task SendAsync(JsonObject msg, CancellationToken ct) { lock (Sent) Sent.Add(msg); return Task.CompletedTask; }
    public async Task<JsonObject?> ReceiveAsync(CancellationToken ct)
    {
        try { await _closed.Task.WaitAsync(ct); } catch (OperationCanceledException) { throw; }
        return null;
    }
    public void Dispose() => _closed.TrySetResult();
}
