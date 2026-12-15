namespace PhantomOverlay.Upscale.WinGpu;

/// <summary>
/// AMD FidelityFX Super Resolution 1.0 (EASU + RCAS), caminho de 32 bits, portado para um compute shader cs_5_0 próprio.
/// Origem: GPUOpen-Effects/FidelityFX-FSR, ffx-fsr/ffx_fsr1.h (funções FsrEasuCon/FsrEasuTapF/FsrEasuSetF/FsrEasuF e
/// FsrRcasCon/FsrRcasF) e as aproximações APrxLoRcpF1/APrxMedRcpF1/APrxLoRsqF1 de ffx_a.h. Licença MIT (texto abaixo e em
/// Shaders/LICENSE-FSR1.txt); o aviso vai embutido no próprio texto do shader, que é compilado em tempo de execução.
/// As constantes de EASU/RCAS são calculadas em C# (<see cref="FsrConstants"/>) com a mesma conta de FsrEasuCon/FsrRcasCon.
/// </summary>
internal static class FsrHlsl
{
    public const string Source = """
// ---------------------------------------------------------------------------------------------------------------------
// Port of AMD FidelityFX Super Resolution 1.0 (EASU + RCAS, 32-bit path) for PhantomOverlay.
// Original: ffx_fsr1.h / ffx_a.h from https://github.com/GPUOpen-Effects/FidelityFX-FSR
//
// Copyright (c) 2021 Advanced Micro Devices, Inc. All rights reserved.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.  IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.
// ---------------------------------------------------------------------------------------------------------------------

Texture2D<float4> Src : register(t0);
SamplerState Lin : register(s0);
RWTexture2D<float4> Dst : register(u0);

cbuffer FsrCB : register(b0)
{
    uint4 Con0;      // EASU (FsrEasuCon)
    uint4 Con1;
    uint4 Con2;
    uint4 Con3;
    uint4 RcasCon;   // RCAS (FsrRcasCon)
    int2 DstOrigin;  // canto do retângulo de saída (barras pretas em volta)
    int2 DstSize;
};

// ---- ffx_a.h ----
float APrxLoRcpF1(float a) { return asfloat(0x7ef07ebbu - asuint(a)); }
float APrxMedRcpF1(float a) { float b = asfloat(0x7ef19fffu - asuint(a)); return b * (-b * a + 2.0); }
float APrxLoRsqF1(float a) { return asfloat(0x5f347d74u - (asuint(a) >> 1u)); }
float3 AMin3F3(float3 x, float3 y, float3 z) { return min(x, min(y, z)); }
float3 AMax3F3(float3 x, float3 y, float3 z) { return max(x, max(y, z)); }
float AMin3F1(float x, float y, float z) { return min(x, min(y, z)); }
float AMax3F1(float x, float y, float z) { return max(x, max(y, z)); }

// ---- EASU ----
float4 FsrEasuRF(float2 p) { return Src.GatherRed(Lin, p); }
float4 FsrEasuGF(float2 p) { return Src.GatherGreen(Lin, p); }
float4 FsrEasuBF(float2 p) { return Src.GatherBlue(Lin, p); }

void FsrEasuTapF(inout float3 aC, inout float aW, float2 off, float2 dir, float2 len, float lob, float clp, float3 c)
{
    float2 v;
    v.x = (off.x * ( dir.x)) + (off.y * dir.y);
    v.y = (off.x * (-dir.y)) + (off.y * dir.x);
    v *= len;
    float d2 = v.x * v.x + v.y * v.y;
    d2 = min(d2, clp);
    float wB = (2.0 / 5.0) * d2 + (-1.0);
    float wA = lob * d2 + (-1.0);
    wB *= wB;
    wA *= wA;
    wB = (25.0 / 16.0) * wB + (-(25.0 / 16.0 - 1.0));
    float w = wB * wA;
    aC += c * w;
    aW += w;
}

void FsrEasuSetF(inout float2 dir, inout float len, float2 pp, bool biS, bool biT, bool biU, bool biV,
                 float lA, float lB, float lC, float lD, float lE)
{
    float w = 0.0;
    if (biS) w = (1.0 - pp.x) * (1.0 - pp.y);
    if (biT) w =        pp.x  * (1.0 - pp.y);
    if (biU) w = (1.0 - pp.x) *        pp.y;
    if (biV) w =        pp.x  *        pp.y;
    float dc = lD - lC;
    float cb = lC - lB;
    float lenX = max(abs(dc), abs(cb));
    lenX = APrxLoRcpF1(lenX);
    float dirX = lD - lB;
    dir.x += dirX * w;
    lenX = saturate(abs(dirX) * lenX);
    lenX *= lenX;
    len += lenX * w;
    float ec = lE - lC;
    float ca = lC - lA;
    float lenY = max(abs(ec), abs(ca));
    lenY = APrxLoRcpF1(lenY);
    float dirY = lE - lA;
    dir.y += dirY * w;
    lenY = saturate(abs(dirY) * lenY);
    lenY *= lenY;
    len += lenY * w;
}

float3 FsrEasuF(uint2 ip)
{
    float2 pp = float2(ip) * asfloat(Con0.xy) + asfloat(Con0.zw);
    float2 fp = floor(pp);
    pp -= fp;
    float2 p0 = fp * asfloat(Con1.xy) + asfloat(Con1.zw);
    float2 p1 = p0 + asfloat(Con2.xy);
    float2 p2 = p0 + asfloat(Con2.zw);
    float2 p3 = p0 + asfloat(Con3.xy);
    float4 bczzR = FsrEasuRF(p0);
    float4 bczzG = FsrEasuGF(p0);
    float4 bczzB = FsrEasuBF(p0);
    float4 ijfeR = FsrEasuRF(p1);
    float4 ijfeG = FsrEasuGF(p1);
    float4 ijfeB = FsrEasuBF(p1);
    float4 klhgR = FsrEasuRF(p2);
    float4 klhgG = FsrEasuGF(p2);
    float4 klhgB = FsrEasuBF(p2);
    float4 zzonR = FsrEasuRF(p3);
    float4 zzonG = FsrEasuGF(p3);
    float4 zzonB = FsrEasuBF(p3);
    float4 bczzL = bczzB * 0.5 + (bczzR * 0.5 + bczzG);
    float4 ijfeL = ijfeB * 0.5 + (ijfeR * 0.5 + ijfeG);
    float4 klhgL = klhgB * 0.5 + (klhgR * 0.5 + klhgG);
    float4 zzonL = zzonB * 0.5 + (zzonR * 0.5 + zzonG);
    float bL = bczzL.x;
    float cL = bczzL.y;
    float iL = ijfeL.x;
    float jL = ijfeL.y;
    float fL = ijfeL.z;
    float eL = ijfeL.w;
    float kL = klhgL.x;
    float lL = klhgL.y;
    float hL = klhgL.z;
    float gL = klhgL.w;
    float oL = zzonL.z;
    float nL = zzonL.w;
    float2 dir = 0.0;
    float len = 0.0;
    FsrEasuSetF(dir, len, pp, true,  false, false, false, bL, eL, fL, gL, jL);
    FsrEasuSetF(dir, len, pp, false, true,  false, false, cL, fL, gL, hL, kL);
    FsrEasuSetF(dir, len, pp, false, false, true,  false, fL, iL, jL, kL, nL);
    FsrEasuSetF(dir, len, pp, false, false, false, true,  gL, jL, kL, lL, oL);
    float2 dir2 = dir * dir;
    float dirR = dir2.x + dir2.y;
    bool zro = dirR < (1.0 / 32768.0);
    dirR = APrxLoRsqF1(dirR);
    dirR = zro ? 1.0 : dirR;
    dir.x = zro ? 1.0 : dir.x;
    dir *= dirR;
    len = len * 0.5;
    len *= len;
    float stretch = (dir.x * dir.x + dir.y * dir.y) * APrxLoRcpF1(max(abs(dir.x), abs(dir.y)));
    float2 len2 = float2(1.0 + (stretch - 1.0) * len, 1.0 + (-0.5) * len);
    float lob = 0.5 + ((1.0 / 4.0 - 0.04) - 0.5) * len;
    float clp = APrxLoRcpF1(lob);
    float3 min4 = min(AMin3F3(float3(ijfeR.z, ijfeG.z, ijfeB.z), float3(klhgR.w, klhgG.w, klhgB.w), float3(ijfeR.y, ijfeG.y, ijfeB.y)),
                      float3(klhgR.x, klhgG.x, klhgB.x));
    float3 max4 = max(AMax3F3(float3(ijfeR.z, ijfeG.z, ijfeB.z), float3(klhgR.w, klhgG.w, klhgB.w), float3(ijfeR.y, ijfeG.y, ijfeB.y)),
                      float3(klhgR.x, klhgG.x, klhgB.x));
    float3 aC = 0.0;
    float aW = 0.0;
    FsrEasuTapF(aC, aW, float2( 0.0, -1.0) - pp, dir, len2, lob, clp, float3(bczzR.x, bczzG.x, bczzB.x)); // b
    FsrEasuTapF(aC, aW, float2( 1.0, -1.0) - pp, dir, len2, lob, clp, float3(bczzR.y, bczzG.y, bczzB.y)); // c
    FsrEasuTapF(aC, aW, float2(-1.0,  1.0) - pp, dir, len2, lob, clp, float3(ijfeR.x, ijfeG.x, ijfeB.x)); // i
    FsrEasuTapF(aC, aW, float2( 0.0,  1.0) - pp, dir, len2, lob, clp, float3(ijfeR.y, ijfeG.y, ijfeB.y)); // j
    FsrEasuTapF(aC, aW, float2( 0.0,  0.0) - pp, dir, len2, lob, clp, float3(ijfeR.z, ijfeG.z, ijfeB.z)); // f
    FsrEasuTapF(aC, aW, float2(-1.0,  0.0) - pp, dir, len2, lob, clp, float3(ijfeR.w, ijfeG.w, ijfeB.w)); // e
    FsrEasuTapF(aC, aW, float2( 1.0,  1.0) - pp, dir, len2, lob, clp, float3(klhgR.x, klhgG.x, klhgB.x)); // k
    FsrEasuTapF(aC, aW, float2( 2.0,  1.0) - pp, dir, len2, lob, clp, float3(klhgR.y, klhgG.y, klhgB.y)); // l
    FsrEasuTapF(aC, aW, float2( 2.0,  0.0) - pp, dir, len2, lob, clp, float3(klhgR.z, klhgG.z, klhgB.z)); // h
    FsrEasuTapF(aC, aW, float2( 1.0,  0.0) - pp, dir, len2, lob, clp, float3(klhgR.w, klhgG.w, klhgB.w)); // g
    FsrEasuTapF(aC, aW, float2( 1.0,  2.0) - pp, dir, len2, lob, clp, float3(zzonR.z, zzonG.z, zzonB.z)); // o
    FsrEasuTapF(aC, aW, float2( 0.0,  2.0) - pp, dir, len2, lob, clp, float3(zzonR.w, zzonG.w, zzonB.w)); // n
    return min(max4, max(min4, aC * (1.0 / aW)));
}

[numthreads(8, 8, 1)]
void CSEasu(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)DstSize.x || id.y >= (uint)DstSize.y) return;
    Dst[uint2(DstOrigin) + id.xy] = float4(FsrEasuF(id.xy), 1.0);
}

// ---- RCAS (lê a saída do EASU; as bordas do retângulo repetem o pixel da beirada, sem puxar o preto das barras) ----
#define FSR_RCAS_LIMIT (0.25 - (1.0 / 16.0))

float3 FsrRcasLoadF(int2 p)
{
    p = clamp(p, DstOrigin, DstOrigin + DstSize - 1);
    return Src.Load(int3(p, 0)).rgb;
}

[numthreads(8, 8, 1)]
void CSRcas(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)DstSize.x || id.y >= (uint)DstSize.y) return;
    int2 sp = DstOrigin + int2(id.xy);
    float3 b = FsrRcasLoadF(sp + int2( 0, -1));
    float3 d = FsrRcasLoadF(sp + int2(-1,  0));
    float3 e = FsrRcasLoadF(sp);
    float3 f = FsrRcasLoadF(sp + int2( 1,  0));
    float3 h = FsrRcasLoadF(sp + int2( 0,  1));
    float bR = b.r; float bG = b.g; float bB = b.b;
    float dR = d.r; float dG = d.g; float dB = d.b;
    float eR = e.r; float eG = e.g; float eB = e.b;
    float fR = f.r; float fG = f.g; float fB = f.b;
    float hR = h.r; float hG = h.g; float hB = h.b;
    float mn4R = min(AMin3F1(bR, dR, fR), hR);
    float mn4G = min(AMin3F1(bG, dG, fG), hG);
    float mn4B = min(AMin3F1(bB, dB, fB), hB);
    float mx4R = max(AMax3F1(bR, dR, fR), hR);
    float mx4G = max(AMax3F1(bG, dG, fG), hG);
    float mx4B = max(AMax3F1(bB, dB, fB), hB);
    float2 peakC = float2(1.0, -1.0 * 4.0);
    float hitMinR = min(mn4R, eR) * rcp(4.0 * mx4R);
    float hitMinG = min(mn4G, eG) * rcp(4.0 * mx4G);
    float hitMinB = min(mn4B, eB) * rcp(4.0 * mx4B);
    float hitMaxR = (peakC.x - max(mx4R, eR)) * rcp(4.0 * mn4R + peakC.y);
    float hitMaxG = (peakC.x - max(mx4G, eG)) * rcp(4.0 * mn4G + peakC.y);
    float hitMaxB = (peakC.x - max(mx4B, eB)) * rcp(4.0 * mn4B + peakC.y);
    float lobeR = max(-hitMinR, hitMaxR);
    float lobeG = max(-hitMinG, hitMaxG);
    float lobeB = max(-hitMinB, hitMaxB);
    float lobe = max(-FSR_RCAS_LIMIT, min(AMax3F1(lobeR, lobeG, lobeB), 0.0)) * asfloat(RcasCon.x);
    float rcpL = APrxMedRcpF1(4.0 * lobe + 1.0);
    float3 pix;
    pix.r = (lobe * bR + lobe * dR + lobe * hR + lobe * fR + eR) * rcpL;
    pix.g = (lobe * bG + lobe * dG + lobe * hG + lobe * fG + eG) * rcpL;
    pix.b = (lobe * bB + lobe * dB + lobe * hB + lobe * fB + eB) * rcpL;
    Dst[uint2(sp)] = float4(saturate(pix), 1.0);
}
""";
}

/// <summary>Constantes do FSR 1 calculadas como em FsrEasuCon/FsrRcasCon (ffx_fsr1.h, MIT, AMD).</summary>
internal static class FsrConstants
{
    private static uint U(float f) => BitConverter.SingleToUInt32Bits(f);

    /// <summary>EASU: imagem de entrada inteira (viewport = textura) para um retângulo de saída de outW×outH.</summary>
    public static void Easu(int inW, int inH, int outW, int outH, Span<uint> con /* 16 */)
    {
        float ivx = inW, ivy = inH, isx = inW, isy = inH, osx = outW, osy = outH;
        con[0] = U(ivx * (1f / osx));
        con[1] = U(ivy * (1f / osy));
        con[2] = U(0.5f * ivx * (1f / osx) - 0.5f);
        con[3] = U(0.5f * ivy * (1f / osy) - 0.5f);
        con[4] = U(1f / isx);
        con[5] = U(1f / isy);
        con[6] = U(1f * (1f / isx));
        con[7] = U(-1f * (1f / isy));
        con[8] = U(-1f * (1f / isx));
        con[9] = U(2f * (1f / isy));
        con[10] = U(1f * (1f / isx));
        con[11] = U(2f * (1f / isy));
        con[12] = U(0f * (1f / isx));
        con[13] = U(4f * (1f / isy));
        con[14] = 0;
        con[15] = 0;
    }

    /// <summary>RCAS: "stops" de 0 (máxima) a N (cada stop corta a nitidez pela metade).</summary>
    public static uint Rcas(float stops) => U(MathF.Pow(2f, -stops));
}
