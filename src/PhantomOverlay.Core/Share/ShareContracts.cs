using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PhantomOverlay.Share;

// Compartilhar tela (#28 rede local, #29 internet). Quem hospeda cria uma sala (ShareHost), quem assiste entra pelo próprio
// app (ShareClient). Sem servidor: a sinalização é direta por TCP na rede local (ShareSignaling) ou por relays públicos do
// Nostr / troca manual de códigos pela internet (NostrSignaling, ShareManualCode), sempre cifrada com a chave da sala; o
// vídeo vai por WebRTC (SIPSorcery: ICE com STUN e porta aberta no roteador, DTLS-SRTP), H.264 pela placa de vídeo
// (FFmpeg embutido) ou por software. Repasse/TURN (#30) e áudio (#31) vêm depois.

public enum ShareSourceKind { Screen, Window, TestPattern }

/// <summary>O que compartilhar: um monitor (índice na lista do sistema), uma janela (XID/HWND) ou o padrão de teste.</summary>
public sealed record ShareSource(ShareSourceKind Kind, int Monitor = 0, nint Window = 0, string Title = "");

/// <summary>Qualidade escolhida por quem hospeda (vale para todos os espectadores).</summary>
public sealed class ShareQuality
{
    /// <summary>Altura máxima do vídeo (720 ou 1080); 0 = a resolução da fonte (limitada a 1440).</summary>
    public int MaxHeight { get; set; } = 1080;
    public int Fps { get; set; } = 60;
    /// <summary>Taxa de bits do vídeo em kbit/s.</summary>
    public int BitrateKbps { get; set; } = 12000;
    /// <summary>Codificador: "auto" ou um de H264Encoders (nvenc, vaapi, amf, mf, mf-sw, openh264).</summary>
    public string Encoder { get; set; } = "auto";
    /// <summary>Manda o som do PC junto (#31).</summary>
    public bool Audio { get; set; } = true;
    /// <summary>Baixa a taxa (e a resolução e o FPS, se precisar) quando quem assiste perde pacotes ou atrasa (#31).</summary>
    public bool Auto { get; set; } = true;

    public ShareQuality Clone() => (ShareQuality)MemberwiseClone();

    /// <summary>Para o log.</summary>
    public string Describe() => $"até {(MaxHeight <= 0 ? "a fonte" : MaxHeight + "p")}, {Fps} FPS, {BitrateKbps} kbit/s, codificador {Encoder}" +
                                $", som {(Audio ? "sim" : "não")}, automática {(Auto ? "sim" : "não")}";

    /// <summary>Tamanho do vídeo para uma fonte WxH: cabe na altura máxima, mantém a proporção, lados pares.</summary>
    public (int W, int H) OutputSize(int srcW, int srcH)
    {
        int maxH = MaxHeight <= 0 ? 1440 : MaxHeight;
        double scale = Math.Min(1.0, (double)maxH / Math.Max(1, srcH));
        // Largura também limitada (telas ultrawide): no máximo 16:9 da altura máxima * 1,34 (~21:9).
        scale = Math.Min(scale, maxH * 16.0 / 9.0 * 1.34 / Math.Max(1, srcW));
        int w = Math.Max(2, (int)Math.Round(srcW * scale) & ~1), h = Math.Max(2, (int)Math.Round(srcH * scale) & ~1);
        return (w, h);
    }
}

/// <summary>Sala anunciada na rede local (descoberta automática).</summary>
public sealed record ShareRoomInfo(string RoomId, string Name, string HostName, string Address, int Port, DateTime SeenUtc)
{
    public string Endpoint => $"{Address}:{Port}";
    /// <summary>Rótulo da chave (<see cref="ShareCode.LanTag"/>); vazio com salas da v0.30.</summary>
    public string KeyTag { get; init; } = "";
}

/// <summary>Por onde o vídeo chega a um espectador (fases 1 a 3).</summary>
public enum ShareRoute { Unknown, Lan, Virtual, Internet, PortMapped, Relayed, Turn }

public static class ShareRoutes
{
    /// <summary>Texto para a tela (traduzido).</summary>
    public static string Text(ShareRoute r) => r switch
    {
        ShareRoute.Lan => L.T("direto, pela rede local"),
        ShareRoute.Virtual => L.T("direto, pela rede virtual"),
        ShareRoute.Internet => L.T("direto, pela internet"),
        ShareRoute.PortMapped => L.T("direto, pela porta aberta no roteador (UPnP)"),
        ShareRoute.Relayed => L.T("repassado por outro espectador"),
        ShareRoute.Turn => L.T("por um servidor TURN"),
        _ => "",
    };

    public static string Id(ShareRoute r) => r.ToString().ToLowerInvariant();
    public static ShareRoute Parse(string? s) => Enum.TryParse<ShareRoute>(s, true, out var r) ? r : ShareRoute.Unknown;
}

/// <summary>Espectador visto por quem hospeda.</summary>
public sealed record ShareViewerInfo(string Id, string Name, string Address, string State, DateTime JoinedUtc, double Kbps, double RttMs,
    long KeyRequests = 0, long KeyRequestsIgnored = 0, long NacksReceived = 0, long PacketsResent = 0,
    ShareRoute Route = ShareRoute.Unknown, string Via = "", string RelayedBy = "");

/// <summary>Números de quem hospeda, atualizados a cada segundo.</summary>
public sealed record ShareHostStats(int Width, int Height, double CaptureFps, double EncodeMs, double Kbps, string Encoder, bool Hardware, int Viewers,
    long KeyFramesForced = 0,
    // Qualidade automática (#31): taxa alvo agora (0 = desligada) e por que mudou; som saindo (descrição da captura).
    int AutoKbps = 0, string? AutoReason = null, string? Audio = null,
    // Motivo para a tela: "loss", "latency" ou "clean", de quem e o número (perda em % ou atraso a mais em ms).
    string? AutoKind = null, string? AutoViewer = null, double AutoValue = 0);

/// <summary>Números de quem assiste, atualizados a cada segundo.</summary>
public sealed record ShareViewerStats(int Width, int Height, double Fps, double Kbps, double LatencyMs, double StampLatencyMs, double DecodeMs,
    double RttMs, int Lost, string Decoder, long Frames, long Received = 0, bool WaitingKey = false,
    // Recuperação de perdas, acumulado desde a conexão: pedidos de quadro-chave (PLI), congelamentos, recuperações (tempo
    // médio e máximo da perda até o próximo quadro bom na tela), tempo total congelado e pacotes descartados de propósito
    // (PHANTOM_SHARE_DROP, só em teste); NACKs enviados, pacotes que voltaram pelo reenvio e os dados como perdidos.
    long KeyRequests = 0, long Freezes = 0, long Recoveries = 0, double RecoveryAvgMs = 0, double RecoveryMaxMs = 0,
    double FrozenMs = 0, long Dropped = 0, long NacksSent = 0, long PacketsRecovered = 0, long PacketsGivenUp = 0);

/// <summary>
/// Chave da sala e código de convite. A chave tem 80 bits aleatórios, escrita em 16 letras/números (base32 sem I, L, O, U)
/// em grupos de 4. O código junta endereço e chave: "192.168.0.15:47810/ABCD-EFGH-JKMN-PQRS". Nas próximas fases o mesmo
/// código vai num link phantomoverlay://sala/... (#29).
/// </summary>
public static class ShareCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewKey()
    {
        Span<byte> b = stackalloc byte[10];
        RandomNumberGenerator.Fill(b);
        var chars = new char[16];
        // 80 bits = 16 grupos de 5 bits
        int bit = 0;
        for (int i = 0; i < 16; i++)
        {
            int v = 0;
            for (int k = 0; k < 5; k++, bit++) v = (v << 1) | ((b[bit / 8] >> (7 - bit % 8)) & 1);
            chars[i] = Alphabet[v];
        }
        return Pretty(new string(chars));
    }

    /// <summary>Normaliza o que a pessoa digitou (minúsculas, espaços, O→0, I/L→1) e põe os hífens. null se inválida.</summary>
    public static string? NormalizeKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new System.Text.StringBuilder();
        foreach (char ch in text.ToUpperInvariant())
        {
            char c = ch switch { 'O' => '0', 'I' or 'L' => '1', 'U' => 'V', _ => ch };
            if (Alphabet.Contains(c)) sb.Append(c);
            else if (c is '-' or ' ' or '\t') continue;
            else return null;
        }
        return sb.Length == 16 ? Pretty(sb.ToString()) : null;
    }

    // Toda chave que passa por aqui (nova, digitada ou lida de um código) fica proibida no log, com e sem hífens.
    private static string Pretty(string k16)
    {
        string k = $"{k16[..4]}-{k16[4..8]}-{k16[8..12]}-{k16[12..]}";
        AppLog.Secret(k);
        AppLog.Secret(k16);
        return k;
    }

    /// <summary>Bytes da chave (para derivar as chaves da cifra). A forma com hífens é a canônica.</summary>
    public static byte[] KeyBytes(string key) => System.Text.Encoding.ASCII.GetBytes(NormalizeKey(key) ?? throw new ArgumentException("chave inválida"));

    public static string Format(string address, int port, string key) => $"{address}:{port}/{key}";

    /// <summary>
    /// Rótulo da chave para o anúncio na rede local (HMAC, 8 bytes): quem tem a chave reconhece a sala na lista; quem não
    /// tem não descobre a chave a partir dele.
    /// </summary>
    public static string LanTag(string key) => Convert.ToHexStringLower(
        HMACSHA256.HashData(KeyBytes(key), System.Text.Encoding.ASCII.GetBytes("PhantomOverlay lan tag"))[..8]);

    private static readonly Regex Endpoint = new(@"(?<host>\d{1,3}(?:\.\d{1,3}){3}|\[[0-9A-Fa-f:]+\]|[A-Za-z0-9][A-Za-z0-9.\-]*):(?<port>\d{2,5})", RegexOptions.Compiled);

    /// <summary>
    /// Lê um código colado: "ip:porta/CHAVE", "phantomoverlay://sala/lan/ip:porta/CHAVE" ou só "ip:porta" e a chave
    /// separada. Devolve false com o motivo (traduzido).
    /// </summary>
    public static bool TryParse(string? text, out string host, out int port, out string key, out string? error)
    {
        host = ""; port = 0; key = ""; error = null;
        text = (text ?? "").Trim();
        if (text.StartsWith("phantomoverlay://", StringComparison.OrdinalIgnoreCase))
            text = text["phantomoverlay://".Length..].Replace("sala/lan/", "", StringComparison.OrdinalIgnoreCase);
        var m = Endpoint.Match(text);
        if (!m.Success) { error = L.T("O código precisa ter o endereço e a porta de quem hospeda (ex.: 192.168.0.15:47810)."); return false; }
        host = m.Groups["host"].Value.Trim('[', ']');
        if (!int.TryParse(m.Groups["port"].Value, out port) || port < 1 || port > 65535) { error = L.T("Porta inválida no código."); return false; }
        string rest = (text[..m.Index] + " " + text[(m.Index + m.Length)..]).Replace('/', ' ').Trim();
        var k = NormalizeKey(rest);
        if (k == null) { error = L.T("A chave da sala (16 letras e números) está faltando ou incompleta."); return false; }
        key = k;
        return true;
    }
}

/// <summary>Por que a entrada na sala falhou (a tela escolhe o que oferecer: convite pela internet, troca manual...).</summary>
public enum ShareJoinFailure
{
    Other,
    /// <summary>Ninguém respondeu no endereço (tempo esgotado ou sem rota): provavelmente não estão na mesma rede.</summary>
    NoAnswer,
    /// <summary>O PC respondeu, mas recusou a conexão (sala fechada nessa porta ou firewall que recusa).</summary>
    Refused,
    WrongKey,
    /// <summary>A sala recusou (expulso, cheia, bloqueado).</summary>
    Denied,
    /// <summary>Nenhum relay do Nostr conectou.</summary>
    RelaysDown,
    /// <summary>Os relays funcionam, mas nenhuma sala respondeu com essa chave.</summary>
    RoomSilent,
    /// <summary>A sinalização deu certo, mas o vídeo não achou caminho (NAT dos dois lados).</summary>
    DirectFailed,
}

/// <summary>Falha ao entrar, com a mensagem traduzida e o tipo.</summary>
public sealed class ShareJoinException(ShareJoinFailure kind, string message, Exception? inner = null) : InvalidOperationException(message, inner)
{
    public ShareJoinFailure Kind { get; } = kind;
}

/// <summary>
/// Convite da fase 2 (#29). O link <c>phantomoverlay://sala/ABCD-EFGH-JKMN-PQRS?lan=192.168.0.15:47810&amp;n=Sala</c> leva a
/// chave (que basta para achar a sala pelos relays do Nostr, de qualquer lugar), o endereço na rede local (para entrar
/// direto quando os dois estão na mesma rede, mesmo sem internet) e o nome da sala (só para mostrar enquanto conecta).
/// O código curto para copiar e colar é a própria chave. Os códigos antigos ("192.168.0.15:47810/CHAVE") continuam valendo.
/// </summary>
public sealed record ShareInvite(string Key, string? LanHost = null, int LanPort = 0, string? RoomName = null)
{
    public const string Scheme = "phantomoverlay";

    public string Link
    {
        get
        {
            var q = new List<string>();
            if (LanHost != null && LanPort > 0) q.Add("lan=" + Uri.EscapeDataString(LanHost).Replace("%3A", ":") + ":" + LanPort);
            if (!string.IsNullOrEmpty(RoomName)) q.Add("n=" + Uri.EscapeDataString(RoomName));
            return $"{Scheme}://sala/{Key}" + (q.Count > 0 ? "?" + string.Join("&", q) : "");
        }
    }

    /// <summary>
    /// Lê o que a pessoa colou ou o link aberto pelo sistema: link novo, link/código antigo (endereço:porta/chave) ou só a
    /// chave. false com o motivo traduzido.
    /// </summary>
    public static bool TryParse(string? text, out ShareInvite invite, out string? error)
    {
        invite = new ShareInvite("");
        error = null;
        text = (text ?? "").Trim().Trim('"', '\'', '<', '>');
        if (text.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase) && !text.Contains("/lan/", StringComparison.OrdinalIgnoreCase))
        {
            string rest = text[(Scheme.Length + 3)..];
            if (rest.StartsWith("sala/", StringComparison.OrdinalIgnoreCase)) rest = rest[5..];
            else if (rest.StartsWith("room/", StringComparison.OrdinalIgnoreCase)) rest = rest[5..];
            string query = "";
            int qi = rest.IndexOf('?');
            if (qi >= 0) { query = rest[(qi + 1)..]; rest = rest[..qi]; }
            var key = ShareCode.NormalizeKey(Uri.UnescapeDataString(rest.Trim('/')));
            if (key == null) { error = L.T("O link do convite está incompleto: falta a chave da sala."); return false; }
            string? lanHost = null, name = null;
            int lanPort = 0;
            foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                string k = kv[..eq], v = Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' '));
                if (k == "lan" && ShareCode.TryParse(v + "/" + key, out var h, out int p, out _, out _)) { lanHost = h; lanPort = p; }
                else if (k == "n") name = v.Length > 60 ? v[..60] : v;
            }
            invite = new ShareInvite(key, lanHost, lanPort, name);
            return true;
        }
        if (ShareCode.TryParse(text, out var host, out int port, out var k2, out _))
        {
            invite = new ShareInvite(k2, host, port);
            return true;
        }
        if (ShareCode.NormalizeKey(text) is { } k3)
        {
            invite = new ShareInvite(k3);
            return true;
        }
        error = L.T("Cole o link do convite ou a chave da sala (16 letras e números).");
        return false;
    }
}

/// <summary>Ajustes avançados do Compartilhar tela (Configurações), salvos no perfil.</summary>
public sealed class ShareSettings
{
    /// <summary>TURN de reserva para quando a conexão direta e o repasse não dão: "off" ou "custom" (o servidor da pessoa).</summary>
    public string TurnMode { get; set; } = "off";
    /// <summary>Servidor TURN próprio: turn:host:porta (ou turns:), usuário e senha.</summary>
    public string TurnUrl { get; set; } = "";
    public string TurnUser { get; set; } = "";
    public string TurnPassword { get; set; } = "";
    /// <summary>Quem hospeda deixa um espectador repassar o vídeo para quem não conseguiu conectar direto.</summary>
    public bool AllowRelay { get; set; } = true;
}

/// <summary>Onde o núcleo lê os ajustes do Compartilhar tela (o app liga ao perfil; sem app, os padrões).</summary>
public static class ShareConfig
{
    public static Func<ShareSettings> Current { get; set; } = () => new ShareSettings();
    /// <summary>
    /// Leituras do PC de quem hospeda para o overlay de quem assiste (#31): rótulo → texto já formatado (ex.: "CPU" →
    /// "62 °C · 35 %"). O app liga isto aos sensores dele; null = sem sensores.
    /// </summary>
    public static Func<IReadOnlyList<KeyValuePair<string, string>>>? Sensors { get; set; }
}
