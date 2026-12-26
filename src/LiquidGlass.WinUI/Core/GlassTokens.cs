using System;
using System.Collections.Generic;
using System.Numerics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LiquidGlass.WinUI.Core;

/// <summary>Glass surface finish matching Liquid Glass UI's surface provider.</summary>
public enum GlassSurface
{
    Liquid,
    Frosted,
    Hybrid,
    Clear
}

/// <summary>Whether a glass component is transparent clear glass or adopts a solid tint fill color.</summary>
public enum GlassMaterial
{
    Clear,
    Tinted
}

/// <summary>Optical tuning parameters for a glass lens or surface.</summary>
public sealed record GlassOptics(
    float BevelDip = 18f,
    float RefractionDip = 14f,
    float Magnification = 0.08f,
    float Dispersion = 0.22f,
    float BlurPx = 10f,
    float FrostAmount = 0.25f,
    float RimIntensity = 0.55f,
    float InnerShade = 0.10f,
    float TopReflection = 0.30f,
    float Caustic = 0.08f)
{
    // Exact constants ported from liquid-glass-android / glass-surface.tsx & engine.ts
    public static readonly GlassOptics Liquid = new(
        BevelDip: 16f,
        RefractionDip: 15f,
        Magnification: 0.08f,
        Dispersion: 0.12f,
        BlurPx: 0f,
        FrostAmount: 0.0f,
        RimIntensity: 0.55f,
        InnerShade: 0.10f,
        TopReflection: 0.30f,
        Caustic: 0.08f);

    public static readonly GlassOptics Frosted = new(
        BevelDip: 14f,
        RefractionDip: 14f,
        Magnification: 0.0f,
        Dispersion: 0.0f,
        BlurPx: 10f,
        FrostAmount: 1.0f,
        RimIntensity: 0.55f,
        InnerShade: 0.10f,
        TopReflection: 0.30f,
        Caustic: 0.08f);

    public static readonly GlassOptics Hybrid = new(
        BevelDip: 16f,
        RefractionDip: 14f,
        Magnification: 0.0f,
        Dispersion: 0.0f,
        BlurPx: 10f,
        FrostAmount: 1.0f,
        RimIntensity: 0.55f,
        InnerShade: 0.10f,
        TopReflection: 0.30f,
        Caustic: 0.08f);

    public static readonly GlassOptics Clear = new(
        BevelDip: 18f,
        RefractionDip: 18f,
        Magnification: 0.08f,
        Dispersion: 0.22f,
        BlurPx: 0f,
        FrostAmount: 0.0f,
        RimIntensity: 0.55f,
        InnerShade: 0.10f,
        TopReflection: 0.30f,
        Caustic: 0.08f);

    public static readonly GlassOptics LensCapsule = new(
        BevelDip: 14f,
        RefractionDip: 14f,
        Magnification: 0.12f,
        Dispersion: 0.22f,
        BlurPx: 0f,
        FrostAmount: 0.0f,
        RimIntensity: 0.55f,
        InnerShade: 0.10f,
        TopReflection: 0.30f,
        Caustic: 0.08f);

    public static GlassOptics ForSurface(GlassSurface surface) => surface switch
    {
        GlassSurface.Liquid => Liquid,
        GlassSurface.Frosted => Frosted,
        GlassSurface.Hybrid => Hybrid,
        GlassSurface.Clear => Clear,
        _ => Hybrid
    };
}

/// <summary>Palette tokens matching liquid-glass-android &amp; controls/glass/tokens.ts.</summary>
public sealed record GlassPalette(
    bool IsDark,
    Color Surface,
    Color Track,
    Color Accent,
    Color AccentDeep,
    Color FrostCenter,
    Color FrostEdge,
    Color Text,
    Color TextMuted,
    Color Well,
    Color Danger,
    Color Success,
    Color Warning,
    Color Scrim,
    Color ControlSurface)
{
    public static readonly GlassPalette Light = new(
        IsDark: false,
        Surface: GlassColor.FromHex(0xFFFFFF),
        Track: GlassColor.FromHex(0xC6C5C9),
        Accent: GlassColor.FromHex(0x3291FF),
        AccentDeep: GlassColor.FromHex(0x02458F),
        FrostCenter: GlassColor.FromHex(0xF9FAFC),
        FrostEdge: GlassColor.FromHex(0xE2E4E9),
        Text: GlassColor.FromHex(0x1D1D1F),
        TextMuted: GlassColor.FromHex(0x6E6E75),
        Well: Color.FromArgb(14, 0, 0, 0),
        Danger: GlassColor.FromHex(0xFF3B30),
        Success: GlassColor.FromHex(0x34C759),
        Warning: GlassColor.FromHex(0xFF9500),
        Scrim: Color.FromArgb(76, 10, 12, 20),
        ControlSurface: GlassColor.FromHex(0xDEDFE2));

    public static readonly GlassPalette Dark = new(
        IsDark: true,
        Surface: GlassColor.FromHex(0x0B0B0E),
        Track: GlassColor.FromHex(0x34353B),
        Accent: GlassColor.FromHex(0x3291FF),
        AccentDeep: GlassColor.FromHex(0x02458F),
        FrostCenter: GlassColor.FromHex(0x2A2C31),
        FrostEdge: GlassColor.FromHex(0x1C1D21),
        Text: GlassColor.FromHex(0xF5F5F7),
        TextMuted: GlassColor.FromHex(0x8D8D95),
        Well: Color.FromArgb(16, 255, 255, 255),
        Danger: GlassColor.FromHex(0xFF453A),
        Success: GlassColor.FromHex(0x30D158),
        Warning: GlassColor.FromHex(0xFF9F0A),
        Scrim: Color.FromArgb(135, 0, 0, 0),
        ControlSurface: GlassColor.FromHex(0x17181C));
}

/// <summary>
/// Global configuration and capability reporting for Liquid Glass WinUI.
/// Mirrors <c>GlassConfig</c> in liquid-glass-android and respects Windows' system
/// "Show animations in Windows" accessibility setting via <see cref="UISettings"/>.
/// </summary>
public static class GlassConfig
{
    private static readonly List<Action> s_listeners = new();
    private static UISettings? s_uiSettings;
    private static bool s_uiSettingsInitFailed;

    public static GlassSurface DefaultSurface { get; set; } = GlassSurface.Hybrid;
    public static GlassTempo Tempo
    {
        get => GlassSprings.Tempo;
        set => GlassSprings.Tempo = value;
    }
    public static bool IsDark { get; set; }
    public static GlassPalette? PaletteOverride { get; set; }
    public static bool? ReducedMotionOverride { get; set; }

    /// <summary>Default UI font family used by Win2D-drawn labels and counters.</summary>
    public static string FontFamily { get; set; } = "Segoe UI Variable";

    public static GlassPalette Palette => PaletteOverride ?? (IsDark ? GlassPalette.Dark : GlassPalette.Light);

    public static bool SupportsHlsl => GlassShaders.IsHlslAvailable;

    public static string TierLabel => SupportsHlsl
        ? "WinUI 3 · Win2D HLSL Refraction"
        : "WinUI 3 · Win2D Vector Fallback";

    public static bool IsReducedMotion()
    {
        if (ReducedMotionOverride.HasValue)
        {
            return ReducedMotionOverride.Value;
        }

        if (s_uiSettingsInitFailed)
        {
            return false;
        }

        try
        {
            s_uiSettings ??= new UISettings();
            return !s_uiSettings.AnimationsEnabled;
        }
        catch
        {
            s_uiSettingsInitFailed = true;
            return false;
        }
    }

    public static void AddThemeListener(Action listener)
    {
        if (!s_listeners.Contains(listener))
        {
            s_listeners.Add(listener);
        }
    }

    public static void RemoveThemeListener(Action listener)
    {
        s_listeners.Remove(listener);
    }

    public static void NotifyThemeChanged()
    {
        var snapshot = s_listeners.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i]();
        }
    }

    public static void SetTheme(bool dark, GlassSurface? surface = null)
    {
        var targetSurface = surface ?? DefaultSurface;
        bool changed = IsDark != dark || DefaultSurface != targetSurface;
        IsDark = dark;
        DefaultSurface = targetSurface;
        if (changed)
        {
            NotifyThemeChanged();
        }
    }
}

/// <summary>Color math utilities for <see cref="Windows.UI.Color"/>.</summary>
public static class GlassColor
{
    private const float Inv255 = 1f / 255f;

    public static readonly Color Transparent = Color.FromArgb(0, 0, 0, 0);
    public static readonly Color White = Color.FromArgb(255, 255, 255, 255);
    public static readonly Color Black = Color.FromArgb(255, 0, 0, 0);

    public static Color FromHex(uint rgb, byte alpha = 255) => Color.FromArgb(
        alpha,
        (byte)((rgb >> 16) & 0xFF),
        (byte)((rgb >> 8) & 0xFF),
        (byte)(rgb & 0xFF));

    public static Color Blend(Color c1, Color c2, float ratio)
    {
        float t = Math.Clamp(ratio, 0f, 1f);
        byte a = (byte)Math.Clamp((int)(c1.A + (c2.A - c1.A) * t), 0, 255);
        byte r = (byte)Math.Clamp((int)(c1.R + (c2.R - c1.R) * t), 0, 255);
        byte g = (byte)Math.Clamp((int)(c1.G + (c2.G - c1.G) * t), 0, 255);
        byte b = (byte)Math.Clamp((int)(c1.B + (c2.B - c1.B) * t), 0, 255);
        return Color.FromArgb(a, r, g, b);
    }

    public static Color WithAlpha(Color color, float alpha)
    {
        byte a = (byte)Math.Clamp((int)(Math.Clamp(alpha, 0f, 1f) * 255f), 0, 255);
        return Color.FromArgb(a, color.R, color.G, color.B);
    }

    public static Vector3 ToVector3(Color color) => new(color.R * Inv255, color.G * Inv255, color.B * Inv255);

    public static bool IsTransparent(Color color) => color.A == 0;

    public static double Luminance(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
}
