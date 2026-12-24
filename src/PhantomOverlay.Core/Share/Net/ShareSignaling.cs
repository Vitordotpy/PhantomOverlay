using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Cifra das mensagens de sinalização com a chave da sala: AES-256-GCM com chave derivada por HKDF-SHA256. Quem não tem a
/// chave não consegue nem ler (SDP, endereços) nem escrever (entrar ou trocar a impressão digital do DTLS). A mesma caixa
/// serve para a sinalização pela internet da fase 2 (#29), que passa por relays públicos.
/// </summary>
public sealed class ShareCipher : IDisposable
{
    private readonly AesGcm _aes;
    private const int NonceSize = 12, TagSize = 16;

    public ShareCipher(string roomKey)
    {
        byte[] ikm = ShareCode.KeyBytes(roomKey);
        byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Encoding.ASCII.GetBytes("PhantomOverlay share v1"),
                                    Encoding.ASCII.GetBytes("signaling"));
        _aes = new AesGcm(key, TagSize);
    }

    /// <summary>nonce(12) | tag(16) | texto cifrado. <paramref name="label"/> amarra a direção (host→viewer ou o contrário).</summary>
    public byte[] Seal(ReadOnlySpan<byte> plain, string label)
    {
        var outBuf = new byte[NonceSize + TagSize + plain.Length];
        var nonce = outBuf.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        _aes.Encrypt(nonce, plain, outBuf.AsSpan(NonceSize + TagSize), outBuf.AsSpan(NonceSize, TagSize), Encoding.ASCII.GetBytes(label));
        return outBuf;
    }

    /// <summary>null se a chave não confere ou a mensagem foi alterada.</summary>
    public byte[]? Open(ReadOnlySpan<byte> sealedMsg, string label)
    {
        if (sealedMsg.Length < NonceSize + TagSize) return null;
        var plain = new byte[sealedMsg.Length - NonceSize - TagSize];
        try
        {
            _aes.Decrypt(sealedMsg[..NonceSize], sealedMsg[(NonceSize + TagSize)..], sealedMsg.Slice(NonceSize, TagSize), plain,
                         Encoding.ASCII.GetBytes(label));
            return plain;
        }
        catch (AuthenticationTagMismatchException) { return null; }
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>
/// Canal de sinalização por TCP: quadros com 4 bytes de tamanho (big-endian) e o conteúdo. O primeiro quadro de cada lado
/// é em claro (apresentação e desafio); depois tudo vai cifrado com <see cref="ShareCipher"/>. Mensagens em JSON com o
/// campo "t" (tipo).
/// </summary>
internal sealed class SignalingChannel : IShareSignal
{
    public const int MaxFrame = 256 * 1024;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private ShareCipher? _cipher;
    private string _sendLabel = "", _recvLabel = "";

    public string RemoteAddress { get; }

    public SignalingChannel(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        RemoteAddress = (tcp.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address.MapToIPv4().ToString() ?? "?";
    }

    /// <summary>Passa a cifrar. <paramref name="isHost"/> escolhe os rótulos de direção.</summary>
    public void StartCipher(ShareCipher cipher, bool isHost)
    {
        _cipher = cipher;
        _sendLabel = isHost ? "h2v" : "v2h";
        _recvLabel = isHost ? "v2h" : "h2v";
    }

    public async Task SendAsync(JsonObject msg, CancellationToken ct, bool plain)
    {
        byte[] body = Encoding.UTF8.GetBytes(msg.ToJsonString());
        if (!plain)
        {
            if (_cipher == null) throw new InvalidOperationException("canal sem cifra");
            body = _cipher.Seal(body, _sendLabel);
        }
        var head = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(head, body.Length);
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(head, ct);
            await _stream.WriteAsync(body, ct);
            await _stream.FlushAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>Próxima mensagem; null = conexão fechada. Lança <see cref="CryptographicException"/> se não decifrar.</summary>
    /// <param name="allowPlainDenied">Aceita também a recusa em claro do host ("denied"), que vem quando a chave não confere.</param>
    public Task SendAsync(JsonObject msg, CancellationToken ct) => SendAsync(msg, ct, false);
    public Task<JsonObject?> ReceiveAsync(CancellationToken ct) => ReceiveAsync(ct, false, false);

    public async Task<JsonObject?> ReceiveAsync(CancellationToken ct, bool plain, bool allowPlainDenied = false)
    {
        var head = new byte[4];
        if (!await ReadExact(head, ct)) return null;
        int len = BinaryPrimitives.ReadInt32BigEndian(head);
        if (len <= 0 || len > MaxFrame) throw new InvalidDataException($"quadro de sinalização inválido ({len} bytes)");
        var body = new byte[len];
        if (!await ReadExact(body, ct)) return null;
        if (!plain)
        {
            if (_cipher == null) throw new InvalidOperationException("canal sem cifra");
            var opened = _cipher.Open(body, _recvLabel);
            if (opened == null && allowPlainDenied && TryPlainDenied(body) is { } denied) return denied;
            body = opened ?? throw new CryptographicException("chave da sala não confere");
        }
        return JsonNode.Parse(body) as JsonObject ?? throw new InvalidDataException("mensagem de sinalização inválida");
    }

    private static JsonObject? TryPlainDenied(byte[] body)
    {
        try { return JsonNode.Parse(body) is JsonObject o && o.Str("t") == "denied" ? o : null; }
        catch { return null; }
    }

    private async Task<bool> ReadExact(byte[] buf, CancellationToken ct)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int n = await _stream.ReadAsync(buf.AsMemory(got), ct);
            if (n == 0) return false;
            got += n;
        }
        return true;
    }

    public void Dispose()
    {
        try { _tcp.Close(); } catch { }
        _tcp.Dispose();
    }
}

internal static class Json
{
    public static string Str(this JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";
    public static long Long(this JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue(out long l) ? l : 0;
    public static JsonObject Msg(string type, params (string K, JsonNode? V)[] fields)
    {
        var o = new JsonObject { ["t"] = type };
        foreach (var (k, v) in fields) o[k] = v;
        return o;
    }
    public static string Serialize(JsonObject o) => o.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
}
