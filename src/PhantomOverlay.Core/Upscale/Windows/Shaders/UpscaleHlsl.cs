namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>
/// Shaders próprios do motor (código do PhantomOverlay): escala bilinear, texto das medições e geração de quadros
/// (pirâmide de luma, busca de blocos simétrica, refinamento e warp bidirecional com volta para mistura em oclusão).
/// Todos cs_5_0, compilados em tempo de execução pelo D3DCompiler.
/// </summary>
internal static class UpscaleHlsl
{
    /// <summary>Todos os compute shaders do motor: nome do arquivo virtual, fonte e ponto de entrada (cs_5_0).</summary>
    public static readonly (string File, string Entry)[] Kernels =
    {
        ("fsr.hlsl", "CSEasu"), ("fsr.hlsl", "CSRcas"), ("nis.hlsl", "CSNis"),
        ("common.hlsl", "CSLinear"), ("common.hlsl", "CSText"),
        ("framegen.hlsl", "CSLumaFromColor"), ("framegen.hlsl", "CSLumaDown"), ("framegen.hlsl", "CSFlowSearch"),
        ("framegen.hlsl", "CSFlowRefine"), ("framegen.hlsl", "CSWarp"),
    };

    /// <summary>Fonte HLSL de um arquivo virtual de <see cref="Kernels"/>.</summary>
    public static string SourceOf(string file) => file switch
    {
        "fsr.hlsl" => FsrHlsl.Source,
        "nis.hlsl" => NisHlsl.Source,
        "common.hlsl" => Common,
        "framegen.hlsl" => FrameGen,
        _ => throw new ArgumentException(file),
    };

    /// <summary>Escala bilinear (filtro "Linear") e caixa de texto com as medições (ShowStats).</summary>
    public const string Common = """
// PhantomOverlay: escala bilinear e texto das medições.
Texture2D<float4> Src : register(t0);
SamplerState Lin : register(s0);
RWTexture2D<float4> Dst : register(u0);

cbuffer CommonCB : register(b0)
{
    int2 DstOrigin;
    int2 DstSize;
    int2 TextOrigin;
    int TextScale;
    int TextCount;
    uint4 TextCodes[12];  // até 48 caracteres, um índice de Font por componente
};

[numthreads(8, 8, 1)]
void CSLinear(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)DstSize.x || id.y >= (uint)DstSize.y) return;
    float2 uv = (float2(id.xy) + 0.5) / float2(DstSize);
    Dst[uint2(DstOrigin) + id.xy] = float4(Src.SampleLevel(Lin, uv, 0).rgb, 1.0);
}

// Fonte 5x7 própria: "0123456789.> FPSGUMLATX" (uma linha de 5 bits por entrada, bit 4 = coluna da esquerda).
static const uint Font[23 * 7] =
{
    0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E, // 0
    0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E, // 1
    0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F, // 2
    0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E, // 3
    0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02, // 4
    0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E, // 5
    0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E, // 6
    0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08, // 7
    0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E, // 8
    0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C, // 9
    0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C, // .
    0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08, // >
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // espaço
    0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10, // F
    0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10, // P
    0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E, // S
    0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F, // G
    0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E, // U
    0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11, // M
    0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F, // L
    0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11, // A
    0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, // T
    0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11, // X
};

// Caixa preta com o texto em amarelo; cada célula da fonte vira TextScale x TextScale pixels.
[numthreads(8, 8, 1)]
void CSText(uint3 id : SV_DispatchThreadID)
{
    uint2 cell = id.xy / (uint)max(TextScale, 1);
    uint boxW = (uint)TextCount * 6 + 1;
    if (cell.x >= boxW || cell.y >= 9) return;
    bool on = false;
    if (cell.x >= 1 && cell.y >= 1 && cell.y < 8)
    {
        uint gx = cell.x - 1;
        uint gy = cell.y - 1;
        uint ch = gx / 6;
        uint col = gx - ch * 6;
        if (ch < (uint)TextCount && col < 5)
        {
            uint code = min(TextCodes[ch >> 2][ch & 3], 22u);
            uint row = Font[code * 7 + gy];
            on = ((row >> (4 - col)) & 1u) != 0;
        }
    }
    Dst[uint2(TextOrigin) + id.xy] = on ? float4(1.0, 0.85, 0.2, 1.0) : float4(0.0, 0.0, 0.0, 1.0);
}
""";

    /// <summary>Geração de quadros (fase 3): pirâmide de luma, fluxo óptico por blocos e quadro intermediário.</summary>
    public const string FrameGen = """
// PhantomOverlay: interpolação de quadros por fluxo óptico em blocos (sem vetores de movimento do jogo).
// O fluxo é estimado na "grade do meio": para cada bloco do quadro intermediário procura o vetor v que melhor
// casa A(p - v/2) com B(p + v/2) (busca simétrica), começando no nível mais grosso da pirâmide e descendo.
Texture2D<float4> ColA : register(t0);   // quadro real anterior (cor)
Texture2D<float4> ColB : register(t1);   // quadro real novo (cor)
Texture2D<float> LumA : register(t2);    // luma do anterior, no nível da pirâmide em uso
Texture2D<float> LumB : register(t3);    // luma do novo (também é a entrada do CSLumaDown)
Texture2D<float4> FlowIn : register(t4); // xy = vetor (pixels do nível), z = custo médio por pixel
SamplerState Lin : register(s0);
RWTexture2D<float> LumOut : register(u0);
RWTexture2D<float4> FlowOut : register(u1);
RWTexture2D<float4> ColOut : register(u2);

cbuffer FrameGenCB : register(b0)
{
    int2 InSize;       // entrada do passo (pixels)
    int2 OutSize;      // saída do passo (pixels ou blocos)
    int2 FlowSize;     // grade de blocos de FlowIn
    int Radius;        // raio da busca em pixels do nível
    int HasParent;     // FlowIn é o nível de cima (busca) ou o mesmo nível (refinamento/warp)
    float2 InvLumSize; // 1 / tamanho do nível de luma
    float Lambda;      // penalidade por se afastar da previsão (suavidade do campo)
    float FlowToSrc;   // pixels da fonte por pixel do nível do fluxo fino
    float2 InvSrcSize; // 1 / tamanho da fonte
    float2 Pad0;
};

#define BLOCK 8

float Luma(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }

// Nível 1 (meia resolução) direto da cor: a amostra bilinear no canto comum de 2x2 é a média dos quatro.
[numthreads(8, 8, 1)]
void CSLumaFromColor(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)OutSize.x || id.y >= (uint)OutSize.y) return;
    float2 uv = (float2(id.xy) * 2.0 + 1.0) / float2(InSize);
    LumOut[id.xy] = Luma(ColB.SampleLevel(Lin, uv, 0).rgb);
}

// Próximo nível da pirâmide (metade).
[numthreads(8, 8, 1)]
void CSLumaDown(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)OutSize.x || id.y >= (uint)OutSize.y) return;
    float2 uv = (float2(id.xy) * 2.0 + 1.0) / float2(InSize);
    LumOut[id.xy] = LumB.SampleLevel(Lin, uv, 0);
}

// Diferença absoluta média do bloco entre A recuado meio vetor e B avançado meio vetor.
float BlockCost(float2 corner, float2 v)
{
    float2 h = v * 0.5;
    float s = 0.0;
    [unroll] for (int y = 0; y < BLOCK; y++)
    {
        [unroll] for (int x = 0; x < BLOCK; x++)
        {
            float2 p = corner + float2(x, y) + 0.5;
            float a = LumA.SampleLevel(Lin, (p - h) * InvLumSize, 0);
            float b = LumB.SampleLevel(Lin, (p + h) * InvLumSize, 0);
            s += abs(a - b);
        }
    }
    return s * (1.0 / (BLOCK * BLOCK));
}

float2 ParentVector(int2 pb)
{
    pb = clamp(pb, int2(0, 0), FlowSize - 1);
    return FlowIn.Load(int3(pb, 0)).xy * 2.0;
}

// Busca por blocos num nível: candidatos do nível de cima (bloco pai e vizinhos) + janela de +-Radius em volta do melhor.
[numthreads(8, 8, 1)]
void CSFlowSearch(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)OutSize.x || id.y >= (uint)OutSize.y) return;
    float2 corner = float2(id.xy) * BLOCK;
    float2 pred = float2(0.0, 0.0);
    float2 best = float2(0.0, 0.0);
    float bestCost = BlockCost(corner, best) * 0.98; // leve preferência pelo parado (HUD, fundo estático)
    if (HasParent != 0)
    {
        int2 pb = int2(id.xy >> 1);
        pred = ParentVector(pb);
        [loop] for (int i = 0; i < 5; i++)
        {
            int2 o = i == 0 ? int2(0, 0) : i == 1 ? int2(-1, 0) : i == 2 ? int2(1, 0) : i == 3 ? int2(0, -1) : int2(0, 1);
            float2 v = ParentVector(pb + o);
            float k = BlockCost(corner, v) + Lambda * length(v - pred);
            if (k < bestCost) { bestCost = k; best = v; }
        }
    }
    float2 center = best;
    [loop] for (int dy = -Radius; dy <= Radius; dy++)
    {
        [loop] for (int dx = -Radius; dx <= Radius; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            float2 v = center + float2(dx, dy);
            float k = BlockCost(corner, v) + Lambda * length(v - pred);
            if (k < bestCost) { bestCost = k; best = v; }
        }
    }
    FlowOut[id.xy] = float4(best, BlockCost(corner, best), 0.0);
}

// Refinamento no nível fino: testa o vetor dos 8 vizinhos (suaviza o campo e conserta blocos perdidos) e meio pixel.
[numthreads(8, 8, 1)]
void CSFlowRefine(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)OutSize.x || id.y >= (uint)OutSize.y) return;
    float2 corner = float2(id.xy) * BLOCK;
    float2 own = FlowIn.Load(int3(id.xy, 0)).xy;
    float2 best = own;
    float bestCost = BlockCost(corner, own);
    [loop] for (int dy = -1; dy <= 1; dy++)
    {
        [loop] for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            int2 q = clamp(int2(id.xy) + int2(dx, dy), int2(0, 0), FlowSize - 1);
            float2 v = FlowIn.Load(int3(q, 0)).xy;
            float k = BlockCost(corner, v) + Lambda * length(v - own);
            if (k < bestCost) { bestCost = k; best = v; }
        }
    }
    float2 center = best;
    [loop] for (int i = 0; i < 4; i++)
    {
        float2 o = i == 0 ? float2(0.5, 0.0) : i == 1 ? float2(-0.5, 0.0) : i == 2 ? float2(0.0, 0.5) : float2(0.0, -0.5);
        float k = BlockCost(corner, center + o);
        if (k < bestCost) { bestCost = k; best = center + o; }
    }
    FlowOut[id.xy] = float4(best, BlockCost(corner, best), 0.0);
}

// Quadro intermediário na resolução da fonte. Cada pixel escolhe, entre os vetores dos 4 blocos mais próximos e o
// interpolado entre eles, o que melhor casa A(p - v/2) com B(p + v/2) numa cruz de 5 amostras (assim a borda de um objeto
// pega o vetor do objeto e o fundo ao lado pega o do fundo). Onde nenhum casa (oclusão: a área só existe em um dos dois
// quadros, HUD sobre movimento) volta para a mistura simples de A e B no mesmo lugar.
float PatchError(float2 p, float2 h)
{
    float e = 0.0;
    [unroll] for (int i = 0; i < 5; i++)
    {
        float2 o = i == 0 ? float2(0.0, 0.0) : i == 1 ? float2(-1.5, 0.0) : i == 2 ? float2(1.5, 0.0) : i == 3 ? float2(0.0, -1.5) : float2(0.0, 1.5);
        float3 a = ColA.SampleLevel(Lin, (p - h + o) * InvSrcSize, 0).rgb;
        float3 b = ColB.SampleLevel(Lin, (p + h + o) * InvSrcSize, 0).rgb;
        float3 d = abs(a - b);
        e += d.r + d.g + d.b;
    }
    return e * (1.0 / 15.0);
}

[numthreads(8, 8, 1)]
void CSWarp(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)OutSize.x || id.y >= (uint)OutSize.y) return;
    float2 p = float2(id.xy) + 0.5;
    float2 q = p / (BLOCK * FlowToSrc) - 0.5;   // posição na grade de blocos (centro do bloco i = i)
    int2 i0 = int2(floor(q));
    float2 fuv = (q + 0.5) / float2(FlowSize);
    float2 best = FlowIn.SampleLevel(Lin, fuv, 0).xy * FlowToSrc;
    float bestErr = PatchError(p, best * 0.5);
    [loop] for (int c = 0; c < 4; c++)
    {
        int2 cell = clamp(i0 + int2(c & 1, c >> 1), int2(0, 0), FlowSize - 1);
        float2 v = FlowIn.Load(int3(cell, 0)).xy * FlowToSrc;
        float e = PatchError(p, v * 0.5);
        if (e < bestErr) { bestErr = e; best = v; }
    }
    float2 h = best * 0.5;
    float3 a = ColA.SampleLevel(Lin, (p - h) * InvSrcSize, 0).rgb;
    float3 b = ColB.SampleLevel(Lin, (p + h) * InvSrcSize, 0).rgb;
    float3 warped = 0.5 * (a + b);
    float3 blend = 0.5 * (ColA.Load(int3(id.xy, 0)).rgb + ColB.Load(int3(id.xy, 0)).rgb);
    float w = saturate((bestErr - 0.04) * 10.0);
    ColOut[id.xy] = float4(lerp(warped, blend, w), 1.0);
}
""";
}
