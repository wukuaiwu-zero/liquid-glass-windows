using System;
using System.Collections.Generic;
using System.Numerics;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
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
using Windows.UI;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassSlideToConfirm</c> (06 Drag) — ported 1:1 from <c>GlassSlideToConfirm.kt</c>:
/// <list type="bullet">
///   <item>Idle: thumb rests at start; continuous 2.0s band shimmer crosses the dim instruction label.</item>
///   <item>Drag: clear refractive lens swells (<c>+12%</c>), stretches with speed (<c>+20% W / -12% H</c>),
///   pulls a trailing accent fill (<c>Tail: ω=17, ζ=0.8</c>) connected by a pinching liquid bridge, and
///   bulges the surrounding track membrane (<c>Membrane: ω=24, ζ=0.32</c>).</item>
///   <item>Confirm (reaching end while dragging, releasing &gt;= 0.88, or flick &gt;= 0.6 DIP/ms past 0.5):
///   track collapses from left into a circle around the thumb (<c>Draw: ω=13.4, ζ=1</c>), confirmed label
///   appears beside it, thumb dissolves into <see cref="AccentColor"/>, pops (<c>+12%</c>), and its 3-point
///   chevron bends smoothly into a checkmark.</item>
/// </list>
/// </summary>
public class GlassSlideToConfirm : UserControl
{
    // Exact springs from glass-slide-to-confirm.tsx
    private static readonly SpringParams TailParams = new(17f, 0.8f);
    private static readonly SpringParams MembraneParams = new(24f, 0.32f);
    private static readonly SpringParams DrawParams = new(13.4f, 1.0f);
    private static readonly SpringParams MorphParams = new(20f, 1.0f);
    private static readonly SpringParams HomeParams = new(22f, 0.75f);

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;

    private string _label = "Slide to confirm";
    private string _confirmedLabel = "Confirmed";
    private Color _accentColor = GlassColor.FromHex(0x3291FF);
    private bool _fillTrail = true;

    private GlassRenderer? _renderer;
    private CanvasRenderTarget? _trackTarget;
    private CanvasTextFormat? _labelFormat;
    private CanvasTextFormat? _statusFormat;
    private CanvasStrokeStyle? _markStrokeStyle;
    private CanvasTextLayout? _labelLayout;
    private string? _labelLayoutText;
    private float _labelLayoutW;
    private float _labelLayoutH;
    private string? _labelLayoutFont;
    private CanvasTextLayout? _statusLayout;
    private string? _statusLayoutText;
    private float _statusLayoutW;
    private float _statusLayoutH;
    private string? _statusLayoutFont;
    private CanvasLinearGradientBrush? _shimmerBrush;
    private readonly CanvasGradientStop[] _shimmerStops = new CanvasGradientStop[3];
    private bool _shimmerHasKey;
    private Color _shimmerKeyMuted;
    private Color _shimmerKeyHighlight;
    private CanvasGeometry? _markGeom;
    private float _markGeomCx = float.NaN;
    private float _markGeomCy = float.NaN;
    private float _markGeomMorph = float.NaN;
    private string? _cachedFontFamily;
    private InputSystemCursor? _handCursor;

    private bool _staticTrackDirty = true;
    private float _staticTrackW;
    private float _staticTrackH;
    private float _staticTrackDpi;
    private bool _staticTrackDark;
    private Color _staticTrackAccent;
    private string _staticTrackLabel = string.Empty;

    private readonly SpringState _posSpring = new(0f, 0f);      // 0..1 thumb progress
    private readonly SpringState _tailSpring = new(0f, 0f);     // trailing fill tail
    private readonly SpringState _liftSpring = new(0f, 0f);     // 0 resting, 1 held/moving
    private readonly SpringState _swellSpring = new(0f, 0f);    // track membrane bulge
    private readonly SpringState _collapseSpring = new(0f, 0f); // 0 full track, 1 drawn into circle around thumb
    private readonly SpringState _morphSpring = new(0f, 0f);    // 0 chevron -> 1 checkmark
    private readonly SpringState _popSpring = new(0f, 0f);      // check arrival pop

    private readonly List<(float X, long TimeMs)> _touchTrail = new(12);
    private uint? _capturedPointerId;
    private long _visibilityCallbackToken;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _dragging;
    private bool _reopening;
    private bool _homing;
    private bool _greeted;
    private float _dragStartX;
    private float _dragStartProg;
    private float _dragTarget;
    private float _shimmerPhase;

    public string Label
    {
        get => _label;
        set
        {
            _label = value ?? string.Empty;
            _staticTrackDirty = true;
            _canvas.Invalidate();
        }
    }

    public string ConfirmedLabel
    {
        get => _confirmedLabel;
        set
        {
            _confirmedLabel = value ?? string.Empty;
            _canvas.Invalidate();
        }
    }

    public Color AccentColor
    {
        get => _accentColor;
        set
        {
            _accentColor = value;
            _staticTrackDirty = true;
            _canvas.Invalidate();
        }
    }

    public bool FillTrail
    {
        get => _fillTrail;
        set
        {
            _fillTrail = value;
            _canvas.Invalidate();
        }
    }

    public Action? OnConfirmed { get; set; }

    public bool Confirmed { get; private set; }

    public GlassSlideToConfirm()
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
        _themeListener = () =>
        {
            _staticTrackDirty = true;
            _canvas.Invalidate();
            if (_isLoaded && !Confirmed && !GlassConfig.IsReducedMotion() && Visibility == Visibility.Visible)
            {
                ScheduleTick();
            }
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
    }

    public void Reset()
    {
        if (!Confirmed && _dragTarget == 0f)
        {
            return;
        }

        Confirmed = false;
        _greeted = false;
        _dragTarget = 0f;
        if (_collapseSpring.X > 0.12f)
        {
            _reopening = true;
        }
        else
        {
            _reopening = false;
            _homing = true;
        }

        ScheduleTick();
    }

    private void CommitConfirm()
    {
        if (Confirmed)
        {
            return;
        }

        Confirmed = true;
        _dragging = false;
        _reopening = false;
        _dragTarget = 1f;
        _capturedPointerId = null;
        ReleasePointerCaptures();
        OnConfirmed?.Invoke();
        ScheduleTick();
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
        _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityPropertyChanged);
        if (!GlassConfig.IsReducedMotion() && !Confirmed && Visibility == Visibility.Visible)
        {
            ScheduleTick();
        }

        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        GlassConfig.RemoveThemeListener(_themeListener);
        ReleaseHandCursor();
        if (_visibilityCallbackToken != 0)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }

        _animHandle.Stop();
        _dragging = false;
        _capturedPointerId = null;
        _touchTrail.Clear();
        _staticTrackDirty = true;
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

    private void OnVisibilityPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_isLoaded && Visibility == Visibility.Visible && !Confirmed && !GlassConfig.IsReducedMotion())
        {
            ScheduleTick();
        }
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        DisposeDeviceResources();
    }

    private void DisposeDeviceResources()
    {
        _shimmerBrush?.Dispose();
        _shimmerBrush = null;
        _shimmerHasKey = false;
        _labelLayout?.Dispose();
        _labelLayout = null;
        _labelLayoutText = null;
        _statusLayout?.Dispose();
        _statusLayout = null;
        _statusLayoutText = null;
        _markGeom?.Dispose();
        _markGeom = null;
        _markGeomCx = float.NaN;
        _trackTarget?.Dispose();
        _trackTarget = null;
        _renderer?.Dispose();
        _renderer = null;
        _staticTrackDirty = true;
    }

    private void DisposeRenderResources()
    {
        DisposeDeviceResources();
        _labelFormat?.Dispose();
        _labelFormat = null;
        _statusFormat?.Dispose();
        _statusFormat = null;
        _markStrokeStyle?.Dispose();
        _markStrokeStyle = null;
        _cachedFontFamily = null;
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

        // Reopening waits at the right end until the track opens (REOPEN = 0.09), then flies home
        if (_reopening && _collapseSpring.X <= 0.09f)
        {
            _reopening = false;
            _homing = true;
        }

        float targetPos = (Confirmed || _reopening)
            ? 1f
            : _dragging ? _dragTarget : 0f;
        SpringParams posParams = _dragging
            ? GlassSprings.Drag
            : _homing ? HomeParams : GlassSprings.Slide;

        bool m1 = _posSpring.Step(targetPos, posParams, dt, rm);
        if (!m1)
        {
            _homing = false;
        }

        bool m2 = _tailSpring.Step(_posSpring.X, TailParams, dt, rm);
        bool traveling = !_dragging && !Confirmed && !_reopening && Math.Abs(_posSpring.X - targetPos) > 0.04f;
        bool m3 = _liftSpring.Step((_dragging || traveling) ? 1f : 0f, GlassSprings.Press, dt, rm);
        bool m4 = _swellSpring.Step(_dragging ? 1f : 0f, MembraneParams, dt, rm);

        float collapseGoal = (Confirmed && _posSpring.X >= 0.92f) ? 1f : 0f;
        bool m5 = _collapseSpring.Step(collapseGoal, DrawParams, dt, rm);

        bool fullyDrawn = Confirmed && _collapseSpring.X >= 0.94f;
        if (fullyDrawn && !_greeted && !rm)
        {
            _greeted = true;
            _popSpring.V += 18f;
        }

        float morphGoal = (Confirmed && _collapseSpring.X >= 0.65f) ? 1f : 0f;
        bool m6 = _morphSpring.Step(morphGoal, MorphParams, dt, rm);
        bool m7 = _popSpring.Step(0f, GlassSprings.HoverX, dt, rm);

        bool shimmerWanted = _isLoaded && Visibility == Visibility.Visible && !Confirmed && !rm && _collapseSpring.X < 0.35f;
        bool springsActive = m1 || m2 || m3 || m4 || m5 || m6 || m7 || _dragging || _reopening;
        if (shimmerWanted)
        {
            // 2.0-second shimmer sweep (SHIMMER.seconds = 2)
            _shimmerPhase = (_shimmerPhase + dt * 0.50f) % 1f;
        }

        _canvas.Invalidate();
        return springsActive || shimmerWanted;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Confirmed || _reopening)
        {
            return;
        }

        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        float w = (float)ActualWidth;
        float h = (float)ActualHeight;
        const float pad = 8f;
        const float innerPad = 4f;
        float thumbR = Math.Max((h - pad * 2f) * 0.5f - innerPad, 16f);
        float travel = Math.Max(w - pad * 2f - innerPad * 2f - thumbR * 2f, 1f);
        float x = (float)pt.Position.X;

        float thumbCx = pad + innerPad + thumbR + _posSpring.X * travel;
        if (Math.Abs(x - thumbCx) <= thumbR * 1.6f)
        {
            Focus(FocusState.Pointer);
            _dragging = true;
            _dragStartX = x;
            _dragStartProg = _posSpring.X;
            _touchTrail.Clear();
            _touchTrail.Add((x, GlassFrameLoop.NowMilliseconds));
            _capturedPointerId = e.Pointer.PointerId;
            CapturePointer(e.Pointer);
            ScheduleTick();
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || Confirmed || _reopening ||
            (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        float w = (float)ActualWidth;
        float h = (float)ActualHeight;
        const float pad = 8f;
        const float innerPad = 4f;
        float thumbR = Math.Max((h - pad * 2f) * 0.5f - innerPad, 16f);
        float travel = Math.Max(w - pad * 2f - innerPad * 2f - thumbR * 2f, 1f);
        float x = (float)e.GetCurrentPoint(this).Position.X;
        long nowMs = GlassFrameLoop.NowMilliseconds;

        float dx = x - _dragStartX;
        _dragTarget = Math.Clamp(_dragStartProg + dx / travel, -0.06f, 1f);
        _touchTrail.Add((x, nowMs));
        while (_touchTrail.Count > 2 && nowMs - _touchTrail[0].TimeMs > 80L)
        {
            _touchTrail.RemoveAt(0);
        }

        // Reaching the end confirms immediately while pointer is still down
        if (_dragTarget >= 0.985f)
        {
            CommitConfirm();
            e.Handled = true;
            return;
        }

        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        FinishDrag(chose: true, e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        FinishDrag(chose: false, e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging)
        {
            FinishDrag(chose: false, null);
        }
    }

    private void FinishDrag(bool chose, Pointer? pointer)
    {
        _dragging = false;
        _capturedPointerId = null;
        if (pointer != null)
        {
            ReleasePointerCapture(pointer);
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

        bool flicked = speedDipMs >= 0.6f && _dragTarget >= 0.5f;
        if (chose && (_dragTarget >= 0.88f || flicked))
        {
            CommitConfirm();
        }
        else
        {
            _dragTarget = 0f;
            ScheduleTick();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double desiredW = 300.0;
        double desiredH = 72.0; // Extra vertical room for membrane bulge + thumb swell
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var result = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(result);
        return result;
    }

    private void EnsureFormatsAndStyles()
    {
        string fontFamily = GlassConfig.FontFamily;
        if (_labelFormat == null || _statusFormat == null || _cachedFontFamily != fontFamily)
        {
            _labelFormat?.Dispose();
            _statusFormat?.Dispose();

            _labelFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = 15f,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };

            _statusFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = 15f,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Right,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };

            _cachedFontFamily = fontFamily;
        }

        _markStrokeStyle ??= new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round,
            LineJoin = CanvasLineJoin.Round
        };
    }

    private void EnsureTrackTarget(ICanvasResourceCreator resourceCreator, float w, float h, float dpi)
    {
        if (_trackTarget == null ||
            Math.Abs((float)_trackTarget.Size.Width - w) > 0.5f ||
            Math.Abs((float)_trackTarget.Size.Height - h) > 0.5f ||
            Math.Abs(_trackTarget.Dpi - dpi) > 0.5f)
        {
            _trackTarget?.Dispose();
            _trackTarget = new CanvasRenderTarget(resourceCreator, w, h, dpi);
            _staticTrackDirty = true;
        }
    }

    private CanvasTextLayout EnsureLabelLayout(ICanvasResourceCreator resourceCreator, float w, float h)
    {
        float reqW = Math.Max(1f, w);
        float reqH = Math.Max(1f, h);
        if (_labelLayout == null ||
            _labelLayoutText != _label ||
            _labelLayoutFont != _cachedFontFamily ||
            Math.Abs(_labelLayoutW - reqW) > 0.5f ||
            Math.Abs(_labelLayoutH - reqH) > 0.5f)
        {
            _labelLayout?.Dispose();
            _labelLayout = new CanvasTextLayout(resourceCreator, _label, _labelFormat!, reqW, reqH);
            _labelLayoutText = _label;
            _labelLayoutFont = _cachedFontFamily;
            _labelLayoutW = reqW;
            _labelLayoutH = reqH;
        }

        return _labelLayout;
    }

    private CanvasTextLayout EnsureStatusLayout(ICanvasResourceCreator resourceCreator, float rightX, float h)
    {
        float reqW = Math.Max(1f, rightX);
        float reqH = Math.Max(1f, h);
        if (_statusLayout == null ||
            _statusLayoutText != _confirmedLabel ||
            _statusLayoutFont != _cachedFontFamily ||
            Math.Abs(_statusLayoutW - reqW) > 0.5f ||
            Math.Abs(_statusLayoutH - reqH) > 0.5f)
        {
            _statusLayout?.Dispose();
            _statusLayout = new CanvasTextLayout(resourceCreator, _confirmedLabel, _statusFormat!, reqW, reqH);
            _statusLayoutText = _confirmedLabel;
            _statusLayoutFont = _cachedFontFamily;
            _statusLayoutW = reqW;
            _statusLayoutH = reqH;
        }

        return _statusLayout;
    }

    private CanvasLinearGradientBrush EnsureShimmerBrush(
        ICanvasResourceCreator resourceCreator,
        Color baseColor,
        Color highlightColor)
    {
        if (_shimmerBrush == null ||
            !_shimmerHasKey ||
            _shimmerKeyMuted != baseColor ||
            _shimmerKeyHighlight != highlightColor)
        {
            _shimmerBrush?.Dispose();
            _shimmerStops[0] = new CanvasGradientStop { Position = 0f, Color = GlassColor.WithAlpha(baseColor, 0.78f) };
            _shimmerStops[1] = new CanvasGradientStop { Position = 0.5f, Color = GlassColor.WithAlpha(highlightColor, 1f) };
            _shimmerStops[2] = new CanvasGradientStop { Position = 1f, Color = GlassColor.WithAlpha(baseColor, 0.78f) };
            _shimmerBrush = new CanvasLinearGradientBrush(resourceCreator, _shimmerStops);
            _shimmerKeyMuted = baseColor;
            _shimmerKeyHighlight = highlightColor;
            _shimmerHasKey = true;
        }

        return _shimmerBrush;
    }

    private void DrawInstructionLabel(
        CanvasDrawingSession target,
        ICanvasResourceCreator resourceCreator,
        GlassPalette p,
        float w,
        float h,
        float shiftX,
        float fade,
        bool includeShimmer)
    {
        if (fade <= 0.01f || string.IsNullOrEmpty(_label) || _labelFormat == null)
        {
            return;
        }

        float tx = w * 0.5f + 16f + shiftX;
        float cy = h * 0.5f;
        CanvasTextLayout layout = EnsureLabelLayout(resourceCreator, w, h);

        if (includeShimmer && !Confirmed && !GlassConfig.IsReducedMotion())
        {
            float tw = Math.Max((float)layout.LayoutBounds.Width, 80f);
            float bandCenter = (tx - tw * 0.75f) + _shimmerPhase * (tw * 1.5f);
            const float halfSpread = 38f;

            CanvasLinearGradientBrush shimmerBrush = EnsureShimmerBrush(resourceCreator, p.TextMuted, p.Text);
            shimmerBrush.StartPoint = new Vector2(bandCenter - halfSpread, cy);
            shimmerBrush.EndPoint = new Vector2(bandCenter + halfSpread, cy);
            shimmerBrush.Opacity = Math.Clamp(fade, 0f, 1f);
            target.DrawTextLayout(layout, 16f + shiftX, 0f, shimmerBrush);
        }
        else
        {
            Color color = GlassColor.WithAlpha(p.TextMuted, fade);
            target.DrawTextLayout(layout, 16f + shiftX, 0f, color);
        }
    }

    private void DrawIdleTrackAndLabel(
        CanvasDrawingSession target,
        ICanvasResourceCreator resourceCreator,
        GlassPalette p,
        float w,
        float h,
        bool includeShimmer)
    {
        const float pad = 8f;
        float trackH = Math.Max(1f, h - pad * 2f);
        float trackW = Math.Max(1f, w - pad * 2f);
        float r = trackH * 0.5f;

        Color trackColor = p.IsDark
            ? GlassColor.WithAlpha(GlassColor.White, 0.10f)
            : GlassColor.WithAlpha(GlassColor.Black, 0.075f);
        target.FillRoundedRectangle(pad, pad, trackW, trackH, r, r, trackColor);

        DrawInstructionLabel(target, resourceCreator, p, w, h, shiftX: 0f, fade: 1f, includeShimmer: includeShimmer);
    }

    private void RenderTrackTexture(
        ICanvasResourceCreator resourceCreator,
        GlassPalette p,
        float w,
        float h,
        float dpi,
        float prog,
        float tailProg,
        float collapse,
        float bulgeAmp,
        float thumbCx,
        float thumbR,
        float travel)
    {
        EnsureTrackTarget(resourceCreator, w, h, dpi);
        if (_trackTarget == null)
        {
            return;
        }

        using CanvasDrawingSession c = _trackTarget.CreateDrawingSession();
        c.Clear(GlassColor.Transparent);

        const float pad = 8f;
        const float innerPad = 4f;
        float trackH = Math.Max(1f, h - pad * 2f);
        float r = trackH * 0.5f;
        float cy = h * 0.5f;

        // Track left retreats into the thumb as collapse goes 0 -> 1
        float leftOff = collapse * Math.Max(0f, w - pad * 2f - trackH);
        float trackLeft = pad + leftOff;
        float trackRight = w - pad;
        float morph = Math.Clamp(_morphSpring.X, 0f, 1f);
        float bedAlpha = Math.Clamp(1f - morph, 0f, 1f);

        if (bedAlpha > 0.01f && trackRight - trackLeft >= trackH - 1f)
        {
            Color bedColor = p.IsDark
                ? GlassColor.WithAlpha(GlassColor.White, 0.10f * bedAlpha)
                : GlassColor.WithAlpha(GlassColor.Black, 0.075f * bedAlpha);

            if (bulgeAmp > 0.3f && trackRight - trackLeft > trackH + 8f)
            {
                // Membrane bell bulge around the held thumb (BULGE = 0.043)
                float reach = Math.Max(thumbR * 1.45f, 1f);
                float x0 = trackLeft + r;
                float x1 = trackRight - r;
                const int steps = 20;

                using var pb = new CanvasPathBuilder(resourceCreator);
                pb.BeginFigure(x0, pad);
                for (int i = 0; i <= steps; i++)
                {
                    float x = x0 + (x1 - x0) * (i / (float)steps);
                    float dx = (x - thumbCx) / reach;
                    float up = bulgeAmp * MathF.Exp(-dx * dx);
                    pb.AddLine(x, pad - up);
                }

                // Right cap: -90 deg (-PI/2) sweep +180 deg (+PI) clockwise
                pb.AddArc(new Vector2(x1, cy), r, r, -MathF.PI * 0.5f, MathF.PI);

                for (int i = steps; i >= 0; i--)
                {
                    float x = x0 + (x1 - x0) * (i / (float)steps);
                    float dx = (x - thumbCx) / reach;
                    float down = bulgeAmp * MathF.Exp(-dx * dx);
                    pb.AddLine(x, h - pad + down);
                }

                // Left cap: +90 deg (+PI/2) sweep +180 deg (+PI) clockwise
                pb.AddArc(new Vector2(x0, cy), r, r, MathF.PI * 0.5f, MathF.PI);
                pb.EndFigure(CanvasFigureLoop.Closed);

                using CanvasGeometry bedGeom = CanvasGeometry.CreatePath(pb);
                c.FillGeometry(bedGeom, bedColor);
            }
            else
            {
                c.FillRoundedRectangle(trackLeft, pad, Math.Max(1f, trackRight - trackLeft), trackH, r, r, bedColor);
            }
        }

        // Trailing accent fill with pinching liquid bridge between tailCx and headCx
        if (_fillTrail && (prog > 0.008f || tailProg > 0.008f) && _morphSpring.X < 0.99f)
        {
            float baseStart = pad + innerPad + thumbR;
            float tailCx = Math.Max(baseStart + Math.Clamp(tailProg, 0f, 1f) * travel, trackLeft + innerPad + thumbR);
            float headCx = Math.Max(baseStart + Math.Clamp(prog, 0f, 1f) * travel, tailCx);
            float gap = Math.Max(headCx - tailCx, 0f);
            float fillLeft = Math.Min(trackLeft + innerPad, headCx - thumbR);
            float topY = cy - thumbR;
            float botY = cy + thumbR;
            float fillShow = Math.Clamp((Math.Max(headCx, tailCx) - baseStart) / 8f, 0f, 1f) * (1f - morph);

            if (fillShow > 0.01f)
            {
                Color fillColor = GlassColor.WithAlpha(_accentColor, 0.92f * fillShow);
                if (gap > 2f && tailCx > fillLeft + thumbR)
                {
                    float waist = Math.Min(0.20f * gap, 0.72f * thumbR);
                    float midX = tailCx + gap * 0.5f;

                    using var pb = new CanvasPathBuilder(resourceCreator);
                    pb.BeginFigure(fillLeft + thumbR, botY);
                    pb.AddArc(new Vector2(fillLeft + thumbR, cy), thumbR, thumbR, MathF.PI * 0.5f, MathF.PI);
                    pb.AddLine(tailCx, topY);
                    pb.AddCubicBezier(
                        new Vector2(midX, topY + waist),
                        new Vector2(midX, topY + waist),
                        new Vector2(headCx, topY));
                    pb.AddArc(new Vector2(headCx, cy), thumbR, thumbR, -MathF.PI * 0.5f, MathF.PI);
                    pb.AddCubicBezier(
                        new Vector2(midX, botY - waist),
                        new Vector2(midX, botY - waist),
                        new Vector2(tailCx, botY));
                    pb.AddLine(fillLeft + thumbR, botY);
                    pb.EndFigure(CanvasFigureLoop.Closed);

                    using CanvasGeometry fillGeom = CanvasGeometry.CreatePath(pb);
                    c.FillGeometry(fillGeom, fillColor);
                }
                else
                {
                    float fillW = Math.Max(thumbR * 2f, (headCx + thumbR) - fillLeft);
                    c.FillRoundedRectangle(fillLeft, topY, fillW, thumbR * 2f, thumbR, thumbR, fillColor);
                }
            }
        }

        // Dim instruction label + continuous band shimmer (refracted through the sliding glass thumb)
        float clampedProg = Math.Clamp(prog, 0f, 1f);
        float fade = Math.Clamp((1f - 0.72f * clampedProg) * (1f - Math.Clamp(collapse * 3f, 0f, 1f)), 0f, 1f);
        if (fade > 0.01f)
        {
            float shiftX = 12f * clampedProg;
            DrawInstructionLabel(c, resourceCreator, p, w, h, shiftX, fade, includeShimmer: true);
        }

        // Confirmed status label standing cleanly to the left of the collapsed thumb circle
        float statusAlpha = Math.Clamp((collapse - 0.45f) / 0.55f, 0f, 1f);
        if (statusAlpha > 0.01f && !string.IsNullOrEmpty(_confirmedLabel) && _statusFormat != null)
        {
            float rightX = thumbCx - thumbR - 14f;
            if (rightX > 1f)
            {
                CanvasTextLayout statusLayout = EnsureStatusLayout(resourceCreator, rightX, h);
                c.DrawTextLayout(statusLayout, 0f, 0f, GlassColor.WithAlpha(p.Text, statusAlpha));
            }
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

        EnsureFormatsAndStyles();

        CanvasDrawingSession session = args.DrawingSession;
        GlassPalette p = GlassConfig.Palette;
        float dpi = sender.Dpi;

        const float pad = 8f;
        const float innerPad = 4f;
        float trackH = Math.Max(1f, h - pad * 2f);
        float thumbR = Math.Max(trackH * 0.5f - innerPad, 16f);
        float travel = Math.Max(w - pad * 2f - innerPad * 2f - thumbR * 2f, 1f);

        float prog = Math.Clamp(_posSpring.X, -0.05f, 1.03f);
        float lift = Math.Clamp(_liftSpring.X, 0f, 1.18f);
        float collapse = Math.Clamp(_collapseSpring.X, 0f, 1f);
        float morph = Math.Clamp(_morphSpring.X, 0f, 1f);
        float speedNorm = Math.Clamp(Math.Abs(_posSpring.V) * 0.32f, 0f, 1f);

        float thumbCx = pad + innerPad + thumbR + Math.Clamp(prog, 0f, 1f) * travel;
        float thumbCy = h * 0.5f;
        float bulgeAmp = Math.Max(_swellSpring.X, 0f) * trackH * 0.055f * (1f + 0.7f * speedNorm);

        bool isIdle = !_dragging && !Confirmed && !_reopening &&
                      lift < 0.01f && prog < 0.005f && _tailSpring.X < 0.005f &&
                      collapse < 0.01f && morph < 0.01f;

        if (isIdle)
        {
            // Draw idle track + shimmering label directly on hardware canvas (zero offscreen redraw per frame)
            DrawIdleTrackAndLabel(session, sender, p, w, h, includeShimmer: true);

            // Keep a static snapshot in _trackTarget for resting thumb lens refraction
            if (_staticTrackDirty || _trackTarget == null ||
                Math.Abs(_staticTrackW - w) > 0.5f ||
                Math.Abs(_staticTrackH - h) > 0.5f ||
                Math.Abs(_staticTrackDpi - dpi) > 0.5f ||
                _staticTrackDark != p.IsDark ||
                _staticTrackAccent != _accentColor ||
                _staticTrackLabel != _label)
            {
                EnsureTrackTarget(sender, w, h, dpi);
                if (_trackTarget != null)
                {
                    using CanvasDrawingSession tc = _trackTarget.CreateDrawingSession();
                    tc.Clear(GlassColor.Transparent);
                    DrawIdleTrackAndLabel(tc, sender, p, w, h, includeShimmer: false);
                }

                _staticTrackDirty = false;
                _staticTrackW = w;
                _staticTrackH = h;
                _staticTrackDpi = dpi;
                _staticTrackDark = p.IsDark;
                _staticTrackAccent = _accentColor;
                _staticTrackLabel = _label;
            }
        }
        else
        {
            _staticTrackDirty = true;
            RenderTrackTexture(
                sender, p, w, h, dpi,
                Math.Clamp(prog, 0f, 1f),
                Math.Clamp(_tailSpring.X, 0f, 1f),
                collapse, bulgeAmp, thumbCx, thumbR, travel);

            if (_trackTarget != null)
            {
                session.DrawImage(_trackTarget);
            }
        }

        float swell = 1f + lift * 0.12f + _popSpring.X * 0.12f;
        float stretchX = Math.Max(swell + speedNorm * 0.20f, 0.82f);
        float stretchY = Math.Max(swell - speedNorm * 0.12f, 0.82f);

        // Thumb glass: clear/default lens at idle & drag; dissolves into AccentColor tinted glass when confirmed
        _renderer ??= new GlassRenderer();
        _renderer.DrawLens(
            session,
            sender,
            new GlassDrawParams
            {
                ViewWidth = w,
                ViewHeight = h,
                CenterX = thumbCx,
                CenterY = thumbCy,
                HalfW = thumbR,
                HalfH = thumbR,
                StretchX = stretchX,
                StretchY = stretchY,
                CornerRadius = thumbR,
                Dpi = dpi,
                Surface = lift > 0.15f ? GlassSurface.Clear : GlassConfig.DefaultSurface,
                Material = morph > 0.5f ? GlassMaterial.Tinted : GlassMaterial.Clear,
                TintColor = morph > 0.02f ? _accentColor : GlassColor.Transparent,
                TintMix = morph * 0.90f,
                Optics = GlassOptics.LensCapsule with
                {
                    RefractionDip = 12f + lift * 12f,
                    Magnification = 0.08f * Math.Clamp(lift, 0f, 1f),
                    Dispersion = 0.28f + lift * 0.28f,
                    FrostAmount = (1f - Math.Clamp(lift, 0f, 1f)) * (1f - morph) * (p.IsDark ? 0.25f : 0.48f),
                    BlurPx = 0f
                },
                Palette = p,
                ShadowOffset = 4f,
                ShadowSoft = 7f,
                ShadowOpacity = p.IsDark ? 0.16f : 0.06f,
                BackFallbackColor = p.Surface
            },
            _trackTarget);

        // 3-point stroke morph from Chevron [9.5,5.5 -> 16,12 -> 9.5,18.5] to Check [4.5,12.75 -> 10.5,18.75 -> 19.5,5.25]
        if (_markGeom == null ||
            Math.Abs(_markGeomCx - thumbCx) > 0.01f ||
            Math.Abs(_markGeomCy - thumbCy) > 0.01f ||
            Math.Abs(_markGeomMorph - morph) > 0.0005f)
        {
            _markGeom?.Dispose();
            const float iconScale = 20f / 24f;
            float x0 = (9.5f + (4.5f - 9.5f) * morph - 12f) * iconScale;
            float y0 = (5.5f + (12.75f - 5.5f) * morph - 12f) * iconScale;
            float x1 = (16f + (10.5f - 16f) * morph - 12f) * iconScale;
            float y1 = (12f + (18.75f - 12f) * morph - 12f) * iconScale;
            float x2 = (9.5f + (19.5f - 9.5f) * morph - 12f) * iconScale;
            float y2 = (18.5f + (5.25f - 18.5f) * morph - 12f) * iconScale;

            using var markBuilder = new CanvasPathBuilder(sender);
            markBuilder.BeginFigure(thumbCx + x0, thumbCy + y0);
            markBuilder.AddLine(thumbCx + x1, thumbCy + y1);
            markBuilder.AddLine(thumbCx + x2, thumbCy + y2);
            markBuilder.EndFigure(CanvasFigureLoop.Open);

            _markGeom = CanvasGeometry.CreatePath(markBuilder);
            _markGeomCx = thumbCx;
            _markGeomCy = thumbCy;
            _markGeomMorph = morph;
        }

        Color markColor = (morph > 0.35f || (lift > 0.4f && prog > 0.15f && _fillTrail))
            ? GlassColor.White
            : p.Text;
        session.DrawGeometry(_markGeom, markColor, 2.3f, _markStrokeStyle);
    }
}
