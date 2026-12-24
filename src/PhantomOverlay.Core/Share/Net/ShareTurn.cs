using SIPSorcery.Net;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// TURN de reserva (#30): só entra quando a pessoa configura o próprio servidor em Configurações (URL, usuário e senha).
/// O app não traz chave paga nem pessoal, e em dezembro de 2026 não há TURN público sem conta funcionando: o Open Relay
/// da Metered pede conta (20 GB/mês grátis; o antigo openrelay.metered.ca e o "staticauth" não respondem mais) e o
/// Cloudflare Realtime TURN pede conta e credenciais geradas por API (1000 GB/mês grátis, válidas por até 48 h).
/// O vídeo continua cifrado de ponta a ponta (DTLS-SRTP): o servidor TURN só vê pacotes cifrados e os dois IPs.
/// </summary>
public static class ShareTurn
{
    public static List<RTCIceServer> Servers()
    {
        var s = ShareConfig.Current();
        var list = new List<RTCIceServer>();
        if (s.TurnMode == "custom" && s.TurnUrl.Trim() is { Length: > 0 } url)
            list.Add(new RTCIceServer { urls = url.StartsWith("turn", StringComparison.OrdinalIgnoreCase) ? url : "turn:" + url,
                                        username = s.TurnUser.Trim(), credential = s.TurnPassword });
        return list;
    }

    /// <summary>Para o log (sem usuário nem senha).</summary>
    public static string Describe()
    {
        var s = ShareConfig.Current();
        if (s.TurnMode != "custom" || s.TurnUrl.Trim().Length == 0) return "nenhum";
        string host = s.TurnUrl.Trim();
        int i = host.IndexOf(':');
        if (host.StartsWith("turn", StringComparison.OrdinalIgnoreCase) && i >= 0) host = host[(i + 1)..];
        return "servidor próprio " + host.Split('?')[0];
    }
}
