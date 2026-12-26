// Liquid Glass WinUI — Dual-texture Metaball HLSL Pixel Shader (ps_4_0)
// Faithfully ported statement-for-statement from liquid-glass-android METABALL_AGSL.

#define D2D_INPUT_COUNT 2
#define D2D_INPUT0_COMPLEX
#define D2D_INPUT1_COMPLEX
#define D2D_REQUIRES_SCENE_POSITION

#ifdef D2D_USE_SDK_HELPERS
#include "d2d1effecthelpers.hlsli"
#pragma warning(disable : 4121)
#define SAMPLE_SHARP(uv, off) D2DSampleInput(0, (uv).xy + (off) * (uv).zw)
#define SAMPLE_FROST(uv, off) D2DSampleInput(1, (uv).xy + (off) * (uv).zw)
#else
Texture2D InputTexture0 : register(t0);
SamplerState InputSampler0 : register(s0);
Texture2D InputTexture1 : register(t1);
SamplerState InputSampler1 : register(s1);
#define SAMPLE_SHARP(uv, off) InputTexture0.SampleLevel(InputSampler0, (uv).xy + (off) * (uv).zw, 0.0)
#define SAMPLE_FROST(uv, off) InputTexture1.SampleLevel(InputSampler1, (uv).xy + (off) * (uv).zw, 0.0)
#endif

cbuffer constants : register(b0)
{
    float2 uSize;
    float  uUnit;
    float4 uBody;
    float  uBodyR;
    float4 uDrop1;
    float4 uDrop2;
    float4 uDrop3;
    float  uSmooth;
    float  uBevel;
    float  uRefract;
    float  uDisp;
    float3 uSurface;
    float  uFrostMix;
    float3 uFaceTone;
    float  uSaturation;
    float2 uFaceLight;
    float2 uHairline;
    float  uFollow;
    float3 uTint;
    float  uTintMix;
    float  uSolidTint;
    float2 uLightDir;
    float4 uLight;
    float  uShOff;
    float  uShSoft;
    float  uShOp;
    float4 uFaceBend;
    float4 uKitOptics;
};

float smin(float a, float b, float k)
{
    if (k <= 0.01) return min(a, b);
    float h = clamp(0.5 + 0.5 * (b - a) / k, 0.0, 1.0);
    return lerp(b, a, h) - k * h * (1.0 - h);
}

float sdRound(float2 p, float2 b, float r)
{
    float rr = clamp(r, 0.0, min(b.x, b.y));
    float2 q = abs(p) - b + float2(rr, rr);
    return length(max(q, float2(0.0, 0.0))) + min(max(q.x, q.y), 0.0) - rr;
}

float sceneDist(float2 p)
{
    float d = sdRound(p - uBody.xy, uBody.zw, uBodyR);
    if (uDrop1.z > 0.5 && uDrop1.w > 0.5)
    {
        d = smin(d, sdRound(p - uDrop1.xy, uDrop1.zw, min(uDrop1.z, uDrop1.w)), uSmooth);
    }
    if (uDrop2.z > 0.5 && uDrop2.w > 0.5)
    {
        d = smin(d, sdRound(p - uDrop2.xy, uDrop2.zw, min(uDrop2.z, uDrop2.w)), uSmooth);
    }
    if (uDrop3.z > 0.5 && uDrop3.w > 0.5)
    {
        d = smin(d, sdRound(p - uDrop3.xy, uDrop3.zw, min(uDrop3.z, uDrop3.w)), uSmooth);
    }
    return d;
}

float faceCover(float d, float px)
{
    return 1.0 - smoothstep(-0.8 * px, 0.8 * px, d);
}

float faceLine(float d, float width, float px)
{
    float lineV = 7.0 * (faceCover(d - width * 0.173, px) + faceCover(d - width * 0.827, px))
                + 16.0 * faceCover(d - width * 0.5, px);
    return max(lineV / 30.0 - faceCover(d, px), 0.0);
}

float faceEdge(float x)
{
    float a = abs(x) * 0.70710678;
    float t = 1.0 + a * (0.278393 + a * (0.230389 + a * (0.000972 + a * 0.078108)));
    float t2 = t * t;
    return 0.5 * (1.0 + sign(x) * (1.0 - 1.0 / (t2 * t2)));
}

float tabProfile(float within, float band)
{
    float t = clamp(within / max(band, 0.0001), 0.0, 1.0);
    return 1.0 - sqrt(max(t * (2.0 - t), 0.0));
}

float faceLuma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float dimF(float k) { return pow(abs(clamp(k, 0.0001, 1.0)), 0.45454545); }

float3 dim3(float3 k)
{
    return pow(abs(clamp(k, float3(0.0001, 0.0001, 0.0001), float3(1.0, 1.0, 1.0))), float3(0.45454545, 0.45454545, 0.45454545));
}

float bevelHeight(float d, float bevel)
{
    float b = max(bevel, 1.0);
    float t = clamp(-d / b, 0.0001, 1.0);
    float inner = 1.0 - pow(abs(t), 0.7142857);
    return sqrt(max(1.0 - inner * inner, 0.0));
}

float3 evalSharp(float2 xy, float2 curPx, float4 uv0)
{
    float4 c = SAMPLE_SHARP(uv0, xy - curPx);
    return c.rgb + (1.0 - c.a) * uSurface;
}

float3 evalFrost(float2 xy, float2 curPx, float4 uv1)
{
    float4 c = SAMPLE_FROST(uv1, xy - curPx);
    return c.rgb + (1.0 - c.a) * uSurface;
}

float3 faceFinish(float3 seen, float2 n, float dDp, float pxDp, float2 light, float follow)
{
    if (dDp <= -18.0 || follow < 0.0) return seen;
    float depth = max(-dDp, 0.0);
    float2 from = normalize(lerp(float2(0.0, -1.0), uLightDir, follow) + float2(0.0001, 0.0));
    float facing = follow > 0.0 ? dot(n, from) : -n.y;
    float flank = 1.0 - abs(facing);
    float bump = depth < 7.0 ? smoothstep(0.0, 7.0, depth) : 1.0 - smoothstep(7.0, 18.0, depth);
    seen *= 1.0 - 0.019 * (max(facing, 0.0) * bump + flank * (1.0 - smoothstep(5.0, 17.0, depth)));
    float shine = abs(facing * facing * facing);
    shine *= lerp(1.0, facing > 0.0 ? 2.8 : 0.6, follow);
    seen += (1.0 - seen) * light.y * shine * max(1.0 - depth / 6.0, 0.0);
    float edgeLine = faceLine(-dDp, 1.02, pxDp) / max(faceCover(dDp, pxDp), 0.0001);
    return min(seen + light.x * shine * edgeLine, float3(1.0, 1.0, 1.0));
}

float4 shadeMetaball(float2 px, float4 uv0, float4 uv1)
{
    float unit = max(uUnit, 1.0);
    float pxDp = 1.0 / unit;
    float distPx = sceneDist(px);
    float distDp = distPx / unit;
    float mask = faceCover(distDp, pxDp);

    if (mask <= 0.001)
    {
        float shA = 0.0;
        if (uShOp > 0.001)
        {
            float shDist = sceneDist(px - float2(0.0, uShOff));
            float shSig = max(uShSoft, 1.0);
            float border = min(min(px.x, px.y), min(uSize.x - px.x, uSize.y - px.y));
            float borderFade = smoothstep(0.0, 14.0, border);
            shA = uShOp * (1.0 - faceEdge(shDist / shSig)) * borderFade;
        }
        float hairA = 0.0;
        if (uHairline.x > 0.001 && distDp < 2.5 && distDp > -2.5)
        {
            float e = 0.5 * unit;
            float2 grad = float2(
                sceneDist(px + float2(e, 0.0)) - sceneDist(px - float2(e, 0.0)),
                sceneDist(px + float2(0.0, e)) - sceneDist(px - float2(0.0, e))
            );
            float2 n = dot(grad, grad) > 0.000001 ? normalize(grad) : float2(0.0, -1.0);
            hairA = faceLine(distDp, 0.85, pxDp)
                  * min(uHairline.x * lerp(uHairline.y, 1.0, 1.0 - abs(n.y)) / max(faceLuma(evalSharp(px, px, uv0)), 0.35), 0.9);
        }
        return float4(0.0, 0.0, 0.0, clamp(shA + hairA * (1.0 - shA), 0.0, 1.0));
    }

    float bvl = max(uBevel, 2.0);
    float halfMin = max(min(uBody.z, uBody.w), 1.0);
    float halfMinDp = halfMin / unit;
    float withinPx = max(-distPx, 0.0);
    float withinDp = max(-distDp, 0.0);
    bool useKitLight = (uSolidTint > 0.5) || (uFollow < -0.5);

    bool needNormal = (mask < 0.999)
        || useKitLight
        || (uSolidTint <= 0.5 && uFaceBend.x <= 0.5)
        || (withinPx < max(uFaceBend.x, unit))
        || (withinDp < 18.0);
    float2 n = float2(0.0, -1.0);
    if (needNormal)
    {
        float e = 0.5 * unit;
        float2 grad = float2(
            sceneDist(px + float2(e, 0.0)) - sceneDist(px - float2(e, 0.0)),
            sceneDist(px + float2(0.0, e)) - sceneDist(px - float2(0.0, e))
        );
        n = dot(grad, grad) > 0.000001 ? normalize(grad) : float2(0.0, -1.0);
    }

    float shA = 0.0;
    float hairA = 0.0;
    if (mask < 0.999)
    {
        if (uShOp > 0.001)
        {
            float shDist = sceneDist(px - float2(0.0, uShOff));
            float shSig = max(uShSoft, 1.0);
            float border = min(min(px.x, px.y), min(uSize.x - px.x, uSize.y - px.y));
            float borderFade = smoothstep(0.0, 14.0, border);
            shA = uShOp * (1.0 - faceEdge(shDist / shSig)) * borderFade;
        }
        if (uHairline.x > 0.001 && distDp < 2.5 && distDp > -2.5)
        {
            hairA = faceLine(distDp, 0.85, pxDp)
                  * min(uHairline.x * lerp(uHairline.y, 1.0, 1.0 - abs(n.y)) / max(faceLuma(evalSharp(px, px, uv0)), 0.35), 0.9);
        }
    }

    float3 col;
    if (uSolidTint > 0.5)
    {
        float edgeT = 1.0 - smoothstep(0.0, bvl * 0.35, withinPx);
        col = lerp(uSurface, uTint, 1.0 - edgeT * 0.2);
    }
    else if (uFaceBend.x > 0.5)
    {
        float pull = halfMin * uFaceBend.y * tabProfile(withinPx, clamp(uFaceBend.x, unit, halfMin));
        float2 bentAt = px - n * pull;
        float3 raw;
        if (uFrostMix >= 0.999)
        {
            raw = evalFrost(bentAt, px, uv1);
        }
        else
        {
            float3 sharpCol;
            float parted = uFaceBend.z * pull / max(halfMin * uFaceBend.y, 0.001);
            if (parted > 0.001)
            {
                sharpCol = float3(
                    evalSharp(px - n * pull * (1.0 - parted), px, uv0).r,
                    evalSharp(bentAt, px, uv0).g,
                    evalSharp(px - n * pull * (1.0 + parted), px, uv0).b
                );
            }
            else
            {
                sharpCol = evalSharp(bentAt, px, uv0);
            }
            raw = uFrostMix <= 0.001 ? sharpCol : lerp(sharpCol, evalFrost(bentAt, px, uv1), clamp(uFrostMix, 0.0, 1.0));
        }

        if (uFaceTone.x > 0.0001)
        {
            float luma = faceLuma(raw);
            float most = max(max(raw.r, raw.g), raw.b);
            float chroma = most - min(min(raw.r, raw.g), raw.b);
            float sat = uSaturation * (1.0 - 0.38 * smoothstep(0.12, 0.72, chroma));
            float toneV = uFaceTone.x + luma * (uFaceTone.y - uFaceTone.z * luma);
            col = clamp(float3(toneV, toneV, toneV) + (raw - float3(luma, luma, luma)) * sat, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
            if (withinDp < 1.0 && uFaceBend.w > 0.5)
            {
                float outerDp = max(16.0, halfMinDp * 0.5) * tabProfile(withinDp, max(16.0, halfMinDp * 0.4));
                col = lerp(col, evalFrost(px + n * outerDp * unit, px, uv1), 0.6 * (1.0 - withinDp));
            }
        }
        else
        {
            col = raw;
        }

        if (uTintMix > 0.001)
        {
            col = lerp(col, clamp(uTint * (0.75 + 0.5 * faceLuma(col)), float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0)), clamp(uTintMix, 0.0, 1.0));
        }

        if (!useKitLight)
        {
            col = faceFinish(col, n, distDp, pxDp, uFaceLight, uFollow);
            if (uFaceBend.w > 0.5)
            {
                bool crisp = uFrostMix <= 0.001;
                float reachDp = min(crisp ? 5.0 : 12.0, 0.6 * halfMinDp);
                if (withinDp < reachDp)
                {
                    float wash = 1.0 - withinDp / max(reachDp, 0.001);
                    float2 edgePx = px - n * distPx;
                    float2 rayPx = n * 60.0 * unit;
                    float3 farCol = crisp ? evalSharp(edgePx + rayPx, px, uv0) : evalFrost(edgePx + rayPx, px, uv1);
                    float3 nearby = crisp
                        ? (0.42 * evalSharp(edgePx + rayPx * 0.33, px, uv0) + 0.34 * evalSharp(edgePx + rayPx * 0.66, px, uv0) + 0.24 * farCol)
                        : max(0.42 * evalFrost(edgePx + rayPx * 0.33, px, uv1) + 0.34 * evalFrost(edgePx + rayPx * 0.66, px, uv1) + 0.24 * farCol, 0.62 * farCol);
                    float3 edgeCol = crisp ? evalSharp(edgePx, px, uv0) : evalFrost(edgePx, px, uv1);
                    float hue = max(max(nearby.r, nearby.g), nearby.b) - min(min(nearby.r, nearby.g), nearby.b);
                    if (hue > 0.008)
                    {
                        float3 delta = max(nearby - edgeCol, float3(0.0, 0.0, 0.0));
                        float peak = max(max(delta.r, delta.g), delta.b);
                        if (peak > 0.0001)
                        {
                            float bevelLine = faceLine(-distDp, 1.2, pxDp) / max(mask, 0.0001);
                            float gain = crisp ? 0.55 : (1.0 / sqrt(0.05 + peak));
                            col += (1.0 - col) * delta * gain * smoothstep(0.008, 0.075, hue)
                                 * (0.3 * wash * wash + 0.76 * bevelLine);
                        }
                    }
                }
            }
        }
    }
    else
    {
        float edgeL = 1.0 - smoothstep(0.0, bvl * 0.35, withinPx);
        float2 refr = -n * uRefract * pow(abs(max(edgeL, 0.0001)), 1.6);
        float disp = uDisp * 0.35;
        if (disp > 0.005 && edgeL > 0.01)
        {
            col = float3(
                evalSharp(px + refr * (1.0 + disp), px, uv0).r,
                evalSharp(px + refr, px, uv0).g,
                evalSharp(px + refr * (1.0 - disp), px, uv0).b
            );
        }
        else
        {
            col = evalSharp(px + refr, px, uv0);
        }
        if (uFrostMix > 0.001)
        {
            col = lerp(col, evalFrost(px + refr, px, uv1), clamp(uFrostMix, 0.0, 1.0));
        }
        if (uTintMix > 0.001)
        {
            col = lerp(col, clamp(uTint * (0.75 + 0.5 * faceLuma(col)), float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0)), clamp(uTintMix, 0.0, 1.0));
        }
    }

    if (useKitLight)
    {
        float h = bevelHeight(distPx, bvl);
        float depth01 = clamp(1.0 - h, 0.0, 1.0);
        float du = max(uBody.w * 2.0 / 120.0, 0.1);
        float2 localBody = px - uBody.xy;
        float ny = localBody.y / max(uBody.w, 1.0);
        float nx = localBody.x / max(uBody.z, 1.0);
        float topAmt = (1.0 - smoothstep(-0.05, 0.75, ny)) * (1.0 - nx * 0.12) * uKitOptics.z * 0.6
                     + (uKitOptics.z > 0.001 ? 0.02 : 0.0);
        col *= dim3(float3(1.0, 1.0, 1.0) - float3(1.0, 1.0, 0.72) * topAmt);

        float up = clamp(-n.y, 0.0, 1.0);
        float right = clamp(n.x, 0.0, 1.0);
        float left = clamp(-n.x, 0.0, 1.0);
        float down = clamp(n.y, 0.0, 1.0);
        float inner = uKitOptics.y;
        float innerBand = smoothstep(bvl * -0.19, bvl * -0.024, distPx);
        col *= dimF(1.0 - innerBand * (up + left * 0.6 + right * 0.3 + down * 0.15) * inner * 2.2);
        float deepBand = smoothstep(bvl * -0.73, bvl * -0.13, distPx);
        col *= dimF(1.0 - deepBand * left * inner * 2.0);
        float hxRing = (distPx + bvl * 0.45) / max(bvl * 0.26, 1.0);
        float ring = exp(-hxRing * hxRing);
        col *= dimF(1.0 - ring * (right * 0.9 + up * 0.5 + left * 0.4 + down * 0.3) * inner * 1.5);

        float eh = max(1.25 * du, 0.75);
        float fresnel = 0.0;
        if (withinPx < bvl + eh)
        {
            float2 hGrad = float2(
                bevelHeight(sceneDist(px + float2(eh, 0.0)), bvl) - h,
                bevelHeight(sceneDist(px + float2(0.0, eh)), bvl) - h
            ) / eh;
            float3 surfN = normalize(float3(-hGrad * 42.0 * du, 1.0));
            fresnel = pow(abs(clamp(1.0 - surfN.z, 0.0001, 1.0)), 6.0);
        }
        float rimW = clamp(du, 1.1, 1.2 * unit);
        float rimLine = 1.0 - smoothstep(0.0, rimW * 1.6, abs(distPx + rimW * 1.8));
        float lyNorm = localBody.y / max(uBody.w * 0.5, 1.0);
        float fallY = exp(-lyNorm * lyNorm);
        float studio = right * right * fallY * 0.9 + down * down * 0.2 + left * left * 0.55;
        float lightCos = dot(n, uLightDir);
        float facing = clamp(lightCos, 0.0, 1.0);
        float away = clamp(-lightCos, 0.0, 1.0);
        float aimed = facing * facing * 0.9 + away * away * 0.55;
        float kitLean = clamp(-(uFollow + 1.0), 0.0, 1.0) * 0.4;
        float rimDir = lerp(studio, aimed, kitLean);
        float front = lerp(right, facing, kitLean);
        float back = lerp(left, away, kitLean);

        float3 bounce = float3(1.0, 1.0, 1.0);
        if (uSolidTint < 0.5 && uFaceBend.w > 0.5)
        {
            float3 sOut = evalFrost((px - n * distPx) + n * 32.0 * unit, px, uv1);
            float sMax = max(max(sOut.r, sOut.g), sOut.b);
            bounce = lerp(float3(1.0, 1.0, 1.0), sOut / max(sMax, 0.001), smoothstep(0.08, 0.5, sMax));
        }
        float3 rimCol = lerp(float3(1.0, 1.0, 1.0), bounce, down * 0.6);
        rimCol = lerp(rimCol, bounce * 0.6, back * 0.85);
        col += rimCol * (rimLine * rimDir * uKitOptics.x + fresnel * front * 0.02);
        col += float3(1.0, 0.92, 0.86) * smoothstep(0.72, 0.98, depth01) * down * uKitOptics.w;
    }

    if (uLight.w > 0.001)
    {
        float lf = max(1.0 - length(px - uLight.xy) / max(uLight.z, 1.0), 0.0);
        col = lerp(col, float3(1.0, 1.0, 1.0), clamp(uLight.w * lf, 0.0, 1.0));
    }

    col = clamp(col, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
    float underA = clamp(shA + hairA * (1.0 - shA), 0.0, 1.0);
    return float4(col * mask, clamp(mask + underA * (1.0 - mask), 0.0, 1.0));
}

#ifdef D2D_USE_SDK_HELPERS
D2D_PS_ENTRY(main)
{
    return shadeMetaball(D2DGetScenePosition().xy, D2DGetInputCoordinate(0), D2DGetInputCoordinate(1));
}
#else
float4 main(
    float4 clipSpaceOutput  : SV_POSITION,
    float4 sceneSpaceOutput : SCENE_POSITION,
    float4 texelSpaceInput0 : TEXCOORD0,
    float4 texelSpaceInput1 : TEXCOORD1
) : SV_TARGET
{
    return shadeMetaball(sceneSpaceOutput.xy, texelSpaceInput0, texelSpaceInput1);
}
#endif
