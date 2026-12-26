using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.UI;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Lightweight vector path icons drawn directly with Win2D so the library has zero icon font or asset dependencies.
/// </summary>
public enum GlassIconType
{
    ArrowRight,
    Check,
    ChevronDown,
    ChevronUp,
    Search,
    Close,
    Plus,
    Minus,
    Play,
    Sparkle,
    Bell,
    Sun,
    Moon,
    Home,
    Sliders,
    Layers,
    Calendar,
    Copy,
    Share,
    Trash,
    More,
    Info,
    Star,
    Bookmark,
    Music,
    User,
    Mail
}

/// <summary>
/// Zero-allocation-at-steady-state Win2D vector icon drawer.
/// Shares a single device-independent round <see cref="CanvasStrokeStyle"/> and caches origin-centered
/// <see cref="CanvasGeometry"/> paths per <see cref="CanvasDevice"/> and quantized size so animating controls
/// (tabs, chevrons, buttons, toasts) draw at 120Hz without per-frame geometry construction.
/// </summary>
public static class GlassIcons
{
    private const float DegToRad = MathF.PI / 180f;
    private const int MaxCachedPerDevice = 256;

    // Device-independent stroke style shared safely across drawing sessions
    private static readonly CanvasStrokeStyle s_roundStroke = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    private static readonly ConditionalWeakTable<CanvasDevice, Dictionary<(GlassIconType Type, int SizeQ), CanvasGeometry>> s_geometryCache = new();
    private static readonly object s_cacheLock = new();

    public static void Draw(
        CanvasDrawingSession session,
        ICanvasResourceCreator resourceCreator,
        GlassIconType type,
        float cx,
        float cy,
        float size,
        Color color,
        float? strokeWidth = null,
        float progress = 1f)
    {
        if (size <= 0f) return;

        float sw = strokeWidth ?? (size * 0.11f);
        float r = size * 0.36f;

        switch (type)
        {
            // Pure-primitive icons (zero path geometry needed)
            case GlassIconType.Search:
                session.DrawCircle(cx - r * 0.16f, cy - r * 0.16f, r * 0.62f, color, sw, s_roundStroke);
                session.DrawLine(cx + r * 0.3f, cy + r * 0.3f, cx + r * 0.88f, cy + r * 0.88f, color, sw, s_roundStroke);
                return;

            case GlassIconType.Close:
                session.DrawLine(cx - r * 0.68f, cy - r * 0.68f, cx + r * 0.68f, cy + r * 0.68f, color, sw, s_roundStroke);
                session.DrawLine(cx + r * 0.68f, cy - r * 0.68f, cx - r * 0.68f, cy + r * 0.68f, color, sw, s_roundStroke);
                return;

            case GlassIconType.Plus:
                session.DrawLine(cx - r * 0.75f, cy, cx + r * 0.75f, cy, color, sw, s_roundStroke);
                session.DrawLine(cx, cy - r * 0.75f, cx, cy + r * 0.75f, color, sw, s_roundStroke);
                return;

            case GlassIconType.Minus:
                session.DrawLine(cx - r * 0.75f, cy, cx + r * 0.75f, cy, color, sw, s_roundStroke);
                return;

            case GlassIconType.Sun:
                session.DrawCircle(cx, cy, r * 0.42f, color, sw, s_roundStroke);
                for (int i = 0; i < 8; i++)
                {
                    float a = i * 45f * DegToRad;
                    float cosA = MathF.Cos(a);
                    float sinA = MathF.Sin(a);
                    session.DrawLine(
                        cx + cosA * r * 0.68f,
                        cy + sinA * r * 0.68f,
                        cx + cosA * r * 0.96f,
                        cy + sinA * r * 0.96f,
                        color,
                        sw,
                        s_roundStroke);
                }
                return;

            case GlassIconType.Sliders:
                session.DrawLine(cx - r * 0.8f, cy - r * 0.48f, cx + r * 0.8f, cy - r * 0.48f, color, sw, s_roundStroke);
                session.DrawLine(cx - r * 0.8f, cy + r * 0.48f, cx + r * 0.8f, cy + r * 0.48f, color, sw, s_roundStroke);
                session.DrawCircle(cx - r * 0.25f, cy - r * 0.48f, r * 0.22f, color, sw, s_roundStroke);
                session.DrawCircle(cx + r * 0.3f, cy + r * 0.48f, r * 0.22f, color, sw, s_roundStroke);
                return;

            case GlassIconType.Calendar:
                session.DrawRoundedRectangle(
                    cx - r * 0.78f,
                    cy - r * 0.56f,
                    r * 1.56f,
                    r * 1.36f,
                    r * 0.2f,
                    r * 0.2f,
                    color,
                    sw,
                    s_roundStroke);
                session.DrawLine(cx - r * 0.78f, cy - r * 0.1f, cx + r * 0.78f, cy - r * 0.1f, color, sw, s_roundStroke);
                session.DrawLine(cx - r * 0.35f, cy - r * 0.82f, cx - r * 0.35f, cy - r * 0.36f, color, sw, s_roundStroke);
                session.DrawLine(cx + r * 0.35f, cy - r * 0.82f, cx + r * 0.35f, cy - r * 0.36f, color, sw, s_roundStroke);
                return;

            case GlassIconType.Share:
                session.DrawCircle(cx - r * 0.58f, cy, r * 0.2f, color, sw, s_roundStroke);
                session.DrawCircle(cx + r * 0.55f, cy - r * 0.55f, r * 0.2f, color, sw, s_roundStroke);
                session.DrawCircle(cx + r * 0.55f, cy + r * 0.55f, r * 0.2f, color, sw, s_roundStroke);
                session.DrawLine(cx - r * 0.4f, cy - r * 0.1f, cx + r * 0.38f, cy - r * 0.46f, color, sw, s_roundStroke);
                session.DrawLine(cx - r * 0.4f, cy + r * 0.1f, cx + r * 0.38f, cy + r * 0.46f, color, sw, s_roundStroke);
                return;

            case GlassIconType.More:
                session.FillCircle(cx - r * 0.65f, cy, r * 0.16f, color);
                session.FillCircle(cx, cy, r * 0.16f, color);
                session.FillCircle(cx + r * 0.65f, cy, r * 0.16f, color);
                return;

            case GlassIconType.Info:
                session.DrawCircle(cx, cy, r * 0.8f, color, sw, s_roundStroke);
                session.DrawLine(cx, cy - r * 0.08f, cx, cy + r * 0.44f, color, sw, s_roundStroke);
                session.FillCircle(cx, cy - r * 0.38f, r * 0.11f, color);
                return;

            // Animated partial checkmark (uses cached geometry once progress >= 0.999)
            case GlassIconType.Check:
            {
                float p = Math.Clamp(progress, 0f, 1f);
                if (p <= 0.0001f) return;

                if (p >= 0.999f)
                {
                    CanvasGeometry fullCheck = GetCachedGeometry(resourceCreator, type, size);
                    session.DrawGeometry(fullCheck, cx, cy, color, sw, s_roundStroke);
                    return;
                }

                float x0 = cx - r * 0.85f;
                float y0 = cy + r * 0.05f;
                float x1 = cx - r * 0.2f;
                float y1 = cy + r * 0.72f;
                float x2 = cx + r * 0.92f;
                float y2 = cy - r * 0.65f;

                using var pb = new CanvasPathBuilder(resourceCreator);
                pb.BeginFigure(x0, y0);
                if (p <= 0.42f)
                {
                    float t = p / 0.42f;
                    pb.AddLine(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t);
                }
                else
                {
                    float t = (p - 0.42f) / 0.58f;
                    pb.AddLine(x1, y1);
                    pb.AddLine(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t);
                }
                pb.EndFigure(CanvasFigureLoop.Open);

                using CanvasGeometry geom = CanvasGeometry.CreatePath(pb);
                session.DrawGeometry(geom, color, sw, s_roundStroke);
                return;
            }

            // Filled cached path icons
            case GlassIconType.Play:
            case GlassIconType.Sparkle:
            {
                CanvasGeometry geom = GetCachedGeometry(resourceCreator, type, size);
                session.FillGeometry(geom, cx, cy, color);
                return;
            }

            // Hybrid icons (primitives + cached path)
            case GlassIconType.Copy:
            {
                session.DrawRoundedRectangle(
                    cx - r * 0.28f,
                    cy - r * 0.28f,
                    r * 1.04f,
                    r * 1.04f,
                    r * 0.18f,
                    r * 0.18f,
                    color,
                    sw,
                    s_roundStroke);
                CanvasGeometry geom = GetCachedGeometry(resourceCreator, type, size);
                session.DrawGeometry(geom, cx, cy, color, sw, s_roundStroke);
                return;
            }

            case GlassIconType.Music:
            {
                CanvasGeometry geom = GetCachedGeometry(resourceCreator, type, size);
                session.DrawGeometry(geom, cx, cy, color, sw, s_roundStroke);
                session.DrawCircle(cx - r * 0.5f, cy + r * 0.5f, r * 0.25f, color, sw, s_roundStroke);
                session.DrawCircle(cx + r * 0.4f, cy + r * 0.32f, r * 0.25f, color, sw, s_roundStroke);
                return;
            }

            case GlassIconType.User:
            {
                session.DrawCircle(cx, cy - r * 0.34f, r * 0.36f, color, sw, s_roundStroke);
                CanvasGeometry geom = GetCachedGeometry(resourceCreator, type, size);
                session.DrawGeometry(geom, cx, cy, color, sw, s_roundStroke);
                return;
            }

            case GlassIconType.Mail:
            {
                session.DrawRoundedRectangle(
                    cx - r * 0.82f,
                    cy - r * 0.56f,
                    r * 1.64f,
                    r * 1.12f,
                    r * 0.16f,
                    r * 0.16f,
                    color,
                    sw,
                    s_roundStroke);
                CanvasGeometry geom = GetCachedGeometry(resourceCreator, type, size);
                session.DrawGeometry(geom, cx, cy, color, sw, s_roundStroke);
                return;
            }

            // Stroked cached path icons
            default:
            {
                CanvasGeometry geom = GetCachedGeometry(resourceCreator, type, size);
                session.DrawGeometry(geom, cx, cy, color, sw, s_roundStroke);
                return;
            }
        }
    }

    private static CanvasGeometry GetCachedGeometry(ICanvasResourceCreator creator, GlassIconType type, float size)
    {
        CanvasDevice device = creator.Device;
        int sizeQ = Math.Max(1, (int)MathF.Round(size * 4f));
        var key = (type, sizeQ);

        lock (s_cacheLock)
        {
            if (!s_geometryCache.TryGetValue(device, out Dictionary<(GlassIconType, int), CanvasGeometry>? map))
            {
                map = new Dictionary<(GlassIconType, int), CanvasGeometry>();
                s_geometryCache.Add(device, map);
            }

            if (map.TryGetValue(key, out CanvasGeometry? cached))
            {
                return cached;
            }

            CanvasGeometry built = BuildOriginGeometry(creator, type, sizeQ * 0.25f);
            if (map.Count >= MaxCachedPerDevice)
            {
                // Avoid unbounded cache growth; let GC safely finalize evicted entries after in-flight GPU work finishes
                map.Clear();
            }

            map[key] = built;
            return built;
        }
    }

    private static CanvasGeometry BuildOriginGeometry(ICanvasResourceCreator creator, GlassIconType type, float size)
    {
        float r = size * 0.36f;
        using var pb = new CanvasPathBuilder(creator);

        switch (type)
        {
            case GlassIconType.ArrowRight:
                pb.BeginFigure(-r, 0f);
                pb.AddLine(r, 0f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(r * 0.15f, -r * 0.72f);
                pb.AddLine(r, 0f);
                pb.AddLine(r * 0.15f, r * 0.72f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.Check:
                pb.BeginFigure(-r * 0.85f, r * 0.05f);
                pb.AddLine(-r * 0.2f, r * 0.72f);
                pb.AddLine(r * 0.92f, -r * 0.65f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.ChevronDown:
                pb.BeginFigure(-r * 0.78f, -r * 0.32f);
                pb.AddLine(0f, r * 0.48f);
                pb.AddLine(r * 0.78f, -r * 0.32f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.ChevronUp:
                pb.BeginFigure(-r * 0.78f, r * 0.32f);
                pb.AddLine(0f, -r * 0.48f);
                pb.AddLine(r * 0.78f, r * 0.32f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.Play:
                pb.BeginFigure(-r * 0.55f, -r * 0.78f);
                pb.AddLine(r * 0.78f, 0f);
                pb.AddLine(-r * 0.55f, r * 0.78f);
                pb.EndFigure(CanvasFigureLoop.Closed);
                break;

            case GlassIconType.Sparkle:
                pb.BeginFigure(0f, -r * 0.95f);
                pb.AddQuadraticBezier(new Vector2(r * 0.12f, -r * 0.12f), new Vector2(r * 0.95f, 0f));
                pb.AddQuadraticBezier(new Vector2(r * 0.12f, r * 0.12f), new Vector2(0f, r * 0.95f));
                pb.AddQuadraticBezier(new Vector2(-r * 0.12f, r * 0.12f), new Vector2(-r * 0.95f, 0f));
                pb.AddQuadraticBezier(new Vector2(-r * 0.12f, -r * 0.12f), new Vector2(0f, -r * 0.95f));
                pb.EndFigure(CanvasFigureLoop.Closed);
                break;

            case GlassIconType.Bell:
            {
                pb.BeginFigure(-r * 0.72f, r * 0.42f);
                pb.AddLine(r * 0.72f, r * 0.42f);
                pb.EndFigure(CanvasFigureLoop.Open);

                float arcCy = -r * 0.18f;
                float arcR = r * 0.52f;
                pb.BeginFigure(-r * 0.52f, r * 0.42f);
                pb.AddLine(-r * 0.52f, -r * 0.1f);
                pb.AddArc(new Vector2(0f, arcCy), arcR, arcR, 180f * DegToRad, 180f * DegToRad);
                pb.AddLine(r * 0.52f, r * 0.42f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(-r * 0.18f, r * 0.72f);
                pb.AddLine(r * 0.18f, r * 0.72f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;
            }

            case GlassIconType.Moon:
            {
                float arcR = r * 0.75f;
                float startRad = 40f * DegToRad;
                float sweepRad = 260f * DegToRad;
                pb.BeginFigure(arcR * MathF.Cos(startRad), arcR * MathF.Sin(startRad));
                pb.AddArc(Vector2.Zero, arcR, arcR, startRad, sweepRad);
                pb.AddQuadraticBezier(new Vector2(-r * 0.15f, -r * 0.1f), new Vector2(r * 0.57f, r * 0.48f));
                pb.EndFigure(CanvasFigureLoop.Open);
                break;
            }

            case GlassIconType.Home:
                pb.BeginFigure(-r * 0.85f, -r * 0.05f);
                pb.AddLine(0f, -r * 0.82f);
                pb.AddLine(r * 0.85f, -r * 0.05f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(-r * 0.62f, r * 0.12f);
                pb.AddLine(-r * 0.62f, r * 0.8f);
                pb.AddLine(r * 0.62f, r * 0.8f);
                pb.AddLine(r * 0.62f, r * 0.12f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.Layers:
                pb.BeginFigure(0f, -r * 0.8f);
                pb.AddLine(r * 0.85f, -r * 0.25f);
                pb.AddLine(0f, r * 0.3f);
                pb.AddLine(-r * 0.85f, -r * 0.25f);
                pb.EndFigure(CanvasFigureLoop.Closed);

                pb.BeginFigure(-r * 0.82f, r * 0.22f);
                pb.AddLine(0f, r * 0.78f);
                pb.AddLine(r * 0.82f, r * 0.22f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.Copy:
                pb.BeginFigure(-r * 0.28f, r * 0.32f);
                pb.AddLine(-r * 0.72f, r * 0.32f);
                pb.AddLine(-r * 0.72f, -r * 0.72f);
                pb.AddLine(r * 0.32f, -r * 0.72f);
                pb.AddLine(r * 0.32f, -r * 0.28f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.Trash:
                pb.BeginFigure(-r * 0.8f, -r * 0.46f);
                pb.AddLine(r * 0.8f, -r * 0.46f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(-r * 0.32f, -r * 0.46f);
                pb.AddLine(-r * 0.32f, -r * 0.76f);
                pb.AddLine(r * 0.32f, -r * 0.76f);
                pb.AddLine(r * 0.32f, -r * 0.46f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(-r * 0.56f, -r * 0.46f);
                pb.AddLine(-r * 0.48f, r * 0.76f);
                pb.AddLine(r * 0.48f, r * 0.76f);
                pb.AddLine(r * 0.56f, -r * 0.46f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.Star:
                for (int i = 0; i < 10; i++)
                {
                    float ang = (-90f + i * 36f) * DegToRad;
                    float rad = (i % 2 == 0) ? r * 0.9f : r * 0.4f;
                    float x = MathF.Cos(ang) * rad;
                    float y = MathF.Sin(ang) * rad;
                    if (i == 0) pb.BeginFigure(x, y);
                    else pb.AddLine(x, y);
                }
                pb.EndFigure(CanvasFigureLoop.Closed);
                break;

            case GlassIconType.Bookmark:
                pb.BeginFigure(-r * 0.55f, -r * 0.8f);
                pb.AddLine(r * 0.55f, -r * 0.8f);
                pb.AddLine(r * 0.55f, r * 0.8f);
                pb.AddLine(0f, r * 0.32f);
                pb.AddLine(-r * 0.55f, r * 0.8f);
                pb.EndFigure(CanvasFigureLoop.Closed);
                break;

            case GlassIconType.Music:
                pb.BeginFigure(-r * 0.25f, r * 0.48f);
                pb.AddLine(-r * 0.25f, -r * 0.58f);
                pb.AddLine(r * 0.65f, -r * 0.78f);
                pb.AddLine(r * 0.65f, r * 0.3f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;

            case GlassIconType.User:
            {
                float acy = r * 0.645f;
                float rx = r * 0.72f;
                float ry = r * 0.505f;
                float startRad = 195f * DegToRad;
                float sweepRad = 150f * DegToRad;
                pb.BeginFigure(rx * MathF.Cos(startRad), acy + ry * MathF.Sin(startRad));
                pb.AddArc(new Vector2(0f, acy), rx, ry, startRad, sweepRad);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;
            }

            case GlassIconType.Mail:
                pb.BeginFigure(-r * 0.76f, -r * 0.45f);
                pb.AddLine(0f, r * 0.12f);
                pb.AddLine(r * 0.76f, -r * 0.45f);
                pb.EndFigure(CanvasFigureLoop.Open);
                break;
        }

        return CanvasGeometry.CreatePath(pb);
    }
}
