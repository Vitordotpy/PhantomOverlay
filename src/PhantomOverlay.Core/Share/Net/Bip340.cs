using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Math;
using ECPoint = Org.BouncyCastle.Math.EC.ECPoint;

namespace PhantomOverlay.Share.Net;

/// <summary>
/// Assinaturas Schnorr do BIP-340 (secp256k1), as que os relays do Nostr exigem em cada evento. A aritmética da curva é a
/// do BouncyCastle (já vem com o SIPSorcery, que o usa no DTLS); aqui só o algoritmo do BIP-340, conferido pelos vetores
/// de teste oficiais (<see cref="SelfTest"/>). As chaves são descartáveis: uma por sala e uma por espectador, nunca
/// guardadas; a identidade de verdade é a chave da sala, que cifra o conteúdo.
/// </summary>
internal static class Bip340
{
    private static readonly X9ECParameters Curve = Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByName("secp256k1");
    private static readonly BigInteger N = Curve.N;
    private static readonly BigInteger P = Curve.Curve.Field.Characteristic;

    public static byte[] NewPrivateKey()
    {
        while (true)
        {
            var k = RandomNumberGenerator.GetBytes(32);
            var d = new BigInteger(1, k);
            if (d.SignValue > 0 && d.CompareTo(N) < 0) return k;
        }
    }

    /// <summary>Chave pública x-only (32 bytes).</summary>
    public static byte[] PublicKey(byte[] secret)
    {
        var pt = Curve.G.Multiply(new BigInteger(1, secret)).Normalize();
        return To32(pt.AffineXCoord.ToBigInteger());
    }

    public static byte[] Sign(byte[] msg32, byte[] secret, byte[]? aux = null)
    {
        aux ??= RandomNumberGenerator.GetBytes(32);
        var d0 = new BigInteger(1, secret);
        if (d0.SignValue == 0 || d0.CompareTo(N) >= 0) throw new ArgumentException("chave privada fora da faixa");
        var pt = Curve.G.Multiply(d0).Normalize();
        var d = HasEvenY(pt) ? d0 : N.Subtract(d0);
        byte[] px = To32(pt.AffineXCoord.ToBigInteger());
        byte[] t = Xor(To32(d), TaggedHash("BIP0340/aux", aux));
        var k0 = new BigInteger(1, TaggedHash("BIP0340/nonce", Concat(t, px, msg32))).Mod(N);
        if (k0.SignValue == 0) throw new CryptographicException("nonce zero");
        var r = Curve.G.Multiply(k0).Normalize();
        var k = HasEvenY(r) ? k0 : N.Subtract(k0);
        byte[] rx = To32(r.AffineXCoord.ToBigInteger());
        var e = new BigInteger(1, TaggedHash("BIP0340/challenge", Concat(rx, px, msg32))).Mod(N);
        return Concat(rx, To32(k.Add(e.Multiply(d)).Mod(N)));
    }

    public static bool Verify(byte[] msg32, byte[] pubX, byte[] sig)
    {
        if (sig.Length != 64 || pubX.Length != 32) return false;
        var pt = LiftX(new BigInteger(1, pubX));
        if (pt == null) return false;
        var r = new BigInteger(1, sig.AsSpan(0, 32).ToArray());
        var s = new BigInteger(1, sig.AsSpan(32, 32).ToArray());
        if (r.CompareTo(P) >= 0 || s.CompareTo(N) >= 0) return false;
        var e = new BigInteger(1, TaggedHash("BIP0340/challenge", Concat(sig.AsSpan(0, 32).ToArray(), pubX, msg32))).Mod(N);
        var rr = Curve.G.Multiply(s).Add(pt.Multiply(N.Subtract(e))).Normalize();
        if (rr.IsInfinity || !HasEvenY(rr)) return false;
        return rr.AffineXCoord.ToBigInteger().Equals(r);
    }

    private static ECPoint? LiftX(BigInteger x)
    {
        if (x.CompareTo(P) >= 0) return null;
        var c = x.ModPow(BigInteger.Three, P).Add(BigInteger.ValueOf(7)).Mod(P);
        var y = c.ModPow(P.Add(BigInteger.One).ShiftRight(2), P);
        if (!y.ModPow(BigInteger.Two, P).Equals(c)) return null;
        if (y.TestBit(0)) y = P.Subtract(y);
        return Curve.Curve.CreatePoint(x, y);
    }

    private static bool HasEvenY(ECPoint p) => !p.AffineYCoord.ToBigInteger().TestBit(0);

    private static byte[] TaggedHash(string tag, byte[] msg)
    {
        byte[] th = SHA256.HashData(Encoding.ASCII.GetBytes(tag));
        return SHA256.HashData(Concat(th, th, msg));
    }

    private static byte[] To32(BigInteger v)
    {
        byte[] b = v.ToByteArrayUnsigned();
        if (b.Length == 32) return b;
        var o = new byte[32];
        b.CopyTo(o, 32 - b.Length);
        return o;
    }

    private static byte[] Xor(byte[] a, byte[] b)
    {
        var o = new byte[a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = (byte)(a[i] ^ b[i]);
        return o;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var o = new byte[parts.Sum(p => p.Length)];
        int at = 0;
        foreach (var p in parts) { p.CopyTo(o, at); at += p.Length; }
        return o;
    }

    /// <summary>Vetores 0 a 3 do BIP-340 (assinatura exata e verificação). false = a implementação está errada.</summary>
    public static bool SelfTest()
    {
        (string Sk, string Pk, string Aux, string Msg, string Sig)[] v =
        {
            ("0000000000000000000000000000000000000000000000000000000000000003", "F9308A019258C31049344F85F89D5229B531C845836F99B08601F113BCE036F9",
             "0000000000000000000000000000000000000000000000000000000000000000", "0000000000000000000000000000000000000000000000000000000000000000",
             "E907831F80848D1069A5371B402410364BDF1C5F8307B0084C55F1CE2DCA821525F66A4A85EA8B71E482A74F382D2CE5EBEEE8FDB2172F477DF4900D310536C0"),
            ("B7E151628AED2A6ABF7158809CF4F3C762E7160F38B4DA56A784D9045190CFEF", "DFF1D77F2A671C5F36183726DB2341BE58FEAE1DA2DECED843240F7B502BA659",
             "0000000000000000000000000000000000000000000000000000000000000001", "243F6A8885A308D313198A2E03707344A4093822299F31D0082EFA98EC4E6C89",
             "6896BD60EEAE296DB48A229FF71DFE071BDE413E6D43F917DC8DCF8C78DE33418906D11AC976ABCCB20B091292BFF4EA897EFCB639EA871CFA95F6DE339E4B0A"),
            ("C90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B14E5C9", "DD308AFEC5777E13121FA72B9CC1B7CC0139715309B086C960E18FD969774EB8",
             "C87AA53824B4D7AE2EB035A2B5BBBCCC080E76CDC6D1692C4B0B62D798E6D906", "7E2D58D8B3BCDF1ABADEC7829054F90DDA9805AAB56C77333024B9D0A508B75C",
             "5831AAEED7B44BB74E5EAB94BA9D4294C49BCF2A60728D8B4C200F50DD313C1BAB745879A5AD954A72C45A91C3A51D3C7ADEA98D82F8481E0E1E03674A6F3FB7"),
            ("0B432B2677937381AEF05BB02A66ECD012773062CF3FA2549E44F58ED2401710", "25D1DFF95105F5253C4022F628A996AD3A0D95FBF21D468A1B33F8C160D8F517",
             "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF", "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF",
             "7EB0509757E246F19449885651611CB965ECC1A187DD51B64FDA1EDC9637D5EC97582B9CB13DB3933705B32BA982AF5AF25FD78881EBB32771FC5922EFC66EA3"),
        };
        foreach (var t in v)
        {
            byte[] sk = Convert.FromHexString(t.Sk), msg = Convert.FromHexString(t.Msg);
            if (!PublicKey(sk).AsSpan().SequenceEqual(Convert.FromHexString(t.Pk))) return false;
            byte[] sig = Sign(msg, sk, Convert.FromHexString(t.Aux));
            if (!sig.AsSpan().SequenceEqual(Convert.FromHexString(t.Sig))) return false;
            if (!Verify(msg, Convert.FromHexString(t.Pk), sig)) return false;
        }
        return true;
    }
}
