using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PhantomOverlay.Share.Net;

/// <summary>Endereço IPv4 desta máquina que vale anunciar: interface, se é rede virtual (Tailscale, ZeroTier...) e o prefixo.</summary>
public sealed record LocalAddress(string Ip, string Interface, bool Virtual, bool HasGateway, int PrefixLength)
{
    /// <summary>Nome curto da rede virtual para a tela ("Tailscale", "ZeroTier"...), ou "" se for rede física.</summary>
    public string VirtualName => !Virtual ? "" : ShareNet.VirtualName(Interface);
}

/// <summary>
/// Interfaces de rede para o compartilhamento: quais endereços anunciar na LAN, pôr no convite e oferecer ao WebRTC.
/// Ficam de fora as pontes de contêiner e de máquina virtual (Docker, br-*, veth*, virbr*, Hyper-V, WSL, VMware,
/// VirtualBox), que só existem dentro do próprio PC e confundiam quem assiste, e os endereços link-local (169.254.x.x).
/// Redes virtuais que ligam PCs de verdade (Tailscale, ZeroTier, Radmin, Hamachi, WireGuard) entram, marcadas.
/// </summary>
public static class ShareNet
{
    private static readonly string[] ExcludedPrefixes = { "docker", "br-", "veth", "virbr", "vmnet", "vboxnet", "lxcbr", "lxdbr", "podman", "cni", "flannel", "kube" };
    private static readonly string[] ExcludedWords = { "hyper-v", "vethernet", "wsl", "vmware", "virtualbox", "docker", "loopback", "npcap" };
    private static readonly (string Word, string Name)[] VirtualNets =
    {
        ("tailscale", "Tailscale"), ("zerotier", "ZeroTier"), ("radmin", "Radmin VPN"), ("hamachi", "Hamachi"),
        ("wireguard", "WireGuard"), ("wg", "WireGuard"), ("tun", "VPN"), ("tap", "VPN"), ("ztn", "ZeroTier"), ("zt", "ZeroTier"),
    };

    /// <summary>
    /// Ponte de contêiner/máquina virtual: nunca anunciada. Os adaptadores do Hyper-V/WSL/VMware só saem quando não têm
    /// gateway: com um comutador externo do Hyper-V, o endereço de verdade do PC fica num "vEthernet".
    /// </summary>
    public static bool IsExcluded(string name, string description, bool hasGateway = false)
    {
        string n = name.ToLowerInvariant(), d = description.ToLowerInvariant();
        return ExcludedPrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal))
               || (!hasGateway && ExcludedWords.Any(w => n.Contains(w) || d.Contains(w)));
    }

    /// <summary>Rede virtual entre PCs (Tailscale, ZeroTier...): anunciada, mas marcada.</summary>
    public static bool IsVirtual(string name, string description)
    {
        string n = name.ToLowerInvariant(), d = description.ToLowerInvariant();
        return VirtualNets.Any(v => v.Word.Length <= 3 ? n.StartsWith(v.Word, StringComparison.Ordinal) : n.Contains(v.Word) || d.Contains(v.Word));
    }

    internal static string VirtualName(string iface)
    {
        string n = iface.ToLowerInvariant();
        foreach (var (w, name) in VirtualNets)
            if (w.Length <= 3 ? n.StartsWith(w, StringComparison.Ordinal) : n.Contains(w)) return name;
        return "VPN";
    }

    /// <summary>100.64.0.0/10: faixa do CGNAT (e do Tailscale).</summary>
    public static bool IsCgnat(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0xC0) == 64;
    }

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || IPAddress.IsLoopback(ip);
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || b[0] == 127 || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>Endereço que serve na internet (nem privado, nem CGNAT, nem link-local).</summary>
    public static bool IsPublic(IPAddress ip) => !IsPrivate(ip) && !IsCgnat(ip) && !ip.Equals(IPAddress.Any);

    private sealed record Iface(NetworkInterface Ni, bool Excluded, bool Virtual, bool HasGateway);

    private static IEnumerable<Iface> Interfaces()
    {
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { yield break; }
        foreach (var ni in all)
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            bool gw;
            try { gw = ni.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)); }
            catch { gw = false; }
            yield return new Iface(ni, IsExcluded(ni.Name, ni.Description, gw), IsVirtual(ni.Name, ni.Description), gw);
        }
    }

    private static IEnumerable<(Iface If, UnicastIPAddressInformation Ua)> Ipv4()
    {
        foreach (var f in Interfaces())
        {
            UnicastIPAddressInformationCollection uas;
            try { uas = f.Ni.GetIPProperties().UnicastAddresses; }
            catch { continue; }
            foreach (var ua in uas)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // link-local
                if (b[0] == 127) continue;
                yield return (f, ua);
            }
        }
    }

    /// <summary>
    /// Endereços IPv4 desta máquina que vale anunciar, o mais provável primeiro: rede física com gateway, rede física,
    /// rede virtual (Tailscale...). Sem pontes de contêiner/VM nem link-local.
    /// </summary>
    public static List<LocalAddress> LocalAddresses()
    {
        var list = new List<(LocalAddress A, int Rank)>();
        foreach (var (f, ua) in Ipv4())
        {
            if (f.Excluded) continue;
            int prefix = ua.PrefixLength > 0 ? ua.PrefixLength : 24;
            bool priv = IsPrivate(ua.Address);
            int rank = (f.Virtual ? 4 : 0) + (f.HasGateway ? 0 : 2) + (priv || f.Virtual ? 0 : 1);
            list.Add((new LocalAddress(ua.Address.ToString(), f.Ni.Name, f.Virtual, f.HasGateway, prefix), rank));
        }
        return list.OrderBy(x => x.Rank).Select(x => x.A).DistinctBy(a => a.Ip).ToList();
    }

    /// <summary>Endereços que ficaram de fora (pontes), para o log.</summary>
    public static List<string> ExcludedAddresses() =>
        Ipv4().Where(x => x.If.Excluded).Select(x => $"{x.Ua.Address} ({x.If.Ni.Name})").Distinct().ToList();

    /// <summary>Broadcast de cada rede IPv4 anunciável (sem as pontes de contêiner/VM).</summary>
    public static List<IPAddress> BroadcastAddresses()
    {
        var list = new List<IPAddress>();
        foreach (var (f, ua) in Ipv4())
        {
            if (f.Excluded || ua.IPv4Mask == null) continue;
            byte[] ip = ua.Address.GetAddressBytes(), mask = ua.IPv4Mask.GetAddressBytes();
            if (mask.All(b => b == 0) || mask.All(b => b == 255)) continue;
            var b = new byte[4];
            for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
            var a = new IPAddress(b);
            if (!list.Contains(a)) list.Add(a);
        }
        return list;
    }

    /// <summary>O endereço está numa das redes deste PC (mesma sub-rede de uma interface anunciável)?</summary>
    public static bool OnLocalSubnet(IPAddress target)
    {
        if (target.IsIPv4MappedToIPv6) target = target.MapToIPv4();
        if (target.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(target)) return true;
        uint t = ToUInt(target);
        foreach (var (f, ua) in Ipv4())
        {
            if (f.Excluded) continue;
            int prefix = ua.PrefixLength is > 0 and <= 32 ? ua.PrefixLength : 24;
            uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
            if ((ToUInt(ua.Address) & mask) == (t & mask)) return true;
        }
        return false;
    }

    /// <summary>O endereço é deste PC?</summary>
    public static bool IsLocalAddress(IPAddress ip) =>
        IPAddress.IsLoopback(ip) || Ipv4().Any(x => x.Ua.Address.Equals(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip));

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    /// <summary>Gateway IPv4 da interface padrão (o roteador), para UPnP/NAT-PMP/PCP.</summary>
    public static IPAddress? DefaultGateway()
    {
        foreach (var f in Interfaces().Where(f => f.HasGateway && !f.Excluded && !f.Virtual))
        {
            try
            {
                var g = f.Ni.GetIPProperties().GatewayAddresses.Select(x => x.Address)
                         .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                if (g != null) return g;
            }
            catch { }
        }
        return null;
    }

    // ---------------- Candidatos do ICE ----------------

    /// <summary>
    /// Só para testes: PHANTOM_SHARE_ICE_ONLY=srflx (ou "srflx,relay"...) faz os dois lados ignorarem os candidatos de
    /// outros tipos, para simular PCs em casas diferentes na mesma máquina (sem o caminho pela rede local).
    /// </summary>
    public static readonly string[]? TestOnlyTypes =
        Environment.GetEnvironmentVariable("PHANTOM_SHARE_ICE_ONLY") is { Length: > 0 } v
            ? v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;

    /// <summary>Tipo de um candidato ("host", "srflx", "prflx", "relay") a partir da linha "candidate:...".</summary>
    public static string CandidateType(string candidate)
    {
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int i = Array.IndexOf(parts, "typ");
        return i >= 0 && i + 1 < parts.Length ? parts[i + 1] : "?";
    }

    /// <summary>Endereço de um candidato.</summary>
    public static string CandidateAddress(string candidate)
    {
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 5 ? $"{parts[4]}:{parts[5]}" : "?";
    }

    /// <summary>
    /// Candidato que pode ir para o outro lado (ou ser aceito dele): sem endereços de pontes de contêiner/VM nem
    /// link-local e, em teste, só dos tipos de PHANTOM_SHARE_ICE_ONLY.
    /// </summary>
    public static bool CandidateAllowed(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        // "mapped" = a porta aberta no roteador (UPnP/NAT-PMP/PCP), que no SDP é um srflx com a fundação própria.
        if (TestOnlyTypes != null && !TestOnlyTypes.Contains(candidate.StartsWith("candidate:" + ShareRtc.MappedFoundation + " ", StringComparison.Ordinal) ? "mapped" : CandidateType(candidate)))
            return false;
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 4 && IPAddress.TryParse(parts[4], out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes() is [169, 254, ..]) return false;
            if (ip.IsIPv6LinkLocal) return false;
            if (CandidateType(candidate) == "host" && IsLocalAddress(ip) && !LocalAddresses().Any(a => a.Ip == ip.ToString())) return false;
        }
        return true;
    }

    /// <summary>Tira de um SDP as linhas de candidato que não passam em <see cref="CandidateAllowed"/>.</summary>
    public static string FilterSdp(string sdp) =>
        string.Join('\n', sdp.Split('\n').Where(l => !l.StartsWith("a=candidate:", StringComparison.Ordinal) || CandidateAllowed(l[2..].TrimEnd('\r'))));
}
