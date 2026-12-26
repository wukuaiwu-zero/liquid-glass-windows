using System;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Base glass container control (analogous to <c>GlassSurfaceView</c> in liquid-glass-android).
/// Draws the refractive / frosted glass slab behind its <see cref="InnerContent"/>, tracks pointer press
/// springs and pinned pointer light, preserves explicit per-view surfaces across theme switches,
/// and consumes zero CPU/GPU ticks when settled.
/// </summary>
[ContentProperty(Name = nameof(InnerContent))]
public class GlassSurfaceView : UserControl
{
    private readonly Grid _rootGrid;
    private readonly CanvasControl _canvas;
    private readonly ContentPresenter _contentPresenter;
    private readonly SpringState _pressSpring = new(0f, 0f);
    private readonly SpringState _lightSpring = new(0f, 0f);
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropUpdated;

    private GlassRenderer? _renderer;
    private GlassBackdropLayout? _backdrop;
    private InputSystemCursor? _handCursor;
    private SolidColorBrush? _hitTestBrush;
    private bool _cursorIsHand;
    private bool _canvasHooked;
    private bool _isPressed;
    private uint? _capturedPointerId;

    private GlassSurface? _explicitSurface;
    private GlassMaterial _glassMaterial = GlassMaterial.Clear;
    private Color _glassTintColor = GlassColor.Transparent;
    private float _glassTintMix;
    private float _cornerRadiusDip = 24f;
    private GlassOptics _optics;
    private bool _interactive;
    private bool _liveBackdrop;
    private float _shadowOffsetDip = 8f;
    private float _shadowSoftDip = 12f;
    private float _shadowOpacity = 0.06f;
    private float _shadowInsetDip = 6f;
    private bool _squircleCorners = true;
    private Thickness _contentPadding;
    private object? _innerContent;

    private float _pressTarget;
    private float _lightTarget;
    private float _pressOriginX;
    private float _pressOriginY;
    private float _pointerX;
    private float _pointerY;

    /// <summary>Raised when <see cref="Interactive"/> is true and a press releases inside bounds.</summary>
    public event EventHandler? Clicked;

    public GlassSurface GlassSurface
    {
        get => _explicitSurface ?? GlassConfig.DefaultSurface;
        set
        {
            _explicitSurface = value;
            _optics = GlassOptics.ForSurface(value);
            InvalidateGlass();
        }
    }

    /// <summary>Clears an explicit surface override so this control follows <see cref="GlassConfig.DefaultSurface"/>.</summary>
    public void ClearExplicitSurface()
    {
        _explicitSurface = null;
        _optics = GlassOptics.ForSurface(GlassSurface);
        InvalidateGlass();
    }

    public GlassMaterial GlassMaterial
    {
        get => _glassMaterial;
        set
        {
            if (_glassMaterial != value)
            {
                _glassMaterial = value;
                InvalidateGlass();
            }
        }
    }

    public Color GlassTintColor
    {
        get => _glassTintColor;
        set
        {
            if (_glassTintColor != value)
            {
                _glassTintColor = value;
                InvalidateGlass();
            }
        }
    }

    public float GlassTintMix
    {
        get => _glassTintMix;
        set
        {
            if (MathF.Abs(_glassTintMix - value) > 0.0001f)
            {
                _glassTintMix = value;
                InvalidateGlass();
            }
        }
    }

    public float CornerRadiusDip
    {
        get => _cornerRadiusDip;
        set
        {
            if (MathF.Abs(_cornerRadiusDip - value) > 0.0001f)
            {
                _cornerRadiusDip = value;
                InvalidateGlass();
            }
        }
    }

    public GlassOptics Optics
    {
        get => _optics;
        set
        {
            _optics = value ?? GlassOptics.ForSurface(GlassSurface);
            InvalidateGlass();
        }
    }

    public bool Interactive
    {
        get => _interactive;
        set
        {
            if (_interactive != value)
            {
                _interactive = value;
                _rootGrid.Background = value
                    ? (_hitTestBrush ??= new SolidColorBrush(GlassColor.Transparent))
                    : null;
                UpdateCursor();
            }
        }
    }

    public bool LiveBackdrop
    {
        get => _liveBackdrop;
        set => _liveBackdrop = value;
    }

    public float ShadowOffsetDip
    {
        get => _shadowOffsetDip;
        set
        {
            if (MathF.Abs(_shadowOffsetDip - value) > 0.0001f)
            {
                _shadowOffsetDip = value;
                InvalidateGlass();
            }
        }
    }

    public float ShadowSoftDip
    {
        get => _shadowSoftDip;
        set
        {
            if (MathF.Abs(_shadowSoftDip - value) > 0.0001f)
            {
                _shadowSoftDip = value;
                InvalidateGlass();
            }
        }
    }

    public float ShadowOpacity
    {
        get => _shadowOpacity;
        set
        {
            if (MathF.Abs(_shadowOpacity - value) > 0.0001f)
            {
                _shadowOpacity = value;
                InvalidateGlass();
            }
        }
    }

    public float ShadowInsetDip
    {
        get => _shadowInsetDip;
        set
        {
            if (MathF.Abs(_shadowInsetDip - value) > 0.0001f)
            {
                _shadowInsetDip = value;
                InvalidateGlass();
            }
        }
    }

    public bool SquircleCorners
    {
        get => _squircleCorners;
        set
        {
            if (_squircleCorners != value)
            {
                _squircleCorners = value;
                InvalidateGlass();
            }
        }
    }

    public Thickness ContentPadding
    {
        get => _contentPadding;
        set
        {
            _contentPadding = value;
            _contentPresenter.Padding = value;
        }
    }

    public object? InnerContent
    {
        get => _innerContent;
        set
        {
            _innerContent = value;
            _contentPresenter.Content = value;
        }
    }

    public GlassSurfaceView()
    {
        _optics = GlassOptics.ForSurface(GlassSurface);
        _themeListener = OnThemeChanged;
        _backdropUpdated = InvalidateGlass;
        _animHandle = GlassFrameLoop.Create(OnAnimationTick);

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _contentPresenter = new ContentPresenter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Padding = _contentPadding
        };

        _rootGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _rootGrid.Children.Add(_canvas);
        _rootGrid.Children.Add(_contentPresenter);

        Content = _rootGrid;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
    }

    private void UpdateCursor()
    {
        if (!IsLoaded) return;
        if (_cursorIsHand == _interactive) return;
        try
        {
            if (_interactive)
            {
                _handCursor ??= InputSystemCursor.Create(InputSystemCursorShape.Hand);
                ProtectedCursor = _handCursor;
            }
            else
            {
                ProtectedCursor = null;
                _handCursor?.Dispose();
                _handCursor = null;
            }
            _cursorIsHand = _interactive;
        }
        catch
        {
            // Cursor creation may fail before dispatcher/window initialization.
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.AddThemeListener(_themeListener);
        if (_explicitSurface == null)
        {
            _optics = GlassOptics.ForSurface(GlassSurface);
        }

        if (!_canvasHooked)
        {
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }

        _renderer ??= new GlassRenderer();
        AttachBackdropConsumer();
        UpdateCursor();
        InvalidateGlass();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.RemoveThemeListener(_themeListener);
        DetachBackdropConsumer();
        _animHandle.Stop();
        _isPressed = false;
        _capturedPointerId = null;
        _pressTarget = 0f;
        _lightTarget = 0f;

        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;
        _cursorIsHand = false;

        if (_canvasHooked)
        {
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }

        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnThemeChanged()
    {
        if (_explicitSurface == null)
        {
            _optics = GlassOptics.ForSurface(GlassSurface);
        }

        InvalidateGlass();
    }

    private void AttachBackdropConsumer()
    {
        GlassBackdropLayout? found = GlassBackdropLayout.FindNearest(this);
        if (!ReferenceEquals(_backdrop, found))
        {
            _backdrop?.UnregisterConsumer(_backdropUpdated);
            _backdrop = found;
            _backdrop?.RegisterConsumer(_backdropUpdated);
        }
    }

    private void DetachBackdropConsumer()
    {
        _backdrop?.UnregisterConsumer(_backdropUpdated);
        _backdrop = null;
    }

    private bool OnAnimationTick(float dt)
    {
        bool rm = GlassConfig.IsReducedMotion();
        bool movingA = _pressSpring.Step(_pressTarget, GlassSprings.Press, dt, rm);
        bool movingB = _lightSpring.Step(
            _lightTarget,
            _lightTarget > 0.001f ? GlassSprings.LightRise : GlassSprings.LightFade,
            dt,
            rm);
        InvalidateGlass();
        return movingA || movingB;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_interactive || !IsEnabled || _isPressed) return;

        PointerPoint pp = e.GetCurrentPoint(this);
        if (pp.PointerDeviceType == PointerDeviceType.Mouse && !pp.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pt = pp.Position;
        float cx = (float)ActualWidth * 0.5f;
        float cy = (float)ActualHeight * 0.5f;
        float lx = (float)pt.X - cx;
        float ly = (float)pt.Y - cy;

        _isPressed = true;
        _capturedPointerId = e.Pointer.PointerId;
        _pressOriginX = lx;
        _pressOriginY = ly;
        _pointerX = lx;
        _pointerY = ly;
        _pressTarget = 1f;
        _lightTarget = GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight;
        CapturePointer(e.Pointer);
        _animHandle.Schedule();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_interactive || !IsEnabled || !_isPressed) return;
        if (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value) return;

        Point pt = e.GetCurrentPoint(this).Position;
        _pointerX = (float)pt.X - (float)ActualWidth * 0.5f;
        _pointerY = (float)pt.Y - (float)ActualHeight * 0.5f;
        InvalidateGlass();
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed) return;
        if (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value) return;

        _isPressed = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);
        _pressTarget = 0f;
        _lightTarget = 0f;
        _animHandle.Schedule();

        Point pt = e.GetCurrentPoint(this).Position;
        if (pt.X >= 0 && pt.X <= ActualWidth && pt.Y >= 0 && pt.Y <= ActualHeight)
        {
            Clicked?.Invoke(this, EventArgs.Empty);
        }

        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed) return;
        if (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value) return;

        _isPressed = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);
        _pressTarget = 0f;
        _lightTarget = 0f;
        _animHandle.Schedule();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed) return;
        if (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value) return;

        _isPressed = false;
        _capturedPointerId = null;
        _pressTarget = 0f;
        _lightTarget = 0f;
        _animHandle.Schedule();
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 0f || h <= 0f) return;

        float pad = _shadowInsetDip;
        float halfW = Math.Max(w * 0.5f - pad, 1f);
        float halfH = Math.Max(h * 0.5f - pad, 1f);
        float scale = 1f + _pressSpring.X * 0.045f;
        float lightLen = MathF.Sqrt(_pointerX * _pointerX + _pointerY * _pointerY);
        float ldX = (_lightSpring.X > 0.01f && lightLen > 4f) ? _pointerX / lightLen : 0.55f;
        float ldY = (_lightSpring.X > 0.01f && lightLen > 4f) ? _pointerY / lightLen : -0.83f;

        if (_backdrop == null)
        {
            AttachBackdropConsumer();
        }
        GlassBackdropLayout.BackdropPair? pair = _backdrop?.GetBackdropPairFor(this, sender, forceRefresh: _liveBackdrop);

        float maxSide = Math.Max(halfW, halfH) * 2f;
        float radiusDip = Math.Clamp(
            maxSide * GlassLightSpec.SizeRatio,
            GlassLightSpec.SizeMinDip,
            GlassLightSpec.SizeMaxDip);
        GlassPalette palette = GlassConfig.Palette;
        float effectiveShadowOp = _shadowOpacity <= 0f
            ? 0f
            : palette.IsDark ? Math.Min(_shadowOpacity * 2.2f, 0.24f) : _shadowOpacity;

        _renderer ??= new GlassRenderer();
        _renderer.DrawLens(
            args.DrawingSession,
            sender,
            new GlassDrawParams
            {
                ViewWidth = w,
                ViewHeight = h,
                CenterX = w * 0.5f,
                CenterY = h * 0.5f,
                HalfW = halfW,
                HalfH = halfH,
                StretchX = scale,
                StretchY = scale,
                CornerRadius = _cornerRadiusDip,
                Dpi = sender.Dpi,
                Surface = GlassSurface,
                Material = _glassMaterial,
                TintColor = _glassTintColor,
                TintMix = _glassTintMix,
                Optics = _optics,
                Palette = palette,
                LightDirX = ldX,
                LightDirY = ldY,
                LightMix = _lightSpring.X > 0.01f ? 0.72f : 0.0f,
                PointerX = _pressOriginX,
                PointerY = _pressOriginY,
                PointerRadius = radiusDip,
                PointerStrength = Math.Clamp(_lightSpring.X, 0f, 1f),
                ShadowOffset = _shadowOffsetDip,
                ShadowSoft = _shadowSoftDip,
                ShadowOpacity = effectiveShadowOp,
                Squircle = _squircleCorners
            },
            pair);
    }

    /// <summary>Ensure glass background updates cleanly if parent content changes or scrolls.</summary>
    public void RefreshBackdrop()
    {
        if (_backdrop == null)
        {
            AttachBackdropConsumer();
        }
        _backdrop?.MarkBackdropDirty();
        InvalidateGlass();
    }

    protected void InvalidateGlass()
    {
        _canvas.Invalidate();
    }

    protected float CurrentPressAmount() => _pressSpring.X;
}
