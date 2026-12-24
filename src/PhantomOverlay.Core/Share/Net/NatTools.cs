using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PhantomOverlay.Share.Net;

/// <summary>Servidores STUN públicos (só dizem de que endereço o pacote chegou; não passam vídeo).</summary>
public static class ShareStun
{
    public static readonly string[] Servers = { "stun.l.google.com:19302", "stun.cloudflare.com:3478", "stun1.l.google.com:19302" };

    /// <summary>Para o ICE do SIPSorcery ("stun:host:porta").</summary>
    public static IEnumerable<string> Urls => Servers.Take(2).Select(s => "stun:" + s);
}

/// <summary>O que a sala descobriu da rede de quem hospeda (para avisar e para o log).</summary>
public sealed record ShareNatInfo(
    /// <summary>IP público visto pelo STUN (null = STUN não respondeu).</summary>
    string? PublicIp,
    /// <summary>A porta mapeada foi a mesma para dois servidores STUN (NAT "cone", bom para conexão direta).</summary>
    bool? EndpointIndependent,
    /// <summary>IP do lado de fora do roteador, segundo UPnP/NAT-PMP/PCP.</summary>
    string? RouterExternalIp,
    /// <summary>Como o roteador abre portas ("UPnP", "NAT-PMP", "PCP"); null = não abre.</summary>
    string? MapMethod,
    /// <summary>O roteador está atrás de CGNAT (IP de fora dele em 100.64.0.0/10 ou privado, diferente do STUN).</summary>
    bool Cgnat)
{
    /// <summary>Resumo curto para o outro lado ("cgnat", "symmetric", "ok", "unknown").</summary>
    public string Kind => Cgnat ? "cgnat" : EndpointIndependent == false ? "symmetric" : PublicIp != null ? "ok" : "unknown";
}

/// <summary>Consulta STUN (RFC 5389, só Binding) para achar o IP público e se o NAT muda a porta por destino.</summary>
internal static class StunProbe
{
    public static async Task<(IPEndPoint? A, IPEndPoint? B)> ProbeAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var a = await Query(udp, ShareStun.Servers[0], ct);
        var b = await Query(udp, ShareStun.Servers[1], ct);
        return (a, b);
    }

    private static async Task<IPEndPoint?> Query(UdpClient udp, string server, CancellationToken ct)
    {
        var parts = server.Split(':');
        IPAddress? ip;
        try { ip = (await Dns.GetHostAddressesAsync(parts[0], AddressFamily.InterNetwork, ct)).FirstOrDefault(); }
        catch { return null; }
        if (ip == null) return null;
        var target = new IPEndPoint(ip, int.Parse(parts[1]));
        byte[] tid = RandomNumberGenerator.GetBytes(12);
        var req = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(req, 1);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4), 0x2112A442);
        tid.CopyTo(req, 8);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await udp.SendAsync(req, target, ct);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(800);
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    var d = r.Buffer;
                    if (d.Length < 20 || !d.AsSpan(8, 12).SequenceEqual(tid)) continue;
                    return ParseMapped(d);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException) { return null; }
        }
        return null;
    }

    private static IPEndPoint? ParseMapped(byte[] d)
    {
        int i = 20;
        while (i + 4 <= d.Length)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i)), len = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i + 2));
            if (i + 4 + len > d.Length) break;
            var v = d.AsSpan(i + 4, len);
            if ((type == 0x0020 || type == 0x0001) && len >= 8 && v[1] == 1)
            {
                int port = BinaryPrimitives.ReadUInt16BigEndian(v[2..]);
                var ipb = v.Slice(4, 4).ToArray();
                if (type == 0x0020)
                {
                    port ^= 0x2112;
                    byte[] magic = { 0x21, 0x12, 0xA4, 0x42 };
                    for (int k = 0; k < 4; k++) ipb[k] ^= magic[k];
                }
                return new IPEndPoint(new IPAddress(ipb), port);
            }
            i += 4 + ((len + 3) & ~3);
        }
        return null;
    }
}

/// <summary>
/// Abre portas UDP no roteador para a conexão direta pela internet: PCP (RFC 6887) e NAT-PMP (RFC 6886) pela porta 5351
/// do gateway, e UPnP-IGD (SSDP + SOAP) como a maioria dos roteadores de casa. Os mapeamentos têm prazo (1 h, renovado
/// pela sala; se o roteador só aceitar permanente, fica permanente) e são removidos quando o espectador sai e quando a
/// sala fecha (<see cref="Dispose"/>). Nada fica aberto depois.
/// </summary>
internal sealed class PortMapper : IDisposable
{
    private readonly IPAddress _gateway;
    private readonly IPAddress _localIp;
    private string? _upnpControl, _upnpService;
    private readonly Dictionary<int, (int External, byte[] Nonce)> _maps = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    public string Method { get; private set; } = "";
    public IPAddress? ExternalIp { get; private set; }

    private PortMapper(IPAddress gateway, IPAddress localIp) { _gateway = gateway; _localIp = localIp; }

    /// <summary>Procura um jeito de abrir portas no roteador (até ~3 s). null = nenhum (UPnP desligado, roteador sem suporte).</summary>
    public static async Task<PortMapper?> DiscoverAsync(CancellationToken ct)
    {
        var gw = ShareNet.DefaultGateway();
        if (gw == null) { AppLog.Info("Share", "Roteador: sem gateway padrão; não dá para abrir porta"); return null; }
        IPAddress local;
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(new IPEndPoint(gw, 5351));
            local = ((IPEndPoint)s.LocalEndPoint!).Address;
        }
        catch { return null; }
        var pcp = new PortMapper(gw, local);
        var pmp = new PortMapper(gw, local);
        var upnp = new PortMapper(gw, local);
        var tPcp = pcp.TryPcpAsync(ct);
        var tPmp = pmp.TryNatPmpAsync(ct);
        var tUpnp = upnp.TryUpnpAsync(ct);
        await Task.WhenAll(tPcp, tPmp, tUpnp);
        // Preferência: UPnP (o mais comum e o que o usuário reconhece), depois PCP e NAT-PMP.
        if (tUpnp.Result) return upnp;
        if (tPcp.Result) return pcp;
        if (tPmp.Result) return pmp;
        AppLog.Info("Share", $"Roteador ({AppLog.Ip(gw)}): nem UPnP, nem PCP, nem NAT-PMP responderam");
        return null;
    }

    // ---------------- NAT-PMP ----------------

    private async Task<bool> TryNatPmpAsync(CancellationToken ct)
    {
        var resp = await Udp5351(new byte[] { 0, 0 }, 12, r => r[0] == 0 && r[1] == 128, ct);
        if (resp == null || BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(2)) != 0) return false;
        Method = "NAT-PMP";
        ExternalIp = new IPAddress(resp.AsSpan(8, 4));
        return true;
    }

    private async Task<int?> NatPmpMap(int internalPort, int external, int lifetime, CancellationToken ct)
    {
        var req = new byte[12];
        req[1] = 1; // UDP
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(4), (ushort)internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(6), (ushort)external);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(8), (uint)lifetime);
        var resp = await Udp5351(req, 16, r => r[0] == 0 && r[1] == 129, ct);
        if (resp == null || BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(2)) != 0) return null;
        return BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(10));
    }

    // ---------------- PCP ----------------

    private static void PutIp(Span<byte> dst, IPAddress ip)
    {
        dst[..16].Clear();
        dst[10] = 0xFF; dst[11] = 0xFF;
        ip.MapToIPv4().GetAddressBytes().CopyTo(dst[12..]);
    }

    private byte[] PcpMapRequest(int internalPort, int external, int lifetime, byte[] nonce)
    {
        var req = new byte[60];
        req[0] = 2; req[1] = 1; // versão 2, MAP
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4), (uint)lifetime);
        PutIp(req.AsSpan(8), _localIp);
        nonce.CopyTo(req, 24);
        req[36] = 17; // UDP
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(40), (ushort)internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(42), (ushort)external);
        PutIp(req.AsSpan(44), IPAddress.Any);
        return req;
    }

    private async Task<bool> TryPcpAsync(CancellationToken ct)
    {
        // Pergunta com um MAP de vida 0 numa porta qualquer: a resposta diz se há PCP e qual o IP de fora.
        var nonce = RandomNumberGenerator.GetBytes(12);
        var resp = await Udp5351(PcpMapRequest(9, 0, 0, nonce), 60, r => r[0] == 2 && r[1] == 0x81, ct);
        if (resp == null || resp[3] != 0) return false;
        Method = "PCP";
        var ext = new IPAddress(resp.AsSpan(56, 4));
        ExternalIp = ext.Equals(IPAddress.Any) ? null : ext;
        return true;
    }

    private async Task<(int Port, IPAddress Ip)?> PcpMap(int internalPort, int external, int lifetime, byte[] nonce, CancellationToken ct)
    {
        var resp = await Udp5351(PcpMapRequest(internalPort, external, lifetime, nonce), 60, r => r[0] == 2 && r[1] == 0x81, ct);
        if (resp == null || resp[3] != 0) return null;
        return (BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(42)), new IPAddress(resp.AsSpan(56, 4)));
    }

    private async Task<byte[]?> Udp5351(byte[] req, int minLen, Func<byte[], bool> ok, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(_localIp, 0));
            var ep = new IPEndPoint(_gateway, 5351);
            for (int attempt = 0, wait = 250; attempt < 3; attempt++, wait *= 2)
            {
                await udp.SendAsync(req, ep, ct);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(wait);
                try
                {
                    while (true)
                    {
                        var r = await udp.ReceiveAsync(cts.Token);
                        if (r.Buffer.Length >= minLen && r.RemoteEndPoint.Address.Equals(_gateway) && ok(r.Buffer)) return r.Buffer;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch (SocketException) { }
        return null;
    }

    // ---------------- UPnP-IGD ----------------

    private async Task<bool> TryUpnpAsync(CancellationToken ct)
    {
        var locations = new HashSet<string>();
        try
        {
            using var udp = new UdpClient(new IPEndPoint(_localIp, 0));
            foreach (var st in new[] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:device:InternetGatewayDevice:2" })
            {
                string msg = "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: " + st + "\r\n\r\n";
                byte[] data = Encoding.ASCII.GetBytes(msg);
                await udp.SendAsync(data, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900), ct);
                await udp.SendAsync(data, new IPEndPoint(_gateway, 1900), ct);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2500);
            try
            {
                while (locations.Count < 4)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    var m = Regex.Match(Encoding.ASCII.GetString(r.Buffer), @"^LOCATION:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                    if (m.Success && locations.Add(m.Groups[1].Value) && locations.Count >= 1) cts.CancelAfter(400);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        catch (SocketException) { return false; }
        foreach (var loc in locations)
        {
            try
            {
                var xml = XDocument.Parse(await Http.GetStringAsync(loc, ct));
                XNamespace ns = xml.Root!.GetDefaultNamespace();
                var svc = xml.Descendants(ns + "service").FirstOrDefault(s =>
                    (string?)s.Element(ns + "serviceType") is { } t && (t.Contains(":WANIPConnection:") || t.Contains(":WANPPPConnection:")));
                if (svc == null) continue;
                string control = (string)svc.Element(ns + "controlURL")!;
                string? baseUrl = (string?)xml.Root.Element(ns + "URLBase");
                _upnpControl = new Uri(new Uri(string.IsNullOrEmpty(baseUrl) ? loc : baseUrl), control).ToString();
                _upnpService = (string)svc.Element(ns + "serviceType")!;
                var ext = await Soap("GetExternalIPAddress", "", ct);
                if (ext != null && Regex.Match(ext, @"<NewExternalIPAddress>([^<]*)<") is { Success: true } em && IPAddress.TryParse(em.Groups[1].Value, out var eip))
                    ExternalIp = eip;
                Method = "UPnP";
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                AppLog.Info("Share", $"Roteador: descrição UPnP em {AppLog.Ip(new Uri(loc).Host)} não serviu: {ex.Message}");
            }
        }
        return false;
    }

    /// <summary>Resposta SOAP (texto) ou null; <paramref name="errorCode"/> traz o código de erro UPnP, se houver.</summary>
    private async Task<string?> Soap(string action, string args, CancellationToken ct, Action<int>? errorCode = null)
    {
        string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
                      "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
                      $"<u:{action} xmlns:u=\"{_upnpService}\">{args}</u:{action}></s:Body></s:Envelope>";
        using var req = new HttpRequestMessage(HttpMethod.Post, _upnpControl) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };
        req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{_upnpService}#{action}\"");
        using var resp = await Http.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode) return text;
        var m = Regex.Match(text, @"<errorCode>(\d+)</errorCode>");
        errorCode?.Invoke(m.Success ? int.Parse(m.Groups[1].Value) : (int)resp.StatusCode);
        return null;
    }

    private async Task<bool> UpnpAdd(int internalPort, int external, int lease, CancellationToken ct, Action<int> err) =>
        await Soap("AddPortMapping",
            $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{external}</NewExternalPort><NewProtocol>UDP</NewProtocol>" +
            $"<NewInternalPort>{internalPort}</NewInternalPort><NewInternalClient>{_localIp}</NewInternalClient><NewEnabled>1</NewEnabled>" +
            $"<NewPortMappingDescription>PhantomOverlay compartilhar tela</NewPortMappingDescription><NewLeaseDuration>{lease}</NewLeaseDuration>",
            ct, err) != null;

    // ---------------- Comum ----------------

    /// <summary>
    /// Abre a porta UDP <paramref name="internalPort"/> deste PC no roteador. Devolve o endereço de fora (IP e porta) ou
    /// null. Tenta a mesma porta por fora; se estiver ocupada, outra.
    /// </summary>
    public async Task<IPEndPoint?> MapUdpAsync(int internalPort, CancellationToken ct)
    {
        const int Lifetime = 3600;
        try
        {
            switch (Method)
            {
                case "UPnP":
                    foreach (int ext in new[] { internalPort, Random.Shared.Next(20000, 60000), Random.Shared.Next(20000, 60000) })
                    {
                        int code = 0;
                        bool ok = await UpnpAdd(internalPort, ext, Lifetime, ct, c => code = c);
                        if (!ok && code == 725) ok = await UpnpAdd(internalPort, ext, 0, ct, c => code = c); // só permanente
                        if (ok)
                        {
                            lock (_maps) _maps[internalPort] = (ext, Array.Empty<byte>());
                            AppLog.Info("Share", $"Roteador (UPnP): porta UDP {ext} aberta para {AppLog.Ip(_localIp)}:{internalPort}");
                            return ExternalIp != null ? new IPEndPoint(ExternalIp, ext) : null;
                        }
                        AppLog.Info("Share", $"Roteador (UPnP): AddPortMapping {ext} recusado (erro {code})");
                        if (code != 718) break; // 718 = porta ocupada: tenta outra
                    }
                    return null;
                case "PCP":
                    {
                        var nonce = RandomNumberGenerator.GetBytes(12);
                        var r = await PcpMap(internalPort, internalPort, Lifetime, nonce, ct);
                        if (r == null) return null;
                        lock (_maps) _maps[internalPort] = (r.Value.Port, nonce);
                        ExternalIp = r.Value.Ip;
                        AppLog.Info("Share", $"Roteador (PCP): porta UDP {r.Value.Port} aberta para {AppLog.Ip(_localIp)}:{internalPort}");
                        return new IPEndPoint(r.Value.Ip, r.Value.Port);
                    }
                case "NAT-PMP":
                    {
                        var p = await NatPmpMap(internalPort, internalPort, Lifetime, ct);
                        if (p == null) return null;
                        lock (_maps) _maps[internalPort] = (p.Value, Array.Empty<byte>());
                        AppLog.Info("Share", $"Roteador (NAT-PMP): porta UDP {p.Value} aberta para {AppLog.Ip(_localIp)}:{internalPort}");
                        return ExternalIp != null ? new IPEndPoint(ExternalIp, p.Value) : null;
                    }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn("Share", $"Roteador ({Method}): não abriu a porta {internalPort}: {ex.Message}");
        }
        return null;
    }

    /// <summary>Confere no roteador (UPnP) se o mapeamento existe. null = não dá para conferir.</summary>
    public async Task<bool?> IsMappedAsync(int internalPort, CancellationToken ct)
    {
        if (Method != "UPnP") return null;
        int ext;
        lock (_maps) { if (!_maps.TryGetValue(internalPort, out var m)) return false; ext = m.External; }
        var r = await Soap("GetSpecificPortMappingEntry",
            $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{ext}</NewExternalPort><NewProtocol>UDP</NewProtocol>", ct);
        return r != null && r.Contains($"<NewInternalPort>{internalPort}<", StringComparison.Ordinal);
    }

    /// <summary>Fecha a porta aberta para <paramref name="internalPort"/>.</summary>
    public async Task UnmapAsync(int internalPort)
    {
        (int External, byte[] Nonce) m;
        lock (_maps)
        {
            if (!_maps.Remove(internalPort, out m)) return;
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            bool ok = Method switch
            {
                "UPnP" => await Soap("DeletePortMapping",
                    $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{m.External}</NewExternalPort><NewProtocol>UDP</NewProtocol>", cts.Token) != null,
                "PCP" => await PcpMap(internalPort, m.External, 0, m.Nonce, cts.Token) != null,
                "NAT-PMP" => await NatPmpMap(internalPort, 0, 0, cts.Token) != null,
                _ => false,
            };
            AppLog.Info("Share", ok ? $"Roteador ({Method}): porta UDP {m.External} fechada"
                                    : $"Roteador ({Method}): o roteador não confirmou o fechamento da porta UDP {m.External}");
        }
        catch (Exception ex) { AppLog.Warn("Share", $"Roteador ({Method}): erro ao fechar a porta UDP {m.External}: {ex.Message}"); }
    }

    public int OpenCount { get { lock (_maps) return _maps.Count; } }

    /// <summary>Fecha tudo o que esta sala abriu (espera até ~4 s).</summary>
    public void Dispose()
    {
        List<int> ports;
        lock (_maps) ports = _maps.Keys.ToList();
        if (ports.Count == 0) return;
        try { Task.WhenAll(ports.Select(UnmapAsync)).Wait(TimeSpan.FromSeconds(5)); } catch { }
    }
}
