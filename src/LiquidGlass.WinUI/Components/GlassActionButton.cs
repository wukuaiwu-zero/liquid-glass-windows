using System;
using System.Collections.Generic;
using System.Numerics;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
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

/// <summary>Lifecycle state of <see cref="GlassActionButton"/>.</summary>
public enum GlassActionState
{
    Idle,
    Loading,
    Done
}

/// <summary>
/// <c>GlassActionButton</c> (02 Merge) — matches <c>GlassActionButton.kt</c> / <c>glass-action-button.tsx</c>:
/// <list type="bullet">
///   <item><see cref="GlassActionState.Idle"/>: <c>[ Deploy to production ]  ( → )</c> — arrow floats apart on the right as a metaball droplet.</item>
///   <item><see cref="GlassActionState.Loading"/>: <c>[ Deploying…    ◌ ]</c> — droplet melts into the right end; spinner turns where the arrow was.</item>
///   <item><see cref="GlassActionState.Done"/>: <c>[ Deployed    ✓ ]</c> — self-drawing checkmark draws on the right while the glass pulses/swells and the label reveals letter-by-letter.</item>
/// </list>
/// </summary>
public class GlassActionButton : UserControl
{
    private static readonly SpringParams s_widthSpringParams = new(18f, 0.88f);
    private static readonly SpringParams s_checkSpringParams = new(16f, 0.95f);

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private GlassRenderer? _renderer;
    private GlassBackdropLayout? _backdropLayout;
    private CanvasTextFormat? _textFormat;
    private DispatcherQueueTimer? _defaultDelayTimer;
    private InputSystemCursor? _handCursor;

    // Cached GPU / DirectWrite draw resources (zero per-frame draw allocations at 120Hz)
    private CanvasTextLayout? _cachedLabelLayout;
    private string? _cachedLayoutLabel;
    private float _cachedLabelOffsetY;
    private float[] _cachedGlyphX = Array.Empty<float>();
    private CanvasTextLayout?[] _cachedGlyphLayouts = Array.Empty<CanvasTextLayout?>();
    private bool _glyphCacheBuilt;
    private CanvasGeometry? _spinnerArcGeom;
    private CanvasStrokeStyle? _roundStrokeStyle;

    // 1.0 = droplet separated out, 0.0 = melted completely into main pill
    private readonly SpringState _mergeSpring = new(1f, 0f);
    private readonly SpringState _pressSpring = new(0f, 0f);
    private readonly SpringState _pulseSpring = new(0f, 0f);
    private readonly SpringState _checkSpring = new(0f, 0f);
    private readonly SpringState _lightSpring = new(0f, 0f);
    private readonly SpringState _labelWidthSpring = new(0f, 0f);

    private string _idleLabel = "Deploy to production";
    private string _loadingLabel = "Deploying…";
    private string _doneLabel = "Deployed";
    private GlassSurface? _surfaceOverride;
    private Color _tintColor = GlassColor.Transparent;
    private float _tintMix;

    private float _mergeTarget = 1f;
    private float _pressTarget;
    private float _pulseHoldSec;
    private float _checkTarget;
    private float _lightTarget;
    private float _labelWidthTarget;
    private float _spinDeg;
    private float _pressOriginX;
    private float _pressOriginY;
    private double _swapStartSec;
    private bool _swapActive;
    private int _actionSeq;

    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _isPressed;
    private bool _keyboardPressed;
    private uint _capturedPointerId;

    public GlassActionButton()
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
            SyncLabelTarget(animateSwap: false);
            InvalidateMeasure();
            InvalidateGlass();
        };
        _backdropListener = InvalidateGlass;

        float initW = MeasureTextWidth(null, _idleLabel);
        _labelWidthTarget = initW;
        _labelWidthSpring.Snap(initW);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsEnabledChanged += OnIsEnabledChanged;
        LostFocus += OnLostFocus;
        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
    }

    public string IdleLabel
    {
        get => _idleLabel;
        set
        {
            _idleLabel = value ?? string.Empty;
            if (State == GlassActionState.Idle)
            {
                DisposeCachedLayout();
                SyncLabelTarget(animateSwap: false);
            }

            InvalidateMeasure();
            InvalidateGlass();
        }
    }

    public string LoadingLabel
    {
        get => _loadingLabel;
        set
        {
            _loadingLabel = value ?? string.Empty;
            if (State == GlassActionState.Loading)
            {
                DisposeCachedLayout();
                SyncLabelTarget(animateSwap: false);
            }

            InvalidateMeasure();
            InvalidateGlass();
        }
    }

    public string DoneLabel
    {
        get => _doneLabel;
        set
        {
            _doneLabel = value ?? string.Empty;
            if (State == GlassActionState.Done)
            {
                DisposeCachedLayout();
                SyncLabelTarget(animateSwap: false);
            }

            InvalidateMeasure();
            InvalidateGlass();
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

    public Action<Action>? OnAction { get; set; }

    public GlassActionState State { get; private set; } = GlassActionState.Idle;

    public void StartAction()
    {
        if (State != GlassActionState.Idle) return;

        StopDefaultDelayTimer();
        int seq = ++_actionSeq;
        State = GlassActionState.Loading;
        _mergeTarget = 0f;
        _checkTarget = 0f;
        _checkSpring.Snap(0f);
        SyncLabelTarget(animateSwap: true);
        ScheduleTick();

        Action<Action>? cb = OnAction;
        if (cb != null)
        {
            cb(() =>
            {
                DispatcherQueue? dq = DispatcherQueue;
                if (dq != null && !dq.HasThreadAccess)
                {
                    dq.TryEnqueue(() =>
                    {
                        if (seq == _actionSeq) MarkDone();
                    });
                }
                else
                {
                    if (seq == _actionSeq) MarkDone();
                }
            });
        }
        else
        {
            DispatcherQueue? dq = DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (dq != null)
            {
                DispatcherQueueTimer timer = dq.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(1350);
                timer.IsRepeating = false;
                timer.Tick += (s, _) =>
                {
                    s.Stop();
                    if (ReferenceEquals(_defaultDelayTimer, s))
                    {
                        _defaultDelayTimer = null;
                    }

                    if (seq == _actionSeq && State == GlassActionState.Loading)
                    {
                        MarkDone();
                    }
                };
                _defaultDelayTimer = timer;
                timer.Start();
            }
            else
            {
                MarkDone();
            }
        }
    }

    public void MarkDone()
    {
        if (State == GlassActionState.Done) return;

        StopDefaultDelayTimer();
        State = GlassActionState.Done;
        _mergeTarget = 0f;
        _checkTarget = 1f;
        // Success swell pulse (`pulseHold` in glass-action-button.tsx: check 0.54s + wait 0.6s)
        _pulseHoldSec = 0.85f;
        SyncLabelTarget(animateSwap: true);
        ScheduleTick();
    }

    public void Reset()
    {
        StopDefaultDelayTimer();
        _actionSeq++;
        bool changed = State != GlassActionState.Idle;
        State = GlassActionState.Idle;
        _mergeTarget = 1f;
        _checkTarget = 0f;
        _pulseHoldSec = 0f;
        SyncLabelTarget(animateSwap: changed);
        ScheduleTick();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        const float inset = 8f * 2f;
        float maxLabel = MathF.Max(
            MeasureTextWidth(null, _idleLabel),
            MathF.Max(MeasureTextWidth(null, _loadingLabel), MeasureTextWidth(null, _doneLabel)));
        const float pillH = 48f;
        // Apart: padLeft(22) + label + padRight(20) + gap(12) + droplet(48)
        float maxTotalW = 22f + maxLabel + 20f + 12f + pillH;

        double desiredW = Math.Ceiling(maxTotalW + inset + 6f);
        double desiredH = Math.Ceiling(pillH + inset);
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var measured = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(measured);
        return measured;
    }

    private string ActiveLabel() => State switch
    {
        GlassActionState.Idle => _idleLabel,
        GlassActionState.Loading => _loadingLabel,
        GlassActionState.Done => _doneLabel,
        _ => _idleLabel
    };

    private void SyncLabelTarget(bool animateSwap)
    {
        string lbl = ActiveLabel();
        _labelWidthTarget = MeasureTextWidth(null, lbl);
        if (!_isLoaded || GlassConfig.IsReducedMotion())
        {
            _labelWidthSpring.Snap(_labelWidthTarget);
            _swapActive = false;
        }
        else if (animateSwap)
        {
            _swapStartSec = GlassFrameLoop.NowSeconds;
            _swapActive = true;
        }
    }

    private void InvalidateGlass()
    {
        _canvas.Invalidate();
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

    private void StopDefaultDelayTimer()
    {
        if (_defaultDelayTimer != null)
        {
            _defaultDelayTimer.Stop();
            _defaultDelayTimer = null;
        }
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
        if (State == GlassActionState.Loading)
        {
            ScheduleTick();
        }
        else
        {
            InvalidateGlass();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _isPressed = false;
        _keyboardPressed = false;
        _capturedPointerId = 0;
        _actionSeq++;
        StopDefaultDelayTimer();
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
        DisposeSpinnerResources();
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
        DisposeSpinnerResources();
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

    private bool OnTick(float dt)
    {
        bool rm = GlassConfig.IsReducedMotion();
        if (_pulseHoldSec > 0f)
        {
            _pulseHoldSec = MathF.Max(_pulseHoldSec - dt, 0f);
        }

        bool m1 = _mergeSpring.Step(
            _mergeTarget,
            _mergeTarget < _mergeSpring.X ? GlassSprings.DropletIn : GlassSprings.DropletOut,
            dt,
            rm);
        bool m2 = _pressSpring.Step(_pressTarget, GlassSprings.Press, dt, rm);
        bool m3 = _pulseSpring.Step(_pulseHoldSec > 0f ? 1f : 0f, GlassSprings.Press, dt, rm);
        bool m4 = _checkSpring.Step(_checkTarget, s_checkSpringParams, dt, rm);
        bool m5 = _lightSpring.Step(
            _lightTarget,
            _lightTarget > _lightSpring.X ? GlassSprings.LightRise : GlassSprings.LightFade,
            dt,
            rm);
        bool m6 = _labelWidthSpring.Step(_labelWidthTarget, s_widthSpringParams, dt, rm);

        bool loading = State == GlassActionState.Loading;
        if (loading)
        {
            _spinDeg = (_spinDeg + dt * 420f) % 360f;
        }

        if (_swapActive)
        {
            double elapsed = GlassFrameLoop.NowSeconds - _swapStartSec;
            if (elapsed >= 0.28 + ActiveLabel().Length * 0.01)
            {
                _swapActive = false;
            }
        }

        InvalidateGlass();
        return m1 || m2 || m3 || m4 || m5 || m6 || loading || _swapActive || _pulseHoldSec > 0f;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;

        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isPressed = true;
        _capturedPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);

        _pressOriginX = (float)pt.Position.X;
        _pressOriginY = (float)pt.Position.Y;
        _pressTarget = 1f;
        _lightTarget = GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight;
        ScheduleTick();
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
        ScheduleTick();

        const float slop = 10f;
        if (IsEnabled && x >= -slop && x <= ActualWidth + slop && y >= -slop && y <= ActualHeight + slop)
        {
            if (State == GlassActionState.Idle)
            {
                StartAction();
            }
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
        ScheduleTick();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPressed) return;

        _isPressed = false;
        _capturedPointerId = 0;
        _pressTarget = 0f;
        _lightTarget = 0f;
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
                _pressOriginX = (float)ActualWidth * 0.5f;
                _pressOriginY = (float)ActualHeight * 0.5f;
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
                _pressOriginX = (float)ActualWidth * 0.5f;
                _pressOriginY = (float)ActualHeight * 0.5f;
                if (State == GlassActionState.Idle)
                {
                    StartAction();
                }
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
            if (IsEnabled && State == GlassActionState.Idle)
            {
                StartAction();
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
        const float inset = 8f;
        GlassPalette p = GlassConfig.Palette;
        float cy = h * 0.5f;
        float pillH = MathF.Max(h - inset * 2f, 36f);
        float pillR = pillH * 0.5f;
        float sep = Math.Clamp(_mergeSpring.X, 0f, 1.12f);
        float sepClamped = Math.Clamp(sep, 0f, 1f);

        const float padL = 22f;
        const float padIdleR = 20f;
        const float mergedSlot = 42f; // Right icon slot when merged (`sizes.lg.merged = 42`)
        const float gap = 11f;        // Gap between body and separated droplet (`0.25 * h`)

        float curLabelW = MathF.Max(_labelWidthSpring.X, 24f);
        float rightSpace = padIdleR * sepClamped + mergedSlot * (1f - sepClamped);
        float bodyW = MathF.Max(padL + curLabelW + rightSpace, pillH);

        float swell = 1f + _pressSpring.X * 0.035f + _pulseSpring.X * 0.045f;
        float bodyCx = inset + bodyW * 0.5f;
        float bodyHx = bodyW * 0.5f * swell;
        float bodyHy = pillR * (1f + _pressSpring.X * 0.045f + _pulseSpring.X * 0.055f);

        float dropletR = pillR * (0.94f + 0.06f * sepClamped);
        float dropCx = inset + bodyW + gap * sep - dropletR * (1f - sepClamped) * 0.55f + dropletR * sepClamped;
        float dropRadius = MathF.Max(dropletR * sepClamped, 0f);
        var arrowDrop = new Vector4(dropCx, cy, dropRadius, dropRadius);
        var emptyDrop = Vector4.Zero;

        GlassBackdropLayout.BackdropPair? pair = GetBackdropPair(sender);

        _renderer.DrawMetaball(
            session,
            sender,
            w,
            h,
            bodyCx,
            cy,
            bodyHx,
            bodyHy,
            bodyHy,
            arrowDrop,
            emptyDrop,
            emptyDrop,
            12f,
            dpi,
            Surface,
            _tintColor,
            _tintMix,
            _pressOriginX,
            _pressOriginY,
            MathF.Min(_lightSpring.X + _pulseSpring.X * 0.16f, 0.45f),
            pair);

        string label = ActiveLabel();
        Color fg = p.Text;
        float contentScale = 1f + _pulseSpring.X * 0.025f;

        Matrix3x2 prevTransform = session.Transform;
        Matrix3x2 scaledTransform = Matrix3x2.CreateScale(contentScale, contentScale, new Vector2(bodyCx, cy)) * prevTransform;
        session.Transform = scaledTransform;
        try
        {
            float x = inset + padL;
            CanvasTextLayout? labelLayout = EnsureCachedLayout(sender, label);
            if (labelLayout != null)
            {
                if (_swapActive)
                {
                    EnsureGlyphCache(sender, labelLayout, label);
                    DrawSwappingText(session, x, cy + _cachedLabelOffsetY, fg, 4f, _swapStartSec);
                }
                else
                {
                    session.DrawTextLayout(labelLayout, x, cy + _cachedLabelOffsetY, fg);
                }
            }

            // Right-end slot where the droplet merged in: spinner while Loading, self-drawing check when Done
            float mergedIconCx = inset + bodyW - mergedSlot * 0.5f - 2f;
            const float iconSz = 18f;
            if (State == GlassActionState.Loading)
            {
                float spinAlpha = Math.Clamp(1f - sepClamped * 1.4f, 0f, 1f);
                if (spinAlpha > 0.02f)
                {
                    EnsureSpinnerResources(sender, iconSz * 0.38f);
                    float startRad = _spinDeg * (MathF.PI / 180f);
                    session.Transform = Matrix3x2.CreateRotation(startRad)
                                      * Matrix3x2.CreateTranslation(mergedIconCx, cy)
                                      * scaledTransform;
                    session.DrawGeometry(_spinnerArcGeom!, GlassColor.WithAlpha(fg, spinAlpha), 2.2f, _roundStrokeStyle!);
                    session.Transform = scaledTransform;
                }
            }
            else if (State == GlassActionState.Done)
            {
                float ck = Math.Clamp(_checkSpring.X, 0f, 1f);
                if (ck > 0.02f)
                {
                    GlassIcons.Draw(session, sender, GlassIconType.Check, mergedIconCx, cy, iconSz, fg, 2.35f, ck);
                }
            }
        }
        finally
        {
            session.Transform = prevTransform;
        }

        // Arrow riding inside the separated droplet on the right
        if (sepClamped > 0.14f)
        {
            float aAlpha = Math.Clamp((sepClamped - 0.14f) / 0.65f, 0f, 1f);
            Color arrowColor = GlassColor.WithAlpha(fg, aAlpha);
            GlassIcons.Draw(session, sender, GlassIconType.ArrowRight, dropCx, cy, 18.5f, arrowColor, 2.1f);
        }
    }

    private void EnsureSpinnerResources(ICanvasResourceCreator resourceCreator, float sr)
    {
        if (_spinnerArcGeom == null)
        {
            const float sweepRad = 260f * (MathF.PI / 180f);
            using var pb = new CanvasPathBuilder(resourceCreator);
            pb.BeginFigure(new Vector2(sr, 0f));
            pb.AddArc(Vector2.Zero, sr, sr, 0f, sweepRad);
            pb.EndFigure(CanvasFigureLoop.Open);
            _spinnerArcGeom = CanvasGeometry.CreatePath(pb);
        }

        _roundStrokeStyle ??= new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round
        };
    }

    private void DisposeSpinnerResources()
    {
        _spinnerArcGeom?.Dispose();
        _spinnerArcGeom = null;
        _roundStrokeStyle?.Dispose();
        _roundStrokeStyle = null;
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

    private CanvasTextLayout? EnsureCachedLayout(ICanvasResourceCreator resourceCreator, string label)
    {
        if (label.Length == 0)
        {
            DisposeCachedLayout();
            return null;
        }

        if (_cachedLabelLayout != null && string.Equals(_cachedLayoutLabel, label, StringComparison.Ordinal))
        {
            return _cachedLabelLayout;
        }

        DisposeCachedLayout();
        CanvasTextFormat format = EnsureTextFormat();
        var layout = new CanvasTextLayout(resourceCreator, label, format, 10000f, 0f);
        Rect bounds = layout.LayoutBounds;
        _cachedLabelLayout = layout;
        _cachedLayoutLabel = label;
        _cachedLabelOffsetY = -(float)(bounds.Top + bounds.Height * 0.5);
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
            _textFormat = new CanvasTextFormat
            {
                FontFamily = GlassConfig.FontFamily,
                FontSize = 14.5f,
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
        _cachedLabelLayout?.Dispose();
        _cachedLabelLayout = null;
        _cachedLayoutLabel = null;
        _cachedLabelOffsetY = 0f;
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
