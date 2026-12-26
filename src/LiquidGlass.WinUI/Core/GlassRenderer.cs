using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.UI;

namespace LiquidGlass.WinUI.Core;

public sealed record GlassDrawParams
{
    public float ViewWidth { get; init; }
    public float ViewHeight { get; init; }
    public float CenterX { get; init; }
    public float CenterY { get; init; }
    public float HalfW { get; init; }
    public float HalfH { get; init; }
    public float StretchX { get; init; } = 1f;
    public float StretchY { get; init; } = 1f;
    public float CornerRadius { get; init; }
    public float Dpi { get; init; } = 96f;
    public GlassSurface Surface { get; init; } = GlassConfig.DefaultSurface;
    public GlassMaterial Material { get; init; } = GlassMaterial.Clear;
    public Color TintColor { get; init; } = GlassColor.Transparent;
    public float TintMix { get; init; } = 0f;
    public GlassOptics? Optics { get; init; }
    public GlassPalette? Palette { get; init; }
    public float LightDirX { get; init; } = 0.55f;
    public float LightDirY { get; init; } = -0.83f;
    public float LightMix { get; init; } = 0f;
    public float PointerX { get; init; } = 0f;
    public float PointerY { get; init; } = 0f;
    public float PointerRadius { get; init; } = 120f;
    public float PointerStrength { get; init; } = 0f;
    public float ShadowOffset { get; init; } = 7f;
    public float ShadowSoft { get; init; } = 2.2f;
    public float ShadowOpacity { get; init; } = 0.012f;
    public Color? BackFallbackColor { get; init; }
    public float FrostCover { get; init; } = 0f;
    public Color? FrostCenterColor { get; init; }
    public Color? FrostEdgeColor { get; init; }
    public bool UseControlSurface { get; init; } = false;
    public bool Floating { get; init; } = false;
    public bool Squircle { get; init; } = false;
}

/// <summary>
/// Dual-texture Win2D HLSL liquid-glass lens and metaball renderer with automatic Win2D vector fallback.
/// Uses a per-session <see cref="PixelShaderEffect"/> pool so multiple glass surfaces can be drawn inside
/// a single <see cref="CanvasDrawingSession"/> without property collisions or GPU pipeline flushes.
/// </summary>
public sealed class GlassRenderer : IDisposable
{
    private static readonly Color DarkFallbackBase = Color.FromArgb(255, 34, 36, 42);
    private static HashSet<string>? s_lensKeys;
    private static HashSet<string>? s_metaballKeys;

    private readonly List<PixelShaderEffect> _lensPool = new();
    private readonly List<PixelShaderEffect> _metaballPool = new();
    private readonly CanvasGradientStop[] _fallbackFillStops = new CanvasGradientStop[2];
    private readonly CanvasGradientStop[] _fallbackLightStops = new CanvasGradientStop[2];
    private readonly CanvasGradientStop[] _fallbackRimStops = new CanvasGradientStop[3];
    private WeakReference<CanvasDrawingSession>? _activeSessionRef;
    private CanvasDevice? _lastDevice;
    private int _lensPoolIndex;
    private int _metaballPoolIndex;
    private bool _disposed;

    public bool IsUsingHlsl => GlassShaders.IsHlslAvailable;

    /// <summary>Single-texture convenience overload for self-contained controls (tabs, slider, switch, badge).</summary>
    public void DrawLens(
        CanvasDrawingSession session,
        ICanvasResourceCreator resourceCreator,
        GlassDrawParams p,
        ICanvasImage? localBackdrop)
    {
        GlassBackdropLayout.BackdropPair? pair = localBackdrop != null
            ? GlassBackdropLayout.BackdropPair.FromLocalImage(localBackdrop, isFullScreen: false)
            : null;
        DrawLens(session, resourceCreator, p, pair);
    }

    /// <summary>Dual-texture render matching exact <c>GlassDrawHelper.kt</c> / <c>engine.ts</c> optical constants.</summary>
    public void DrawLens(
        CanvasDrawingSession session,
        ICanvasResourceCreator resourceCreator,
        GlassDrawParams p,
        GlassBackdropLayout.BackdropPair? pair)
    {
        float w = p.ViewWidth;
        float h = p.ViewHeight;
        if (w <= 0f || h <= 0f || p.HalfW <= 0f || p.HalfH <= 0f)
        {
            return;
        }

        if (!_disposed && pair != null && IsUsingHlsl)
        {
            PixelShaderEffect? effect = AcquireLensEffect(session, resourceCreator);
            if (effect != null)
            {
                float dpiScale = Math.Max(p.Dpi / 96f, 1f);
                GlassPalette palette = p.Palette ?? GlassConfig.Palette;
                GlassOptics optics = p.Optics ?? GlassOptics.ForSurface(p.Surface);
                bool isDark = palette.IsDark;
                bool isClear = p.Surface == GlassSurface.Clear;
                bool isHybrid = p.Surface == GlassSurface.Hybrid;
                bool isLiquid = p.Surface == GlassSurface.Liquid;
                bool isSolidTint = p.Material == GlassMaterial.Tinted && !GlassColor.IsTransparent(p.TintColor);

                // Apply stretch directly to half-size so local coordinates stay 1:1
                float scaledHalfW = Math.Max(p.HalfW * p.StretchX, 1f);
                float scaledHalfH = Math.Max(p.HalfH * p.StretchY, 1f);
                float minStretch = Math.Max(Math.Min(p.StretchX, p.StretchY), 0.05f);
                float scaledRadius = Math.Min(p.CornerRadius * minStretch, Math.Min(scaledHalfW, scaledHalfH));
                float shorterDip = Math.Max(1f, Math.Min(scaledHalfW, scaledHalfH) * 2f);

                // Exact constants from GlassDrawHelper.kt / glass-surface.tsx
                float lift = (isClear || isLiquid) ? 0f : (isDark ? 30f / 255f : 128f / 255f);
                float gain = (isClear || isLiquid)
                    ? 1f
                    : (isHybrid && isDark) ? 0.62f : isDark ? 0.83f : 0.55f;
                float curve = (isClear || isLiquid)
                    ? 0f
                    : (isHybrid && isDark) ? 0.34f : isDark ? 0.405f : 0.06f;
                float sat = (isClear || isLiquid) ? 1f : (isDark ? 1.3f : 1.2f);
                float baseShine = isClear
                    ? (isDark ? 0.22f : 0.165f)
                    : (isDark ? 0.275f : 0.198f);
                float shine = (isHybrid && !isDark) ? baseShine * 1.5f : baseShine;
                float sheen = isDark ? 0.0825f : 0.099f;
                float hairA = (isSolidTint || isLiquid || (isHybrid && isDark))
                    ? 0.0f
                    : isClear ? 0.34f : (isDark ? 0.46f : 0.38f);
                float hairCap = isDark ? 0.0f : 0.3f;

                // Exact follow encoding:
                // < -0.5 => kitLight (-1 - lightMix) for LIQUID, TINTED, and Dark HYBRID
                // >= 0   => faceFinish lean (HYBRID light leans with pointer, FROSTED/CLEAR stay overhead 0)
                float lightMix = Math.Clamp(p.LightMix, 0f, 1f);
                float follow = (isSolidTint || isLiquid || (isHybrid && isDark))
                    ? (-1.0f - lightMix)
                    : (isHybrid && !isDark) ? lightMix : 0.0f;

                // Exact faceOf bend parameters (only full-screen backdrop glasses use faceGlass)
                bool useFace = !isLiquid && !isSolidTint && pair.IsFullScreen;
                float faceBezelPx = useFace
                    ? Math.Min(20f, shorterDip * (isClear ? 0.28f : 0.25f)) * dpiScale
                    : 0f;
                float facePullShare = useFace
                    ? Math.Min(isClear ? 0.48f : 0.72f, 120f / shorterDip)
                    : 0f;
                float faceSplit = isClear ? 0.20f : 0f;
                float spillEnable = pair.IsFullScreen ? 1f : 0f;

                float frostMix = (isClear || isLiquid)
                    ? 0f
                    : isHybrid ? 1f : Math.Clamp(optics.FrostAmount, 0f, 1f);

                Color fallbackColor = p.BackFallbackColor
                    ?? (p.UseControlSurface ? palette.ControlSurface : palette.Surface);
                Color effectiveTintColor = !GlassColor.IsTransparent(p.TintColor) ? p.TintColor : palette.Accent;
                Color fcColor = p.FrostCenterColor ?? palette.FrostCenter;
                Color feColor = p.FrostEdgeColor ?? palette.FrostEdge;

                float effectiveTintMix = isSolidTint ? 0f : Math.Clamp(p.TintMix, 0f, 1f);
                float lightLen = Math.Max(MathF.Sqrt(p.LightDirX * p.LightDirX + p.LightDirY * p.LightDirY), 0.001f);

                float shOffDip = p.Floating ? 8f : p.ShadowOffset;
                float shSoftDip = p.Floating ? 24f : p.ShadowSoft;
                float shOp = p.Floating
                    ? (isDark ? 0.18f : 0.12f)
                    : Math.Clamp(p.ShadowOpacity, 0f, 0.35f);

                effect.Source1 = pair.SharpImage;
                effect.Source2 = pair.FrostImage;
                float maxHalfPx = MathF.Max(scaledHalfW, scaledHalfH) * dpiScale;
                float magShiftPx = optics.Magnification > 0f
                    ? maxHalfPx * (optics.Magnification / (1f + optics.Magnification))
                    : 0f;
                float refrShiftPx = optics.RefractionDip * dpiScale * (1f + optics.Dispersion * 0.35f);
                float spillPx = pair.IsFullScreen ? 84f * dpiScale : 0f;
                float requiredOffsetPx = MathF.Max(MathF.Max(96f * dpiScale, spillPx), magShiftPx + refrShiftPx + 16f * dpiScale);
                int maxOffset = Math.Clamp((int)Math.Ceiling(requiredOffsetPx), 1, 2048);
                if (effect.MaxSamplerOffset != maxOffset)
                {
                    effect.MaxSamplerOffset = maxOffset;
                }

                HashSet<string> keys = Volatile.Read(ref s_lensKeys)!;
                SetProp(effect, keys, "uSize", new Vector2(w * dpiScale, h * dpiScale));
                SetProp(effect, keys, "uCenter", new Vector2(p.CenterX * dpiScale, p.CenterY * dpiScale));
                SetProp(effect, keys, "uHalf", new Vector2(scaledHalfW * dpiScale, scaledHalfH * dpiScale));
                SetProp(effect, keys, "uRadius", scaledRadius * dpiScale);
                SetProp(effect, keys, "uUnit", dpiScale);
                SetProp(effect, keys, "uBevel", Math.Max(optics.BevelDip * dpiScale, 4f));
                SetProp(effect, keys, "uRefract", optics.RefractionDip * dpiScale);
                SetProp(effect, keys, "uMag", optics.Magnification);
                SetProp(effect, keys, "uDisp", optics.Dispersion);
                SetProp(effect, keys, "uSurface", GlassColor.ToVector3(fallbackColor));
                SetProp(effect, keys, "uFrostMix", frostMix);
                SetProp(effect, keys, "uFaceTone", new Vector3(lift, gain, curve));
                SetProp(effect, keys, "uSaturation", sat);
                SetProp(effect, keys, "uFaceLight", new Vector2(shine, sheen));
                SetProp(effect, keys, "uHairline", new Vector2(hairA, hairCap));
                SetProp(effect, keys, "uFollow", follow);
                SetProp(effect, keys, "uLightDir", new Vector2(p.LightDirX / lightLen, p.LightDirY / lightLen));
                SetProp(effect, keys, "uTint", GlassColor.ToVector3(effectiveTintColor));
                SetProp(effect, keys, "uTintMix", effectiveTintMix);
                SetProp(effect, keys, "uSolidTint", isSolidTint ? 1f : 0f);
                SetProp(
                    effect,
                    keys,
                    "uLight",
                    new Vector4(
                        p.PointerX * dpiScale,
                        p.PointerY * dpiScale,
                        Math.Max(p.PointerRadius * dpiScale, 16f),
                        Math.Clamp(p.PointerStrength, 0f, 1f)));
                SetProp(effect, keys, "uShSoft", Math.Max(shSoftDip * dpiScale, 1f));
                SetProp(effect, keys, "uShOff", shOffDip * dpiScale);
                SetProp(effect, keys, "uShOp", shOp);
                SetProp(effect, keys, "uFaceBend", new Vector4(faceBezelPx, facePullShare, faceSplit, spillEnable));
                SetProp(effect, keys, "uKitOptics", new Vector4(optics.RimIntensity, optics.InnerShade, optics.TopReflection, optics.Caustic));
                SetProp(effect, keys, "uFrostCenter", GlassColor.ToVector3(fcColor));
                SetProp(effect, keys, "uFrostEdge", GlassColor.ToVector3(feColor));
                SetProp(effect, keys, "uFrostCover", Math.Clamp(p.FrostCover, 0f, 1f));
                SetProp(effect, keys, "uSquircle", p.Squircle ? 1f : 0f);

                float marginDip = shOp > 0.001f
                    ? (Math.Max(shSoftDip, 1f) * 3.4f + MathF.Abs(shOffDip) + 4f)
                    : 4f;
                float dlDip = Math.Max(0f, p.CenterX - scaledHalfW - marginDip);
                float dtDip = Math.Max(0f, p.CenterY - scaledHalfH - marginDip);
                float drDip = Math.Min(w, p.CenterX + scaledHalfW + marginDip);
                float dbDip = Math.Min(h, p.CenterY + scaledHalfH + marginDip);
                if (drDip > dlDip && dbDip > dtDip)
                {
                    var rect = new Rect(dlDip, dtDip, drDip - dlDip, dbDip - dtDip);
                    session.DrawImage(effect, rect, rect);
                }
                return;
            }
        }

        DrawFallbackLens(session, resourceCreator, p);
    }

    /// <summary>Single-texture overload for <see cref="DrawMetaball"/>.</summary>
    public void DrawMetaball(
        CanvasDrawingSession session,
        ICanvasResourceCreator resourceCreator,
        float viewW,
        float viewH,
        float bodyCx,
        float bodyCy,
        float bodyHx,
        float bodyHy,
        float bodyR,
        Vector4 drop1,
        Vector4 drop2,
        Vector4 drop3,
        float smoothDip,
        float dpi,
        GlassSurface surface,
        Color tintColor,
        float tintMix,
        float pointerX,
        float pointerY,
        float pointerStrength,
        ICanvasImage? localBackdrop)
    {
        GlassBackdropLayout.BackdropPair? pair = localBackdrop != null
            ? GlassBackdropLayout.BackdropPair.FromLocalImage(localBackdrop, isFullScreen: false)
            : null;
        DrawMetaball(
            session,
            resourceCreator,
            viewW,
            viewH,
            bodyCx,
            bodyCy,
            bodyHx,
            bodyHy,
            bodyR,
            drop1,
            drop2,
            drop3,
            smoothDip,
            dpi,
            surface,
            tintColor,
            tintMix,
            pointerX,
            pointerY,
            pointerStrength,
            pair);
    }

    /// <summary>Dual-texture smooth-min metaball renderer matching <c>GlassDrawHelper.kt</c>.</summary>
    public void DrawMetaball(
        CanvasDrawingSession session,
        ICanvasResourceCreator resourceCreator,
        float viewW,
        float viewH,
        float bodyCx,
        float bodyCy,
        float bodyHx,
        float bodyHy,
        float bodyR,
        Vector4 drop1,
        Vector4 drop2,
        Vector4 drop3,
        float smoothDip,
        float dpi,
        GlassSurface surface,
        Color tintColor,
        float tintMix,
        float pointerX,
        float pointerY,
        float pointerStrength,
        GlassBackdropLayout.BackdropPair? pair)
    {
        if (viewW <= 0f || viewH <= 0f || bodyHx <= 0f || bodyHy <= 0f)
        {
            return;
        }

        float dpiScale = Math.Max(dpi / 96f, 1f);
        GlassPalette palette = GlassConfig.Palette;
        GlassOptics optics = GlassOptics.ForSurface(surface);
        bool isDark = palette.IsDark;
        bool isClear = surface == GlassSurface.Clear;
        bool isHybrid = surface == GlassSurface.Hybrid;
        bool isLiquid = surface == GlassSurface.Liquid;
        bool isSolidTint = !GlassColor.IsTransparent(tintColor) && tintMix >= 0.72f;

        if (!_disposed && pair != null && IsUsingHlsl)
        {
            PixelShaderEffect? effect = AcquireMetaballEffect(session, resourceCreator);
            if (effect != null)
            {
                float shorterDip = Math.Max(1f, Math.Min(bodyHx, bodyHy) * 2f);
                float panelT = Math.Clamp((shorterDip - 64f) / 96f, 0f, 1f);

                float lift = (isClear || isLiquid) ? 0f : (isDark ? 30f / 255f : 128f / 255f);
                float gain = (isClear || isLiquid)
                    ? 1f
                    : (isHybrid && isDark) ? 0.62f : isDark ? 0.83f : 0.55f;
                float curve = (isClear || isLiquid)
                    ? 0f
                    : (isHybrid && isDark) ? 0.34f : isDark ? 0.405f : 0.06f;
                float sat = (isClear || isLiquid) ? 1f : (isDark ? 1.3f : 1.2f);
                float baseShine = isClear
                    ? (isDark ? 0.22f : 0.165f)
                    : (isDark ? 0.275f : 0.198f);
                float shine = (isHybrid && !isDark) ? baseShine * 1.5f : baseShine;
                float sheen = isDark ? 0.0825f : 0.099f;
                float hairA = (isSolidTint || isLiquid || (isHybrid && isDark))
                    ? 0.0f
                    : isClear ? 0.34f : (isDark ? 0.46f : 0.38f);
                float hairCap = isDark ? 0.0f : 0.3f;

                float dxL = pointerX - bodyCx;
                float dyL = pointerY - bodyCy;
                float lenL = MathF.Sqrt(dxL * dxL + dyL * dyL);
                float ldx = (pointerStrength > 0.01f && lenL > 2f) ? dxL / lenL : 0.55f;
                float ldy = (pointerStrength > 0.01f && lenL > 2f) ? dyL / lenL : -0.83f;
                float activeMix = pointerStrength > 0.01f ? Math.Clamp(pointerStrength / 0.25f, 0f, 1f) : 0f;
                float follow = (isSolidTint || isLiquid || (isHybrid && isDark))
                    ? (-1.0f - activeMix)
                    : (isHybrid && !isDark) ? activeMix : 0.0f;

                bool useFace = !isLiquid && !isSolidTint && pair.IsFullScreen;
                float faceBezelPx = useFace
                    ? Math.Min(20f, shorterDip * (isClear ? 0.28f : 0.25f)) * dpiScale
                    : 0f;
                float facePullShare = useFace
                    ? Math.Min(isClear ? 0.48f : 0.72f, 120f / shorterDip)
                    : 0f;
                float faceSplit = isClear ? 0.20f : 0f;
                float spillEnable = pair.IsFullScreen ? 1f : 0f;

                float frostMix = (isClear || isLiquid)
                    ? 0f
                    : isHybrid ? 1f : Math.Clamp(optics.FrostAmount, 0f, 1f);

                float shOffDip = GlassMath.Lerp(7f, 8f, panelT);
                float shSoftDip = GlassMath.Lerp(2.2f, 12f, panelT);
                float shOp = GlassMath.Lerp(isDark ? 0.06f : 0.012f, isDark ? 0.14f : 0.06f, panelT);

                Color effectiveTintColor = !GlassColor.IsTransparent(tintColor) ? tintColor : palette.Accent;
                float lightRadiusDip = Math.Clamp(
                    Math.Max(bodyHx, bodyHy) * 2f * GlassLightSpec.SizeRatio,
                    GlassLightSpec.SizeMinDip,
                    GlassLightSpec.SizeMaxDip);

                effect.Source1 = pair.SharpImage;
                effect.Source2 = pair.FrostImage;
                float refrShiftPx = optics.RefractionDip * dpiScale * (1f + optics.Dispersion * 0.35f);
                float spillPx = pair.IsFullScreen ? 84f * dpiScale : 0f;
                float requiredOffsetPx = MathF.Max(MathF.Max(96f * dpiScale, spillPx), refrShiftPx + 36f * dpiScale);
                int maxOffset = Math.Clamp((int)Math.Ceiling(requiredOffsetPx), 1, 2048);
                if (effect.MaxSamplerOffset != maxOffset)
                {
                    effect.MaxSamplerOffset = maxOffset;
                }

                HashSet<string> keys = Volatile.Read(ref s_metaballKeys)!;
                SetProp(effect, keys, "uSize", new Vector2(viewW * dpiScale, viewH * dpiScale));
                SetProp(effect, keys, "uUnit", dpiScale);
                SetProp(effect, keys, "uBody", new Vector4(bodyCx * dpiScale, bodyCy * dpiScale, bodyHx * dpiScale, bodyHy * dpiScale));
                SetProp(effect, keys, "uBodyR", bodyR * dpiScale);
                SetProp(effect, keys, "uDrop1", drop1 * dpiScale);
                SetProp(effect, keys, "uDrop2", drop2 * dpiScale);
                SetProp(effect, keys, "uDrop3", drop3 * dpiScale);
                SetProp(effect, keys, "uSmooth", smoothDip * dpiScale);
                SetProp(effect, keys, "uBevel", Math.Max(optics.BevelDip * dpiScale, 4f));
                SetProp(effect, keys, "uRefract", optics.RefractionDip * dpiScale);
                SetProp(effect, keys, "uDisp", optics.Dispersion);
                SetProp(effect, keys, "uSurface", GlassColor.ToVector3(palette.Surface));
                SetProp(effect, keys, "uFrostMix", frostMix);
                SetProp(effect, keys, "uFaceTone", new Vector3(lift, gain, curve));
                SetProp(effect, keys, "uSaturation", sat);
                SetProp(effect, keys, "uFaceLight", new Vector2(shine, sheen));
                SetProp(effect, keys, "uHairline", new Vector2(hairA, hairCap));
                SetProp(effect, keys, "uFollow", follow);
                SetProp(effect, keys, "uTint", GlassColor.ToVector3(effectiveTintColor));
                SetProp(effect, keys, "uTintMix", isSolidTint ? 0f : Math.Clamp(tintMix, 0f, 1f));
                SetProp(effect, keys, "uSolidTint", isSolidTint ? 1f : 0f);
                SetProp(effect, keys, "uLightDir", new Vector2(ldx, ldy));
                SetProp(
                    effect,
                    keys,
                    "uLight",
                    new Vector4(
                        pointerX * dpiScale,
                        pointerY * dpiScale,
                        lightRadiusDip * dpiScale,
                        Math.Clamp(pointerStrength, 0f, 1f)));
                SetProp(effect, keys, "uShOff", shOffDip * dpiScale);
                SetProp(effect, keys, "uShSoft", Math.Max(shSoftDip * dpiScale, 1f));
                SetProp(effect, keys, "uShOp", shOp);
                SetProp(effect, keys, "uFaceBend", new Vector4(faceBezelPx, facePullShare, faceSplit, spillEnable));
                SetProp(effect, keys, "uKitOptics", new Vector4(optics.RimIntensity, optics.InnerShade, optics.TopReflection, optics.Caustic));

                float marginDip = shOp > 0.001f
                    ? (Math.Max(shSoftDip, 1f) * 3.4f + MathF.Abs(shOffDip) + 4f)
                    : 4f;
                float minX = bodyCx - bodyHx;
                float minY = bodyCy - bodyHy;
                float maxX = bodyCx + bodyHx;
                float maxY = bodyCy + bodyHy;
                if (drop1.Z > 0.5f && drop1.W > 0.5f)
                {
                    minX = Math.Min(minX, drop1.X - drop1.Z);
                    minY = Math.Min(minY, drop1.Y - drop1.W);
                    maxX = Math.Max(maxX, drop1.X + drop1.Z);
                    maxY = Math.Max(maxY, drop1.Y + drop1.W);
                }
                if (drop2.Z > 0.5f && drop2.W > 0.5f)
                {
                    minX = Math.Min(minX, drop2.X - drop2.Z);
                    minY = Math.Min(minY, drop2.Y - drop2.W);
                    maxX = Math.Max(maxX, drop2.X + drop2.Z);
                    maxY = Math.Max(maxY, drop2.Y + drop2.W);
                }
                if (drop3.Z > 0.5f && drop3.W > 0.5f)
                {
                    minX = Math.Min(minX, drop3.X - drop3.Z);
                    minY = Math.Min(minY, drop3.Y - drop3.W);
                    maxX = Math.Max(maxX, drop3.X + drop3.Z);
                    maxY = Math.Max(maxY, drop3.Y + drop3.W);
                }

                float padDip = smoothDip * 0.5f + marginDip;
                float dlDip = Math.Max(0f, minX - padDip);
                float dtDip = Math.Max(0f, minY - padDip);
                float drDip = Math.Min(viewW, maxX + padDip);
                float dbDip = Math.Min(viewH, maxY + padDip);
                if (drDip > dlDip && dbDip > dtDip)
                {
                    var rect = new Rect(dlDip, dtDip, drDip - dlDip, dbDip - dtDip);
                    session.DrawImage(effect, rect, rect);
                }
                return;
            }
        }

        // Vector capsule fallback when HLSL effect or backdrop pair is unavailable
        void DrawCapsule(float cx, float cy, float hx, float hy, float r)
        {
            if (hx <= 0.5f || hy <= 0.5f) return;
            DrawFallbackLens(
                session,
                resourceCreator,
                new GlassDrawParams
                {
                    ViewWidth = viewW,
                    ViewHeight = viewH,
                    CenterX = cx,
                    CenterY = cy,
                    HalfW = hx,
                    HalfH = hy,
                    CornerRadius = r,
                    Dpi = dpi,
                    Surface = surface,
                    Material = isSolidTint ? GlassMaterial.Tinted : GlassMaterial.Clear,
                    TintColor = tintColor,
                    TintMix = tintMix,
                    Palette = palette,
                    ShadowOffset = 5f,
                    ShadowSoft = 6f,
                    ShadowOpacity = palette.IsDark ? 0.14f : 0.035f
                });
        }

        DrawCapsule(bodyCx, bodyCy, bodyHx, bodyHy, bodyR);
        if (drop1.Z > 1f && drop1.W > 1f) DrawCapsule(drop1.X, drop1.Y, drop1.Z, drop1.W, Math.Min(drop1.Z, drop1.W));
        if (drop2.Z > 1f && drop2.W > 1f) DrawCapsule(drop2.X, drop2.Y, drop2.Z, drop2.W, Math.Min(drop2.Z, drop2.W));
        if (drop3.Z > 1f && drop3.W > 1f) DrawCapsule(drop3.X, drop3.Y, drop3.Z, drop3.W, Math.Min(drop3.Z, drop3.W));
    }

    private void DrawFallbackLens(
        CanvasDrawingSession session,
        ICanvasResourceCreator resourceCreator,
        GlassDrawParams p)
    {
        float hw = p.HalfW * p.StretchX;
        float hh = p.HalfH * p.StretchY;
        if (hw <= 0.5f || hh <= 0.5f)
        {
            return;
        }

        float r = Math.Min(p.CornerRadius * Math.Min(p.StretchX, p.StretchY), Math.Min(hw, hh));
        float left = p.CenterX - hw;
        float top = p.CenterY - hh;
        float width = hw * 2f;
        float height = hh * 2f;
        GlassPalette palette = p.Palette ?? GlassConfig.Palette;

        // Soft multi-ring ambient drop shadow
        if (p.ShadowOpacity > 0.004f)
        {
            float offY = Math.Min(p.ShadowOffset * 0.45f, 8f);
            float spread = Math.Clamp(p.ShadowSoft * 0.35f, 1.5f, 8f);
            float baseA = Math.Min(p.ShadowOpacity * 0.45f, 0.14f);
            for (int ring = 2; ring >= 0; ring--)
            {
                float expand = spread * (ring + 1) / 3f;
                float alpha = baseA * ((3 - ring) / 6f);
                float shR = r + expand * 0.4f;
                session.FillRoundedRectangle(
                    left - expand * 0.5f,
                    top + offY - expand * 0.25f,
                    width + expand,
                    height + expand,
                    shR,
                    shR,
                    GlassColor.WithAlpha(GlassColor.Black, alpha));
            }
        }

        Color baseFill;
        if (p.FrostCover > 0.5f)
        {
            baseFill = p.FrostCenterColor ?? palette.FrostCenter;
        }
        else if (p.Material == GlassMaterial.Tinted && !GlassColor.IsTransparent(p.TintColor))
        {
            baseFill = p.TintColor;
        }
        else if (p.TintMix > 0.01f && !GlassColor.IsTransparent(p.TintColor))
        {
            baseFill = GlassColor.Blend(
                GlassColor.WithAlpha(palette.IsDark ? DarkFallbackBase : GlassColor.White, palette.IsDark ? 0.76f : 0.78f),
                GlassColor.WithAlpha(p.TintColor, 0.88f),
                p.TintMix);
        }
        else
        {
            float a = p.Surface switch
            {
                GlassSurface.Clear => palette.IsDark ? 0.28f : 0.46f,
                GlassSurface.Liquid => palette.IsDark ? 0.36f : 0.58f,
                GlassSurface.Hybrid => palette.IsDark ? 0.68f : 0.78f,
                GlassSurface.Frosted => palette.IsDark ? 0.74f : 0.84f,
                _ => palette.IsDark ? 0.68f : 0.78f
            };
            baseFill = GlassColor.WithAlpha(palette.IsDark ? DarkFallbackBase : GlassColor.White, a);
        }

        _fallbackFillStops[0] = new CanvasGradientStop
        {
            Position = 0f,
            Color = GlassColor.Blend(baseFill, GlassColor.White, palette.IsDark ? 0.08f : 0.20f)
        };
        _fallbackFillStops[1] = new CanvasGradientStop
        {
            Position = 1f,
            Color = baseFill
        };
        using (var fillBrush = new CanvasLinearGradientBrush(resourceCreator, _fallbackFillStops))
        {
            fillBrush.StartPoint = new Vector2(left, top);
            fillBrush.EndPoint = new Vector2(left, top + height);
            session.FillRoundedRectangle(left, top, width, height, r, r, fillBrush);
        }

        if (p.PointerStrength > 0.01f)
        {
            _fallbackLightStops[0] = new CanvasGradientStop
            {
                Position = 0f,
                Color = GlassColor.WithAlpha(GlassColor.White, Math.Min(p.PointerStrength * 0.45f, 0.35f))
            };
            _fallbackLightStops[1] = new CanvasGradientStop
            {
                Position = 1f,
                Color = GlassColor.Transparent
            };
            float rad = Math.Max(p.PointerRadius, 24f);
            using var radialBrush = new CanvasRadialGradientBrush(resourceCreator, _fallbackLightStops);
            radialBrush.Center = new Vector2(p.CenterX + p.PointerX, p.CenterY + p.PointerY);
            radialBrush.RadiusX = rad;
            radialBrush.RadiusY = rad;
            session.FillRoundedRectangle(left, top, width, height, r, r, radialBrush);
        }

        // 1) Crisp top-specular rim sheen
        const float strokeW = 1.0f;
        const float inset = strokeW * 0.5f;
        float innerW = Math.Max(0f, width - strokeW);
        float innerH = Math.Max(0f, height - strokeW);
        float innerR = Math.Max(0f, r - inset);
        _fallbackRimStops[0] = new CanvasGradientStop
        {
            Position = 0f,
            Color = GlassColor.WithAlpha(GlassColor.White, palette.IsDark ? 0.28f : 0.55f)
        };
        _fallbackRimStops[1] = new CanvasGradientStop
        {
            Position = 0.48f,
            Color = GlassColor.WithAlpha(GlassColor.White, palette.IsDark ? 0.05f : 0.08f)
        };
        _fallbackRimStops[2] = new CanvasGradientStop
        {
            Position = 1f,
            Color = GlassColor.WithAlpha(GlassColor.White, palette.IsDark ? 0.14f : 0.24f)
        };
        using (var rimBrush = new CanvasLinearGradientBrush(resourceCreator, _fallbackRimStops))
        {
            rimBrush.StartPoint = new Vector2(left + inset, top + inset);
            rimBrush.EndPoint = new Vector2(left + inset, top + inset + innerH);
            session.DrawRoundedRectangle(left + inset, top + inset, innerW, innerH, innerR, innerR, rimBrush, strokeW);
        }

        // 2) Subtle outer dark hairline (matches faceHairline in light mode)
        if (!palette.IsDark && p.Material != GlassMaterial.Tinted)
        {
            session.DrawRoundedRectangle(
                left,
                top,
                width,
                height,
                r,
                r,
                GlassColor.WithAlpha(GlassColor.Black, 0.09f),
                0.85f);
        }
    }

    private void SyncSessionAndDevice(CanvasDrawingSession session, ICanvasResourceCreator resourceCreator)
    {
        CanvasDevice device = resourceCreator.Device;
        if (_lastDevice != null && !ReferenceEquals(_lastDevice, device))
        {
            ClearPools();
        }
        _lastDevice = device;

        if (_activeSessionRef == null || !_activeSessionRef.TryGetTarget(out CanvasDrawingSession? active) || !ReferenceEquals(active, session))
        {
            if (_activeSessionRef == null)
            {
                _activeSessionRef = new WeakReference<CanvasDrawingSession>(session);
            }
            else
            {
                _activeSessionRef.SetTarget(session);
            }
            _lensPoolIndex = 0;
            _metaballPoolIndex = 0;
        }
    }

    private PixelShaderEffect? AcquireLensEffect(CanvasDrawingSession session, ICanvasResourceCreator resourceCreator)
    {
        SyncSessionAndDevice(session, resourceCreator);
        if (_lensPoolIndex < _lensPool.Count)
        {
            return _lensPool[_lensPoolIndex++];
        }

        PixelShaderEffect? created = GlassShaders.CreateLensEffect();
        if (created == null)
        {
            return null;
        }

        created.Source1Mapping = SamplerCoordinateMapping.Offset;
        created.Source2Mapping = SamplerCoordinateMapping.Offset;
        if (Volatile.Read(ref s_lensKeys) == null)
        {
            var keys = new HashSet<string>(created.Properties.Keys, StringComparer.Ordinal);
            Interlocked.CompareExchange(ref s_lensKeys, keys, null);
        }

        _lensPool.Add(created);
        _lensPoolIndex++;
        return created;
    }

    private PixelShaderEffect? AcquireMetaballEffect(CanvasDrawingSession session, ICanvasResourceCreator resourceCreator)
    {
        SyncSessionAndDevice(session, resourceCreator);
        if (_metaballPoolIndex < _metaballPool.Count)
        {
            return _metaballPool[_metaballPoolIndex++];
        }

        PixelShaderEffect? created = GlassShaders.CreateMetaballEffect();
        if (created == null)
        {
            return null;
        }

        created.Source1Mapping = SamplerCoordinateMapping.Offset;
        created.Source2Mapping = SamplerCoordinateMapping.Offset;
        if (Volatile.Read(ref s_metaballKeys) == null)
        {
            var keys = new HashSet<string>(created.Properties.Keys, StringComparer.Ordinal);
            Interlocked.CompareExchange(ref s_metaballKeys, keys, null);
        }

        _metaballPool.Add(created);
        _metaballPoolIndex++;
        return created;
    }

    private static void SetProp(PixelShaderEffect effect, HashSet<string> validKeys, string name, object value)
    {
        if (validKeys.Contains(name))
        {
            effect.Properties[name] = value;
        }
    }

    private void ClearPools()
    {
        for (int i = 0; i < _lensPool.Count; i++)
        {
            _lensPool[i].Dispose();
        }
        _lensPool.Clear();

        for (int i = 0; i < _metaballPool.Count; i++)
        {
            _metaballPool[i].Dispose();
        }
        _metaballPool.Clear();

        _lensPoolIndex = 0;
        _metaballPoolIndex = 0;
        _activeSessionRef = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearPools();
        _lastDevice = null;
    }
}
