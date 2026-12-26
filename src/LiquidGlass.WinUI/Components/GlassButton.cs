using System;
using System.Collections.Generic;
using System.Numerics;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace LiquidGlass.WinUI.Components;

/// <summary>Size presets for <see cref="GlassButton"/> matching liquid-glass-android.</summary>
public enum GlassButtonSize
{
    Xs,
    Sm,
    Md,
    Lg,
    Xl
}

/// <summary>
/// <c>GlassButton</c> (01 Press) — swells under touch/click with spring physics, pins radial touch
/// light where the pointer landed while steering specular rim lighting toward pointer travel,
/// pulls &amp; stretches like gel when dragged (<see cref="Pull"/> = <see langword="true"/>), and
/// refracts the live backdrop behind it via Direct2D HLSL <c>PixelShaderEffect</c>.
/// </summary>
public class GlassButton : UserControl
{
    private static readonly SpringParams s_pullSpringParams = new(20f, 0.62f);

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private GlassRenderer? _renderer;
    private GlassBackdropLayout? _backdropLayout;
    private CanvasTextFormat? _textFormat;
    private InputSystemCursor? _handCursor;

    // Cached DirectWrite text layout & per-glyph swap positions (zero per-frame draw allocations)
    private CanvasTextLayout? _cachedTextLayout;
    private string? _cachedLayoutText;
    private float _cachedTextWidth;
    private float _cachedTextOffsetY;
    private float[] _cachedGlyphX = Array.Empty<float>();
    private CanvasTextLayout?[] _cachedGlyphLayouts = Array.Empty<CanvasTextLayout?>();
    private bool _glyphCacheBuilt;

    private readonly SpringState _pressSpring = new(0f, 0f);
    private readonly SpringState _lightSpring = new(0f, 0f);
    private readonly SpringState _pullXSpring = new(0f, 0f);
    private readonly SpringState _pullYSpring = new(0f, 0f);

    private string _text = "Button";
    private GlassButtonSize _buttonSize = GlassButtonSize.Md;
    private GlassSurface? _surfaceOverride;
    private GlassMaterial _material = GlassMaterial.Clear;
    private Color _tintColor = GlassColor.Transparent;
    private float _tintMix;
    private float _cornerRadiusDip = 999f;
    private GlassIconType? _icon;
    private bool _iconAtStart = true;
    private Color? _customTextColor;
    private bool _pull = true;
    private float _shadowInsetDip = 8f;

    private float _pressTarget;
    private float _lightTarget;
    private float _pullTargetX;
    private float _pullTargetY;
    private float _downX;
    private float _downY;
    private float _pressOriginX;
    private float _pressOriginY;
    private float _pointerX;
    private float _pointerY;

    private double _swapStartSec;
    private bool _swapActive;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _isPressed;
    private bool _keyboardPressed;
    private uint _capturedPointerId;

    public GlassButton()
    {
        IsTabStop = true;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        Background = new SolidColorBrush(GlassColor.Transparent);

        _canvas = new CanvasControl();
        Content = _canvas;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = () =>
        {
            DisposeTextResources();
            InvalidateMeasure();
            InvalidateGlass();
        };
        _backdropListener = InvalidateGlass;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsEnabledChanged += OnIsEnabledChanged;
        LostFocus += OnLostFocus;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
    }

    public string Text
    {
        get => _text;
        set
        {
            string next = value ?? string.Empty;
            if (!string.Equals(_text, next, StringComparison.Ordinal))
            {
                bool animateSwap = _isLoaded && _text.Length > 0 && !GlassConfig.IsReducedMotion();
                _text = next;
                DisposeCachedLayout();
                if (animateSwap)
                {
                    _swapStartSec = GlassFrameLoop.NowSeconds;
                    _swapActive = true;
                    ScheduleTick();
                }

                InvalidateMeasure();
                InvalidateGlass();
            }
        }
    }

    public GlassButtonSize ButtonSize
    {
        get => _buttonSize;
        set
        {
            if (_buttonSize != value)
            {
                _buttonSize = value;
                DisposeTextResources();
                InvalidateMeasure();
                InvalidateGlass();
            }
        }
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

    public GlassMaterial Material
    {
        get => _material;
        set
        {
            if (_material != value)
            {
                _material = value;
                InvalidateGlass();
            }
        }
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

    public float CornerRadiusDip
    {
        get => _cornerRadiusDip;
        set
        {
            if (MathF.Abs(_cornerRadiusDip - value) > 1e-5f)
            {
                _cornerRadiusDip = value;
                InvalidateGlass();
            }
        }
    }

    public GlassIconType? Icon
    {
        get => _icon;
        set
        {
            if (_icon != value)
            {
                _icon = value;
                InvalidateMeasure();
                InvalidateGlass();
            }
        }
    }

    public bool IconAtStart
    {
        get => _iconAtStart;
        set
        {
            if (_iconAtStart != value)
            {
                _iconAtStart = value;
                InvalidateGlass();
            }
        }
    }

    public Color? CustomTextColor
    {
        get => _customTextColor;
        set
        {
            if (_customTextColor != value)
            {
                _customTextColor = value;
                InvalidateGlass();
            }
        }
    }

    /// <summary>Hold and drag: button follows pointer slightly via rubber-band and stretches along pull.</summary>
    public bool Pull
    {
        get => _pull;
        set => _pull = value;
    }

    public float ShadowInsetDip
    {
        get => _shadowInsetDip;
        set
        {
            if (MathF.Abs(_shadowInsetDip - value) > 1e-5f)
            {
                _shadowInsetDip = value;
                InvalidateMeasure();
                InvalidateGlass();
            }
        }
    }

    public Action? OnClick { get; set; }

    public event EventHandler? Clicked;

    public void TriggerTextReveal()
    {
        if (!GlassConfig.IsReducedMotion() && _text.Length > 0)
        {
            _swapStartSec = GlassFrameLoop.NowSeconds;
            _swapActive = true;
            ScheduleTick();
        }
    }

    protected void InvalidateGlass()
    {
        _canvas.Invalidate();
    }

    protected virtual void OnClicked()
    {
        Clicked?.Invoke(this, EventArgs.Empty);
        OnClick?.Invoke();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (heightDip, padHDip, _, iconDip) = GetSizeMetrics(_buttonSize);
        float inset = _shadowInsetDip * 2f;
        float labelW = _text.Length > 0 ? MeasureTextWidth(null, _text) : 0f;
        float iconW = _icon.HasValue ? iconDip : 0f;
        float gap = _icon.HasValue && _text.Length > 0 ? 8f : 0f;
        float contentW = labelW + iconW + gap + padHDip * 2f;

        double desiredW = Math.Ceiling(contentW + inset);
        double desiredH = Math.Ceiling(heightDip + inset);
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var measured = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(measured);
        return measured;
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
        if (_handCursor == null)
        {
            try
            {
                _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
                ProtectedCursor = _handCursor;
            }
            catch
            {
                // Ignore cursor creation failure in headless/design environments.
            }
        }

        GlassConfig.AddThemeListener(_themeListener);
        AttachBackdropLayout();
        InvalidateGlass();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _isPressed = false;
        _keyboardPressed = false;
        _capturedPointerId = 0;
        _animHandle.Stop();
        GlassConfig.RemoveThemeListener(_themeListener);
        DetachBackdropLayout();
        if (_canvasHooked)
        {
            _canvas.CreateResources -= OnCanvasCreateResources;
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;
        _renderer?.Dispose();
        _renderer = null;
        DisposeTextResources();
    }

    private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled && (_isPressed || _keyboardPressed))
        {
            _isPressed = false;
            _keyboardPressed = false;
            _capturedPointerId = 0;
            _pressTarget = 0f;
            _lightTarget = 0f;
            _pullTargetX = 0f;
            _pullTargetY = 0f;
            ScheduleTick();
        }

        InvalidateGlass();
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (_keyboardPressed)
        {
            _keyboardPressed = false;
            _pressTarget = 0f;
            _lightTarget = 0f;
            ScheduleTick();
        }
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _renderer?.Dispose();
        _renderer = null;
        DisposeCachedLayout();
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

    private void ScheduleTick()
    {
        if (_isLoaded)
        {
            _animHandle.Schedule();
        }
        else
        {
            InvalidateGlass();
        }
    }

    private bool OnTick(float dt)
    {
        bool rm = GlassConfig.IsReducedMotion();
        bool m1 = _pressSpring.Step(_pressTarget, GlassSprings.Press, dt, rm);
        bool m2 = _lightSpring.Step(
            _lightTarget,
            _lightTarget > _lightSpring.X ? GlassSprings.LightRise : GlassSprings.LightFade,
            dt,
            rm);
        bool m3 = _pullXSpring.Step(_pullTargetX, s_pullSpringParams, dt, rm);
        bool m4 = _pullYSpring.Step(_pullTargetY, s_pullSpringParams, dt, rm);

        if (_swapActive)
        {
            double elapsed = GlassFrameLoop.NowSeconds - _swapStartSec;
            if (elapsed >= 0.34 + _text.Length * 0.01)
            {
                _swapActive = false;
            }
        }

        InvalidateGlass();
        return m1 || m2 || m3 || m4 || _swapActive;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;

        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        float cx = (float)ActualWidth * 0.5f;
        float cy = (float)ActualHeight * 0.5f;
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _isPressed = true;
        _capturedPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);

        _downX = x;
        _downY = y;
        _pressOriginX = x - cx;
        _pressOriginY = y - cy;
        _pointerX = _pressOriginX;
        _pointerY = _pressOriginY;
        _pressTarget = 1f;
        _pullTargetX = 0f;
        _pullTargetY = 0f;
        _lightTarget = GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight;

        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed || e.Pointer.PointerId != _capturedPointerId) return;

        PointerPoint pt = e.GetCurrentPoint(this);
        float cx = (float)ActualWidth * 0.5f;
        float cy = (float)ActualHeight * 0.5f;
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _pointerX = x - cx;
        _pointerY = y - cy;

        if (_pull && !GlassConfig.IsReducedMotion())
        {
            const float maxPull = 9f;
            _pullTargetX = GlassMath.RubberBand((x - _downX) * 0.35f, maxPull, 0.55f);
            _pullTargetY = GlassMath.RubberBand((y - _downY) * 0.35f, maxPull, 0.55f);
            ScheduleTick();
        }
        else
        {
            InvalidateGlass();
        }

        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed || e.Pointer.PointerId != _capturedPointerId) return;

        PointerPoint pt = e.GetCurrentPoint(this);
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _isPressed = false;
        _capturedPointerId = 0;
        ReleasePointerCapture(e.Pointer);

        _pressTarget = 0f;
        _lightTarget = 0f;
        _pullTargetX = 0f;
        _pullTargetY = 0f;
        ScheduleTick();

        const float slop = 12f;
        if (IsEnabled && x >= -slop && x <= ActualWidth + slop && y >= -slop && y <= ActualHeight + slop)
        {
            OnClicked();
        }

        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed || e.Pointer.PointerId != _capturedPointerId) return;

        _isPressed = false;
        _capturedPointerId = 0;
        ReleasePointerCapture(e.Pointer);

        _pressTarget = 0f;
        _lightTarget = 0f;
        _pullTargetX = 0f;
        _pullTargetY = 0f;
        ScheduleTick();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed) return;

        _isPressed = false;
        _capturedPointerId = 0;
        _pressTarget = 0f;
        _lightTarget = 0f;
        _pullTargetX = 0f;
        _pullTargetY = 0f;
        ScheduleTick();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsEnabled) return;

        if (e.Key == VirtualKey.Space)
        {
            if (!e.KeyStatus.WasKeyDown)
            {
                _keyboardPressed = true;
                _pressOriginX = 0f;
                _pressOriginY = 0f;
                _pointerX = 0f;
                _pointerY = 0f;
                _pressTarget = 1f;
                _lightTarget = GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight;
                ScheduleTick();
            }

            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            if (!e.KeyStatus.WasKeyDown)
            {
                _pressOriginX = 0f;
                _pressOriginY = 0f;
                _pointerX = 0f;
                _pointerY = 0f;
                if (!GlassConfig.IsReducedMotion())
                {
                    _pressSpring.V = MathF.Max(_pressSpring.V, 7.5f);
                    _lightSpring.X = GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight;
                    ScheduleTick();
                }

                OnClicked();
            }

            e.Handled = true;
        }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space && _keyboardPressed)
        {
            _keyboardPressed = false;
            _pressTarget = 0f;
            _lightTarget = 0f;
            ScheduleTick();
            if (IsEnabled)
            {
                OnClicked();
            }

            e.Handled = true;
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 0f || h <= 0f) return;

        CanvasDrawingSession session = args.DrawingSession;
        using CanvasActiveLayer? disabledLayer = !IsEnabled ? session.CreateLayer(0.42f) : null;

        _renderer ??= new GlassRenderer();
        float dpi = sender.Dpi;
        float inset = _shadowInsetDip;
        float pxOff = _pullXSpring.X;
        float pyOff = _pullYSpring.X;
        float cx = w * 0.5f + pxOff;
        float cy = h * 0.5f + pyOff;
        float hw = MathF.Max((w - inset * 2f) * 0.5f, 1f);
        float hh = MathF.Max((h - inset * 2f) * 0.5f, 1f);
        float maxGrowFactor = 1f + (6f / MathF.Max(hw, 24f));
        float swell = MathF.Min(1f + _pressSpring.X * 0.065f, maxGrowFactor);
        float strain = Math.Clamp((MathF.Abs(pxOff) - MathF.Abs(pyOff)) / 140f, -0.055f, 0.055f);
        float stretchX = MathF.Max(swell + strain, 0.85f);
        float stretchY = MathF.Max(swell - strain, 0.85f);

        float cr = MathF.Min(_cornerRadiusDip, MathF.Min(hw, hh));
        GlassPalette p = GlassConfig.Palette;
        GlassSurface effectiveSurface = Surface;
        float len = MathF.Sqrt(_pointerX * _pointerX + _pointerY * _pointerY);
        float ldX = (_lightSpring.X > 0.01f && len > 2f) ? _pointerX / len : 0.55f;
        float ldY = (_lightSpring.X > 0.01f && len > 2f) ? _pointerY / len : -0.83f;
        GlassBackdropLayout.BackdropPair? pair = GetBackdropPair(sender);

        _renderer.DrawLens(
            session,
            sender,
            new GlassDrawParams
            {
                ViewWidth = w,
                ViewHeight = h,
                CenterX = cx,
                CenterY = cy,
                HalfW = hw,
                HalfH = hh,
                StretchX = stretchX,
                StretchY = stretchY,
                CornerRadius = cr,
                Dpi = dpi,
                Surface = effectiveSurface,
                Material = _material,
                TintColor = _tintColor,
                TintMix = _tintMix,
                Optics = GlassOptics.ForSurface(effectiveSurface),
                Palette = p,
                LightDirX = ldX,
                LightDirY = ldY,
                LightMix = _lightSpring.X > 0.01f ? 0.78f : 0f,
                PointerX = _pressOriginX,
                PointerY = _pressOriginY,
                PointerRadius = Math.Clamp(MathF.Max(hw, hh) * 1.4f, 36f, 180f),
                PointerStrength = _lightSpring.X,
                ShadowOffset = 6f,
                ShadowSoft = 5f + _pressSpring.X * 3f,
                ShadowOpacity = p.IsDark ? 0.14f : 0.04f
            },
            pair);

        // Draw content moving & scaling harmoniously with press swell + gel pull
        Matrix3x2 prevTransform = session.Transform;
        float contentScaleX = 1f + _pressSpring.X * 0.028f + strain * 0.5f;
        float contentScaleY = 1f + _pressSpring.X * 0.028f - strain * 0.5f;
        session.Transform = Matrix3x2.CreateScale(contentScaleX, contentScaleY)
                          * Matrix3x2.CreateTranslation(cx, cy)
                          * prevTransform;
        try
        {
            Color fg;
            if (_customTextColor.HasValue)
            {
                fg = _customTextColor.Value;
            }
            else if (_material == GlassMaterial.Tinted && !GlassColor.IsTransparent(_tintColor))
            {
                fg = GlassColor.Luminance(_tintColor) > 0.62
                    ? GlassColor.FromHex(0x1D1D1F)
                    : GlassColor.White;
            }
            else
            {
                fg = p.Text;
            }

            var (_, _, _, iconSz) = GetSizeMetrics(_buttonSize);
            float gap = _icon.HasValue && _text.Length > 0 ? 8f : 0f;
            CanvasTextLayout? textLayout = EnsureCachedLayout(sender);
            float textW = textLayout != null ? _cachedTextWidth : 0f;

            float totalW = textW + (_icon.HasValue ? iconSz : 0f) + gap;
            float cursorX = -totalW * 0.5f;

            if (_icon.HasValue && _iconAtStart)
            {
                GlassIcons.Draw(session, sender, _icon.Value, cursorX + iconSz * 0.5f, 0f, iconSz, fg, iconSz * 0.115f);
                cursorX += iconSz + gap;
            }

            if (textLayout != null)
            {
                if (_swapActive)
                {
                    EnsureGlyphCache(sender, textLayout, _text);
                    DrawSwappingText(session, cursorX, _cachedTextOffsetY, fg, 4.5f, _swapStartSec);
                }
                else
                {
                    session.DrawTextLayout(textLayout, cursorX, _cachedTextOffsetY, fg);
                }

                cursorX += textW + gap;
            }

            if (_icon.HasValue && !_iconAtStart)
            {
                GlassIcons.Draw(session, sender, _icon.Value, cursorX + iconSz * 0.5f, 0f, iconSz, fg, iconSz * 0.115f);
            }
        }
        finally
        {
            session.Transform = prevTransform;
        }
    }

    private void DrawSwappingText(
        CanvasDrawingSession session,
        float startX,
        float lineTopY,
        Color baseColor,
        float riseDip,
        double swapStartSec)
    {
        float elapsed = (float)(GlassFrameLoop.NowSeconds - swapStartSec);
        float baseAlpha = baseColor.A / 255f;
        float[] xs = _cachedGlyphX;
        CanvasTextLayout?[] glyphs = _cachedGlyphLayouts;

        for (int i = 0; i < glyphs.Length; i++)
        {
            CanvasTextLayout? glyph = glyphs[i];
            if (glyph == null) continue;
            float prog = Math.Clamp((elapsed - i * 0.010f) / 0.25f, 0f, 1f);
            float inv = 1f - prog;
            float ease = 1f - inv * inv * inv;
            Color chColor = GlassColor.WithAlpha(baseColor, baseAlpha * ease);
            session.DrawTextLayout(glyph, startX + xs[i], lineTopY + (1f - ease) * riseDip, chColor);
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
        _cachedTextWidth = MathF.Max((float)bounds.Width, (float)trailingBounds.Width);
        _cachedTextOffsetY = -(float)(bounds.Top + bounds.Height * 0.5);
        _glyphCacheBuilt = false;
        return layout;
    }

    private void EnsureGlyphCache(ICanvasResourceCreator resourceCreator, CanvasTextLayout layout, string text)
    {
        if (_glyphCacheBuilt) return;

        CanvasTextFormat format = EnsureTextFormat();
        var xs = new List<float>(text.Length);
        var glyphs = new List<CanvasTextLayout?>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            int charLen = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            if (char.IsWhiteSpace(text[i]))
            {
                xs.Add(0f);
                glyphs.Add(null);
            }
            else
            {
                CanvasTextLayoutRegion[] regions = layout.GetCharacterRegions(i, charLen);
                if (regions.Length > 0)
                {
                    xs.Add((float)regions[0].LayoutBounds.X);
                    glyphs.Add(new CanvasTextLayout(resourceCreator, text.Substring(i, charLen), format, 0f, 0f));
                }
                else
                {
                    xs.Add(0f);
                    glyphs.Add(null);
                }
            }

            if (charLen == 2) i++;
        }

        _cachedGlyphX = xs.ToArray();
        _cachedGlyphLayouts = glyphs.ToArray();
        _glyphCacheBuilt = true;
    }

    private CanvasTextFormat EnsureTextFormat()
    {
        if (_textFormat == null)
        {
            var (_, _, textSize, _) = GetSizeMetrics(_buttonSize);
            _textFormat = new CanvasTextFormat
            {
                FontFamily = GlassConfig.FontFamily,
                FontSize = textSize,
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
        for (int i = 0; i < _cachedGlyphLayouts.Length; i++)
        {
            _cachedGlyphLayouts[i]?.Dispose();
        }

        _cachedGlyphLayouts = Array.Empty<CanvasTextLayout?>();
        _cachedTextLayout?.Dispose();
        _cachedTextLayout = null;
        _cachedLayoutText = null;
        _cachedTextWidth = 0f;
        _cachedTextOffsetY = 0f;
        _cachedGlyphX = Array.Empty<float>();
        _glyphCacheBuilt = false;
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
            return _cachedTextWidth;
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

    private static (float Height, float PadH, float TextSize, float IconSize) GetSizeMetrics(GlassButtonSize size) => size switch
    {
        GlassButtonSize.Xs => (32f, 12f, 12f, 14f),
        GlassButtonSize.Sm => (38f, 16f, 13f, 15f),
        GlassButtonSize.Md => (44f, 20f, 14.5f, 17f),
        GlassButtonSize.Lg => (52f, 24f, 16f, 19f),
        GlassButtonSize.Xl => (64f, 30f, 18f, 22f),
        _ => (44f, 20f, 14.5f, 17f)
    };
}
