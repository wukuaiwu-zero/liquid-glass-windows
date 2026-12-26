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

/// <summary>An individual action entry inside a <see cref="GlassButtonGroup"/>.</summary>
public sealed record GlassGroupAction(
    string Label,
    GlassIconType? Icon = null,
    bool SeparatorBefore = false);

/// <summary>
/// <c>GlassButtonGroup</c> (12 Share) — related actions sharing a single continuous body of liquid
/// glass. Matches <c>GlassButtonGroup.kt</c> / <c>glass-button-group.tsx</c>: half-height subtle
/// separators (<c>opacity 0.18</c>), unified press swell across the shared glass body, and
/// localized radial press light without jarring text tinting.
/// </summary>
public class GlassButtonGroup : UserControl
{
    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private GlassRenderer? _renderer;
    private GlassBackdropLayout? _backdropLayout;
    private CanvasTextFormat? _textFormat;
    private InputSystemCursor? _handCursor;

    // Cached per-action DirectWrite layouts (zero per-frame draw allocations)
    private CanvasTextLayout?[]? _cachedLayouts;
    private float[] _cachedWidths = Array.Empty<float>();
    private float[] _cachedOffsetsY = Array.Empty<float>();

    private readonly SpringState _pressSpring = new(0f, 0f);
    private readonly SpringState _lightSpring = new(0f, 0f);

    private IReadOnlyList<GlassGroupAction> _actions = new[]
    {
        new GlassGroupAction("Back"),
        new GlassGroupAction("Archive"),
        new GlassGroupAction("Report"),
        new GlassGroupAction("Snooze")
    };

    private bool _vertical;
    private bool _showDividers = true;
    private GlassSurface? _surfaceOverride;

    private int _pressedIdx = -1;
    private int _focusedIdx;
    private float _pressOriginX;
    private float _pressOriginY;
    private float _pointerX;
    private float _pointerY;

    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _isPointerDown;
    private bool _keyboardPressed;
    private uint _capturedPointerId;

    public GlassButtonGroup()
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

    public IReadOnlyList<GlassGroupAction> Actions
    {
        get => _actions;
        set
        {
            _actions = value != null && value.Count > 0
                ? value
                : new[] { new GlassGroupAction("OK") };
            _pressedIdx = -1;
            _focusedIdx = Math.Clamp(_focusedIdx, 0, _actions.Count - 1);
            DisposeCachedLayouts();
            InvalidateMeasure();
            InvalidateGlass();
        }
    }

    public bool Vertical
    {
        get => _vertical;
        set
        {
            if (_vertical != value)
            {
                _vertical = value;
                InvalidateMeasure();
                InvalidateGlass();
            }
        }
    }

    public bool ShowDividers
    {
        get => _showDividers;
        set
        {
            if (_showDividers != value)
            {
                _showDividers = value;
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

    public Action<int, GlassGroupAction>? OnActionClicked { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        const float inset = 8f * 2f;
        int n = Math.Max(_actions.Count, 1);

        double desiredW;
        double desiredH;
        if (_vertical)
        {
            desiredW = Math.Ceiling(180f + inset);
            desiredH = Math.Ceiling(42f * n + 8f + inset);
        }
        else
        {
            float maxText = 0f;
            for (int i = 0; i < _actions.Count; i++)
            {
                GlassGroupAction act = _actions[i];
                float wItem = MeasureTextWidth(null, act.Label) + (act.Icon.HasValue ? 22f : 0f);
                if (wItem > maxText) maxText = wItem;
            }

            float cellW = MathF.Max(72f, maxText + 24f);
            desiredW = Math.Ceiling(cellW * n + 8f + inset);
            desiredH = Math.Ceiling(44f + inset);
        }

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
        _isPointerDown = false;
        _keyboardPressed = false;
        _capturedPointerId = 0;
        _pressedIdx = -1;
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
        if (!IsEnabled && (_isPointerDown || _keyboardPressed))
        {
            _isPointerDown = false;
            _keyboardPressed = false;
            _capturedPointerId = 0;
            _pressedIdx = -1;
            ScheduleTick();
        }

        InvalidateGlass();
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (_keyboardPressed)
        {
            _keyboardPressed = false;
            _pressedIdx = -1;
            ScheduleTick();
        }
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _renderer?.Dispose();
        _renderer = null;
        DisposeCachedLayouts();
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
        float goal = _pressedIdx >= 0 ? 1f : 0f;
        float lGoal = _pressedIdx >= 0
            ? (GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight)
            : 0f;

        bool m1 = _pressSpring.Step(goal, GlassSprings.Press, dt, rm);
        bool m2 = _lightSpring.Step(
            lGoal,
            lGoal > _lightSpring.X ? GlassSprings.LightRise : GlassSprings.LightFade,
            dt,
            rm);

        InvalidateGlass();
        return m1 || m2;
    }

    private int HitIndex(float x, float y)
    {
        const float inset = 8f;
        int n = Math.Max(_actions.Count, 1);
        if (_vertical)
        {
            float cell = MathF.Max(((float)ActualHeight - inset * 2f) / n, 1f);
            return Math.Clamp((int)((y - inset) / cell), 0, n - 1);
        }
        else
        {
            float cell = MathF.Max(((float)ActualWidth - inset * 2f) / n, 1f);
            return Math.Clamp((int)((x - inset) / cell), 0, n - 1);
        }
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

        _isPointerDown = true;
        _capturedPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);

        _pressedIdx = HitIndex(x, y);
        _focusedIdx = _pressedIdx;
        _pressOriginX = x - cx;
        _pressOriginY = y - cy;
        _pointerX = _pressOriginX;
        _pointerY = _pressOriginY;
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerDown || e.Pointer.PointerId != _capturedPointerId) return;

        PointerPoint pt = e.GetCurrentPoint(this);
        float cx = (float)ActualWidth * 0.5f;
        float cy = (float)ActualHeight * 0.5f;
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _pointerX = x - cx;
        _pointerY = y - cy;
        if (x >= 0f && x <= ActualWidth && y >= 0f && y <= ActualHeight)
        {
            int next = HitIndex(x, y);
            if (next != _pressedIdx)
            {
                _pressedIdx = next;
                _pressOriginX = x - cx;
                _pressOriginY = y - cy;
            }
        }
        else
        {
            _pressedIdx = -1;
        }

        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerDown || e.Pointer.PointerId != _capturedPointerId) return;

        PointerPoint pt = e.GetCurrentPoint(this);
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _isPointerDown = false;
        _capturedPointerId = 0;
        ReleasePointerCapture(e.Pointer);

        bool inside = x >= 0f && x <= ActualWidth && y >= 0f && y <= ActualHeight;
        int idx = HitIndex(x, y);
        _pressedIdx = -1;
        ScheduleTick();

        if (IsEnabled && inside && idx >= 0 && idx < _actions.Count)
        {
            OnActionClicked?.Invoke(idx, _actions[idx]);
        }

        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerDown || e.Pointer.PointerId != _capturedPointerId) return;

        _isPointerDown = false;
        _capturedPointerId = 0;
        ReleasePointerCapture(e.Pointer);
        _pressedIdx = -1;
        ScheduleTick();
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerDown) return;

        _isPointerDown = false;
        _capturedPointerId = 0;
        _pressedIdx = -1;
        ScheduleTick();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsEnabled || _actions.Count == 0) return;

        bool prevKey = _vertical ? e.Key == VirtualKey.Up : e.Key == VirtualKey.Left;
        bool nextKey = _vertical ? e.Key == VirtualKey.Down : e.Key == VirtualKey.Right;

        if (prevKey)
        {
            _focusedIdx = (_focusedIdx - 1 + _actions.Count) % _actions.Count;
            e.Handled = true;
            return;
        }

        if (nextKey)
        {
            _focusedIdx = (_focusedIdx + 1) % _actions.Count;
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Space)
        {
            if (!e.KeyStatus.WasKeyDown)
            {
                _keyboardPressed = true;
                _pressedIdx = Math.Clamp(_focusedIdx, 0, _actions.Count - 1);
                SetCellLightOrigin(_pressedIdx);
                ScheduleTick();
            }

            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            if (!e.KeyStatus.WasKeyDown)
            {
                int idx = Math.Clamp(_focusedIdx, 0, _actions.Count - 1);
                SetCellLightOrigin(idx);
                if (!GlassConfig.IsReducedMotion())
                {
                    _pressSpring.V = MathF.Max(_pressSpring.V, 7.5f);
                    _lightSpring.X = GlassConfig.Palette.IsDark ? GlassLightSpec.StrengthDark : GlassLightSpec.StrengthLight;
                    ScheduleTick();
                }

                OnActionClicked?.Invoke(idx, _actions[idx]);
            }

            e.Handled = true;
        }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space && _keyboardPressed)
        {
            int idx = _pressedIdx;
            _keyboardPressed = false;
            _pressedIdx = -1;
            ScheduleTick();
            if (IsEnabled && idx >= 0 && idx < _actions.Count)
            {
                OnActionClicked?.Invoke(idx, _actions[idx]);
            }

            e.Handled = true;
        }
    }

    private void SetCellLightOrigin(int idx)
    {
        int n = Math.Max(_actions.Count, 1);
        float w = (float)ActualWidth;
        float h = (float)ActualHeight;
        const float inset = 8f;
        if (_vertical)
        {
            float cellH = (h - inset * 2f) / n;
            _pressOriginX = 0f;
            _pressOriginY = inset + cellH * (idx + 0.5f) - h * 0.5f;
        }
        else
        {
            float cellW = (w - inset * 2f) / n;
            _pressOriginX = inset + cellW * (idx + 0.5f) - w * 0.5f;
            _pressOriginY = 0f;
        }

        _pointerX = _pressOriginX;
        _pointerY = _pressOriginY;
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
        float hw = MathF.Max((w - inset * 2f) * 0.5f, 1f);
        float hh = MathF.Max((h - inset * 2f) * 0.5f, 1f);
        float maxScale = 1f + 5f / MathF.Max(hw, hh);
        float scale = MathF.Min(1f + _pressSpring.X * 0.035f, maxScale);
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
                CenterX = w * 0.5f,
                CenterY = h * 0.5f,
                HalfW = hw,
                HalfH = hh,
                StretchX = scale,
                StretchY = scale,
                CornerRadius = _vertical ? MathF.Min(20f, MathF.Min(hw, hh)) : hh,
                Dpi = dpi,
                Surface = effectiveSurface,
                Optics = GlassOptics.ForSurface(effectiveSurface),
                Palette = p,
                LightDirX = ldX,
                LightDirY = ldY,
                LightMix = _lightSpring.X > 0.01f ? 0.72f : 0f,
                PointerX = _pressOriginX,
                PointerY = _pressOriginY,
                PointerRadius = MathF.Max(MathF.Min(hw, hh) * 2.2f, 48f),
                PointerStrength = _lightSpring.X,
                ShadowOffset = _vertical ? 4f : 6f,
                ShadowSoft = _vertical ? 5f : 6f,
                ShadowOpacity = p.IsDark ? 0.14f : 0.04f
            },
            pair);

        Matrix3x2 prevTransform = session.Transform;
        float contentScale = 1f + _pressSpring.X * 0.018f;
        session.Transform = Matrix3x2.CreateScale(contentScale, contentScale, new Vector2(w * 0.5f, h * 0.5f)) * prevTransform;
        try
        {
            int n = Math.Max(_actions.Count, 1);
            const float innerPad = 4f;
            // Half-height hairline rule (`rules.md = h-4 = 16dip`, `opacity-18` matching Android)
            Color dividerColor = GlassColor.WithAlpha(p.Text, 0.18f);
            Color fg = p.Text;
            EnsureCachedLayouts(sender);

            for (int i = 0; i < _actions.Count; i++)
            {
                GlassGroupAction act = _actions[i];
                float cellCx;
                float cellCy;
                float cellW;
                float cellH;
                bool drawSep = (_showDividers && i > 0) || act.SeparatorBefore;

                if (_vertical)
                {
                    cellW = MathF.Max(hw * 2f - innerPad * 2f, 1f);
                    cellH = MathF.Max((hh * 2f - innerPad * 2f) / n, 1f);
                    cellCx = w * 0.5f;
                    cellCy = inset + innerPad + cellH * (i + 0.5f);
                    if (drawSep && i > 0)
                    {
                        float ly = inset + innerPad + cellH * i;
                        session.DrawLine(inset + 14f, ly, w - inset - 14f, ly, dividerColor, 0.9f);
                    }
                }
                else
                {
                    cellW = MathF.Max((hw * 2f - innerPad * 2f) / n, 1f);
                    cellH = MathF.Max(hh * 2f - innerPad * 2f, 1f);
                    cellCx = inset + innerPad + cellW * (i + 0.5f);
                    cellCy = h * 0.5f;
                    if (drawSep && i > 0)
                    {
                        float lx = inset + innerPad + cellW * i;
                        const float halfRule = 8f;
                        session.DrawLine(lx, cellCy - halfRule, lx, cellCy + halfRule, dividerColor, 0.9f);
                    }
                }

                if (i == _pressedIdx && _pressSpring.X > 0.02f)
                {
                    Color pillColor = GlassColor.WithAlpha(
                        p.IsDark ? GlassColor.White : GlassColor.Black,
                        0.06f * Math.Clamp(_pressSpring.X, 0f, 1f));
                    float pillW = cellW * 0.96f;
                    float pillH = cellH * 0.92f;
                    float r = MathF.Min(cellH * 0.5f, MathF.Min(pillW * 0.5f, pillH * 0.5f));
                    session.FillRoundedRectangle(
                        cellCx - cellW * 0.48f,
                        cellCy - cellH * 0.46f,
                        pillW,
                        pillH,
                        r,
                        r,
                        pillColor);
                }

                CanvasTextLayout? labelLayout = _cachedLayouts != null && i < _cachedLayouts.Length
                    ? _cachedLayouts[i]
                    : null;
                float tw = i < _cachedWidths.Length ? _cachedWidths[i] : 0f;
                float offsetY = i < _cachedOffsetsY.Length ? _cachedOffsetsY[i] : 0f;

                if (act.Icon.HasValue)
                {
                    float gap = labelLayout != null ? 6f : 0f;
                    const float isz = 15.5f;
                    float startX = cellCx - (tw + isz + gap) * 0.5f;
                    GlassIcons.Draw(session, sender, act.Icon.Value, startX + isz * 0.5f, cellCy, isz, fg, 1.8f);
                    if (labelLayout != null)
                    {
                        session.DrawTextLayout(labelLayout, startX + isz + gap, cellCy + offsetY, fg);
                    }
                }
                else if (labelLayout != null)
                {
                    session.DrawTextLayout(labelLayout, cellCx - tw * 0.5f, cellCy + offsetY, fg);
                }
            }
        }
        finally
        {
            session.Transform = prevTransform;
        }
    }

    private void EnsureCachedLayouts(ICanvasResourceCreator resourceCreator)
    {
        if (_cachedLayouts != null && _cachedLayouts.Length == _actions.Count)
        {
            return;
        }

        DisposeCachedLayouts();
        int count = _actions.Count;
        var layouts = new CanvasTextLayout?[count];
        var widths = new float[count];
        var offsetsY = new float[count];
        CanvasTextFormat format = EnsureTextFormat();

        for (int i = 0; i < count; i++)
        {
            string label = _actions[i].Label;
            if (!string.IsNullOrEmpty(label))
            {
                var layout = new CanvasTextLayout(resourceCreator, label, format, 10000f, 0f);
                Rect bounds = layout.LayoutBounds;
                Rect trailingBounds = layout.LayoutBoundsIncludingTrailingWhitespace;
                layouts[i] = layout;
                widths[i] = MathF.Max((float)bounds.Width, (float)trailingBounds.Width);
                offsetsY[i] = -(float)(bounds.Top + bounds.Height * 0.5);
            }
        }

        _cachedLayouts = layouts;
        _cachedWidths = widths;
        _cachedOffsetsY = offsetsY;
    }

    private CanvasTextFormat EnsureTextFormat()
    {
        if (_textFormat == null)
        {
            _textFormat = new CanvasTextFormat
            {
                FontFamily = GlassConfig.FontFamily,
                FontSize = 13.5f,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Left,
                VerticalAlignment = CanvasVerticalAlignment.Top,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
        }

        return _textFormat;
    }

    private void DisposeCachedLayouts()
    {
        if (_cachedLayouts != null)
        {
            for (int i = 0; i < _cachedLayouts.Length; i++)
            {
                _cachedLayouts[i]?.Dispose();
            }

            _cachedLayouts = null;
        }

        _cachedWidths = Array.Empty<float>();
        _cachedOffsetsY = Array.Empty<float>();
    }

    private void DisposeTextResources()
    {
        DisposeCachedLayouts();
        _textFormat?.Dispose();
        _textFormat = null;
    }

    private float MeasureTextWidth(ICanvasResourceCreator? resourceCreator, string? text)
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
