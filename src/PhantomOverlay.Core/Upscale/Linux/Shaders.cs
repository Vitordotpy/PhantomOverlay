namespace PhantomOverlay.Upscale.Linux;

/// <summary>
/// Shaders próprios do motor (GLSL 3.30): cópia da captura, escala linear, luma, fluxo óptico, interpolação e o texto das
/// estatísticas. FSR e NIS ficam em FsrShaders/NisShaders (ports com licença MIT).
///
/// Convenção: toda textura intermediária guarda a imagem com a linha 0 = topo (y para baixo), como na memória de uma imagem.
/// Num framebuffer de textura, gl_FragCoord.y - 0.5 já é essa linha. Só a janela (framebuffer 0) tem y para cima: os
/// passes que desenham nela recebem uFlip = 1 (ver outPixel).
/// </summary>
internal static class Shaders
{
    /// <summary>Triângulo que cobre a área de desenho inteira, sem buffer de vértices.</summary>
    public const string FullscreenVs = @"#version 330
void main()
{
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}
";

    /// <summary>Pixel de saída (y para baixo) a partir de gl_FragCoord, para passes que podem desenhar na janela.</summary>
    public const string OutHeader = @"
uniform vec2 uOrigin;   // canto da área de saída no framebuffer (pixels)
uniform vec2 uOutSize;  // tamanho da área de saída
uniform int uFlip;      // 1 = framebuffer da janela (y para cima)
ivec2 outPixel()
{
    vec2 p = gl_FragCoord.xy - uOrigin;
    if (uFlip == 1) p.y = uOutSize.y - p.y;
    return ivec2(floor(p));
}
";

    /// <summary>Captura → textura do quadro (RGBA8, y para baixo). uFlipSrc = 1 se a textura da captura tem y para cima.</summary>
    public const string CopyIn = @"#version 330
uniform sampler2D uSrc;
uniform int uFlipSrc;
uniform ivec2 uSize;
out vec4 o;
void main()
{
    ivec2 p = ivec2(gl_FragCoord.xy);
    if (uFlipSrc == 1) p.y = uSize.y - 1 - p.y;
    o = vec4(texelFetch(uSrc, p, 0).rgb, 1.0);
}
";

    /// <summary>Escala bilinear simples (referência).</summary>
    public const string Linear = "#version 330\n" + OutHeader + @"
uniform sampler2D uSrc;
out vec4 o;
void main()
{
    vec2 uv = (vec2(outPixel()) + 0.5) / uOutSize;
    o = vec4(textureLod(uSrc, uv, 0.0).rgb, 1.0);
}
";

    /// <summary>Luma (para o fluxo óptico).</summary>
    public const string Luma = @"#version 330
uniform sampler2D uSrc;
out vec4 o;
void main()
{
    vec3 c = texelFetch(uSrc, ivec2(gl_FragCoord.xy), 0).rgb;
    o = vec4(dot(c, vec3(0.299, 0.587, 0.114)), 0.0, 0.0, 1.0);
}
";

    // ---------------- Fluxo óptico (geração de quadros) ----------------
    // Movimento "simétrico" do quadro do meio: para cada bloco do quadro interpolado procura o v que faz
    // anterior(p - v/2) ≈ atual(p + v/2). Assim não sobram buracos como no warp só para frente.
    // Pirâmide: busca completa no nível 3 (1/8), refino nos níveis 2, 1 e 0, e um filtro de mediana vetorial.

    private const string FlowCommon = @"
uniform sampler2D uPrev;   // luma do quadro anterior (com mipmaps)
uniform sampler2D uCur;    // luma do quadro atual
uniform int uLevel;        // nível da pirâmide
uniform float uGrid;       // tamanho do bloco em pixels da origem
out vec4 o;

// Diferença média numa janela de 8x8 texels do nível, centrada em c (pixels do nível); v = movimento total (pixels do nível).
float sad(vec2 c, vec2 v)
{
    vec2 inv = 1.0 / vec2(textureSize(uPrev, uLevel));
    float lod = float(uLevel);
    float s = 0.0;
    for (int y = -4; y < 4; y++)
        for (int x = -4; x < 4; x++)
        {
            vec2 q = c + vec2(float(x), float(y)) + 0.5;
            s += abs(textureLod(uPrev, (q - 0.5 * v) * inv, lod).r - textureLod(uCur, (q + 0.5 * v) * inv, lod).r);
        }
    return s / 64.0;
}

// Custo: diferença + um pouco do tamanho do movimento (prefere o parado quando empata: HUD, céu, áreas lisas).
float cost(vec2 c, vec2 vLevel)
{
    float scale = exp2(float(uLevel));
    return sad(c, vLevel) + 0.0003 * (abs(vLevel.x) + abs(vLevel.y)) * scale;
}

vec2 blockCenter() { return (floor(gl_FragCoord.xy) + 0.5) * uGrid / exp2(float(uLevel)); }
";

    /// <summary>Busca completa no nível mais grosso. Saída: (vx, vy, custo) em pixels da origem.</summary>
    public const string FlowSearch = "#version 330\n" + FlowCommon + @"
uniform int uRadius;
void main()
{
    vec2 c = blockCenter();
    vec2 best = vec2(0.0);
    float bestCost = cost(c, best);
    for (int y = -uRadius; y <= uRadius; y++)
        for (int x = -uRadius; x <= uRadius; x++)
        {
            vec2 v = vec2(float(x), float(y));
            float k = cost(c, v);
            if (k < bestCost) { bestCost = k; best = v; }
        }
    o = vec4(best * exp2(float(uLevel)), bestCost, 1.0);
}
";

    /// <summary>Refino: candidatos do nível de cima (o bloco e 4 vizinhos) e o parado, depois ±1 (e ±0,5 no nível 0).</summary>
    public const string FlowRefine = "#version 330\n" + FlowCommon + @"
uniform sampler2D uParent;
uniform float uParentGrid;
void main()
{
    vec2 c = blockCenter();
    float scale = exp2(float(uLevel));
    ivec2 ps = textureSize(uParent, 0);
    ivec2 pc = ivec2(floor((floor(gl_FragCoord.xy) + 0.5) * uGrid / uParentGrid));
    vec2 best = vec2(0.0);
    float bestCost = cost(c, best);
    ivec2 offs[5] = ivec2[5](ivec2(0, 0), ivec2(-1, 0), ivec2(1, 0), ivec2(0, -1), ivec2(0, 1));
    for (int i = 0; i < 5; i++)
    {
        vec2 v = texelFetch(uParent, clamp(pc + offs[i], ivec2(0), ps - 1), 0).xy / scale;
        float k = cost(c, v);
        if (k < bestCost) { bestCost = k; best = v; }
    }
    vec2 center = best;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            if (x == 0 && y == 0) continue;
            vec2 v = center + vec2(float(x), float(y));
            float k = cost(c, v);
            if (k < bestCost) { bestCost = k; best = v; }
        }
    if (uLevel == 0)
    {
        center = best;
        for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                if (x == 0 && y == 0) continue;
                vec2 v = center + 0.5 * vec2(float(x), float(y));
                float k = cost(c, v);
                if (k < bestCost) { bestCost = k; best = v; }
            }
    }
    o = vec4(best * scale, bestCost, 1.0);
}
";

    /// <summary>
    /// Suavização 3x3 guiada pelo custo: cada bloco fica com o vetor (dele ou de um vizinho) que melhor casa os dois quadros
    /// ali, com desempate para o mais perto da mediana dos vizinhos. Tira vetores soltos (ruído, áreas lisas) sem apagar o
    /// movimento das bordas de objetos (uma mediana pura apagaria: numa área lisa, a maioria dos vizinhos é parada).
    /// </summary>
    public const string FlowSmooth = "#version 330\n" + FlowCommon + @"
uniform sampler2D uFlow;
void main()
{
    vec2 c = blockCenter();
    ivec2 cell = ivec2(gl_FragCoord.xy);
    ivec2 s = textureSize(uFlow, 0);
    vec2 n[9];
    for (int i = 0; i < 9; i++) n[i] = texelFetch(uFlow, clamp(cell + ivec2(i % 3 - 1, i / 3 - 1), ivec2(0), s - 1), 0).xy;
    int med = 4;
    float bestD = 1e30;
    for (int i = 0; i < 9; i++)
    {
        float d = 0.0;
        for (int j = 0; j < 9; j++) d += abs(n[i].x - n[j].x) + abs(n[i].y - n[j].y);
        if (d < bestD) { bestD = d; med = i; }
    }
    int best = 4;
    float bestScore = 1e30, bestCost = 0.0;
    for (int i = 0; i < 9; i++)
    {
        float k = cost(c, n[i]);
        float score = k + 0.0004 * (abs(n[i].x - n[med].x) + abs(n[i].y - n[med].y));
        if (score < bestScore) { bestScore = score; best = i; bestCost = k; }
    }
    o = vec4(n[best], bestCost, 1.0);
}
";

    /// <summary>
    /// Quadro intermediário (t = 0,5): para cada pixel escolhe entre os vetores dos 3x3 blocos vizinhos e o parado o que
    /// melhor casa anterior(p - t·v) com atual(p + (1-t)·v), com peso suave pelo erro. Onde nenhum casa (oclusão, objeto
    /// que aparece ou some, HUD sobre movimento) vale a mistura simples dos dois quadros.
    /// </summary>
    public const string Interp = @"#version 330
uniform sampler2D uPrevC;
uniform sampler2D uCurC;
uniform sampler2D uPrevL;
uniform sampler2D uCurL;
uniform sampler2D uFlow;
uniform float uGrid;
uniform float uT;
out vec4 o;

void main()
{
    vec2 size = vec2(textureSize(uPrevC, 0));
    vec2 inv = 1.0 / size;
    vec2 p = gl_FragCoord.xy;
    // Candidatos: os vetores dos 3x3 blocos em volta (alcança ~1,5 bloco para cada lado, o bastante para a borda de um
    // objeto achar o vetor dele) e o parado.
    ivec2 g0 = ivec2(floor(p / uGrid));
    ivec2 fs = textureSize(uFlow, 0) - 1;
    vec2 taps[5] = vec2[5](vec2(0.0), vec2(-1.0, 0.0), vec2(1.0, 0.0), vec2(0.0, -1.0), vec2(0.0, 1.0));

    vec3 acc = vec3(0.0);
    float wsum = 0.0;
    float minErr = 1e9;
    for (int i = 0; i < 10; i++)
    {
        vec2 v = i < 9 ? texelFetch(uFlow, clamp(g0 + ivec2(i % 3 - 1, i / 3 - 1), ivec2(0), fs), 0).xy : vec2(0.0);
        vec2 pa = p - uT * v;
        vec2 pb = p + (1.0 - uT) * v;
        float err = 0.0;
        for (int k = 0; k < 5; k++)
            err += abs(textureLod(uPrevL, (pa + taps[k]) * inv, 0.0).r - textureLod(uCurL, (pb + taps[k]) * inv, 0.0).r);
        err *= 0.2;
        // Fora da imagem de um dos lados: só o outro lado vale (bordas da tela com movimento de câmera).
        bool aOut = any(lessThan(pa, vec2(0.0))) || any(greaterThan(pa, size));
        bool bOut = any(lessThan(pb, vec2(0.0))) || any(greaterThan(pb, size));
        vec3 a = textureLod(uPrevC, pa * inv, 0.0).rgb;
        vec3 b = textureLod(uCurC, pb * inv, 0.0).rgb;
        vec3 c = aOut && !bOut ? b : bOut && !aOut ? a : mix(a, b, uT);
        float w = exp(-err * 80.0) + 1e-6;
        acc += c * w;
        wsum += w;
        minErr = min(minErr, err);
    }
    vec3 warped = acc / wsum;
    vec3 blend = mix(textureLod(uPrevC, p * inv, 0.0).rgb, textureLod(uCurC, p * inv, 0.0).rgb, uT);
    float fallback = smoothstep(0.06, 0.2, minErr);
    o = vec4(mix(warped, blend, fallback), 1.0);
}
";

    /// <summary>Texto das estatísticas: fonte 3x5 de bits (uGlyph = bitmap de 15 bits de cada letra), fundo escuro.</summary>
    public const string Text = @"#version 330
uniform int uGlyph[64];
uniform int uLen;
uniform vec2 uBoxOrigin;
uniform vec2 uBox;
uniform float uScale;
out vec4 o;
void main()
{
    vec2 p = gl_FragCoord.xy - uBoxOrigin;
    p.y = uBox.y - p.y;
    vec2 q = (p - 2.0 * uScale) / uScale;
    float on = 0.0;
    if (q.x >= 0.0 && q.y >= 0.0)
    {
        int ci = int(floor(q.x / 4.0));
        int gx = int(floor(q.x)) - ci * 4;
        int gy = int(floor(q.y));
        if (ci < uLen && gx < 3 && gy < 5)
        {
            int bit = 14 - (gy * 3 + gx);
            on = float((uGlyph[ci] >> bit) & 1);
        }
    }
    o = mix(vec4(0.0, 0.0, 0.0, 0.62), vec4(1.0, 1.0, 1.0, 1.0), on);
}
";

    /// <summary>Fonte 3x5 (linhas de cima para baixo, 3 bits cada, bit da esquerda primeiro).</summary>
    public static int Glyph(char ch) => char.ToUpperInvariant(ch) switch
    {
        '0' or 'O' => G("111", "101", "101", "101", "111"),
        '1' => G("010", "110", "010", "010", "111"),
        '2' => G("111", "001", "111", "100", "111"),
        '3' => G("111", "001", "111", "001", "111"),
        '4' => G("101", "101", "111", "001", "001"),
        '5' or 'S' => G("111", "100", "111", "001", "111"),
        '6' => G("111", "100", "111", "101", "111"),
        '7' => G("111", "001", "001", "001", "001"),
        '8' => G("111", "101", "111", "101", "111"),
        '9' => G("111", "101", "111", "001", "111"),
        '.' or ',' => G("000", "000", "000", "000", "010"),
        '>' => G("100", "010", "001", "010", "100"),
        ':' => G("000", "010", "000", "010", "000"),
        '-' => G("000", "000", "111", "000", "000"),
        '/' => G("001", "001", "010", "100", "100"),
        'X' => G("101", "101", "010", "101", "101"),
        'A' => G("010", "101", "111", "101", "101"),
        'C' => G("111", "100", "100", "100", "111"),
        'D' => G("110", "101", "101", "101", "110"),
        'E' => G("111", "100", "111", "100", "111"),
        'F' => G("111", "100", "110", "100", "100"),
        'G' => G("111", "100", "101", "101", "111"),
        'H' => G("101", "101", "111", "101", "101"),
        'I' => G("111", "010", "010", "010", "111"),
        'K' => G("101", "101", "110", "101", "101"),
        'L' => G("100", "100", "100", "100", "111"),
        'M' => G("101", "111", "101", "101", "101"),
        'N' => G("110", "101", "101", "101", "101"),
        'P' => G("111", "101", "111", "100", "100"),
        'R' => G("110", "101", "110", "101", "101"),
        'T' => G("111", "010", "010", "010", "010"),
        'U' => G("101", "101", "101", "101", "111"),
        'V' => G("101", "101", "101", "101", "010"),
        _ => 0,
    };

    private static int G(params string[] rows)
    {
        int v = 0;
        foreach (var r in rows)
            foreach (var c in r) v = (v << 1) | (c == '1' ? 1 : 0);
        return v;
    }
}
