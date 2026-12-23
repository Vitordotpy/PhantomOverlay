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

    public static RTCPeerConnection Create(bool sender)
    {
        var cfg = new RTCConfiguration
        {
            X_UseRtpFeedbackProfile = true,
            iceServers = new List<RTCIceServer>(),
        };
        var pc = new RTCPeerConnection(cfg);
        var track = new MediaStreamTrack(H264, sender ? MediaStreamStatusEnum.SendOnly : MediaStreamStatusEnum.RecvOnly);
        pc.addTrack(track);
        // Quadro-chave 1080p a 20+ Mbit/s passa de 1 MB com folga de sobra.
        try { pc.MaxReconstructedVideoFrameSize = 8 << 20; } catch { }
        return pc;
    }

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
        if (!string.IsNullOrEmpty(init.candidate)) pc.addIceCandidate(init);
    }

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
