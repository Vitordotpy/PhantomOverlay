using System.Runtime.InteropServices;
using PhantomOverlay.Share.Codec;
using SkiaSharp;

namespace PhantomOverlay.Wallpaper;

/// <summary>Miniatura em BGRA pré-multiplicado (o formato do Avalonia), cortada para preencher o tamanho pedido.</summary>
public sealed record WallpaperThumb(int W, int H, byte[] Bgra);

/// <summary>
/// Miniaturas da biblioteca: vídeo (um quadro perto de 10% da duração, pelo FFmpeg, sem placa), imagens e animações (o
/// primeiro quadro, pelo Skia) e shaders (um quadro desenhado num pbuffer da EGL, em t = 2 s). Rodar fora da interface.
/// </summary>
public static unsafe class WallpaperThumbs
{
    public static WallpaperThumb Make(string path, WallpaperKind kind, int w, int h) => kind switch
    {
        WallpaperKind.Video => Video(path, w, h),
        WallpaperKind.Shader => Shader(path, w, h),
        WallpaperKind.Image or WallpaperKind.Animated => Picture(path, w, h),
        _ => throw new InvalidOperationException(L.T("Sem miniatura para este tipo.")),
    };

    /// <summary>A miniatura em PNG (para o cache em disco e para o Avalonia abrir).</summary>
    public static byte[] Png(WallpaperThumb t)
    {
        using var bmp = new SKBitmap(new SKImageInfo(t.W, t.H, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(t.Bgra, 0, bmp.GetPixels(), t.Bgra.Length);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static WallpaperThumb Picture(string path, int w, int h)
    {
        using var bmp = ImageDecode.Still(path, Math.Max(w, h) * 2);
        return Cover(bmp, w, h);
    }

    /// <summary>Corta e reduz para preencher w×h.</summary>
    private static WallpaperThumb Cover(SKBitmap src, int w, int h)
    {
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var c = surface.Canvas;
        c.Clear(SKColors.Black);
        float s = Math.Max((float)w / src.Width, (float)h / src.Height);
        float dw = src.Width * s, dh = src.Height * s;
        using var img = SKImage.FromBitmap(src);
        c.DrawImage(img, new SKRect((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        var bytes = new byte[w * h * 4];
        fixed (byte* p = bytes) surface.ReadPixels(info, (nint)p, w * 4, 0, 0);
        return new WallpaperThumb(w, h, bytes);
    }

    private static WallpaperThumb Video(string path, int w, int h)
    {
        if (!FfMedia.TryLoad(out var why)) throw new InvalidOperationException(why);
        void* ic = null, ctx = null, pkt = null, frame = null;
        var scaler = new Scaler();
        try
        {
            ic = FfMedia.Open(path);
            void* codec = null;
            int si = FfMedia.av_find_best_stream(ic, FfMedia.MediaVideo, -1, -1, &codec, 0);
            if (si < 0 || codec == null) throw new InvalidOperationException(L.T("O arquivo não tem vídeo."));
            void* st = FfMedia.Stream(ic, si);
            ctx = Ff.avcodec_alloc_context3(codec);
            FfMedia.avcodec_parameters_to_context(ctx, (void*)Ff.Get<nint>(st, FfMedia.St.Codecpar));
            Ff.Set(ctx, FfMedia.Cc.ThreadCount, 2);
            int r = Ff.avcodec_open2(ctx, codec, null);
            if (r < 0)
                throw new InvalidOperationException(Ff.Get<int>(ctx, FfMedia.Cc.CodecId) == 225
                    ? L.T("Vídeo AV1: sem miniatura (o AV1 só é decodificado pela placa de vídeo).")
                    : L.F("O decodificador não abriu ({0}).", Ff.Err(r)));
            double dur = FfMedia.Duration(ic);
            if (dur > 2) FfMedia.av_seek_frame(ic, -1, (long)(dur * 0.1 * 1_000_000), FfMedia.SeekBackward);
            pkt = Ff.av_packet_alloc();
            frame = Ff.av_frame_alloc();
            for (int n = 0; n < 2000; n++)
            {
                r = FfMedia.av_read_frame(ic, pkt);
                if (r < 0) Ff.avcodec_send_packet(ctx, null);
                else if (Ff.Get<int>(pkt, FfMedia.Pk.StreamIndex) != si) { Ff.av_packet_unref(pkt); continue; }
                else { Ff.avcodec_send_packet(ctx, pkt); Ff.av_packet_unref(pkt); }
                if (Ff.avcodec_receive_frame(ctx, frame) >= 0)
                {
                    int fw = Ff.Get<int>(frame, FfMedia.Fr.Width), fh = Ff.Get<int>(frame, FfMedia.Fr.Height), fmt = Ff.Get<int>(frame, FfMedia.Fr.Format);
                    int stride = fw * 4;
                    using var bmp = new SKBitmap(new SKImageInfo(fw, fh, SKColorType.Bgra8888, SKAlphaType.Premul));
                    byte* dst = (byte*)bmp.GetPixels();
                    int ds = bmp.RowBytes;
                    scaler.Convert((byte**)((byte*)frame + FfMedia.Fr.Data), (int*)((byte*)frame + FfMedia.Fr.Linesize), fw, fh, fmt, &dst, &ds, fw, fh, Ff.PixBgra);
                    // O swscale deixa o alfa em 0 em alguns caminhos: a miniatura é opaca.
                    for (int y = 0; y < fh; y++) { byte* row = dst + y * ds; for (int x = 0; x < fw; x++) row[x * 4 + 3] = 255; }
                    return Cover(bmp, w, h);
                }
                if (r < 0) break;
            }
            throw new InvalidOperationException(L.T("O vídeo não tem nenhum quadro que dê para mostrar."));
        }
        finally
        {
            if (frame != null) Ff.av_frame_free(&frame);
            if (pkt != null) Ff.av_packet_free(&pkt);
            if (ctx != null) Ff.avcodec_free_context(&ctx);
            if (ic != null) FfMedia.avformat_close_input(&ic);
            scaler.Dispose();
        }
    }

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint d);

    private static readonly object _glLock = new();

    /// <summary>Desenha o shader num pbuffer (sem janela) e lê os pixels. Erro de compilação vira exceção com o log.</summary>
    public static WallpaperThumb Shader(string path, int w, int h, double time = 2)
    {
        lock (_glLock)
        {
            nint xd = OperatingSystem.IsLinux() ? XOpenDisplay(0) : 0;
            try
            {
                using var egl = new EglContext(xd, window: false);
                nint pb = egl.CreatePbuffer(w, h);
                try
                {
                    egl.MakeCurrent(pb);
                    var (src, _) = ShaderSource.Wrap(File.ReadAllText(path));
                    uint prog = Gles.Program(WallpaperGl.Vs, src);
                    uint vao;
                    Gles.GenVertexArrays(1, &vao);
                    Gles.Viewport(0, 0, w, h);
                    Gles.ClearColor(0, 0, 0, 1);
                    Gles.Clear(Gles.COLOR_BUFFER_BIT);
                    Gles.UseProgram(prog);
                    Gles.BindVertexArray(vao);
                    Gles.Uniform3f(Gles.Uniform(prog, "iResolution"), w, h, 1);
                    Gles.Uniform1f(Gles.Uniform(prog, "iTime"), (float)time);
                    Gles.Uniform4f(Gles.Uniform(prog, "iMouse"), w / 2f, h / 2f, 0, 0);
                    Gles.DrawArrays(Gles.TRIANGLES, 0, 3);
                    var rgba = new byte[w * h * 4];
                    Gles.PixelStorei(Gles.PACK_ALIGNMENT, 1);
                    fixed (byte* p = rgba) Gles.ReadPixels(0, 0, w, h, Gles.RGBA, Gles.UNSIGNED_BYTE, p);
                    Gles.DeleteVertexArrays(1, &vao);
                    Gles.DeleteProgram(prog);
                    // De baixo para cima (GL) e RGBA → BGRA opaco.
                    var bgra = new byte[rgba.Length];
                    for (int y = 0; y < h; y++)
                    {
                        int s = (h - 1 - y) * w * 4, d = y * w * 4;
                        for (int x = 0; x < w; x++, s += 4, d += 4)
                        {
                            bgra[d] = rgba[s + 2]; bgra[d + 1] = rgba[s + 1]; bgra[d + 2] = rgba[s]; bgra[d + 3] = 255;
                        }
                    }
                    return new WallpaperThumb(w, h, bgra);
                }
                finally { egl.DestroySurface(pb); }
            }
            finally { if (xd != 0) XCloseDisplay(xd); }
        }
    }

    /// <summary>Confere se o shader compila (para avisar ao adicionar). null = ok; senão o log do compilador.</summary>
    public static string? CheckShader(string path)
    {
        try { Shader(path, 16, 16); return null; }
        catch (Exception ex) { return ex.Message; }
    }
}
