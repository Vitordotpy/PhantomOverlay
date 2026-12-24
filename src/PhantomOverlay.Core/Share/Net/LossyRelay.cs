using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Só para testes (PHANTOM_SHARE_DROP=5 em quem assiste): um repasse UDP no próprio PC entre quem assiste e cada
/// candidato do host, que joga fora essa porcentagem dos pacotes RTP vindos do host. A perda acontece antes do SRTP, como
/// numa rede ruim de verdade: o pacote reenviado depois de um NACK chega como novo (descartar depois da decifragem não
/// serviria, o SRTP recusaria o reenvio como repetição). STUN, DTLS e RTCP passam sempre.
/// Quem assiste recebe os candidatos do host trocados pelos do repasse e não manda os seus (o host aprende o caminho pelas
/// checagens do ICE que chegam do repasse).
/// </summary>
internal sealed partial class LossyRelay : IDisposable
{
    private volatile float _dropPercent;
    /// <summary>Porcentagem perdida agora (muda durante o teste com PHANTOM_SHARE_DROP_PLAN).</summary>
    public double DropPercent { get => _dropPercent; set => _dropPercent = (float)value; }
    private readonly List<Pair> _pairs = new();
    private readonly CancellationTokenSource _cts = new();
    private long _dropped, _passed;

    public long Dropped => Interlocked.Read(ref _dropped);
    public long Passed => Interlocked.Read(ref _passed);

    public LossyRelay(double dropPercent) => _dropPercent = (float)dropPercent;

    private sealed class Pair
    {
        public required Socket ViewerSide; // quem assiste manda para cá
        public required Socket HostSide;   // daqui para o host
        public required IPEndPoint Host;
        public EndPoint? Viewer;
    }

    [GeneratedRegex(@"^(?<pre>(?:a=)?(?:candidate:)?\S+ \d+ udp \d+ )(?<ip>\S+) (?<port>\d+)(?<post> typ host.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex CandidateRe();

    /// <summary>Troca, numa linha de candidato (ou num SDP inteiro), os candidatos UDP do host pelos do repasse.</summary>
    public string Rewrite(string text)
    {
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            var m = CandidateRe().Match(line);
            if (!m.Success || !IPAddress.TryParse(m.Groups["ip"].Value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) continue;
            var pair = Open(new IPEndPoint(ip, int.Parse(m.Groups["port"].Value)));
            var local = (IPEndPoint)pair.ViewerSide.LocalEndPoint!;
            lines[i] = $"{m.Groups["pre"].Value}{local.Address} {local.Port}{m.Groups["post"].Value}" + (lines[i].EndsWith('\r') ? "\r" : "");
        }
        return string.Join('\n', lines);
    }

    /// <summary>Tira os candidatos de um SDP (os de quem assiste não vão para o host).</summary>
    public static string StripCandidates(string sdp) =>
        string.Join('\n', sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:", StringComparison.Ordinal)));

    private Pair Open(IPEndPoint host)
    {
        lock (_pairs)
        {
            var found = _pairs.FirstOrDefault(p => p.Host.Equals(host));
            if (found != null) return found;
            var vs = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            vs.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var hs = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            hs.Bind(new IPEndPoint(IPAddress.Any, 0));
            foreach (var s in new[] { vs, hs }) s.ReceiveBufferSize = s.SendBufferSize = 4 << 20;
            var pair = new Pair { ViewerSide = vs, HostSide = hs, Host = host };
            _pairs.Add(pair);
            _ = Task.Run(() => ViewerToHost(pair));
            _ = Task.Run(() => HostToViewer(pair));
            return pair;
        }
    }

    private async Task ViewerToHost(Pair p)
    {
        var buf = new byte[65536];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var r = await p.ViewerSide.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token);
                p.Viewer = r.RemoteEndPoint;
                await p.HostSide.SendToAsync(buf.AsMemory(0, r.ReceivedBytes), SocketFlags.None, p.Host, _cts.Token);
            }
        }
        catch { }
    }

    private async Task HostToViewer(Pair p)
    {
        var buf = new byte[65536];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var r = await p.HostSide.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token);
                int n = r.ReceivedBytes;
                // RTP (versão 2, tipo fora da faixa do RTCP 192-223): é o que se perde.
                bool rtp = n > 12 && (buf[0] & 0xC0) == 0x80 && buf[1] is < 192 or > 223;
                if (rtp && Random.Shared.NextDouble() * 100 < _dropPercent) { Interlocked.Increment(ref _dropped); continue; }
                if (rtp) Interlocked.Increment(ref _passed);
                if (p.Viewer != null) await p.ViewerSide.SendToAsync(buf.AsMemory(0, n), SocketFlags.None, p.Viewer, _cts.Token);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_pairs)
            foreach (var p in _pairs) { p.ViewerSide.Dispose(); p.HostSide.Dispose(); }
    }
}
