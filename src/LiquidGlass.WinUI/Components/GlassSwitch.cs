using System;
using System.Collections.Generic;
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
/// <c>GlassSwitch</c> (09 Flip) — ported 1:1 from <c>GlassSwitch.kt</c>:
/// <list type="bullet">
///   <item>Clean 137:60 capsule track (<c>68×30</c> DIP, zero inner glyphs) with a wide 81:51 white pill
///   knob (<c>40×25.2</c> DIP).</item>
///   <item>Pressing, dragging, or flicking (<c>&gt;= 0.11 DIP/ms</c> over 80ms) swells the knob
///   (<c>1.48×</c>) into a clear refractive liquid lens while crossing the track, then settles back into
///   a crisp creamy white pill.</item>
///   <item>Supports Space/Enter keyboard toggling.</item>
/// </list>
/// </summary>
public class GlassSwitch : UserControl
{
    // Exact springs from Switch.tsx:93-95: drag (40, 1), settle (15, 0.70), press (16, 0.60)
    private static readonly SpringParams SettleParams = new(15f, 0.70f);
    private static readonly Color PillBottomColor = GlassColor.FromHex(0xECEEF2);

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;

    private bool _checked;
    private Color _activeColor = GlassColor.FromHex(0x34C759);

    private GlassRenderer? _renderer;
    private CanvasRenderTarget? _sceneTarget;
    private CanvasLinearGradientBrush? _pillBrush;
    private InputSystemCursor? _handCursor;

    private readonly SpringState _posSpring = new(0f, 0f);
    private readonly SpringState _lensSpring = new(0f, 0f); // 0 resting white pill, 1 clear refractive lens

    private readonly List<(float X, long TimeMs)> _touchTrail = new(12);
    private uint? _capturedPointerId;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _pressed;
    private bool _dragging;
    private float _startPos;
    private float _dragPos;
    private float _downX;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked != value)
            {
                _checked = value;
                if (!_isLoaded || GlassConfig.IsReducedMotion())
                {
                    _posSpring.Snap(value ? 1f : 0f);
                    _lensSpring.Snap(0f);
                    _canvas.Invalidate();
                }
                else
                {
                    ScheduleTick();
                }

                OnCheckedChanged?.Invoke(value);
            }
        }
    }

    public Color ActiveColor
    {
        get => _activeColor;
        set
        {
            _activeColor = value;
            _canvas.Invalidate();
        }
    }

    public Action<bool>? OnCheckedChanged { get; set; }

    public GlassSwitch()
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

        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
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
        KeyDown += OnKeyDown;
    }

    public void SetCheckedImmediate(bool value)
    {
        Checked = value;
        _posSpring.Snap(value ? 1f : 0f);
        _lensSpring.Snap(0f);
        _animHandle.Stop();
        _canvas.Invalidate();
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
        _dragging = false;
        _capturedPointerId = null;
        _touchTrail.Clear();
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
        float target = _dragging ? _dragPos : (_checked ? 1f : 0f);
        bool m1 = _posSpring.Step(target, _dragging ? GlassSprings.Drag : SettleParams, dt, rm);
        bool travelling = !_dragging && Math.Abs(_posSpring.X - target) > 0.08f;
        bool m2 = _lensSpring.Step((_pressed || _dragging || travelling) ? 1f : 0f, GlassSprings.Press, dt, rm);
        _canvas.Invalidate();
        return m1 || m2 || _pressed || _dragging;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus(FocusState.Pointer);

        float x = (float)pt.Position.X;
        _pressed = true;
        _dragging = false;
        _downX = x;
        _startPos = _checked ? 1f : 0f;
        _dragPos = Math.Clamp(_posSpring.X, 0f, 1f);
        _touchTrail.Clear();
        _touchTrail.Add((x, GlassFrameLoop.NowMilliseconds));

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

        const float trackW = 68f;
        const float knobW = 40f;
        const float knobPad = 2.4f;
        float travel = Math.Max(trackW - knobW - knobPad * 2f, 1f);

        float x = (float)e.GetCurrentPoint(this).Position.X;
        long nowMs = GlassFrameLoop.NowMilliseconds;
        _touchTrail.Add((x, nowMs));
        while (_touchTrail.Count > 2 && nowMs - _touchTrail[0].TimeMs > 80L)
        {
            _touchTrail.RemoveAt(0);
        }

        float dx = x - _downX;
        if (!_dragging && Math.Abs(dx) > 3f)
        {
            _dragging = true;
        }

        if (_dragging)
        {
            _dragPos = Math.Clamp(_startPos + dx / travel, 0f, 1f);
            ScheduleTick();
        }

        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        float speedDipMs = 0f;
        if (_touchTrail.Count >= 2)
        {
            (float firstX, long firstT) = _touchTrail[0];
            (float lastX, long lastT) = _touchTrail[_touchTrail.Count - 1];
            long span = lastT - firstT;
            if (span >= 1L && span <= 160L)
            {
                speedDipMs = (lastX - firstX) / span;
            }
        }

        bool wasDragging = _dragging;
        _pressed = false;
        _dragging = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);

        // Exact flick rule from Switch.tsx:149 (FLICK.speed = 0.11 DIP/ms)
        bool next;
        if (!wasDragging)
        {
            next = !_checked;
        }
        else if (Math.Abs(speedDipMs) >= 0.11f)
        {
            next = speedDipMs > 0f;
        }
        else
        {
            next = _dragPos > 0.5f;
        }

        Checked = next;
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
        _dragging = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressed || _dragging)
        {
            _pressed = false;
            _dragging = false;
            _capturedPointerId = null;
            ScheduleTick();
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space || e.Key == VirtualKey.Enter)
        {
            Checked = !_checked;
            e.Handled = true;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // 68x30 DIP track centered inside 88x50 DIP view so 1.48x lens swell never clips.
        double desiredW = 88.0;
        double desiredH = 50.0;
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

        const float trackW = 68f;
        const float trackH = 30f;
        float trackLeft = (w - trackW) * 0.5f;
        float cy = h * 0.5f;
        float t = Math.Clamp(_posSpring.X, -0.08f, 1.08f);
        float tc = Math.Clamp(t, 0f, 1f);
        float lens = Math.Clamp(_lensSpring.X, -0.10f, 1.18f);
        float pc = Math.Clamp(lens, 0f, 1f);

        Color trackColor = GlassColor.Blend(p.Track, _activeColor, tc);
        float trackR = trackH * 0.5f;

        // Wide pill knob (81:51 -> 40x25.2 DIP at rest, swelling 1.48x when pressed/crossing)
        const float knobPad = 2.4f;
        const float restHw = 20f;
        const float restHh = 12.6f;
        const float lensScale = 1.48f;
        float knobHw = Math.Max(1f, restHw * (1f + (lensScale - 1f) * lens));
        float knobHh = Math.Max(1f, restHh * (1f + (lensScale - 1f) * lens));
        float travel = Math.Max(trackW - knobPad * 2f - restHw * 2f, 1f);
        float knobCx = trackLeft + knobPad + restHw + travel * t;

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
                sc.FillRoundedRectangle(trackLeft, cy - trackR, trackW, trackH, trackR, trackR, trackColor);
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
                    CenterX = knobCx,
                    CenterY = cy,
                    HalfW = knobHw,
                    HalfH = knobHh,
                    CornerRadius = knobHh,
                    Dpi = dpi,
                    Surface = GlassSurface.Clear,
                    Optics = GlassOptics.LensCapsule with
                    {
                        BevelDip = 11f + 6f * pc,
                        RefractionDip = (6f + 16f * pc) * pc,
                        Magnification = 0.05f * pc,
                        Dispersion = 0.24f * pc,
                        FrostAmount = 0f,
                        BlurPx = 0f
                    },
                    Palette = p,
                    ShadowOffset = 3.5f * pc,
                    ShadowSoft = 7f,
                    ShadowOpacity = (p.IsDark ? 0.20f : 0.11f) * pc,
                    BackFallbackColor = p.IsDark ? GlassColor.FromHex(0x23252A) : GlassColor.FromHex(0xF5F6F9)
                },
                _sceneTarget);
        }
        else
        {
            session.FillRoundedRectangle(trackLeft, cy - trackR, trackW, trackH, trackR, trackR, trackColor);
        }

        // Resting creamy white pill (#FFFFFF -> #ECEEF2 in both themes)
        float frostCover = (1f - pc) * (1f - pc * 0.72f);
        if (frostCover > 0.01f)
        {
            float a = Math.Clamp(frostCover, 0f, 1f);
            float rectL = knobCx - knobHw;
            float rectT = cy - knobHh;
            float rectW = knobHw * 2f;
            float rectH = knobHh * 2f;

            Color shadowColor = GlassColor.WithAlpha(GlassColor.Black, (p.IsDark ? 0.24f : 0.11f) * a);
            session.FillRoundedRectangle(
                rectL + 0.5f,
                rectT + 1.8f,
                Math.Max(1f, rectW - 1.0f),
                rectH + 0.4f,
                knobHh,
                knobHh,
                shadowColor);

            _pillBrush ??= new CanvasLinearGradientBrush(sender, GlassColor.White, PillBottomColor);
            _pillBrush.StartPoint = new Vector2(knobCx, cy - knobHh);
            _pillBrush.EndPoint = new Vector2(knobCx, cy + knobHh);
            _pillBrush.Opacity = a;
            session.FillRoundedRectangle(rectL, rectT, rectW, rectH, knobHh, knobHh, _pillBrush);

            session.DrawRoundedRectangle(
                rectL,
                rectT,
                rectW,
                rectH,
                knobHh,
                knobHh,
                GlassColor.WithAlpha(GlassColor.Black, 0.08f * a),
                0.8f);
        }
    }
}
