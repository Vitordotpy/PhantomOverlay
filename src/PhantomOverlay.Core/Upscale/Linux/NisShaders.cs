// Port para GLSL (shader de fragmento, um pixel de saída por invocação) do NVIDIA Image Scaling SDK v1.0.3 (NVScaler),
// a partir de NIS_Scaler.h e NIS_Config.h (NVIDIAGameWorks/NVIDIAImageScaling). Mudanças do port: sem memória
// compartilhada nem blocos de compute (cada pixel lê seus 6x6 vizinhos), coeficientes numa textura 4x64 e só o modo SDR.
// A lógica (mapa de bordas em 4 direções, filtros direcionais, nitidez USM limitada pela luma e LTI) é a do original.
//
// The MIT License(MIT)
//
// Copyright(c) 2022 NVIDIA CORPORATION & AFFILIATES. All rights reserved.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of
// this software and associated documentation files(the "Software"), to deal in
// the Software without restriction, including without limitation the rights to
// use, copy, modify, merge, publish, distribute, sublicense, and / or sell copies of
// the Software, and to permit persons to whom the Software is furnished to do so,
// subject to the following conditions :
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
// FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
// IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
// CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

namespace PhantomOverlay.Upscale.Linux;

/// <summary>NVIDIA Image Scaling (escala + nitidez) em GLSL. O aviso de licença MIT vai junto do código do shader.</summary>
internal static class NisShaders
{
    private const string Notice = @"
// NVIDIA Image Scaling SDK v1.0.3 (NVScaler), port para GLSL do PhantomOverlay.
// The MIT License(MIT). Copyright(c) 2022 NVIDIA CORPORATION & AFFILIATES. All rights reserved.
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files(the ""Software""), to deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and / or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to the following conditions :
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
// Software.
// THE SOFTWARE IS PROVIDED ""AS IS"", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
// WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
";

    /// <summary>Coeficientes do filtro de escala (64 fases x 6 taps), de NIS_Config.h (coef_scale).</summary>
    public static readonly float[] CoefScale =
    {
        0.0000f, 0.0000f, 1.0000f, 0.0000f, 0.0000f, 0.0000f,
        0.0029f, -0.0127f, 1.0000f, 0.0132f, -0.0034f, 0.0000f,
        0.0063f, -0.0249f, 0.9985f, 0.0269f, -0.0068f, 0.0000f,
        0.0088f, -0.0361f, 0.9956f, 0.0415f, -0.0103f, 0.0005f,
        0.0117f, -0.0474f, 0.9932f, 0.0562f, -0.0142f, 0.0005f,
        0.0142f, -0.0576f, 0.9897f, 0.0713f, -0.0181f, 0.0005f,
        0.0166f, -0.0674f, 0.9844f, 0.0874f, -0.0220f, 0.0010f,
        0.0186f, -0.0762f, 0.9785f, 0.1040f, -0.0264f, 0.0015f,
        0.0205f, -0.0850f, 0.9727f, 0.1206f, -0.0308f, 0.0020f,
        0.0225f, -0.0928f, 0.9648f, 0.1382f, -0.0352f, 0.0024f,
        0.0239f, -0.1006f, 0.9575f, 0.1558f, -0.0396f, 0.0029f,
        0.0254f, -0.1074f, 0.9487f, 0.1738f, -0.0439f, 0.0034f,
        0.0264f, -0.1138f, 0.9390f, 0.1929f, -0.0488f, 0.0044f,
        0.0278f, -0.1191f, 0.9282f, 0.2119f, -0.0537f, 0.0049f,
        0.0288f, -0.1245f, 0.9170f, 0.2310f, -0.0581f, 0.0059f,
        0.0293f, -0.1294f, 0.9058f, 0.2510f, -0.0630f, 0.0063f,
        0.0303f, -0.1333f, 0.8926f, 0.2710f, -0.0679f, 0.0073f,
        0.0308f, -0.1367f, 0.8789f, 0.2915f, -0.0728f, 0.0083f,
        0.0308f, -0.1401f, 0.8657f, 0.3120f, -0.0776f, 0.0093f,
        0.0313f, -0.1426f, 0.8506f, 0.3330f, -0.0825f, 0.0103f,
        0.0313f, -0.1445f, 0.8354f, 0.3540f, -0.0874f, 0.0112f,
        0.0313f, -0.1460f, 0.8193f, 0.3755f, -0.0923f, 0.0122f,
        0.0313f, -0.1470f, 0.8022f, 0.3965f, -0.0967f, 0.0137f,
        0.0308f, -0.1479f, 0.7856f, 0.4185f, -0.1016f, 0.0146f,
        0.0303f, -0.1479f, 0.7681f, 0.4399f, -0.1060f, 0.0156f,
        0.0298f, -0.1479f, 0.7505f, 0.4614f, -0.1104f, 0.0166f,
        0.0293f, -0.1470f, 0.7314f, 0.4829f, -0.1147f, 0.0181f,
        0.0288f, -0.1460f, 0.7119f, 0.5049f, -0.1187f, 0.0190f,
        0.0278f, -0.1445f, 0.6929f, 0.5264f, -0.1226f, 0.0200f,
        0.0273f, -0.1431f, 0.6724f, 0.5479f, -0.1260f, 0.0215f,
        0.0264f, -0.1411f, 0.6528f, 0.5693f, -0.1299f, 0.0225f,
        0.0254f, -0.1387f, 0.6323f, 0.5903f, -0.1328f, 0.0234f,
        0.0244f, -0.1357f, 0.6113f, 0.6113f, -0.1357f, 0.0244f,
        0.0234f, -0.1328f, 0.5903f, 0.6323f, -0.1387f, 0.0254f,
        0.0225f, -0.1299f, 0.5693f, 0.6528f, -0.1411f, 0.0264f,
        0.0215f, -0.1260f, 0.5479f, 0.6724f, -0.1431f, 0.0273f,
        0.0200f, -0.1226f, 0.5264f, 0.6929f, -0.1445f, 0.0278f,
        0.0190f, -0.1187f, 0.5049f, 0.7119f, -0.1460f, 0.0288f,
        0.0181f, -0.1147f, 0.4829f, 0.7314f, -0.1470f, 0.0293f,
        0.0166f, -0.1104f, 0.4614f, 0.7505f, -0.1479f, 0.0298f,
        0.0156f, -0.1060f, 0.4399f, 0.7681f, -0.1479f, 0.0303f,
        0.0146f, -0.1016f, 0.4185f, 0.7856f, -0.1479f, 0.0308f,
        0.0137f, -0.0967f, 0.3965f, 0.8022f, -0.1470f, 0.0313f,
        0.0122f, -0.0923f, 0.3755f, 0.8193f, -0.1460f, 0.0313f,
        0.0112f, -0.0874f, 0.3540f, 0.8354f, -0.1445f, 0.0313f,
        0.0103f, -0.0825f, 0.3330f, 0.8506f, -0.1426f, 0.0313f,
        0.0093f, -0.0776f, 0.3120f, 0.8657f, -0.1401f, 0.0308f,
        0.0083f, -0.0728f, 0.2915f, 0.8789f, -0.1367f, 0.0308f,
        0.0073f, -0.0679f, 0.2710f, 0.8926f, -0.1333f, 0.0303f,
        0.0063f, -0.0630f, 0.2510f, 0.9058f, -0.1294f, 0.0293f,
        0.0059f, -0.0581f, 0.2310f, 0.9170f, -0.1245f, 0.0288f,
        0.0049f, -0.0537f, 0.2119f, 0.9282f, -0.1191f, 0.0278f,
        0.0044f, -0.0488f, 0.1929f, 0.9390f, -0.1138f, 0.0264f,
        0.0034f, -0.0439f, 0.1738f, 0.9487f, -0.1074f, 0.0254f,
        0.0029f, -0.0396f, 0.1558f, 0.9575f, -0.1006f, 0.0239f,
        0.0024f, -0.0352f, 0.1382f, 0.9648f, -0.0928f, 0.0225f,
        0.0020f, -0.0308f, 0.1206f, 0.9727f, -0.0850f, 0.0205f,
        0.0015f, -0.0264f, 0.1040f, 0.9785f, -0.0762f, 0.0186f,
        0.0010f, -0.0220f, 0.0874f, 0.9844f, -0.0674f, 0.0166f,
        0.0005f, -0.0181f, 0.0713f, 0.9897f, -0.0576f, 0.0142f,
        0.0005f, -0.0142f, 0.0562f, 0.9932f, -0.0474f, 0.0117f,
        0.0005f, -0.0103f, 0.0415f, 0.9956f, -0.0361f, 0.0088f,
        0.0000f, -0.0068f, 0.0269f, 0.9985f, -0.0249f, 0.0063f,
        0.0000f, -0.0034f, 0.0132f, 1.0000f, -0.0127f, 0.0029f,
    };

    /// <summary>Coeficientes da nitidez USM (64 fases x 6 taps), de NIS_Config.h (coef_usm).</summary>
    public static readonly float[] CoefUsm =
    {
        0.0000f, -0.6001f, 1.2002f, -0.6001f, 0.0000f, 0.0000f,
        0.0029f, -0.6084f, 1.1987f, -0.5903f, -0.0029f, 0.0000f,
        0.0049f, -0.6147f, 1.1958f, -0.5791f, -0.0068f, 0.0005f,
        0.0073f, -0.6196f, 1.1890f, -0.5659f, -0.0103f, 0.0000f,
        0.0093f, -0.6235f, 1.1802f, -0.5513f, -0.0151f, 0.0000f,
        0.0112f, -0.6265f, 1.1699f, -0.5352f, -0.0195f, 0.0005f,
        0.0122f, -0.6270f, 1.1582f, -0.5181f, -0.0259f, 0.0005f,
        0.0142f, -0.6284f, 1.1455f, -0.5005f, -0.0317f, 0.0005f,
        0.0156f, -0.6265f, 1.1274f, -0.4790f, -0.0386f, 0.0005f,
        0.0166f, -0.6235f, 1.1089f, -0.4570f, -0.0454f, 0.0010f,
        0.0176f, -0.6187f, 1.0879f, -0.4346f, -0.0532f, 0.0010f,
        0.0181f, -0.6138f, 1.0659f, -0.4102f, -0.0615f, 0.0015f,
        0.0190f, -0.6069f, 1.0405f, -0.3843f, -0.0698f, 0.0015f,
        0.0195f, -0.6006f, 1.0161f, -0.3574f, -0.0796f, 0.0020f,
        0.0200f, -0.5928f, 0.9893f, -0.3286f, -0.0898f, 0.0024f,
        0.0200f, -0.5820f, 0.9580f, -0.2988f, -0.1001f, 0.0029f,
        0.0200f, -0.5728f, 0.9292f, -0.2690f, -0.1104f, 0.0034f,
        0.0200f, -0.5620f, 0.8975f, -0.2368f, -0.1226f, 0.0039f,
        0.0205f, -0.5498f, 0.8643f, -0.2046f, -0.1343f, 0.0044f,
        0.0200f, -0.5371f, 0.8301f, -0.1709f, -0.1465f, 0.0049f,
        0.0195f, -0.5239f, 0.7944f, -0.1367f, -0.1587f, 0.0054f,
        0.0195f, -0.5107f, 0.7598f, -0.1021f, -0.1724f, 0.0059f,
        0.0190f, -0.4966f, 0.7231f, -0.0649f, -0.1865f, 0.0063f,
        0.0186f, -0.4819f, 0.6846f, -0.0288f, -0.1997f, 0.0068f,
        0.0186f, -0.4668f, 0.6460f, 0.0093f, -0.2144f, 0.0073f,
        0.0176f, -0.4507f, 0.6055f, 0.0479f, -0.2290f, 0.0083f,
        0.0171f, -0.4370f, 0.5693f, 0.0859f, -0.2446f, 0.0088f,
        0.0161f, -0.4199f, 0.5283f, 0.1255f, -0.2598f, 0.0098f,
        0.0161f, -0.4048f, 0.4883f, 0.1655f, -0.2754f, 0.0103f,
        0.0151f, -0.3887f, 0.4497f, 0.2041f, -0.2910f, 0.0107f,
        0.0142f, -0.3711f, 0.4072f, 0.2446f, -0.3066f, 0.0117f,
        0.0137f, -0.3555f, 0.3672f, 0.2852f, -0.3228f, 0.0122f,
        0.0132f, -0.3394f, 0.3262f, 0.3262f, -0.3394f, 0.0132f,
        0.0122f, -0.3228f, 0.2852f, 0.3672f, -0.3555f, 0.0137f,
        0.0117f, -0.3066f, 0.2446f, 0.4072f, -0.3711f, 0.0142f,
        0.0107f, -0.2910f, 0.2041f, 0.4497f, -0.3887f, 0.0151f,
        0.0103f, -0.2754f, 0.1655f, 0.4883f, -0.4048f, 0.0161f,
        0.0098f, -0.2598f, 0.1255f, 0.5283f, -0.4199f, 0.0161f,
        0.0088f, -0.2446f, 0.0859f, 0.5693f, -0.4370f, 0.0171f,
        0.0083f, -0.2290f, 0.0479f, 0.6055f, -0.4507f, 0.0176f,
        0.0073f, -0.2144f, 0.0093f, 0.6460f, -0.4668f, 0.0186f,
        0.0068f, -0.1997f, -0.0288f, 0.6846f, -0.4819f, 0.0186f,
        0.0063f, -0.1865f, -0.0649f, 0.7231f, -0.4966f, 0.0190f,
        0.0059f, -0.1724f, -0.1021f, 0.7598f, -0.5107f, 0.0195f,
        0.0054f, -0.1587f, -0.1367f, 0.7944f, -0.5239f, 0.0195f,
        0.0049f, -0.1465f, -0.1709f, 0.8301f, -0.5371f, 0.0200f,
        0.0044f, -0.1343f, -0.2046f, 0.8643f, -0.5498f, 0.0205f,
        0.0039f, -0.1226f, -0.2368f, 0.8975f, -0.5620f, 0.0200f,
        0.0034f, -0.1104f, -0.2690f, 0.9292f, -0.5728f, 0.0200f,
        0.0029f, -0.1001f, -0.2988f, 0.9580f, -0.5820f, 0.0200f,
        0.0024f, -0.0898f, -0.3286f, 0.9893f, -0.5928f, 0.0200f,
        0.0020f, -0.0796f, -0.3574f, 1.0161f, -0.6006f, 0.0195f,
        0.0015f, -0.0698f, -0.3843f, 1.0405f, -0.6069f, 0.0190f,
        0.0015f, -0.0615f, -0.4102f, 1.0659f, -0.6138f, 0.0181f,
        0.0010f, -0.0532f, -0.4346f, 1.0879f, -0.6187f, 0.0176f,
        0.0010f, -0.0454f, -0.4570f, 1.1089f, -0.6235f, 0.0166f,
        0.0005f, -0.0386f, -0.4790f, 1.1274f, -0.6265f, 0.0156f,
        0.0005f, -0.0317f, -0.5005f, 1.1455f, -0.6284f, 0.0142f,
        0.0005f, -0.0259f, -0.5181f, 1.1582f, -0.6270f, 0.0122f,
        0.0005f, -0.0195f, -0.5352f, 1.1699f, -0.6265f, 0.0112f,
        0.0000f, -0.0151f, -0.5513f, 1.1802f, -0.6235f, 0.0093f,
        0.0000f, -0.0103f, -0.5659f, 1.1890f, -0.6196f, 0.0073f,
        0.0005f, -0.0068f, -0.5791f, 1.1958f, -0.6147f, 0.0049f,
        0.0000f, -0.0029f, -0.5903f, 1.1987f, -0.6084f, 0.0029f,
    };

    /// <summary>Constantes do NVScaler para a nitidez 0..1 (NVScalerUpdateConfig, modo SDR).</summary>
    public static (float DetectRatio, float DetectThres, float MinContrastRatio, float RatioNorm, float SharpStartY, float SharpScaleY,
        float SharpStrengthMin, float SharpStrengthScale, float SharpLimitMin, float SharpLimitScale) Config(float sharpness)
    {
        sharpness = Math.Clamp(sharpness, 0f, 1f);
        float slider = sharpness - 0.5f;
        float maxScale = slider >= 0 ? 1.25f : 1.75f, minScale = slider >= 0 ? 1.25f : 1.0f, limitScale = slider >= 0 ? 1.25f : 1.0f;
        float detectRatio = 2 * 1127f / 1024f, detectThres = 64f / 1024f, minContrast = 2f, maxContrast = 10f;
        float startY = 0.45f, endY = 0.9f;
        float strengthMin = Math.Max(0f, 0.4f + slider * minScale * 1.2f);
        float strengthMax = 1.6f + slider * maxScale * 1.8f;
        float limitMin = Math.Max(0.1f, 0.14f + slider * limitScale * 0.32f);
        float limitMax = 0.5f + slider * limitScale * 0.6f;
        return (detectRatio, detectThres, minContrast, 1f / (maxContrast - minContrast), startY, 1f / (endY - startY),
            strengthMin, strengthMax - strengthMin, limitMin, limitMax - limitMin);
    }

    public const string Scaler = "#version 330\n" + Notice + Shaders.OutHeader + @"
uniform sampler2D uSrc;
uniform sampler2D uCoef;   // 4 x 64 RGBA32F: colunas 0-1 = escala (taps 0-7), 2-3 = USM
uniform vec2 uInSize;
uniform float kDetectRatio, kDetectThres, kMinContrastRatio, kRatioNorm, kSharpStartY, kSharpScaleY;
uniform float kSharpStrengthMin, kSharpStrengthScale, kSharpLimitMin, kSharpLimitScale;
const float kContrastBoost = 1.0;
const float kEps = 1.0 / 255.0;
const int kPhaseCount = 64;
out vec4 o;

float p[36]; // 6x6 de luma: p[linha * 6 + coluna]
float P(int r, int c) { return p[r * 6 + c]; }
float getY(vec3 c) { return 0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b; }
float CS(int phase, int i) { vec4 v = texelFetch(uCoef, ivec2(i / 4, phase), 0); return v[i % 4]; }
float CU(int phase, int i) { vec4 v = texelFetch(uCoef, ivec2(2 + i / 4, phase), 0); return v[i % 4]; }

vec4 GetEdgeMap(int i, int j)
{
    float g_0 = abs(P(0 + i, 0 + j) + P(0 + i, 1 + j) + P(0 + i, 2 + j) - P(2 + i, 0 + j) - P(2 + i, 1 + j) - P(2 + i, 2 + j));
    float g_45 = abs(P(1 + i, 0 + j) + P(0 + i, 0 + j) + P(0 + i, 1 + j) - P(2 + i, 1 + j) - P(2 + i, 2 + j) - P(1 + i, 2 + j));
    float g_90 = abs(P(0 + i, 0 + j) + P(1 + i, 0 + j) + P(2 + i, 0 + j) - P(0 + i, 2 + j) - P(1 + i, 2 + j) - P(2 + i, 2 + j));
    float g_135 = abs(P(1 + i, 0 + j) + P(2 + i, 0 + j) + P(2 + i, 1 + j) - P(0 + i, 1 + j) - P(0 + i, 2 + j) - P(1 + i, 2 + j));
    float g_0_90_max = max(g_0, g_90);
    float g_0_90_min = min(g_0, g_90);
    float g_45_135_max = max(g_45, g_135);
    float g_45_135_min = min(g_45, g_135);
    if (g_0_90_max + g_45_135_max == 0.0) return vec4(0.0);
    float e_0_90 = min(g_0_90_max / (g_0_90_max + g_45_135_max), 1.0);
    float e_45_135 = 1.0 - e_0_90;
    bool c_0_90 = (g_0_90_max > (g_0_90_min * kDetectRatio)) && (g_0_90_max > kDetectThres) && (g_0_90_max > g_45_135_min);
    bool c_45_135 = (g_45_135_max > (g_45_135_min * kDetectRatio)) && (g_45_135_max > kDetectThres) && (g_45_135_max > g_0_90_min);
    bool c_g_0_90 = g_0_90_max == g_0;
    bool c_g_45_135 = g_45_135_max == g_45;
    float f_e_0_90 = (c_0_90 && c_45_135) ? e_0_90 : 1.0;
    float f_e_45_135 = (c_0_90 && c_45_135) ? e_45_135 : 1.0;
    float weight_0 = (c_0_90 && c_g_0_90) ? f_e_0_90 : 0.0;
    float weight_90 = (c_0_90 && !c_g_0_90) ? f_e_0_90 : 0.0;
    float weight_45 = (c_45_135 && c_g_45_135) ? f_e_45_135 : 0.0;
    float weight_135 = (c_45_135 && !c_g_45_135) ? f_e_45_135 : 0.0;
    return vec4(weight_0, weight_90, weight_45, weight_135);
}

float CalcLTI(float p0, float p1, float p2, float p3, float p4, float p5, int phase_index)
{
    bool selector = (phase_index <= kPhaseCount / 2);
    float sel = selector ? p0 : p3;
    float a_min = min(min(p1, p2), sel);
    float a_max = max(max(p1, p2), sel);
    sel = selector ? p2 : p5;
    float b_min = min(min(p3, p4), sel);
    float b_max = max(max(p3, p4), sel);
    float a_cont = a_max - a_min;
    float b_cont = b_max - b_min;
    float cont_ratio = max(a_cont, b_cont) / (min(a_cont, b_cont) + kEps);
    return (1.0 - clamp((cont_ratio - kMinContrastRatio) * kRatioNorm, 0.0, 1.0)) * kContrastBoost;
}

float EvalPoly6(float pxl[6], int phase_int)
{
    float y = 0.0;
    for (int i = 0; i < 6; ++i) y += CS(phase_int, i) * pxl[i];
    float y_usm = 0.0;
    for (int i = 0; i < 6; ++i) y_usm += CU(phase_int, i) * pxl[i];
    float y_scale = 1.0 - clamp((y - kSharpStartY) * kSharpScaleY, 0.0, 1.0);
    float y_sharpness = y_scale * kSharpStrengthScale + kSharpStrengthMin;
    y_usm *= y_sharpness;
    float y_sharpness_limit = (y_scale * kSharpLimitScale + kSharpLimitMin) * y;
    y_usm = min(y_sharpness_limit, max(-y_sharpness_limit, y_usm));
    y_usm *= CalcLTI(pxl[0], pxl[1], pxl[2], pxl[3], pxl[4], pxl[5], phase_int);
    return y + y_usm;
}

float FilterNormal(int phase_x_frac_int, int phase_y_frac_int)
{
    float h_acc = 0.0;
    for (int j = 0; j < 6; ++j)
    {
        float v_acc = 0.0;
        for (int i = 0; i < 6; ++i) v_acc += P(i, j) * CS(phase_y_frac_int, i);
        h_acc += v_acc * CS(phase_x_frac_int, j);
    }
    return h_acc;
}

float AddDirFilters(float phase_x_frac, float phase_y_frac, int phase_x_frac_int, int phase_y_frac_int, vec4 w)
{
    float f = 0.0;
    if (w.x > 0.0)
    {
        float interp0Deg[6];
        for (int i = 0; i < 6; ++i) interp0Deg[i] = mix(P(i, 2), P(i, 3), phase_x_frac);
        f += EvalPoly6(interp0Deg, phase_y_frac_int) * w.x;
    }
    if (w.y > 0.0)
    {
        float interp90Deg[6];
        for (int i = 0; i < 6; ++i) interp90Deg[i] = mix(P(2, i), P(3, i), phase_y_frac);
        f += EvalPoly6(interp90Deg, phase_x_frac_int) * w.y;
    }
    if (w.z > 0.0)
    {
        float pphase_b45 = 0.5 + 0.5 * (phase_x_frac - phase_y_frac);
        float t[7];
        t[1] = mix(P(2, 1), P(1, 2), pphase_b45);
        t[3] = mix(P(3, 2), P(2, 3), pphase_b45);
        t[5] = mix(P(4, 3), P(3, 4), pphase_b45);
        pphase_b45 = pphase_b45 - 0.5;
        float a = (pphase_b45 >= 0.0) ? P(0, 2) : P(2, 0);
        float b = (pphase_b45 >= 0.0) ? P(1, 3) : P(3, 1);
        float c = (pphase_b45 >= 0.0) ? P(2, 4) : P(4, 2);
        float d = (pphase_b45 >= 0.0) ? P(3, 5) : P(5, 3);
        t[0] = mix(P(1, 1), a, abs(pphase_b45));
        t[2] = mix(P(2, 2), b, abs(pphase_b45));
        t[4] = mix(P(3, 3), c, abs(pphase_b45));
        t[6] = mix(P(4, 4), d, abs(pphase_b45));
        float interp45Deg[6];
        float pphase_p45 = phase_x_frac + phase_y_frac;
        if (pphase_p45 >= 1.0)
        {
            for (int i = 0; i < 6; i++) interp45Deg[i] = t[i + 1];
            pphase_p45 = pphase_p45 - 1.0;
        }
        else
        {
            for (int i = 0; i < 6; i++) interp45Deg[i] = t[i];
        }
        f += EvalPoly6(interp45Deg, int(pphase_p45 * 64.0)) * w.z;
    }
    if (w.w > 0.0)
    {
        float pphase_b135 = 0.5 * (phase_x_frac + phase_y_frac);
        float t[7];
        t[1] = mix(P(3, 1), P(4, 2), pphase_b135);
        t[3] = mix(P(2, 2), P(3, 3), pphase_b135);
        t[5] = mix(P(1, 3), P(2, 4), pphase_b135);
        pphase_b135 = pphase_b135 - 0.5;
        float a = (pphase_b135 >= 0.0) ? P(5, 2) : P(3, 0);
        float b = (pphase_b135 >= 0.0) ? P(4, 3) : P(2, 1);
        float c = (pphase_b135 >= 0.0) ? P(3, 4) : P(1, 2);
        float d = (pphase_b135 >= 0.0) ? P(2, 5) : P(0, 3);
        t[0] = mix(P(4, 1), a, abs(pphase_b135));
        t[2] = mix(P(3, 2), b, abs(pphase_b135));
        t[4] = mix(P(2, 3), c, abs(pphase_b135));
        t[6] = mix(P(1, 4), d, abs(pphase_b135));
        float interp135Deg[6];
        float pphase_p135 = 1.0 + (phase_x_frac - phase_y_frac);
        if (pphase_p135 >= 1.0)
        {
            for (int i = 0; i < 6; ++i) interp135Deg[i] = t[i + 1];
            pphase_p135 = pphase_p135 - 1.0;
        }
        else
        {
            for (int i = 0; i < 6; ++i) interp135Deg[i] = t[i];
        }
        f += EvalPoly6(interp135Deg, int(pphase_p135 * 64.0)) * w.w;
    }
    return f;
}

void main()
{
    ivec2 ip = outPixel();
    vec2 kScale = uInSize / uOutSize;
    float srcX = (0.5 + float(ip.x)) * kScale.x - 0.5;
    float srcY = (0.5 + float(ip.y)) * kScale.y - 0.5;
    float fx = srcX - floor(srcX), fy = srcY - floor(srcY);
    int fx_int = int(fx * float(kPhaseCount)), fy_int = int(fy * float(kPhaseCount));
    ivec2 base = ivec2(int(floor(srcX)) - 2, int(floor(srcY)) - 2);
    ivec2 maxp = ivec2(uInSize) - 1;
    for (int r = 0; r < 6; r++)
        for (int c = 0; c < 6; c++)
            p[r * 6 + c] = getY(texelFetch(uSrc, clamp(base + ivec2(c, r), ivec2(0), maxp), 0).rgb);

    // Mapa de bordas nos 4 pixels de origem em volta do ponto, interpolado pela fase.
    vec4 e00 = GetEdgeMap(1, 1), e01 = GetEdgeMap(1, 2), e10 = GetEdgeMap(2, 1), e11 = GetEdgeMap(2, 2);
    vec4 w = mix(mix(e00, e01, fx), mix(e10, e11, fx), fy);
    float baseWeight = 1.0 - w.x - w.y - w.z - w.w;
    float opY = FilterNormal(fx_int, fy_int) * baseWeight;
    opY += AddDirFilters(fx, fy, fx_int, fy_int, w);

    // Cor: amostra bilinear e a correção de luma do filtro.
    vec2 coord = vec2((srcX + 0.5) / uInSize.x, (srcY + 0.5) / uInSize.y);
    vec4 op = textureLod(uSrc, coord, 0.0);
    float y = getY(op.rgb);
    op.rgb += vec3(opY - y);
    o = vec4(clamp(op.rgb, 0.0, 1.0), 1.0);
}
";
}
