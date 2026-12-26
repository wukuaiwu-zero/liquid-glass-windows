// Liquid Glass WinUI — Dual-texture HLSL Pixel Shader (ps_4_0)
// Faithfully ported statement-for-statement from liquid-glass-android LENS_AGSL / engine.ts:
//   faceGlass, faceFinish, faceLine, faceHairline, faceEdge, tabProfile, squircle,
//   kit lighting (topDim / innerBand / deepBand / ring / rim / fresnel / caustic),
//   neighbor spill, and pinned linear pointer light.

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
    float2 uCenter;
    float2 uHalf;        // already scaled by stretchX/stretchY on CPU
    float  uRadius;
    float  uUnit;        // DPI scale (dpi / 96.0)
    float  uBevel;       // bevel width in physical px
    float  uRefract;     // rim refraction push in physical px
    float  uMag;         // interior dome magnification
    float  uDisp;        // chromatic split factor (0.22 = CLEAR, 0.12 = LIQUID)
    float3 uSurface;     // fallback rgb where backdrop alpha == 0
    float  uFrostMix;    // 0 = sharp clear glass, 1 = full frosted face
    float3 uFaceTone;    // lift, gain, curve
    float  uSaturation;  // 1.2 light / 1.3 dark / 1.0 clear
    float2 uFaceLight;   // shine, sheen
    float2 uHairline;    // dark outer hairline alpha, cap
    float  uFollow;      // < -0.5 = kitLight (-1 - lightMix), >= 0 = faceFinish lean (0..1)
    float2 uLightDir;
    float3 uTint;
    float  uTintMix;
    float  uSolidTint;   // 1.0 = solid TINTED glass
    float4 uLight;       // pointer light: local x, y, radius, strength
    float  uShSoft;      // Gaussian shadow sigma in physical px
    float  uShOff;       // shadow vertical offset in physical px
    float  uShOp;        // shadow opacity
    float4 uFaceBend;    // x = faceBezelPx, y = facePullShare, z = faceSplit, w = spillEnable
    float4 uKitOptics;   // x = rimIntensity, y = innerShade, z = topReflection, w = caustic
    float3 uFrostCenter; // resting flat frosted pill center
    float3 uFrostEdge;   // resting flat frosted pill edge
    float  uFrostCover;  // 0..1 resting flat frosted cover
    float  uSquircle;    // 0 = rounded box, 1 = Apple continuous squircle (0.8125)
};

float sdBox(float2 p, float2 b, float r)
{
    float rr = clamp(r, 0.0, min(b.x, b.y));
    float2 q = abs(p) - b + float2(rr, rr);
    return length(max(q, float2(0.0, 0.0))) + min(max(q.x, q.y), 0.0) - rr;
}

// Apple continuous squircle corner turn (smoothing 0.8125)
float2 squircleTurn(float s, float psi)
{
    float from = 1.5707963 - 0.7853982 * s;
    if (s < 0.001 || psi <= from) return float2(1.0, 0.0);
    float span = 1.5707963 + atan(s) - from;
    float root = sqrt(1.0 + s * s);
    float m1 = s * root * span;
    float s2 = s * s;
    float k1 = s2 * (-0.76417 + s * (0.00658 + s * (1.63745 - 0.77474 * s)));
    float k2 = s2 * (0.29963 + s * (-0.15395 + s * (0.60184 + 0.57503 * s)));
    float u = clamp((psi - from) / max(span, 0.0001), 0.0, 1.0);
    float v = 1.0 - u;
    float bump = u * u * v * v;
    float bumps = 2.0 * u * v * v - 2.0 * u * u * v;
    float at = 1.0 + u * u * ((3.0 - 2.0 * u) * (root - 1.0) + (u - 1.0) * m1) + k1 * bump + k2 * bump * u;
    float slope = u * (6.0 * v * (root - 1.0) + (3.0 * u - 2.0) * m1) + k1 * bumps + k2 * (bumps * u + bump);
    return float2(at, slope / max(span, 0.0001));
}

float sdSquircle(float2 p, float2 b, float r, float much)
{
    float rr = clamp(r, 0.0, min(b.x, b.y));
    float2 q = abs(p) - b + float2(rr, rr);
    float edge = max(q.x, q.y) - rr;
    if (rr < 0.001) return edge;
    float2 s = clamp(b / rr - float2(1.0, 1.0), float2(0.0, 0.0), float2(0.8125 * much, 0.8125 * much));
    float span = length(q);
    if (span < 0.0001 || q.y < -s.y * q.x || q.x < -s.x * q.y) return edge;
    float phi = atan2(q.y, q.x);
    bool top = phi > 0.7853982;
    float2 turn = squircleTurn(top ? s.x : s.y, top ? phi : 1.5707963 - phi);
    float slope = turn.y / max(turn.x, 0.0001);
    return max((span - rr * turn.x) / sqrt(1.0 + slope * slope), edge);
}

float sdShape(float2 p, float2 b, float r)
{
    if (uSquircle > 0.5) return sdSquircle(p, b, r, uSquircle);
    return sdBox(p, b, r);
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

float faceLuma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

float dimF(float k)
{
    return pow(abs(clamp(k, 0.0001, 1.0)), 0.45454545);
}

float3 dim3(float3 k)
{
    return pow(abs(clamp(k, float3(0.0001, 0.0001, 0.0001), float3(1.0, 1.0, 1.0))), float3(0.45454545, 0.45454545, 0.45454545));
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

float bevelHeight(float d, float bevel)
{
    float b = max(bevel, 1.0);
    float t = clamp(-d / b, 0.0001, 1.0);
    float inner = 1.0 - pow(abs(t), 0.7142857);
    return sqrt(max(1.0 - inner * inner, 0.0));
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

float faceHairline(float3 page, float2 n, float dDp, float pxDp, float2 dark)
{
    if (dark.x <= 0.001) return 0.0;
    return faceLine(dDp, 0.85, pxDp) * min(dark.x * lerp(dark.y, 1.0, 1.0 - abs(n.y)) / max(faceLuma(page), 0.35), 0.9);
}

float4 shadeLens(float2 px, float4 uv0, float4 uv1)
{
    float unit = max(uUnit, 1.0);
    float pxDp = 1.0 / unit;
    float2 local = px - uCenter;
    float distPx = sdShape(local, uHalf, uRadius);
    float distDp = distPx / unit;
    float mask = faceCover(distDp, pxDp);

    if (mask <= 0.001)
    {
        float shAlpha = 0.0;
        if (uShOp > 0.001)
        {
            float shDist = sdShape(local - float2(0.0, uShOff), uHalf, uRadius);
            float shSig = max(uShSoft, 1.0);
            float border = min(min(px.x, px.y), min(uSize.x - px.x, uSize.y - px.y));
            float borderFade = smoothstep(0.0, 14.0, border);
            shAlpha = uShOp * (1.0 - faceEdge(shDist / shSig)) * borderFade;
        }
        float hairA = 0.0;
        if (uHairline.x > 0.001 && distDp < 2.5 && distDp > -2.5)
        {
            float e = 0.5 * unit;
            float2 grad = float2(
                sdShape(local + float2(e, 0.0), uHalf, uRadius) - sdShape(local - float2(e, 0.0), uHalf, uRadius),
                sdShape(local + float2(0.0, e), uHalf, uRadius) - sdShape(local - float2(0.0, e), uHalf, uRadius)
            );
            float2 n = dot(grad, grad) > 0.000001 ? normalize(grad) : float2(0.0, -1.0);
            hairA = faceHairline(evalSharp(px, px, uv0), n, distDp, pxDp, uHairline);
        }
        float outA = clamp(shAlpha + hairA * (1.0 - shAlpha), 0.0, 1.0);
        return float4(0.0, 0.0, 0.0, outA);
    }

    float bvl = max(uBevel, 2.0);
    float halfMin = min(uHalf.x, uHalf.y);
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
            sdShape(local + float2(e, 0.0), uHalf, uRadius) - sdShape(local - float2(e, 0.0), uHalf, uRadius),
            sdShape(local + float2(0.0, e), uHalf, uRadius) - sdShape(local - float2(0.0, e), uHalf, uRadius)
        );
        n = dot(grad, grad) > 0.000001 ? normalize(grad) : float2(0.0, -1.0);
    }

    float shAlpha = 0.0;
    float hairA = 0.0;
    if (mask < 0.999)
    {
        if (uShOp > 0.001)
        {
            float shDist = sdShape(local - float2(0.0, uShOff), uHalf, uRadius);
            float shSig = max(uShSoft, 1.0);
            float border = min(min(px.x, px.y), min(uSize.x - px.x, uSize.y - px.y));
            float borderFade = smoothstep(0.0, 14.0, border);
            shAlpha = uShOp * (1.0 - faceEdge(shDist / shSig)) * borderFade;
        }
        if (uHairline.x > 0.001 && distDp < 2.5 && distDp > -2.5)
        {
            hairA = faceHairline(evalSharp(px, px, uv0), n, distDp, pxDp, uHairline);
        }
    }

    bool needBevel = useKitLight
        || (uFrostCover > 0.001)
        || (uSolidTint <= 0.5 && uFaceBend.x <= 0.5);
    float h = 1.0;
    float depth01 = 0.0;
    if (needBevel)
    {
        h = bevelHeight(distPx, bvl);
        depth01 = clamp(1.0 - h, 0.0, 1.0);
    }

    float3 seen;

    if (uSolidTint > 0.5)
    {
        float edgeT = 1.0 - smoothstep(0.0, bvl * 0.35, withinPx);
        seen = lerp(uSurface, uTint, 1.0 - edgeT * 0.2);
    }
    else if (uFaceBend.x > 0.5)
    {
        float pull = halfMin * uFaceBend.y * tabProfile(withinPx, clamp(uFaceBend.x, unit, halfMin));
        float2 at = uCenter + local;
        float2 bentAt = at - n * pull;

        float3 raw;
        if (uFrostMix >= 0.999)
        {
            raw = evalFrost(bentAt, px, uv1);
        }
        else
        {
            float3 colSharp;
            float parted = uFaceBend.z * pull / max(halfMin * uFaceBend.y, 0.001);
            if (parted > 0.001)
            {
                float rC = evalSharp(at - n * pull * (1.0 - parted), px, uv0).r;
                float gC = evalSharp(bentAt, px, uv0).g;
                float bC = evalSharp(at - n * pull * (1.0 + parted), px, uv0).b;
                colSharp = float3(rC, gC, bC);
            }
            else
            {
                colSharp = evalSharp(bentAt, px, uv0);
            }
            if (uFrostMix <= 0.001)
            {
                raw = colSharp;
            }
            else
            {
                raw = lerp(colSharp, evalFrost(bentAt, px, uv1), clamp(uFrostMix, 0.0, 1.0));
            }
        }

        if (uFaceTone.x > 0.0001)
        {
            float luma = faceLuma(raw);
            float most = max(max(raw.r, raw.g), raw.b);
            float chroma = most - min(min(raw.r, raw.g), raw.b);
            float sat = uSaturation * (1.0 - 0.38 * smoothstep(0.12, 0.72, chroma));
            float toneV = uFaceTone.x + luma * (uFaceTone.y - uFaceTone.z * luma);
            seen = clamp(float3(toneV, toneV, toneV) + (raw - float3(luma, luma, luma)) * sat, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
            if (withinDp < 1.0 && uFaceBend.w > 0.5)
            {
                float outerDp = max(16.0, halfMinDp * 0.5) * tabProfile(withinDp, max(16.0, halfMinDp * 0.4));
                seen = lerp(seen, evalFrost(px + n * outerDp * unit, px, uv1), 0.6 * (1.0 - withinDp));
            }
        }
        else
        {
            seen = raw;
        }

        if (uTintMix > 0.001)
        {
            seen = lerp(seen, clamp(uTint * (0.75 + 0.5 * faceLuma(seen)), float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0)), clamp(uTintMix, 0.0, 1.0));
        }

        if (uFrostCover > 0.001)
        {
            seen = lerp(seen, lerp(uFrostCenter, uFrostEdge, pow(abs(max(depth01, 0.0001)), 1.6)), clamp(uFrostCover, 0.0, 1.0));
        }

        if (!useKitLight)
        {
            seen = faceFinish(seen, n, distDp, pxDp, uFaceLight, uFollow);
            if (uFaceBend.w > 0.5)
            {
                bool crisp = uFrostMix <= 0.001;
                float reachDp = min(crisp ? 5.0 : 12.0, 0.6 * halfMinDp);
                if (withinDp < reachDp)
                {
                    float wash = 1.0 - withinDp / max(reachDp, 0.001);
                    float2 edgePx = px - n * distPx;
                    float2 rayPx = n * 60.0 * unit;
                    float3 nearby;
                    float3 edgeCol;
                    if (crisp)
                    {
                        float2 sidePx = float2(-rayPx.y, rayPx.x) * 0.1;
                        nearby = 0.24 * evalSharp(edgePx + rayPx * 0.24 - sidePx, px, uv0)
                               + 0.22 * evalSharp(edgePx + rayPx * 0.40 + sidePx, px, uv0)
                               + 0.20 * evalSharp(edgePx + rayPx * 0.57, px, uv0)
                               + 0.18 * evalSharp(edgePx + rayPx * 0.76 - sidePx, px, uv0)
                               + 0.16 * evalSharp(edgePx + rayPx * 0.98 + sidePx, px, uv0);
                        edgeCol = evalSharp(edgePx, px, uv0);
                    }
                    else
                    {
                        float3 farCol = evalFrost(edgePx + rayPx, px, uv1);
                        nearby = max(
                            0.42 * evalFrost(edgePx + rayPx * 0.33, px, uv1)
                          + 0.34 * evalFrost(edgePx + rayPx * 0.66, px, uv1)
                          + 0.24 * farCol,
                            0.62 * farCol
                        );
                        edgeCol = evalFrost(edgePx, px, uv1);
                    }
                    float hue = max(max(nearby.r, nearby.g), nearby.b) - min(min(nearby.r, nearby.g), nearby.b);
                    if (hue > 0.008)
                    {
                        float3 delta = max(nearby - edgeCol, float3(0.0, 0.0, 0.0));
                        float peak = max(max(delta.r, delta.g), delta.b);
                        if (peak > 0.0001)
                        {
                            float bevelLine = faceLine(-distDp, 1.2, pxDp) / max(mask, 0.0001);
                            float2 off = (local - n * distPx) / max(uHalf, float2(1.0, 1.0));
                            float glint = 1.0 - smoothstep(0.0, 0.75, abs(dot(off, float2(-n.y, n.x))));
                            float gain = crisp ? 0.55 : (1.0 / sqrt(0.05 + peak));
                            seen += (1.0 - seen) * delta * gain * smoothstep(0.008, 0.075, hue)
                                  * (0.3 * wash * wash + (0.66 + 0.2 * glint) * bevelLine);
                        }
                    }
                }
            }
        }
    }
    else
    {
        float edgeL = 1.0 - smoothstep(0.0, bvl * 0.35, withinPx);
        float2 magnified = local / (uMag * h + 1.0);
        float2 refr = -n * uRefract * pow(abs(max(edgeL, 0.0001)), 1.6);
        float disp = uDisp * 0.35;
        float2 baseAt = uCenter + magnified;
        if (disp > 0.005 && edgeL > 0.01)
        {
            float rC = evalSharp(baseAt + refr * (1.0 + disp), px, uv0).r;
            float gC = evalSharp(baseAt + refr, px, uv0).g;
            float bC = evalSharp(baseAt + refr * (1.0 - disp), px, uv0).b;
            seen = float3(rC, gC, bC);
        }
        else
        {
            seen = evalSharp(baseAt + refr, px, uv0);
        }
        if (uFrostMix > 0.001)
        {
            seen = lerp(seen, evalFrost(baseAt + refr, px, uv1), clamp(uFrostMix, 0.0, 1.0));
        }
        if (uTintMix > 0.001)
        {
            seen = lerp(seen, clamp(uTint * (0.75 + 0.5 * faceLuma(seen)), float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0)), clamp(uTintMix, 0.0, 1.0));
        }
        if (uFrostCover > 0.001)
        {
            seen = lerp(seen, lerp(uFrostCenter, uFrostEdge, pow(abs(max(depth01, 0.0001)), 1.6)), clamp(uFrostCover, 0.0, 1.0));
        }
    }

    if (useKitLight)
    {
        float du = max(uHalf.y * 2.0 / 120.0, 0.1);
        float clearF = clamp(1.0 - uFrostCover, 0.0, 1.0);
        float ny = local.y / max(uHalf.y, 1.0);
        float nx = local.x / max(uHalf.x, 1.0);

        float topAmt = ((1.0 - smoothstep(-0.05, 0.75, ny)) * (1.0 - nx * 0.12) * uKitOptics.z * 0.6
                      + (uKitOptics.z > 0.001 ? 0.02 : 0.0)) * clearF;
        seen *= dim3(float3(1.0, 1.0, 1.0) - float3(1.0, 1.0, 0.72) * topAmt);

        float up = clamp(-n.y, 0.0, 1.0);
        float right = clamp(n.x, 0.0, 1.0);
        float left = clamp(-n.x, 0.0, 1.0);
        float down = clamp(n.y, 0.0, 1.0);
        float inner = uKitOptics.y * clearF;
        float innerBand = smoothstep(bvl * -0.19, bvl * -0.024, distPx);
        seen *= dimF(1.0 - innerBand * (up + left * 0.6 + right * 0.3 + down * 0.15) * inner * 2.2);
        float deepBand = smoothstep(bvl * -0.73, bvl * -0.13, distPx);
        seen *= dimF(1.0 - deepBand * left * inner * 2.0);
        float hxRing = (distPx + bvl * 0.45) / max(bvl * 0.26, 1.0);
        float ring = exp(-hxRing * hxRing);
        seen *= dimF(1.0 - ring * (right * 0.9 + up * 0.5 + left * 0.4 + down * 0.3) * inner * 1.5);

        float eh = max(1.25 * du, 0.75);
        float fresnel = 0.0;
        if (withinPx < bvl + eh)
        {
            float2 hGrad = float2(
                bevelHeight(sdShape(local + float2(eh, 0.0), uHalf, uRadius), bvl) - h,
                bevelHeight(sdShape(local + float2(0.0, eh), uHalf, uRadius), bvl) - h
            ) / eh;
            float3 surfN = normalize(float3(-hGrad * 42.0 * du, 1.0));
            fresnel = pow(abs(clamp(1.0 - surfN.z, 0.0001, 1.0)), 6.0);
        }
        float rimW = clamp(du, 1.1, 1.2 * unit);
        float rimLine = 1.0 - smoothstep(0.0, rimW * 1.6, abs(distPx + rimW * 1.8));
        float lyNorm = local.y / max(uHalf.y * 0.5, 1.0);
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
            bounce = lerp(float3(1.0, 1.0, 1.0), sOut / max(sMax, 0.001), smoothstep(0.08, 0.5, sMax) * clearF);
        }
        float3 rimCol = lerp(float3(1.0, 1.0, 1.0), bounce, down * 0.6);
        rimCol = lerp(rimCol, bounce * 0.6, back * 0.85);
        seen += rimCol * (rimLine * rimDir * uKitOptics.x * lerp(0.04, 1.0, clearF) + fresnel * front * 0.02 * clearF);

        seen += float3(1.0, 0.92, 0.86) * smoothstep(0.72, 0.98, depth01) * down * uKitOptics.w * clearF;
    }

    if (uLight.w > 0.001)
    {
        float distL = length(local - uLight.xy);
        float fall = max(1.0 - distL / max(uLight.z, 1.0), 0.0);
        seen = lerp(seen, float3(1.0, 1.0, 1.0), clamp(uLight.w * fall, 0.0, 1.0));
    }

    seen = clamp(seen, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
    float underA = clamp(shAlpha + hairA * (1.0 - shAlpha), 0.0, 1.0);
    float finalA = mask + underA * (1.0 - mask);
    return float4(seen * mask, clamp(finalA, 0.0, 1.0));
}

#ifdef D2D_USE_SDK_HELPERS
D2D_PS_ENTRY(main)
{
    return shadeLens(D2DGetScenePosition().xy, D2DGetInputCoordinate(0), D2DGetInputCoordinate(1));
}
#else
float4 main(
    float4 clipSpaceOutput  : SV_POSITION,
    float4 sceneSpaceOutput : SCENE_POSITION,
    float4 texelSpaceInput0 : TEXCOORD0,
    float4 texelSpaceInput1 : TEXCOORD1
) : SV_TARGET
{
    return shadeLens(sceneSpaceOutput.xy, texelSpaceInput0, texelSpaceInput1);
}
#endif
