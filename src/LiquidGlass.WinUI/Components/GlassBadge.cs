using System;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassBadge</c> (05 Flow) — matches <c>GlassBadge.kt</c> / <c>glass-badge.tsx</c>:
/// A compact (<c>68×24dip</c> capsule) tinted liquid glass drop (<c>TintMix = 0.82f</c>, default
/// <c>#3291FF</c>) with crisp white text and a <c>3.2×3.2dip</c> square separator dot flowing
/// beneath the glass so the curved rims refract every passing letter, while the blurred backdrop
/// behind the badge shows softly through.
/// </summary>
public class GlassBadge : UserControl
{
    private static readonly GlassOptics s_badgeOptics = GlassOptics.Clear with
    {
        BevelDip = 7f,
        RefractionDip = 4.2f,
        Magnification = 0.06f,
        Dispersion = 0.14f,
        FrostAmount = 0f,
        BlurPx = 0f
    };

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private GlassRenderer? _renderer;
    private GlassBackdropLayout? _backdropLayout;
    private CanvasTextFormat? _textFormat;

    // Cached DirectWrite layout & fallback clip geometry (zero per-frame allocations at 120Hz)
    private CanvasTextLayout? _cachedTextLayout;
    private string? _cachedLayoutText;
    private float _cachedWordW;
    private float _cachedTextOffsetY;

    private CanvasGeometry? _fallbackClipGeom;
    private float _fallbackClipW;
    private float _fallbackClipH;

    private CanvasRenderTarget? _baseTarget;
    private float _baseW;
    private float _baseH;
    private float _baseDpi;
    private bool _baseDark;
    private Color _baseTintColor;
    private float _baseTintMix = -1f;
    private long _baseGen = long.MinValue;
    private int _baseLocX = int.MinValue;
    private int _baseLocY = int.MinValue;

    private CanvasRenderTarget? _flowTarget;
    private float _flowW;
    private float _flowH;
    private float _flowDpi;

    private string _text = "New";
    private float _speedDipPerSec = 26f;
    private GlassSurface? _surfaceOverride;
    private Color _tintColor = GlassColor.FromHex(0x3291FF);
    private float _tintMix = 0.82f;
    private bool _marquee = true;

    private float _scrollX;
    private bool _canvasHooked;
    private bool _isLoaded;
    private long _visibilityCallbackToken;

    public GlassBadge()
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;

        _canvas = new CanvasControl();
        Content = _canvas;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = () =>
        {
            DisposeTextResources();
            _cachedWordW = MeasureTextWidth(null, _text);
            _baseGen = long.MinValue;
            UpdateMarqueeLoopState();
            InvalidateMeasure();
            InvalidateGlass();
        };
        _backdropListener = () =>
        {
            _baseGen = long.MinValue;
            InvalidateGlass();
        };

        _cachedWordW = MeasureTextWidth(null, _text);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    public string Text
    {
        get => _text;
        set
        {
            string next = value ?? string.Empty;
            if (!string.Equals(_text, next, StringComparison.Ordinal))
            {
                _text = next;
                DisposeCachedLayout();
                _cachedWordW = MeasureTextWidth(null, next);
                InvalidateMeasure();
                InvalidateGlass();
            }
        }
    }

    /// <summary>Marquee scroll speed in DIPs per second (default <c>26f</c>).</summary>
    public float SpeedDipPerSec
    {
        get => _speedDipPerSec;
        set => _speedDipPerSec = value;
    }

    public GlassSurface Surface
    {
        get => _surfaceOverride ?? GlassConfig.DefaultSurface;
        set
        {
            _surfaceOverride = value;
            InvalidateGlass();
        }
    }

    public void ClearSurfaceOverride()
    {
        _surfaceOverride = null;
        InvalidateGlass();
    }

    public Color TintColor
    {
        get => _tintColor;
        set
        {
            if (_tintColor != value)
            {
                _tintColor = value;
                InvalidateGlass();
            }
        }
    }

    public float TintMix
    {
        get => _tintMix;
        set
        {
            if (MathF.Abs(_tintMix - value) > 1e-5f)
            {
                _tintMix = value;
                InvalidateGlass();
            }
        }
    }

    public bool Marquee
    {
        get => _marquee;
        set
        {
            if (_marquee != value)
            {
                _marquee = value;
                UpdateMarqueeLoopState();
                InvalidateGlass();
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Compact 68x24dip capsule + 5dip shadow inset on each side (78x34dip total box)
        const float inset = 5f * 2f;
        const float minContentW = 68f;
        float measuredLabelW = MeasureTextWidth(null, _text) + 26f;
        float pillW = MathF.Max(minContentW, MathF.Min(measuredLabelW, 92f));
        const float pillH = 24f;

        double desiredW = Math.Ceiling(pillW + inset);
        double desiredH = Math.Ceiling(pillH + inset);
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var measured = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(measured);
        return measured;
    }

    private void InvalidateGlass()
    {
        _canvas.Invalidate();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (!_canvasHooked)
        {
            _canvas.CreateResources += OnCanvasCreateResources;
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }
        GlassConfig.AddThemeListener(_themeListener);
        AttachBackdropLayout();
        if (_visibilityCallbackToken == 0)
        {
            _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityPropertyChanged);
        }

        UpdateMarqueeLoopState();
        InvalidateGlass();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _animHandle.Stop();
        if (_visibilityCallbackToken != 0)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }

        GlassConfig.RemoveThemeListener(_themeListener);
        DetachBackdropLayout();
        if (_canvasHooked)
        {
            _canvas.CreateResources -= OnCanvasCreateResources;
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }
        DisposeGpuResources();
        _renderer?.Dispose();
        _renderer = null;
        DisposeTextResources();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateMarqueeLoopState();
    }

    private void OnVisibilityPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        UpdateMarqueeLoopState();
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        DisposeGpuResources();
        DisposeCachedLayout();
        _renderer?.Dispose();
        _renderer = null;
    }

    private void AttachBackdropLayout()
    {
        DetachBackdropLayout();
        _backdropLayout = GlassBackdropLayout.FindNearest(this);
        _backdropLayout?.RegisterConsumer(_backdropListener);
    }

    private void DetachBackdropLayout()
    {
        if (_backdropLayout != null)
        {
            _backdropLayout.UnregisterConsumer(_backdropListener);
            _backdropLayout = null;
        }
    }

    private GlassBackdropLayout.BackdropPair? GetBackdropPair(ICanvasResourceCreator resourceCreator)
    {
        if (_backdropLayout == null && _isLoaded)
        {
            AttachBackdropLayout();
        }

        return _backdropLayout?.GetBackdropPairFor(this, resourceCreator);
    }

    private void UpdateMarqueeLoopState()
    {
        if (_isLoaded && _marquee && Visibility == Visibility.Visible && ActualWidth > 0 && ActualHeight > 0 && !GlassConfig.IsReducedMotion())
        {
            _animHandle.Schedule();
        }
        else
        {
            _animHandle.Stop();
        }
    }

    private bool OnTick(float dt)
    {
        if (!_isLoaded || !_marquee || Visibility != Visibility.Visible || ActualWidth <= 0 || ActualHeight <= 0 || GlassConfig.IsReducedMotion())
        {
            return false;
        }

        _scrollX += _speedDipPerSec * dt;
        float stepW = MathF.Max(_cachedWordW + 14f, 24f);
        if (_scrollX > 100000f || _scrollX < -100000f)
        {
            _scrollX %= stepW;
        }

        InvalidateGlass();
        return true;
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w < 1f || h < 1f) return;

        CanvasDrawingSession session = args.DrawingSession;
        _renderer ??= new GlassRenderer();
        GlassPalette p = GlassConfig.Palette;
        float dpi = sender.Dpi;
        const float inset = 5f;
        float hw = MathF.Max((w - inset * 2f) * 0.5f, 1f);
        float hh = MathF.Max((h - inset * 2f) * 0.5f, 1f);
        float cy = h * 0.5f;

        if (_flowTarget == null || MathF.Abs(_flowW - w) > 0.5f || MathF.Abs(_flowH - h) > 0.5f || MathF.Abs(_flowDpi - dpi) > 0.5f)
        {
            _flowTarget?.Dispose();
            _flowTarget = new CanvasRenderTarget(sender, w, h, dpi);
            _flowW = w;
            _flowH = h;
            _flowDpi = dpi;
        }

        // 1-2. Cache static blurred backdrop + tint overlay; blit on marquee frames instead of re-rasterizing backdrop
        GlassBackdropLayout.BackdropPair? pair = GetBackdropPair(sender);
        long gen = pair?.Generation ?? -1L;
        float mix = Math.Clamp(_tintMix, 0f, 1f);

        int lx = 0;
        int ly = 0;
        try
        {
            Point pt = TransformToVisual(null).TransformPoint(new Point(0, 0));
            lx = (int)Math.Round(pt.X);
            ly = (int)Math.Round(pt.Y);
        }
        catch
        {
            // Control may not yet be connected to a root visual.
        }

        bool sizeChanged = _baseTarget == null
            || MathF.Abs(_baseW - w) > 0.5f
            || MathF.Abs(_baseH - h) > 0.5f
            || MathF.Abs(_baseDpi - dpi) > 0.5f;

        if (sizeChanged
            || _baseDark != p.IsDark
            || _baseTintColor != _tintColor
            || MathF.Abs(_baseTintMix - mix) > 1e-4f
            || _baseGen != gen
            || _baseLocX != lx
            || _baseLocY != ly)
        {
            if (sizeChanged)
            {
                _baseTarget?.Dispose();
                _baseTarget = new CanvasRenderTarget(sender, w, h, dpi);
            }

            using (CanvasDrawingSession bc = _baseTarget!.CreateDrawingSession())
            {
                bc.Clear(p.Surface);
                if (pair != null)
                {
                    var bounds = new Rect(0, 0, w, h);
                    bc.DrawImage(pair.FrostImage, bounds, bounds);
                }

                if (mix > 0.01f && !GlassColor.IsTransparent(_tintColor))
                {
                    bc.FillRectangle(0f, 0f, w, h, GlassColor.WithAlpha(_tintColor, mix));
                }
            }

            _baseW = w;
            _baseH = h;
            _baseDpi = dpi;
            _baseDark = p.IsDark;
            _baseTintColor = _tintColor;
            _baseTintMix = mix;
            _baseGen = gen;
            _baseLocX = lx;
            _baseLocY = ly;
        }

        // 3. Draw flowing text + 3.2dip square dot (`glass-badge.tsx:182-193`)
        Color fg;
        if (mix >= 0.45f)
        {
            fg = GlassColor.Luminance(_tintColor) > 0.66
                ? GlassColor.FromHex(0x1D1D1F)
                : GlassColor.White;
        }
        else
        {
            fg = p.Text;
        }

        Color dotColor = GlassColor.WithAlpha(fg, 0.88f);
        CanvasTextLayout? textLayout = EnsureCachedLayout(sender);
        float wordW = textLayout != null ? _cachedWordW : 0f;
        float textY = cy + _cachedTextOffsetY;
        float stepW = MathF.Max(wordW + 14f, 24f);
        const float dotSz = 3.2f;

        using (CanvasDrawingSession fc = _flowTarget.CreateDrawingSession())
        {
            fc.Clear(p.Surface);
            if (_baseTarget != null)
            {
                fc.DrawImage(_baseTarget);
            }

            DrawMarqueeContent(fc, w, cy, textY, fg, dotColor, textLayout, wordW, stepW, dotSz);
        }

        // 4. Refract through curved clear glass drop
        _renderer.DrawLens(
            session,
            sender,
            new GlassDrawParams
            {
                ViewWidth = w,
                ViewHeight = h,
                CenterX = w * 0.5f,
                CenterY = cy,
                HalfW = hw,
                HalfH = hh,
                CornerRadius = hh,
                Dpi = dpi,
                Surface = GlassSurface.Clear,
                TintColor = GlassColor.Transparent,
                TintMix = 0f,
                Optics = s_badgeOptics,
                Palette = p,
                ShadowOffset = 3f,
                ShadowSoft = 5f,
                ShadowOpacity = p.IsDark ? 0.16f : 0.08f,
                BackFallbackColor = p.Surface
            },
            (ICanvasImage)_flowTarget);

        // Vector fallback when HLSL refraction is unavailable: clip crisp text directly inside tinted capsule
        if (!_renderer.IsUsingHlsl)
        {
            float capsuleW = MathF.Max(w - inset * 2f, 1f);
            float capsuleH = MathF.Max(h - inset * 2f, 1f);
            if (_fallbackClipGeom == null || MathF.Abs(_fallbackClipW - w) > 0.5f || MathF.Abs(_fallbackClipH - h) > 0.5f)
            {
                _fallbackClipGeom?.Dispose();
                _fallbackClipGeom = CanvasGeometry.CreateRoundedRectangle(sender, inset, inset, capsuleW, capsuleH, hh, hh);
                _fallbackClipW = w;
                _fallbackClipH = h;
            }

            using var clipLayer = session.CreateLayer(1f, _fallbackClipGeom);
            if (mix > 0.01f && !GlassColor.IsTransparent(_tintColor))
            {
                session.FillRectangle(inset, inset, capsuleW, capsuleH, GlassColor.WithAlpha(_tintColor, mix));
            }

            DrawMarqueeContent(session, w, cy, textY, fg, dotColor, textLayout, wordW, stepW, dotSz);
        }
    }

    private void DrawMarqueeContent(
        CanvasDrawingSession target,
        float width,
        float cy,
        float textY,
        Color fg,
        Color dotColor,
        CanvasTextLayout? textLayout,
        float wordW,
        float stepW,
        float dotSz)
    {
        if (_marquee && !GlassConfig.IsReducedMotion())
        {
            float offset = _scrollX % stepW;
            if (offset < 0f) offset += stepW;
            float x = -offset - stepW;
            while (x < width + stepW)
            {
                if (textLayout != null)
                {
                    target.DrawTextLayout(textLayout, x + 7f, textY, fg);
                }

                target.FillRectangle(x - dotSz * 0.5f, cy - dotSz * 0.5f, dotSz, dotSz, dotColor);
                x += stepW;
            }
        }
        else if (textLayout != null)
        {
            target.DrawTextLayout(textLayout, (width - wordW) * 0.5f, textY, fg);
        }
    }

    private CanvasTextLayout? EnsureCachedLayout(ICanvasResourceCreator resourceCreator)
    {
        if (_text.Length == 0)
        {
            DisposeCachedLayout();
            return null;
        }

        if (_cachedTextLayout != null && string.Equals(_cachedLayoutText, _text, StringComparison.Ordinal))
        {
            return _cachedTextLayout;
        }

        DisposeCachedLayout();
        CanvasTextFormat format = EnsureTextFormat();
        var layout = new CanvasTextLayout(resourceCreator, _text, format, 10000f, 0f);
        Rect bounds = layout.LayoutBounds;
        Rect trailingBounds = layout.LayoutBoundsIncludingTrailingWhitespace;
        _cachedTextLayout = layout;
        _cachedLayoutText = _text;
        _cachedWordW = MathF.Max((float)bounds.Width, (float)trailingBounds.Width);
        _cachedTextOffsetY = -(float)(bounds.Top + bounds.Height * 0.5);
        return layout;
    }

    private void DisposeGpuResources()
    {
        _baseTarget?.Dispose();
        _baseTarget = null;
        _baseGen = long.MinValue;
        _flowTarget?.Dispose();
        _flowTarget = null;
        _fallbackClipGeom?.Dispose();
        _fallbackClipGeom = null;
        _fallbackClipW = 0f;
        _fallbackClipH = 0f;
    }

    private CanvasTextFormat EnsureTextFormat()
    {
        if (_textFormat == null)
        {
            _textFormat = new CanvasTextFormat
            {
                FontFamily = GlassConfig.FontFamily,
                FontSize = 11.5f,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Left,
                VerticalAlignment = CanvasVerticalAlignment.Top,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
        }

        return _textFormat;
    }

    private void DisposeCachedLayout()
    {
        _cachedTextLayout?.Dispose();
        _cachedTextLayout = null;
        _cachedLayoutText = null;
        _cachedTextOffsetY = 0f;
    }

    private void DisposeTextResources()
    {
        DisposeCachedLayout();
        _textFormat?.Dispose();
        _textFormat = null;
    }

    private float MeasureTextWidth(ICanvasResourceCreator? resourceCreator, string text)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        if (_cachedTextLayout != null && string.Equals(_cachedLayoutText, text, StringComparison.Ordinal))
        {
            return _cachedWordW;
        }

        CanvasTextFormat format = EnsureTextFormat();
        try
        {
            ICanvasResourceCreator creator = resourceCreator ?? CanvasDevice.GetSharedDevice();
            using var layout = new CanvasTextLayout(creator, text, format, 10000f, 0f);
            return MathF.Max(
                (float)layout.LayoutBounds.Width,
                (float)layout.LayoutBoundsIncludingTrailingWhitespace.Width);
        }
        catch
        {
            return text.Length * format.FontSize * 0.56f;
        }
    }
}
