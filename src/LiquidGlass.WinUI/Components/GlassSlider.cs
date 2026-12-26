using System;
using System.Numerics;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassSlider</c> (08 Slide) — ported 1:1 from <c>GlassSlider.kt</c>:
/// <list type="bullet">
///   <item>Resting state (<c>open = 0</c>): solid creamy white pill (<c>49.5×25.5</c> DIP on a clean 11 DIP
///   capsule track, <c>#FFFFFF</c>→<c>#ECEEF2</c> in both light and dark themes).</item>
///   <item>Held / dragged (<c>open -> 1</c> on <c>Press</c>): swells into a wide clear refractive lens
///   (<c>88×43</c> DIP) with <c>PRESS_LEAD</c> offset and velocity-driven squash &amp; stretch, refracting the
///   accent/track boundary underneath.</item>
///   <item>Supports pointer drag, track jump, mouse wheel adjustment, and keyboard arrows.</item>
/// </list>
/// </summary>
public class GlassSlider : UserControl
{
    private static readonly SpringParams ScrubParams = new(30f, 1.0f);
    private static readonly Color PillBottomColor = GlassColor.FromHex(0xECEEF2);

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;

    private float _value = 0.4f;
    private Color _accentColor = GlassColor.FromHex(0x3291FF);

    private GlassRenderer? _renderer;
    private CanvasRenderTarget? _sceneTarget;
    private CanvasLinearGradientBrush? _pillBrush;
    private InputSystemCursor? _handCursor;

    private readonly SpringState _valSpring = new(0.4f, 0f);
    private readonly SpringState _openSpring = new(0f, 0f); // 0 resting white pill, 1 wide clear refractive lens
    private float _smoothStretch;

    private uint? _capturedPointerId;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _pressed;
    private float _dragStartX;
    private float _dragStartVal = 0.4f;

    public float Value
    {
        get => _value;
        set
        {
            float next = Math.Clamp(value, 0f, 1f);
            if (_value != next)
            {
                _value = next;
                if (!_isLoaded || GlassConfig.IsReducedMotion())
                {
                    _valSpring.Snap(next);
                    _canvas.Invalidate();
                }
                else
                {
                    ScheduleTick();
                }

                OnValueChanged?.Invoke(next);
            }
        }
    }

    public Color AccentColor
    {
        get => _accentColor;
        set
        {
            _accentColor = value;
            _canvas.Invalidate();
        }
    }

    public Action<float>? OnValueChanged { get; set; }

    public GlassSlider()
    {
        _canvas = new CanvasControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };

        var root = new Grid
        {
            Background = new SolidColorBrush(GlassColor.Transparent)
        };
        root.Children.Add(_canvas);
        Content = root;

        IsTabStop = true;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = () => _canvas.Invalidate();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
        PointerWheelChanged += OnPointerWheelChanged;
        KeyDown += OnKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (!_canvasHooked)
        {
            _canvas.Draw += OnCanvasDraw;
            _canvas.CreateResources += OnCanvasCreateResources;
            _canvasHooked = true;
        }
        EnsureHandCursor();
        GlassConfig.AddThemeListener(_themeListener);
        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        GlassConfig.RemoveThemeListener(_themeListener);
        ReleaseHandCursor();
        _animHandle.Stop();
        _pressed = false;
        _capturedPointerId = null;
        if (_canvasHooked)
        {
            _canvas.Draw -= OnCanvasDraw;
            _canvas.CreateResources -= OnCanvasCreateResources;
            _canvasHooked = false;
        }
        DisposeRenderResources();
    }

    private void EnsureHandCursor()
    {
        if (_handCursor == null)
        {
            try
            {
                _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
                ProtectedCursor = _handCursor;
            }
            catch
            {
                // Ignore cursor creation errors in non-interactive hosts.
            }
        }
    }

    private void ReleaseHandCursor()
    {
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        DisposeRenderResources();
    }

    private void DisposeRenderResources()
    {
        _pillBrush?.Dispose();
        _pillBrush = null;
        _sceneTarget?.Dispose();
        _sceneTarget = null;
        _renderer?.Dispose();
        _renderer = null;
    }

    private void ScheduleTick()
    {
        if (_isLoaded)
        {
            _animHandle.Schedule();
        }
    }

    private bool OnTick(float dt)
    {
        bool rm = GlassConfig.IsReducedMotion();
        bool m1 = _valSpring.Step(_value, ScrubParams, dt, rm);
        bool m2 = _openSpring.Step(_pressed ? 1f : 0f, GlassSprings.Press, dt, rm);

        // Smoothed velocity squash & stretch (RangeSlider.tsx:124-126)
        float targetStretch = Math.Clamp(_valSpring.V * 0.045f, -0.07f, 0.07f);
        _smoothStretch += (targetStretch - _smoothStretch) * Math.Clamp(dt * 18f, 0f, 1f);
        if (Math.Abs(_smoothStretch) < 1e-4f && !m1)
        {
            _smoothStretch = 0f;
        }

        _canvas.Invalidate();
        return m1 || m2 || _pressed || Math.Abs(_smoothStretch) > 1e-4f;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus(FocusState.Pointer);

        float w = (float)ActualWidth;
        float padH = 26f;
        float trackW = Math.Max(w - padH * 2f, 1f);
        float x = (float)pt.Position.X;

        _pressed = true;
        float curKnobX = padH + trackW * Math.Clamp(_valSpring.X, 0f, 1f);
        bool hitThumb = Math.Abs(x - curKnobX) <= 34f;
        float startV;
        if (hitThumb)
        {
            startV = _value;
        }
        else
        {
            float jumped = Math.Clamp((x - padH) / trackW, 0f, 1f);
            Value = jumped;
            startV = jumped;
        }

        _dragStartX = x;
        _dragStartVal = startV;
        _capturedPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        float w = (float)ActualWidth;
        float padH = 26f;
        float trackW = Math.Max(w - padH * 2f, 1f);
        float x = (float)e.GetCurrentPoint(this).Position.X;

        float dx = x - _dragStartX;
        Value = Math.Clamp(_dragStartVal + dx / trackW, 0f, 1f);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        _pressed = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value)
        {
            return;
        }

        _pressed = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressed)
        {
            _pressed = false;
            _capturedPointerId = null;
            ScheduleTick();
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            float step = (delta / 120f) * 0.05f;
            Value = Math.Clamp(_value + step, 0f, 1f);
            e.Handled = true;
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left:
            case VirtualKey.Down:
                Value = Math.Clamp(_value - 0.05f, 0f, 1f);
                e.Handled = true;
                break;
            case VirtualKey.Right:
            case VirtualKey.Up:
                Value = Math.Clamp(_value + 0.05f, 0f, 1f);
                e.Handled = true;
                break;
            case VirtualKey.Home:
                Value = 0f;
                e.Handled = true;
                break;
            case VirtualKey.End:
                Value = 1f;
                e.Handled = true;
                break;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double desiredW = 280.0;
        double desiredH = 58.0;
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var result = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(result);
        return result;
    }

    private void EnsureSceneTarget(ICanvasResourceCreator resourceCreator, float w, float h, float dpi)
    {
        if (_sceneTarget == null ||
            Math.Abs((float)_sceneTarget.Size.Width - w) > 0.5f ||
            Math.Abs((float)_sceneTarget.Size.Height - h) > 0.5f ||
            Math.Abs(_sceneTarget.Dpi - dpi) > 0.5f)
        {
            _sceneTarget?.Dispose();
            _sceneTarget = new CanvasRenderTarget(resourceCreator, w, h, dpi);
        }
    }

    private void DrawTrack(
        CanvasDrawingSession sc,
        GlassPalette p,
        float w,
        float padH,
        float cy,
        float trackH,
        float cur,
        float fillEnd)
    {
        float trackW = Math.Max(1f, w - padH * 2f);
        float trackR = trackH * 0.5f;
        float top = cy - trackR;

        // 1. Clean inactive track (zero dots)
        sc.FillRoundedRectangle(padH, top, trackW, trackH, trackR, trackR, p.Track);

        // 2. Active accent track
        if (cur > 0.004f)
        {
            float fillW = Math.Max(trackH, fillEnd - padH);
            sc.FillRoundedRectangle(padH, top, fillW, trackH, trackR, trackR, _accentColor);
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 0f || h <= 0f)
        {
            return;
        }

        CanvasDrawingSession session = args.DrawingSession;
        GlassPalette p = GlassConfig.Palette;
        float dpi = sender.Dpi;

        float padH = 26f;
        float trackW = Math.Max(w - padH * 2f, 1f);
        float cy = h * 0.5f;
        float cur = Math.Clamp(_valSpring.X, 0f, 1f);
        float open = Math.Clamp(_openSpring.X, -0.12f, 1.15f);
        float pc = Math.Clamp(open, 0f, 1f);
        float trackH = 11f;

        // Design units (RangeSlider.tsx:52-55): REST = 49.5x25.5 DIP (23.5x12.5 half), LENS = 88x43 DIP (43x21 half), PRESS_LEAD = 7.5 DIP
        const float restHw = 23.5f;
        const float restHh = 12.5f;
        const float heldHw = 43f;
        const float heldHh = 21f;
        float thumbHw = restHw + (heldHw - restHw) * open;
        float thumbHh = restHh + (heldHh - restHh) * open;

        float inset = thumbHw * (1f - 0.44f * pc);
        float rawX = padH + trackW * cur - 7.5f * pc;
        float minKnobX = Math.Min(padH * 0.35f + inset, w * 0.5f);
        float maxKnobX = Math.Max(w - padH * 0.35f - inset, w * 0.5f);
        float knobX = Math.Clamp(rawX, minKnobX, maxKnobX);
        float fillEnd = Math.Clamp(padH + trackW * cur, padH + trackH, Math.Max(padH + trackH, w - padH));

        float stretchX = 1f + Math.Abs(_smoothStretch);
        float stretchY = 1f - Math.Abs(_smoothStretch) * 0.45f;
        float effHw = Math.Max(1f, thumbHw * stretchX);
        float effHh = Math.Max(1f, thumbHh * stretchY);

        bool lensActive = pc > 0.01f;
        if (lensActive)
        {
            EnsureSceneTarget(sender, w, h, dpi);
            if (_sceneTarget == null)
            {
                return;
            }

            using (CanvasDrawingSession sc = _sceneTarget.CreateDrawingSession())
            {
                sc.Clear(GlassColor.Transparent);
                DrawTrack(sc, p, w, padH, cy, trackH, cur, fillEnd);
            }

            session.DrawImage(_sceneTarget);

            _renderer ??= new GlassRenderer();
            _renderer.DrawLens(
                session,
                sender,
                new GlassDrawParams
                {
                    ViewWidth = w,
                    ViewHeight = h,
                    CenterX = knobX,
                    CenterY = cy,
                    HalfW = thumbHw,
                    HalfH = thumbHh,
                    StretchX = stretchX,
                    StretchY = stretchY,
                    CornerRadius = thumbHh,
                    Dpi = dpi,
                    Surface = GlassSurface.Clear,
                    Optics = GlassOptics.LensCapsule with
                    {
                        BevelDip = 11f + 10f * pc,
                        RefractionDip = (6f + 22f * pc) * pc,
                        Magnification = 0.03f * pc,
                        Dispersion = 0.24f * pc,
                        FrostAmount = 0f,
                        BlurPx = 0f
                    },
                    Palette = p,
                    ShadowOffset = (3f + 4f * pc) * pc,
                    ShadowSoft = 6f + 8f * pc,
                    ShadowOpacity = (p.IsDark ? 0.20f : 0.12f) * pc,
                    BackFallbackColor = p.IsDark ? GlassColor.FromHex(0x23252A) : GlassColor.FromHex(0xF5F6F9)
                },
                _sceneTarget);
        }
        else
        {
            DrawTrack(session, p, w, padH, cy, trackH, cur, fillEnd);
        }

        // 4. Resting creamy white pill (#FFFFFF -> #ECEEF2 in both themes), cross-fades smoothly out as pc -> 1
        float frostCover = (1f - pc) * (1f - pc * 0.75f);
        if (frostCover > 0.01f)
        {
            float a = Math.Clamp(frostCover, 0f, 1f);
            float rectL = knobX - effHw;
            float rectT = cy - effHh;
            float rectW = effHw * 2f;
            float rectH = effHh * 2f;

            // Soft elevation shadow beneath the white resting pill
            Color shadowColor = GlassColor.WithAlpha(GlassColor.Black, (p.IsDark ? 0.26f : 0.11f) * a);
            session.FillRoundedRectangle(
                rectL + 0.5f,
                rectT + 2.2f,
                Math.Max(1f, rectW - 1.0f),
                rectH + 0.4f,
                effHh,
                effHh,
                shadowColor);

            _pillBrush ??= new CanvasLinearGradientBrush(sender, GlassColor.White, PillBottomColor);
            _pillBrush.StartPoint = new Vector2(knobX, cy - effHh);
            _pillBrush.EndPoint = new Vector2(knobX, cy + effHh);
            _pillBrush.Opacity = a;
            session.FillRoundedRectangle(rectL, rectT, rectW, rectH, effHh, effHh, _pillBrush);

            session.DrawRoundedRectangle(
                rectL,
                rectT,
                rectW,
                rectH,
                effHh,
                effHh,
                GlassColor.WithAlpha(GlassColor.Black, 0.09f * a),
                0.85f);
        }
    }
}
