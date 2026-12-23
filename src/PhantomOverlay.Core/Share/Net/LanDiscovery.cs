using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Descoberta de salas na rede local por broadcast UDP (porta 47809). Quem hospeda anuncia a cada segundo o nome da sala,
/// o nome do PC e a porta da sinalização; quem procura escuta e, ao começar, pergunta ("query") para as salas responderem
/// na hora. O anúncio não leva a chave: para entrar continua sendo preciso o código. Escolhemos broadcast em vez de mDNS
/// porque não depende de serviço do sistema (Avahi/Bonjour) nem de biblioteca, e o roteador de casa não filtra.
/// Vários apps no mesmo PC escutam juntos (SO_REUSEADDR).
/// </summary>
public sealed class LanDiscovery : IDisposable
{
    public const int Port = 47809;
    private const string Magic = "phantomoverlay-share";
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private readonly object _lock = new();
    private readonly Dictionary<string, ShareRoomInfo> _rooms = new();
    private Func<JsonObject>? _announce;

    /// <summary>Salas vistas nos últimos 4 s (sem as do próprio app quando ele hospeda).</summary>
    public List<ShareRoomInfo> Rooms
    {
        get
        {
            lock (_lock)
            {
                var cut = DateTime.UtcNow.AddSeconds(-4);
                foreach (var k in _rooms.Where(r => r.Value.SeenUtc < cut).Select(r => r.Key).ToList()) _rooms.Remove(k);
                return _rooms.Values.Where(r => r.RoomId != OwnRoomId).OrderBy(r => r.Name).ToList();
            }
        }
    }

    /// <summary>Sala deste app (para não listar a si mesmo).</summary>
    public string? OwnRoomId { get; set; }

    /// <summary>Uma sala apareceu ou mudou (thread da rede).</summary>
    public event Action? Changed;

    /// <summary>Começa a escutar (e a anunciar, se <paramref name="announce"/> for dado). Erros de porta viram exceção.</summary>
    public void Start(Func<JsonObject>? announce = null)
    {
        lock (_lock)
        {
            if (announce != null && _announce == null && _udp != null) AppLog.Info("Share", "Descoberta: anunciando a sala");
            if (announce != null) _announce = announce;
            if (_udp != null) return;
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.EnableBroadcast = true;
            try { udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port)); }
            catch (SocketException ex)
            {
                udp.Dispose();
                AppLog.Error("Share", $"Descoberta: não abriu a porta UDP {Port}: {ex.SocketErrorCode} {ex.Message}");
                throw;
            }
            _udp = udp;
            AppLog.Info("Share", $"Descoberta: escutando na porta UDP {Port}" + (announce != null ? ", anunciando a sala" : ""));
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => ReceiveLoop(udp, ct));
            _ = Task.Run(() => AnnounceLoop(udp, ct));
        }
        SendTo(Broadcasts(), new JsonObject { ["po"] = Magic, ["t"] = "query" });
    }

    /// <summary>Para de anunciar (continua escutando).</summary>
    public void StopAnnouncing()
    {
        lock (_lock)
        {
            if (_announce != null) AppLog.Info("Share", $"Descoberta: parou de anunciar ({_sent} anúncios enviados)");
            _announce = null;
        }
    }

    // Contadores para o log (um resumo por minuto, não uma linha por pacote).
    private long _sent, _received, _queries, _sendErrors;
    private DateTime _summaryAt = DateTime.UtcNow;

    private void Summary()
    {
        if (DateTime.UtcNow - _summaryAt < TimeSpan.FromMinutes(1)) return;
        _summaryAt = DateTime.UtcNow;
        int rooms;
        lock (_lock) rooms = _rooms.Count;
        AppLog.Info("Share", $"Descoberta: {Interlocked.Read(ref _sent)} anúncios enviados, {Interlocked.Read(ref _received)} recebidos, " +
                             $"{Interlocked.Read(ref _queries)} buscas de outros, {rooms} salas vistas, {Interlocked.Read(ref _sendErrors)} erros de envio");
    }

    private async Task AnnounceLoop(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Func<JsonObject>? a;
            lock (_lock) a = _announce;
            if (a != null) { SendTo(Broadcasts(), Wrap(a())); Interlocked.Increment(ref _sent); }
            Summary();
            try { await Task.Delay(1000, ct); } catch { break; }
        }
    }

    private static JsonObject Wrap(JsonObject room)
    {
        room["po"] = Magic;
        room["t"] = "room";
        return room;
    }

    private async Task ReceiveLoop(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                AppLog.Warn("Share", $"Descoberta: erro ao receber: {ex.SocketErrorCode} {ex.Message}");
                try { await Task.Delay(200, ct); } catch { break; }
                continue;
            }
            if (r.Buffer.Length > 2048) continue;
            JsonObject? o;
            try { o = JsonNode.Parse(r.Buffer) as JsonObject; } catch { continue; }
            if (o == null || o.Str("po") != Magic) continue;
            string t = o.Str("t");
            if (t == "query")
            {
                Interlocked.Increment(ref _queries);
                Func<JsonObject>? a;
                lock (_lock) a = _announce;
                if (a != null) SendTo(new[] { r.RemoteEndPoint }, Wrap(a()));
            }
            else if (t == "room")
            {
                int port = (int)o.Long("port");
                string id = o.Str("id");
                if (port is < 1 or > 65535 || id.Length is 0 or > 64) continue;
                string Clip(string s, int n) => s.Length > n ? s[..n] : s;
                var info = new ShareRoomInfo(id, Clip(o.Str("name"), 60), Clip(o.Str("host"), 60), r.RemoteEndPoint.Address.MapToIPv4().ToString(),
                                             port, DateTime.UtcNow);
                bool isNew;
                lock (_lock)
                {
                    isNew = !_rooms.TryGetValue(id, out var old) || old.Name != info.Name || old.Address != info.Address;
                    _rooms[id] = info;
                }
                Interlocked.Increment(ref _received);
                if (isNew)
                {
                    if (id != OwnRoomId) AppLog.Info("Share", $"Descoberta: sala \"{info.Name}\" de {info.HostName} em {AppLog.Ip(info.Address)}:{port}");
                    Changed?.Invoke();
                }
            }
        }
    }

    private void SendTo(IEnumerable<IPEndPoint> targets, JsonObject msg)
    {
        UdpClient? udp;
        lock (_lock) udp = _udp;
        if (udp == null) return;
        byte[] data = Encoding.UTF8.GetBytes(msg.ToJsonString());
        foreach (var ep in targets)
        {
            try { udp.Send(data, data.Length, ep); }
            catch (Exception ex)
            {
                // Uma linha por erro novo seria uma por segundo: só o primeiro de cada destino entra no log.
                if (Interlocked.Increment(ref _sendErrors) <= 5) AppLog.Warn("Share", $"Descoberta: envio para {AppLog.Ip(ep)} falhou: {ex.Message}");
            }
        }
    }

    /// <summary>255.255.255.255 e o broadcast de cada rede IPv4 ligada (alguns sistemas só mandam o global por uma interface).</summary>
    private static List<IPEndPoint> Broadcasts()
    {
        var list = new List<IPEndPoint> { new(IPAddress.Broadcast, Port) };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    byte[] ip = ua.Address.GetAddressBytes(), mask = ua.IPv4Mask.GetAddressBytes();
                    if (mask.All(b => b == 0)) continue;
                    var b = new byte[4];
                    for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                    var ep = new IPEndPoint(new IPAddress(b), Port);
                    if (!list.Contains(ep)) list.Add(ep);
                }
            }
        }
        catch { }
        // Mesmo PC (testes e duas instâncias): o loopback também recebe.
        list.Add(new IPEndPoint(IPAddress.Loopback, Port));
        return list;
    }

    /// <summary>Endereços IPv4 desta máquina na rede local (para montar o código de convite), o mais provável primeiro.</summary>
    public static List<string> LocalAddresses()
    {
        var list = new List<(string Ip, int Rank)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                bool hasGateway = ni.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                string n = (ni.Name + " " + ni.Description).ToLowerInvariant();
                bool virt = n.Contains("docker") || n.Contains("veth") || n.Contains("virbr") || n.Contains("vmnet") || n.Contains("vbox")
                            || n.Contains("tailscale") || n.Contains("zerotier") || n.Contains("hyper-v") || n.Contains("wsl");
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    bool priv = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168);
                    if (b[0] == 169 && b[1] == 254) continue;
                    int rank = (hasGateway ? 0 : 2) + (virt ? 4 : 0) + (priv ? 0 : 1);
                    list.Add((ua.Address.ToString(), rank));
                }
            }
        }
        catch { }
        return list.OrderBy(x => x.Rank).Select(x => x.Ip).Distinct().ToList();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _cts?.Cancel();
            _udp?.Dispose();
            _udp = null;
            _announce = null;
        }
    }
}
