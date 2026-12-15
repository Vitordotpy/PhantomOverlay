using System.Runtime.InteropServices;

namespace PhantomOverlay.Upscale.WinGpu;

// Porte para C# de NVScalerUpdateConfig (NIS/NIS_Config.h, NVIDIA Image Scaling SDK v1.0.3).
// Copyright(c) 2022 NVIDIA CORPORATION & AFFILIATES. All rights reserved. Licença MIT: texto completo em NisHlsl.cs e
// em Shaders/LICENSE-NIS.txt.

/// <summary>Constantes do NVScaler, no mesmo layout do cbuffer de NIS_Main.hlsl (NISConfig).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NisConfig
{
    public float kDetectRatio, kDetectThres, kMinContrastRatio, kRatioNorm;
    public float kContrastBoost, kEps, kSharpStartY, kSharpScaleY;
    public float kSharpStrengthMin, kSharpStrengthScale, kSharpLimitMin, kSharpLimitScale;
    public float kScaleX, kScaleY, kDstNormX, kDstNormY;
    public float kSrcNormX, kSrcNormY;
    public uint kInputViewportOriginX, kInputViewportOriginY, kInputViewportWidth, kInputViewportHeight;
    public uint kOutputViewportOriginX, kOutputViewportOriginY, kOutputViewportWidth, kOutputViewportHeight;
    public float reserved0, reserved1;
    // O cbuffer usa 28 valores de 4 bytes (112); completa até 128 bytes, o tamanho do buffer (múltiplo de 16), porque
    // UpdateSubresource de constant buffer lê o buffer inteiro da struct.
    public float pad0, pad1, pad2, pad3;

    /// <summary>NVScalerUpdateConfig para SDR. Falso se a escala sair do que o NIS aceita (de 1x a 2x por eixo).</summary>
    public static bool Update(ref NisConfig c, float sharpness,
        uint inW, uint inH, uint inTexW, uint inTexH,
        uint outX, uint outY, uint outW, uint outH, uint outTexW, uint outTexH)
    {
        sharpness = Math.Clamp(sharpness, 0f, 1f);
        float sharpenSlider = sharpness - 0.5f;
        float maxScale = sharpenSlider >= 0f ? 1.25f : 1.75f;
        float minScale = sharpenSlider >= 0f ? 1.25f : 1.0f;
        float limitScale = sharpenSlider >= 0f ? 1.25f : 1.0f;

        float kDetectRatio = 2 * 1127f / 1024f;
        float kDetectThres = 64f / 1024f;
        float kMinContrastRatio = 2f;
        float kMaxContrastRatio = 10f;
        float kSharpStartY = 0.45f;
        float kSharpEndY = 0.9f;
        float kSharpStrengthMin = MathF.Max(0f, 0.4f + sharpenSlider * minScale * 1.2f);
        float kSharpStrengthMax = 1.6f + sharpenSlider * maxScale * 1.8f;
        float kSharpLimitMin = MathF.Max(0.1f, 0.14f + sharpenSlider * limitScale * 0.32f);
        float kSharpLimitMax = 0.5f + sharpenSlider * limitScale * 0.6f;

        c.kInputViewportWidth = inW == 0 ? inTexW : inW;
        c.kInputViewportHeight = inH == 0 ? inTexH : inH;
        c.kOutputViewportWidth = outW == 0 ? outTexW : outW;
        c.kOutputViewportHeight = outH == 0 ? outTexH : outH;
        if (c.kInputViewportWidth == 0 || c.kInputViewportHeight == 0 || c.kOutputViewportWidth == 0 || c.kOutputViewportHeight == 0)
            return false;

        c.kInputViewportOriginX = 0;
        c.kInputViewportOriginY = 0;
        c.kOutputViewportOriginX = outX;
        c.kOutputViewportOriginY = outY;
        c.kSrcNormX = 1f / inTexW;
        c.kSrcNormY = 1f / inTexH;
        c.kDstNormX = 1f / outTexW;
        c.kDstNormY = 1f / outTexH;
        c.kScaleX = c.kInputViewportWidth / (float)c.kOutputViewportWidth;
        c.kScaleY = c.kInputViewportHeight / (float)c.kOutputViewportHeight;
        c.kDetectRatio = kDetectRatio;
        c.kDetectThres = kDetectThres;
        c.kMinContrastRatio = kMinContrastRatio;
        c.kRatioNorm = 1f / (kMaxContrastRatio - kMinContrastRatio);
        c.kContrastBoost = 1f;
        c.kEps = 1f / 255f;
        c.kSharpStartY = kSharpStartY;
        c.kSharpScaleY = 1f / (kSharpEndY - kSharpStartY);
        c.kSharpStrengthMin = kSharpStrengthMin;
        c.kSharpStrengthScale = kSharpStrengthMax - kSharpStrengthMin;
        c.kSharpLimitMin = kSharpLimitMin;
        c.kSharpLimitScale = kSharpLimitMax - kSharpLimitMin;

        return !(c.kScaleX < 0.5f || c.kScaleX > 1f || c.kScaleY < 0.5f || c.kScaleY > 1f);
    }
}
