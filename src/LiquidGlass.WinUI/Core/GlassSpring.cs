using System;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Analytic damped harmonic oscillator parameters ported directly from liquid-glass-android / physics.ts.
/// <c>Omega</c> controls angular frequency (speed), <c>Zeta</c> controls damping ratio:
/// <list type="bullet">
///   <item><c>Zeta &lt; 1</c>: underdamped (bouncy overshoot)</item>
///   <item><c>Zeta == 1</c>: critically damped (fast settle, no overshoot)</item>
/// </list>
/// </summary>
public readonly record struct SpringParams(float Omega, float Zeta);

/// <summary>Mutable scalar spring state (<c>X</c> position, <c>V</c> velocity).</summary>
public sealed class SpringState
{
    public float X;
    public float V;

    public SpringState(float x = 0f, float v = 0f)
    {
        X = x;
        V = v;
    }

    public void Snap(float value)
    {
        X = value;
        V = 0f;
    }

    /// <summary>
    /// Advances this spring toward <paramref name="target"/> by <paramref name="dt"/> seconds (clamped for stability).
    /// Returns <see langword="true"/> if still moving (caller should schedule another frame).
    /// </summary>
    public bool Step(float target, SpringParams parameters, float dt, bool reducedMotion = false)
    {
        if (reducedMotion)
        {
            X = target;
            V = 0f;
            return false;
        }

        float clampedDt = Math.Clamp(dt, 0f, 1f / 30f);
        if (clampedDt <= 0f)
        {
            return !IsSettled(target);
        }

        float tempoScale = GlassConfig.Tempo == GlassTempo.Quick ? 1.25f : 1f;
        float omega = parameters.Omega * tempoScale;
        float zeta = parameters.Zeta;
        float d = X - target;

        if (zeta > 0.9995f)
        {
            float b = V + omega * d;
            float e = (float)Math.Exp(-omega * clampedDt);
            X = target + (d + b * clampedDt) * e;
            V = (V - omega * b * clampedDt) * e;
        }
        else
        {
            float wd = omega * (float)Math.Sqrt(1.0 - zeta * zeta);
            float b = (V + zeta * omega * d) / wd;
            float e = (float)Math.Exp(-zeta * omega * clampedDt);
            float cosW = (float)Math.Cos(wd * clampedDt);
            float sinW = (float)Math.Sin(wd * clampedDt);
            float nx = (d * cosW + b * sinW) * e;
            X = target + nx;
            V = e * wd * (b * cosW - d * sinW) - zeta * omega * nx;
        }

        if (IsSettled(target))
        {
            X = target;
            V = 0f;
            return false;
        }

        return true;
    }

    public bool IsSettled(float target)
    {
        float scale = Math.Max(1f, Math.Abs(target));
        return Math.Abs(X - target) < 5e-4f * scale && Math.Abs(V) < 0.005f * scale;
    }
}

public enum GlassTempo
{
    Default,
    Quick
}

public static class GlassSprings
{
    public static readonly SpringParams Press = new(16f, 0.6f);
    public static readonly SpringParams HoverX = new(17f, 0.42f);
    public static readonly SpringParams HoverY = new(12f, 0.34f);
    public static readonly SpringParams LightRise = new(26.18f, 0.80f); // 2*pi / 0.24s, 1 - 0.20 bounce
    public static readonly SpringParams LightFade = new(14.96f, 1.0f);  // 2*pi / 0.42s, critically damped
    public static readonly SpringParams DropletOut = new(5f, 0.72f);
    public static readonly SpringParams DropletIn = new(13f, 0.7f);
    public static readonly SpringParams BudBody = new(9f, 0.6f);
    public static readonly SpringParams BudOut = new(10.8f, 0.75f);
    public static readonly SpringParams BudIn = new(31.46f, 1f);
    public static readonly SpringParams Slide = new(14f, 0.75f);
    public static readonly SpringParams Drag = new(40f, 0.999f);
    public static readonly SpringParams ReelSettle = new(17.5f, 1.04f);
    public static readonly SpringParams DialogOpen = new(16.5f, 0.72f);
    public static readonly SpringParams DialogClose = new(22f, 0.96f);
    public static readonly SpringParams Accordion = new(15f, 0.8f);
    public static readonly SpringParams TabStretch = new(18f, 0.78f);
    public static readonly SpringParams QuickPopupOpen = new(24f, 0.76f);
    public static readonly SpringParams QuickPopupClose = new(28f, 0.98f);
}

public static class GlassLightSpec
{
    public const float StrengthLight = 0.3f;
    public const float StrengthDark = 0.16f;
    public const float Press = 1.0f;
    public const float SizeRatio = 0.9f;
    public const float SizeMinDip = 36f;
    public const float SizeMaxDip = 180f;
    public const float RiseSec = 0.24f;
    public const float RiseBounce = 0.2f;
    public const float FadeSec = 0.42f;
}

public static class GlassBudSpec
{
    public const float WaitSec = 0.117f;
    public const float LeadSec = 0.05f;
    public const float StaggerSec = 0.02f;
    public const float From = 0.5f;
    public const float Seed = 0.35f;
    public const float Grown = 0.55f;
    public const float GrownStep = 0.05f;
    public const float Overshoot = 0.06f;
    public const float Softness = 0.26f;
}

public static class GlassCohesionSpec
{
    public const float Reach = 1.2f;
    public const float ReachMinDip = 2f;
    public const float ReachMaxDip = 6f;
    public const float LightBleed = 0.07f;
}

public static class GlassMath
{
    public static float Clamp(float v, float lo, float hi) => Math.Clamp(v, lo, hi);

    public static float Lerp(float a, float b, float t) => a + (b - a) * t;

    public static float SmoothStep(float edge0, float edge1, float x)
    {
        if (Math.Abs(edge0 - edge1) < 1e-6f)
        {
            return x < edge0 ? 0f : 1f;
        }

        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>iOS-style rubber band resistance past an end.</summary>
    public static float RubberBand(float offset, float dimension, float coeff = 0.55f)
    {
        if (dimension <= 0f) return 0f;
        float sign = offset < 0f ? -1f : 1f;
        float absOffset = Math.Abs(offset);
        float result = (1f - 1f / (absOffset * coeff / dimension + 1f)) * dimension;
        return sign * result;
    }

    /// <summary>Polynomial smooth minimum for metaball necks and merging droplets.</summary>
    public static float Smin(float a, float b, float k)
    {
        if (k <= 0.0001f) return Math.Min(a, b);
        float h = Clamp(0.5f + 0.5f * (b - a) / k, 0f, 1f);
        return Lerp(b, a, h) - k * h * (1f - h);
    }

    /// <summary>Signed distance to a rounded rectangle centered at origin with half-size (hx, hy) and corner r.</summary>
    public static float SdRoundedBox(float px, float py, float hx, float hy, float r)
    {
        float radius = Clamp(r, 0f, Math.Min(hx, hy));
        float qx = Math.Abs(px) - hx + radius;
        float qy = Math.Abs(py) - hy + radius;
        float ox = Math.Max(qx, 0f);
        float oy = Math.Max(qy, 0f);
        float outside = (float)Math.Sqrt(ox * ox + oy * oy);
        float inside = Math.Min(Math.Max(qx, qy), 0f);
        return outside + inside - radius;
    }
}
