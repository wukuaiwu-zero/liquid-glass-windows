using System;
using System.Collections.Generic;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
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

/// <summary>
/// <c>GlassTabs</c> (03 Travel) — segmented control ported 1:1 from <c>GlassTabs.kt</c>:
/// <list type="bullet">
///   <item>Resting state: clean flat highlight pill with sharp active label.</item>
///   <item>Traveling / held / dragged: swells into an overhanging clear refractive glass lens
///   (<c>+12% W, +35% H</c>) that bends and magnifies the tab labels underneath with zero unrefracted ghosting.</item>
/// </list>
/// </summary>
public class GlassTabs : UserControl
{
    private static readonly IReadOnlyList<string> DefaultOptions = new[] { "Day", "Week", "Month", "Year" };

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;

    private IReadOnlyList<string> _options = DefaultOptions;
    private int _selectedIndex;
    private GlassSurface? _surfaceOverride;

    private GlassRenderer? _renderer;
    private CanvasRenderTarget? _sceneTarget;
    private CanvasTextFormat? _textFormat;
    private CanvasTextLayout[]? _optionLayouts;
    private float _optionLayoutsSegW;
    private float _optionLayoutsTrackH;
    private string? _optionLayoutsFont;
    private bool _optionLayoutsDirty = true;
    private string? _cachedFontFamily;

    private readonly SpringState _posSpring = new(0f, 0f);
    private readonly SpringState _liftSpring = new(0f, 0f); // 0 = resting pill, 1 = lifted clear refractive lens

    private InputSystemCursor? _handCursor;
    private DispatcherQueueTimer? _holdTimer;
    private uint? _capturedPointerId;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _pressed;
    private bool _dragging;
    private bool _holdOpened;
    private float _downX;
    private int _downIdx;
    private float _dragTarget;

    public IReadOnlyList<string> Options
    {
        get => _options;
        set
        {
            _options = value is { Count: > 0 } ? new List<string>(value) : new[] { "Tab" };
            int clamped = Math.Clamp(_selectedIndex, 0, _options.Count - 1);
            _selectedIndex = clamped;
            _posSpring.Snap(clamped);
            _optionLayoutsDirty = true;
            InvalidateMeasure();
            _canvas.Invalidate();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int next = Math.Clamp(value, 0, Math.Max(0, _options.Count - 1));
            if (_selectedIndex != next)
            {
                _selectedIndex = next;
                if (!_isLoaded || GlassConfig.IsReducedMotion())
                {
                    _posSpring.Snap(next);
                    _liftSpring.Snap(0f);
                    _canvas.Invalidate();
                }
                else
                {
                    ScheduleTick();
                }

                OnSelectionChanged?.Invoke(next, _options[next]);
            }
        }
    }

    public GlassSurface Surface
    {
        get => _surfaceOverride ?? GlassConfig.DefaultSurface;
        set
        {
            _surfaceOverride = value;
            _canvas.Invalidate();
        }
    }

    public Action<int, string>? OnSelectionChanged { get; set; }

    public GlassTabs()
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
        KeyDown += OnKeyDown;
    }

    public void ClearExplicitSurface()
    {
        _surfaceOverride = null;
        _canvas.Invalidate();
    }

    public void Select(int index, bool notify = true)
    {
        int next = Math.Clamp(index, 0, Math.Max(0, _options.Count - 1));
        if (notify)
        {
            SelectedIndex = next;
        }
        else if (_selectedIndex != next)
        {
            _selectedIndex = next;
            if (!_isLoaded || GlassConfig.IsReducedMotion())
            {
                _posSpring.Snap(next);
                _liftSpring.Snap(0f);
                _canvas.Invalidate();
            }
            else
            {
                ScheduleTick();
            }
        }
        else if (_isLoaded)
        {
            ScheduleTick();
        }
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
        DisposeHoldTimer();
        _animHandle.Stop();
        _pressed = false;
        _dragging = false;
        _holdOpened = false;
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
        DisposeDeviceResources();
    }

    private void DisposeOptionLayouts()
    {
        if (_optionLayouts != null)
        {
            for (int i = 0; i < _optionLayouts.Length; i++)
            {
                _optionLayouts[i]?.Dispose();
            }

            _optionLayouts = null;
        }

        _optionLayoutsDirty = true;
    }

    private void DisposeDeviceResources()
    {
        DisposeOptionLayouts();
        _sceneTarget?.Dispose();
        _sceneTarget = null;
        _renderer?.Dispose();
        _renderer = null;
    }

    private void DisposeRenderResources()
    {
        DisposeDeviceResources();
        _textFormat?.Dispose();
        _textFormat = null;
        _cachedFontFamily = null;
    }

    private void StartHoldTimer()
    {
        if (_holdTimer == null)
        {
            _holdTimer = DispatcherQueue?.CreateTimer();
            if (_holdTimer != null)
            {
                _holdTimer.Interval = TimeSpan.FromMilliseconds(100);
                _holdTimer.IsRepeating = false;
                _holdTimer.Tick += OnHoldTimerTick;
            }
        }

        _holdTimer?.Stop();
        _holdTimer?.Start();
    }

    private void StopHoldTimer()
    {
        _holdTimer?.Stop();
    }

    private void DisposeHoldTimer()
    {
        if (_holdTimer != null)
        {
            _holdTimer.Stop();
            _holdTimer.Tick -= OnHoldTimerTick;
            _holdTimer = null;
        }
    }

    private void OnHoldTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_pressed && !_dragging)
        {
            _holdOpened = true;
            _dragging = true;
            _dragTarget = _downIdx;
            ScheduleTick();
        }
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
        float targetPos = _dragging ? _dragTarget : _selectedIndex;
        bool m1 = _posSpring.Step(targetPos, _dragging ? GlassSprings.Drag : GlassSprings.Slide, dt, rm);
        bool traveling = !_dragging && Math.Abs(_posSpring.X - targetPos) > 0.06f;
        float liftGoal = (_dragging || traveling || (_pressed && _downIdx == _selectedIndex)) ? 1f : 0f;
        bool m2 = _liftSpring.Step(liftGoal, GlassSprings.Press, dt, rm);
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

        float w = (float)ActualWidth;
        float padX = 8f;
        float innerW = Math.Max(w - padX * 2f, 1f);
        int count = Math.Max(_options.Count, 1);
        float segW = innerW / count;
        float x = (float)pt.Position.X;

        _pressed = true;
        _dragging = false;
        _holdOpened = false;
        _downX = x;
        float raw = Math.Clamp((x - padX - segW * 0.5f) / segW, 0f, count - 1);
        _downIdx = Math.Clamp((int)Math.Round(raw), 0, count - 1);
        _dragTarget = raw;

        if (_downIdx != _selectedIndex)
        {
            StartHoldTimer();
        }
        else
        {
            StopHoldTimer();
        }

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
        float padX = 8f;
        float innerW = Math.Max(w - padX * 2f, 1f);
        int count = Math.Max(_options.Count, 1);
        float segW = innerW / count;
        float x = (float)e.GetCurrentPoint(this).Position.X;

        if (!_dragging && Math.Abs(x - _downX) > 4f)
        {
            StopHoldTimer();
            _dragging = true;
        }

        if (_dragging)
        {
            _dragTarget = Math.Clamp((x - padX - segW * 0.5f) / segW, -0.14f, (count - 1) + 0.14f);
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

        StopHoldTimer();
        int lastIdx = Math.Max(0, _options.Count - 1);
        int targetIdx = (_dragging || _holdOpened)
            ? Math.Clamp((int)Math.Round(_dragTarget), 0, lastIdx)
            : _downIdx;

        _pressed = false;
        _dragging = false;
        _holdOpened = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);

        SelectedIndex = targetIdx;
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value)
        {
            return;
        }

        CancelInteraction(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressed || _dragging)
        {
            CancelInteraction(null);
        }
    }

    private void CancelInteraction(Pointer? pointer)
    {
        StopHoldTimer();
        _pressed = false;
        _dragging = false;
        _holdOpened = false;
        _capturedPointerId = null;
        if (pointer != null)
        {
            ReleasePointerCapture(pointer);
        }

        ScheduleTick();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Left && _selectedIndex > 0)
        {
            SelectedIndex = _selectedIndex - 1;
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Right && _selectedIndex < _options.Count - 1)
        {
            SelectedIndex = _selectedIndex + 1;
            e.Handled = true;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // 42 DIP track centered inside 62 DIP view so +35% vertical travel swell never clips.
        double desiredH = 62.0;
        double desiredW = Math.Max(260.0, _options.Count * 74.0);
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var result = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(result);
        return result;
    }

    private CanvasTextFormat EnsureTextFormat()
    {
        string fontFamily = GlassConfig.FontFamily;
        if (_textFormat == null || _cachedFontFamily != fontFamily)
        {
            _textFormat?.Dispose();
            _textFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = 13.5f,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
            _cachedFontFamily = fontFamily;
        }

        return _textFormat;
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

    private CanvasTextLayout[] EnsureOptionLayouts(
        ICanvasResourceCreator resourceCreator,
        CanvasTextFormat textFormat,
        float segW,
        float trackH)
    {
        float reqW = Math.Max(1f, segW);
        float reqH = Math.Max(1f, trackH);
        if (_optionLayouts == null ||
            _optionLayoutsDirty ||
            _optionLayouts.Length != _options.Count ||
            _optionLayoutsFont != _cachedFontFamily ||
            Math.Abs(_optionLayoutsSegW - reqW) > 0.25f ||
            Math.Abs(_optionLayoutsTrackH - reqH) > 0.25f)
        {
            DisposeOptionLayouts();
            var layouts = new CanvasTextLayout[_options.Count];
            for (int i = 0; i < _options.Count; i++)
            {
                layouts[i] = new CanvasTextLayout(resourceCreator, _options[i], textFormat, reqW, reqH);
            }

            _optionLayouts = layouts;
            _optionLayoutsSegW = reqW;
            _optionLayoutsTrackH = reqH;
            _optionLayoutsFont = _cachedFontFamily;
            _optionLayoutsDirty = false;
        }

        return _optionLayouts;
    }

    private void DrawScene(
        CanvasDrawingSession sc,
        CanvasTextLayout[] optionLayouts,
        GlassPalette p,
        bool isLiquid,
        float w,
        float h,
        float padX,
        float trackTop,
        float trackH,
        float segW,
        float lensCx,
        float lensCy,
        float baseHw,
        float baseHh,
        float lensHw,
        float lensHh,
        float stretchX,
        float stretchY,
        float pc)
    {
        float trackW = Math.Max(1f, w - padX * 2f);
        float trackR = trackH * 0.5f;

        // 1. Track fill + subtle hairline border
        Color trackColor = isLiquid
            ? (p.IsDark ? GlassColor.WithAlpha(GlassColor.White, 0.08f) : GlassColor.WithAlpha(GlassColor.Black, 0.055f))
            : (p.IsDark ? Color.FromArgb(175, 36, 38, 43) : Color.FromArgb(185, 244, 245, 248));
        sc.FillRoundedRectangle(padX, trackTop, trackW, trackH, trackR, trackR, trackColor);

        Color borderColor = GlassColor.WithAlpha(
            p.IsDark ? GlassColor.White : GlassColor.Black,
            p.IsDark ? 0.13f : 0.08f);
        sc.DrawRoundedRectangle(padX, trackTop, trackW, trackH, trackR, trackR, borderColor, 0.85f);

        // 2. Resting highlight pill fades out as clear lens opens (1 - pc)
        float pillAlpha = Math.Clamp(1f - pc, 0f, 1f);
        if (pillAlpha > 0.01f && baseHw > 0.5f && baseHh > 0.5f)
        {
            Color pillColor = isLiquid
                ? GlassColor.WithAlpha(p.IsDark ? GlassColor.FromHex(0x3E4047) : GlassColor.White, pillAlpha)
                : GlassColor.WithAlpha(GlassColor.Black, (p.IsDark ? 0.34f : 0.075f) * pillAlpha);
            sc.FillRoundedRectangle(lensCx - baseHw, lensCy - baseHh, baseHw * 2f, baseHh * 2f, baseHh, baseHh, pillColor);
        }

        // 3. Labels painted into sc: muted outside the lens, sharp selected color inside lens bounds
        for (int i = 0; i < optionLayouts.Length; i++)
        {
            float left = padX + segW * i;
            sc.DrawTextLayout(optionLayouts[i], left, trackTop, p.TextMuted);
        }

        float clipW = lensHw * 2f * stretchX;
        float clipH = lensHh * 2f * stretchY;
        if (clipW > 0.5f && clipH > 0.5f)
        {
            var clipRect = new Rect(lensCx - lensHw * stretchX, lensCy - lensHh * stretchY, clipW, clipH);
            using (sc.CreateLayer(1f, clipRect))
            {
                for (int i = 0; i < optionLayouts.Length; i++)
                {
                    float left = padX + segW * i;
                    sc.DrawTextLayout(optionLayouts[i], left, trackTop, p.Text);
                }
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

        CanvasDrawingSession session = args.DrawingSession;
        GlassPalette p = GlassConfig.Palette;
        CanvasTextFormat textFormat = EnsureTextFormat();

        float padX = 8f;
        float trackH = 42f;
        float trackTop = (h - trackH) * 0.5f;
        float innerPad = 4f;
        float innerW = Math.Max(w - padX * 2f, 1f);
        int count = Math.Max(_options.Count, 1);
        float segW = innerW / count;
        float lensPos = Math.Clamp(_posSpring.X, -0.16f, (count - 1) + 0.16f);
        float lift = _liftSpring.X;
        float pc = Math.Clamp(lift, 0f, 1f);
        bool isLiquid = Surface == GlassSurface.Liquid;

        float lensCx = padX + segW * (lensPos + 0.5f);
        float lensCy = h * 0.5f;
        float baseHw = Math.Max(1f, (segW - innerPad * 2f) * 0.5f);
        float baseHh = Math.Max(1f, (trackH - innerPad * 2f) * 0.5f);

        // Exact TRAVEL_W = +12%, TRAVEL_H = +35% from glass-lens.tsx
        float clampedLift = Math.Clamp(lift, -0.1f, 1.15f);
        float swellW = 1f + 0.12f * clampedLift;
        float swellH = 1f + 0.35f * clampedLift;
        float vel = Math.Min(Math.Abs(_posSpring.V), 3f);
        float stretchX = 1f + vel * 0.035f;
        float stretchY = 1f - vel * 0.015f;
        float lensHw = baseHw * swellW;
        float lensHh = baseHh * swellH;

        CanvasTextLayout[] optionLayouts = EnsureOptionLayouts(sender, textFormat, segW, trackH);

        bool lensActive = pc > 0.015f;
        if (lensActive)
        {
            EnsureSceneTarget(sender, w, h, sender.Dpi);
            if (_sceneTarget == null)
            {
                return;
            }

            using (CanvasDrawingSession sc = _sceneTarget.CreateDrawingSession())
            {
                sc.Clear(GlassColor.Transparent);
                DrawScene(
                    sc, optionLayouts, p, isLiquid, w, h, padX, trackTop, trackH, segW,
                    lensCx, lensCy, baseHw, baseHh, lensHw, lensHh, stretchX, stretchY, pc);
            }

            session.DrawImage(_sceneTarget);

            _renderer ??= new GlassRenderer();
            GlassOptics optics = GlassOptics.LensCapsule with
            {
                BevelDip = 12f + 10f * pc,
                RefractionDip = (4f + 18f * pc) * pc,
                Magnification = 0.12f * pc,
                Dispersion = 0.24f * pc,
                FrostAmount = 0f,
                BlurPx = 0f,
                RimIntensity = 0.85f * pc
            };

            _renderer.DrawLens(
                session,
                sender,
                new GlassDrawParams
                {
                    ViewWidth = w,
                    ViewHeight = h,
                    CenterX = lensCx,
                    CenterY = lensCy,
                    HalfW = lensHw,
                    HalfH = lensHh,
                    StretchX = stretchX,
                    StretchY = stretchY,
                    CornerRadius = lensHh,
                    Dpi = sender.Dpi,
                    Surface = GlassSurface.Clear,
                    Optics = optics,
                    Palette = p,
                    PointerStrength = pc * 0.10f,
                    PointerRadius = lensHw * 1.4f,
                    ShadowOffset = 4f * pc,
                    ShadowSoft = 8f * pc,
                    ShadowOpacity = (p.IsDark ? 0.16f : 0.08f) * pc,
                    BackFallbackColor = p.IsDark ? GlassColor.FromHex(0x22242A) : GlassColor.FromHex(0xF3F4F7)
                },
                _sceneTarget);
        }
        else
        {
            DrawScene(
                session, optionLayouts, p, isLiquid, w, h, padX, trackTop, trackH, segW,
                lensCx, lensCy, baseHw, baseHh, lensHw, lensHh, stretchX, stretchY, pc);
        }
    }
}
