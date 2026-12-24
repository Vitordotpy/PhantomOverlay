using System.Text.Json.Nodes;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// WebRTC pelo SIPSorcery (C# puro): ICE para achar o caminho, DTLS-SRTP para cifrar o vídeo de ponta a ponta e um canal
/// de dados "ctl" (SCTP sobre DTLS) para os recados (medir o relógio, estatísticas, expulsar). Na LAN só há
/// candidatos locais; a fase 2 acrescenta STUN e a fase 3, TURN, sem mudar o resto.
/// Pacotes: o SIPSorcery fatia o H.264 (FU-A, RFC 6184) no envio e guarda os enviados para reenviar quando chega um NACK;
/// quem assiste remonta com o H264Depacketizer e pede reenvio (NACK) ou quadro-chave (PLI) por RTCP.
/// </summary>
internal static class ShareRtc
{
    public const int PayloadType = 96;

    public static VideoFormat H264 => new(VideoCodecsEnum.H264, PayloadType, 90000, "packetization-mode=1");
    /// <summary>Som do sistema (#31): Opus 48 kHz estéreo, com correção de perda dentro do próprio Opus.</summary>
    public static AudioFormat Opus => new(AudioCodecsEnum.OPUS, Audio.ShareAudioFormat.PayloadType, 48000, 2, "minptime=10;useinbandfec=1;stereo=1");

    /// <summary>
    /// Conexão WebRTC. <paramref name="internet"/> liga o STUN público (candidatos srflx, o endereço visto de fora);
    /// <paramref name="bindPort"/> fixa a porta UDP local (para abrir no roteador por UPnP/NAT-PMP/PCP).
    /// </summary>
    public static RTCPeerConnection Create(bool sender, bool internet = false, int bindPort = 0)
    {
        var cfg = new RTCConfiguration
        {
            X_UseRtpFeedbackProfile = true,
            iceServers = internet ? ShareStun.Urls.Select(u => new RTCIceServer { urls = u }).Concat(ShareTurn.Servers()).ToList() : new List<RTCIceServer>(),
            X_GatherTimeoutMs = 4000,
        };
        var pc = new RTCPeerConnection(cfg, bindPort);
        var track = new MediaStreamTrack(H264, sender ? MediaStreamStatusEnum.SendOnly : MediaStreamStatusEnum.RecvOnly);
        pc.addTrack(track);
        // Faixa de som sempre negociada (a sala pode estar sem som; aí só não chega pacote). Versões antigas não têm a
        // faixa: o SDP delas fica só com vídeo e a de som é recusada. PHANTOM_SHARE_NO_AUDIO_TRACK=1 imita isso em teste.
        if (Environment.GetEnvironmentVariable("PHANTOM_SHARE_NO_AUDIO_TRACK") != "1")
            pc.addTrack(new MediaStreamTrack(Opus, sender ? MediaStreamStatusEnum.SendOnly : MediaStreamStatusEnum.RecvOnly));
        // Quadro-chave 1080p a 20+ Mbit/s passa de 1 MB com folga de sobra.
        try { pc.MaxReconstructedVideoFrameSize = 8 << 20; } catch { }
        return pc;
    }

    /// <summary>Porta UDP par livre entre <paramref name="from"/> e +40 (o SIPSorcery exige par); 0 = o sistema escolhe.</summary>
    public static int FreeUdpPort(int from)
    {
        for (int p = from + (from & 1); p < from + 40; p += 2)
        {
            try
            {
                using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetworkV6, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
                s.DualMode = true;
                s.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Any, p));
                return p;
            }
            catch { }
        }
        return 0;
    }

    /// <summary>Candidato da porta aberta no roteador, no formato do ICE (tipo srflx, fundação própria).</summary>
    public static JsonObject MappedCandidate(System.Net.IPEndPoint external, int localPort) => Json.Msg("ice",
        ("candidate", $"candidate:{MappedFoundation} 1 udp 1694498815 {external.Address} {external.Port} typ srflx raddr 0.0.0.0 rport {localPort} generation 0"),
        ("sdpMid", "0"), ("sdpMLineIndex", 0));

    public static JsonObject Candidate(RTCIceCandidate c) => Json.Msg("ice",
        ("candidate", c.candidate), ("sdpMid", c.sdpMid), ("sdpMLineIndex", (int)c.sdpMLineIndex));

    public static void AddCandidate(RTCPeerConnection pc, JsonObject m)
    {
        var init = new RTCIceCandidateInit
        {
            candidate = m.Str("candidate"),
            sdpMid = m.Str("sdpMid"),
            sdpMLineIndex = (ushort)m.Long("sdpMLineIndex"),
        };
        if (!string.IsNullOrEmpty(init.candidate) && ShareNet.CandidateAllowed(init.candidate)) pc.addIceCandidate(init);
    }

    /// <summary>Fundação dos candidatos que vêm da porta aberta no roteador (UPnP/NAT-PMP/PCP): o outro lado reconhece.</summary>
    public const string MappedFoundation = "4242";

    /// <summary>Par de candidatos que o ICE escolheu (null antes de conectar).</summary>
    public static (RTCIceCandidate Local, RTCIceCandidate Remote)? SelectedPair(RTCPeerConnection pc)
    {
        try
        {
            if (pc.GetRtpChannel() is RtpIceChannel ice && ice.NominatedEntry is { } e && e.LocalCandidate != null && e.RemoteCandidate != null)
                return (e.LocalCandidate, e.RemoteCandidate);
        }
        catch { }
        return null;
    }

    /// <summary>Caminho do vídeo a partir do par escolhido, visto de quem chama.</summary>
    public static ShareRoute Route(RTCIceCandidate local, RTCIceCandidate remote)
    {
        if (local.type == RTCIceCandidateType.relay || remote.type == RTCIceCandidateType.relay) return ShareRoute.Turn;
        if (remote.foundation == MappedFoundation) return ShareRoute.PortMapped;
        if (System.Net.IPAddress.TryParse(remote.address, out var ip))
        {
            if (ShareNet.IsCgnat(ip) && ShareNet.OnLocalSubnet(ip)) return ShareRoute.Virtual; // Tailscale
            if (remote.type == RTCIceCandidateType.host && ShareNet.IsPrivate(ip)) return ShareRoute.Lan;
            if (ShareNet.IsPrivate(ip) && ShareNet.OnLocalSubnet(ip)) return ShareRoute.Lan;
        }
        return ShareRoute.Internet;
    }

    /// <summary>Para o log: "host 192.168.0.5:5000 ↔ srflx 200.1.2.x:6000".</summary>
    public static string Describe(RTCIceCandidate local, RTCIceCandidate remote) =>
        $"{local.type} {AppLog.Ip(local.address)}:{local.port} ↔ {remote.type}{(remote.foundation == MappedFoundation ? " (porta aberta no roteador)" : "")} " +
        $"{AppLog.Ip(remote.address)}:{remote.port}";

    /// <summary>Tipo das NALs de um quadro em Annex B: tem IDR (5) ou SPS (7)?</summary>
    public static bool IsKeyFrame(ReadOnlySpan<byte> au)
    {
        for (int i = 0; i + 3 < au.Length; i++)
        {
            if (au[i] == 0 && au[i + 1] == 0 && (au[i + 2] == 1 || (au[i + 2] == 0 && i + 4 < au.Length && au[i + 3] == 1)))
            {
                int h = au[i + 2] == 1 ? i + 3 : i + 4;
                if (h >= au.Length) break;
                int type = au[h] & 0x1F;
                if (type == 5 || type == 7) return true;
                i = h;
            }
        }
        return false;
    }
}
