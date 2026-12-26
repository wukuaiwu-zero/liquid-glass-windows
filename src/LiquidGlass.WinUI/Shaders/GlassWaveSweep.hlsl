// Liquid Glass WinUI — 5-Tap Chromatic Wave Sweep HLSL Pixel Shader (ps_4_0)
// Faithfully ported statement-for-statement from liquid-glass-android WAVE_SWEEP_AGSL.

#define D2D_INPUT_COUNT 1
#define D2D_INPUT0_COMPLEX
#define D2D_REQUIRES_SCENE_POSITION

#ifdef D2D_USE_SDK_HELPERS
#include "d2d1effecthelpers.hlsli"
#pragma warning(disable : 4121)
#define SAMPLE_BACK(uv, off) D2DSampleInput(0, (uv).xy + (off) * (uv).zw)
#else
Texture2D InputTexture0 : register(t0);
SamplerState InputSampler0 : register(s0);
#define SAMPLE_BACK(uv, off) InputTexture0.SampleLevel(InputSampler0, (uv).xy + (off) * (uv).zw, 0.0)
#endif

cbuffer constants : register(b0)
{
    float2 uSize;
    float  uProgress;
    float  uUnit;        // DPI scale (dpi / 96.0); defaults to 1.0 at 100% DPI
    float2 uOrigin;
    float  uDir;
    float  uBandW;
    float3 uCol1;
    float3 uCol2;
    float3 uCol3;
    float3 uCol4;
};

float3 paletteBand(float t)
{
    float x = clamp(t, 0.0, 1.0);
    if (x < 0.33) return lerp(uCol1, uCol2, x / 0.33);
    if (x < 0.66) return lerp(uCol2, uCol3, (x - 0.33) / 0.33);
    return lerp(uCol3, uCol4, (x - 0.66) / 0.34);
}

float3 sampleClamped(float2 targetPx, float2 curPx, float2 maxCl, float4 uv0)
{
    float2 p = clamp(targetPx, float2(0.5, 0.5), maxCl);
    return SAMPLE_BACK(uv0, p - curPx).rgb;
}

float4 shadeWave(float2 px, float4 uv0)
{
    float2 safeSize = max(uSize, float2(1.0, 1.0));
    float2 maxCl = max(safeSize - float2(0.5, 0.5), float2(0.5, 0.5));
    float2 uv = px / safeSize;

    float delta;
    float2 bendDir;
    if (uDir > 3.5)
    {
        float2 raw = px - uOrigin;
        float distNorm = length(raw) / max(safeSize.y, 1.0);
        float ang = atan2(raw.y, raw.x);
        float swell = 0.025 * (0.62 * sin(2.0 * ang + uProgress * 6.0) + 0.38 * sin(3.0 * ang - uProgress * 8.0 + 1.7));
        float center = lerp(-0.15, 1.35, uProgress) + swell;
        delta = distNorm - center;
        bendDir = length(raw) > 0.5 ? normalize(raw) : float2(0.0, -1.0);
    }
    else
    {
        float along = (uDir < 0.5) ? uv.y : (uDir < 1.5) ? (1.0 - uv.y) : (uDir < 2.5) ? uv.x : (1.0 - uv.x);
        float across = (uDir < 1.5) ? uv.x : uv.y;
        float c = (across - 0.5) * 2.0;
        float curve = 0.22 * c * c;
        float wobble = sin(across * 6.28318 + uProgress * 7.2) * 0.032
                     + cos(across * 11.4 - uProgress * 5.0) * 0.015;
        float center = lerp(-0.22, 1.38, uProgress) + wobble;
        delta = along - center + curve;
        bendDir = (uDir < 0.5) ? float2(0.0, -1.0)
                : (uDir < 1.5) ? float2(0.0, 1.0)
                : (uDir < 2.5) ? float2(-1.0, 0.0)
                : float2(1.0, 0.0);
    }

    float w = max(uBandW, 0.08);
    float band = exp(-(delta * delta) / (w * w));
    float ld = (delta - w * 0.45) / (w * 0.35);
    float leading = exp(-(ld * ld));
    float entry = lerp(0.25, 1.0, clamp(4.0 * uProgress * (1.0 - uProgress), 0.0, 1.0));
    float alpha = clamp((band * 0.94 + leading * 0.28) * entry, 0.0, 1.0);
    if (alpha <= 0.001)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float unit = max(uUnit, 1.0);
    float dispAmt = band * 32.0 * unit * sin(clamp(delta / w, -1.0, 1.0) * 1.5707);
    float2 split = bendDir * dispAmt * 0.32;
    float2 baseP = px + bendDir * dispAmt;
    float3 s0 = sampleClamped(baseP - split, px, maxCl, uv0);
    float3 s1 = sampleClamped(baseP - split * 0.5, px, maxCl, uv0);
    float3 s2 = sampleClamped(baseP, px, maxCl, uv0);
    float3 s3 = sampleClamped(baseP + split * 0.5, px, maxCl, uv0);
    float3 s4 = sampleClamped(baseP + split, px, maxCl, uv0);
    float3 scene = s0 * float3(0.571, 0.0, 0.0)
                 + s1 * float3(0.343, 0.206, 0.0)
                 + s2 * float3(0.086, 0.588, 0.086)
                 + s3 * float3(0.0, 0.206, 0.343)
                 + s4 * float3(0.0, 0.0, 0.571);

    float3 tint = paletteBand(clamp(0.5 - delta / (w * 1.9), 0.0, 1.0));
    float3 lit = lerp(scene, tint, clamp(band * 0.74 * entry, 0.0, 0.86)) + float3(1.0, 1.0, 1.0) * leading * 0.22 * entry;
    return float4(lit * alpha, alpha);
}

#ifdef D2D_USE_SDK_HELPERS
D2D_PS_ENTRY(main)
{
    return shadeWave(D2DGetScenePosition().xy, D2DGetInputCoordinate(0));
}
#else
float4 main(
    float4 clipSpaceOutput  : SV_POSITION,
    float4 sceneSpaceOutput : SCENE_POSITION,
    float4 texelSpaceInput0 : TEXCOORD0
) : SV_TARGET
{
    return shadeWave(sceneSpaceOutput.xy, texelSpaceInput0);
}
#endif
