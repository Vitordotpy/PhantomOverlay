using System.Buffers.Binary;
using SkiaSharp;

namespace PhantomOverlay.Wallpaper;

/// <summary>
/// APNG (PNG animado). O Skia só lê o primeiro quadro, então cada quadro vira um PNG comum (IHDR do tamanho do quadro,
/// os blocos de paleta/transparência/cor do original e os dados do fdAT como IDAT), lido pelo Skia e montado aqui com as
/// regras da especificação (blend SOURCE/OVER, dispose NONE/BACKGROUND/PREVIOUS).
/// </summary>
internal static class Apng
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    /// <summary>O arquivo é PNG e tem o bloco acTL antes dos dados da imagem?</summary>
    public static bool IsApng(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> head = stackalloc byte[8];
            if (f.Read(head) != 8 || !head.SequenceEqual(Signature)) return false;
            Span<byte> ch = stackalloc byte[8];
            while (f.Read(ch) == 8)
            {
                uint len = BinaryPrimitives.ReadUInt32BigEndian(ch);
                string type = System.Text.Encoding.ASCII.GetString(ch[4..8]);
                if (type == "acTL") return true;
                if (type is "IDAT" or "IEND") return false;
                f.Seek(len + 4, SeekOrigin.Current);
            }
        }
        catch { }
        return false;
    }

    internal sealed record Frame(int W, int H, int X, int Y, int DelayMs, byte Dispose, byte Blend, byte[] Png);

    /// <summary>Separa os quadros. Erro = exceção com o motivo.</summary>
    public static (int W, int H, List<Frame> Frames) Read(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(Signature)) throw new InvalidOperationException("PNG inválido");
        byte[]? ihdr = null;
        var shared = new List<(string Type, byte[] Data)>();
        var frames = new List<Frame>();
        (int W, int H, int X, int Y, int Delay, byte Dispose, byte Blend)? fc = null;
        var parts = new List<byte[]>();
        bool seenIdat = false;

        void Flush()
        {
            if (fc is not { } c || parts.Count == 0) { parts.Clear(); return; }
            frames.Add(new Frame(c.W, c.H, c.X, c.Y, c.Delay, c.Dispose, c.Blend, Build(ihdr!, c.W, c.H, shared, parts)));
            parts.Clear();
        }

        int pos = 8;
        while (pos + 8 <= data.Length)
        {
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            if (len < 0 || pos + 12 + len > data.Length) break;
            var body = data.AsSpan(pos + 8, len);
            switch (type)
            {
                case "IHDR": ihdr = body.ToArray(); break;
                case "fcTL":
                    Flush();
                    int fw = (int)BinaryPrimitives.ReadUInt32BigEndian(body[4..]), fh = (int)BinaryPrimitives.ReadUInt32BigEndian(body[8..]);
                    int fx = (int)BinaryPrimitives.ReadUInt32BigEndian(body[12..]), fy = (int)BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
                    int num = BinaryPrimitives.ReadUInt16BigEndian(body[20..]), den = BinaryPrimitives.ReadUInt16BigEndian(body[22..]);
                    int ms = (int)Math.Round(num * 1000.0 / (den == 0 ? 100 : den));
                    fc = (fw, fh, fx, fy, ms <= 10 ? 100 : ms, body[24], body[25]);
                    break;
                case "IDAT":
                    seenIdat = true;
                    if (fc != null) parts.Add(body.ToArray()); // sem fcTL antes, o IDAT é só a imagem padrão (fora da animação)
                    break;
                case "fdAT": parts.Add(body[4..].ToArray()); break;
                case "IEND": Flush(); pos = data.Length; continue;
                case "acTL": break;
                default:
                    if (!seenIdat && type is "PLTE" or "tRNS" or "gAMA" or "cHRM" or "sRGB" or "iCCP" or "sBIT")
                        shared.Add((type, body.ToArray()));
                    break;
            }
            pos += 12 + len;
        }
        Flush();
        if (ihdr == null || frames.Count == 0) throw new InvalidOperationException("APNG sem quadros");
        return ((int)BinaryPrimitives.ReadUInt32BigEndian(ihdr), (int)BinaryPrimitives.ReadUInt32BigEndian(ihdr.AsSpan(4)), frames);
    }

    private static byte[] Build(byte[] ihdr, int w, int h, List<(string Type, byte[] Data)> shared, List<byte[]> idat)
    {
        using var ms = new MemoryStream();
        ms.Write(Signature);
        var hdr = (byte[])ihdr.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(hdr, (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4), (uint)h);
        Chunk(ms, "IHDR", hdr);
        foreach (var (t, d) in shared) Chunk(ms, t, d);
        foreach (var d in idat) Chunk(ms, "IDAT", d);
        Chunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)data.Length);
        s.Write(b);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(b, crc);
        s.Write(b);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint c, ReadOnlySpan<byte> data)
    {
        foreach (byte x in data) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c;
    }
}

internal sealed class ApngDecoder : IAnimDecoder
{
    private readonly List<Apng.Frame> _frames;
    private byte[]? _saved;

    public ApngDecoder(string path) => (Width, Height, _frames) = Apng.Read(path);

    public int Width { get; }
    public int Height { get; }
    public int FrameCount => _frames.Count;

    public unsafe int Next(int index, SKBitmap canvas)
    {
        var f = _frames[index];
        byte* dst = (byte*)canvas.GetPixels();
        int stride = canvas.RowBytes;
        if (index > 0)
        {
            // Como o quadro anterior pediu para sair da tela.
            var p = _frames[index - 1];
            if (p.Dispose == 1) ClearRect(dst, stride, p.X, p.Y, p.W, p.H);
            else if (p.Dispose == 2 && _saved != null)
                fixed (byte* s = _saved) Buffer.MemoryCopy(s, dst, (long)stride * Height, (long)stride * Height);
        }
        if (f.Dispose == 2 && index > 0)
        {
            _saved ??= new byte[stride * Height];
            fixed (byte* s = _saved) Buffer.MemoryCopy(dst, s, _saved.Length, (long)stride * Height);
        }
        using var codec = SKCodec.Create(new SKMemoryStream(f.Png)) ?? throw new InvalidOperationException(L.F("Quadro {0} do APNG inválido.", index));
        using var fr = new SKBitmap(new SKImageInfo(f.W, f.H, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var r = codec.GetPixels(fr.Info, fr.GetPixels());
        if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new InvalidOperationException(L.F("Quadro {0} da animação não pôde ser lido ({1}).", index, r));
        byte* src = (byte*)fr.GetPixels();
        int w = Math.Min(f.W, Width - f.X), h = Math.Min(f.H, Height - f.Y);
        for (int y = 0; y < h; y++)
        {
            byte* s = src + y * fr.RowBytes;
            byte* d = dst + (f.Y + y) * stride + f.X * 4;
            if (f.Blend == 0 || index == 0) { Buffer.MemoryCopy(s, d, w * 4, w * 4); continue; }
            for (int x = 0; x < w; x++, s += 4, d += 4)
            {
                int sa = s[3];
                if (sa == 255) { *(uint*)d = *(uint*)s; continue; }
                if (sa == 0) continue;
                // "Over" com alfa não pré-multiplicado.
                int da = d[3], oa = sa + da * (255 - sa) / 255;
                if (oa == 0) { *(uint*)d = 0; continue; }
                for (int c = 0; c < 3; c++) d[c] = (byte)((s[c] * sa + d[c] * da * (255 - sa) / 255) / oa);
                d[3] = (byte)oa;
            }
        }
        return f.DelayMs;
    }

    private unsafe void ClearRect(byte* dst, int stride, int x, int y, int w, int h)
    {
        w = Math.Min(w, Width - x); h = Math.Min(h, Height - y);
        for (int r = 0; r < h; r++) new Span<byte>(dst + (y + r) * stride + x * 4, w * 4).Clear();
    }

    public void Dispose() { }
}
