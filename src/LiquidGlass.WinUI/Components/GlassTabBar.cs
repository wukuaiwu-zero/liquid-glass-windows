using System;
using System.Collections.Generic;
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

public sealed record GlassTabItem(string Label, GlassIconType Icon);

/// <summary>
/// <c>GlassTabBar</c> (04 Navigate) — floating bottom/navigation tab bar ported 1:1 from <c>GlassTabBar.kt</c>:
/// <list type="bullet">
///   <item>Resting selection is a quiet flat pill inside the frosted floating bar (<c>#0055B3</c> light /
///   <c>#7AC0FF</c> dark active accent) that never punches through to raw page content.</item>
///   <item>Pressing or dragging lifts the selection (<c>hang = 0.22s</c> minimum hold) into an overhanging
///   clear magnifying lens with velocity squash/stretch that refracts the bar and tab icons/labels.</item>
///   <item>Dragging inside or past any edge pulls and stretches the entire bar in 2D (<c>pullTo</c> rubber-band law).</item>
/// </list>
/// </summary>
public class GlassTabBar : UserControl
{
    private static readonly IReadOnlyList<GlassTabItem> DefaultItems = new[]
    {
        new GlassTabItem("Overview", GlassIconType.Home),
        new GlassTabItem("Controls", GlassIconType.Sliders),
        new GlassTabItem("Pickers", GlassIconType.Calendar),
        new GlassTabItem("Overlays", GlassIconType.Layers)
    };

    // Exact period springs from glass-tab-bar-motion.ts: omega = 2*PI / response
    private static readonly SpringParams SettleParams = new(15.71f, 0.85f);   // response 0.40, damping 0.85
    private static readonly SpringParams FollowParams = new(31.42f, 0.85f);   // response 0.20, damping 0.85
    private static readonly SpringParams RiseParams = new(25.13f, 1.0f);      // response 0.25, damping 1.0
    private static readonly SpringParams FadeParams = new(15.71f, 1.0f);      // response 0.40, damping 1.0
    private static readonly SpringParams BarHoldParams = new(20.5f, 0.625f);
    private static readonly SpringParams BarReleaseParams = new(17.4f, 0.55f);

    private static readonly GlassOptics LiquidBarOptics = GlassOptics.Liquid with
    {
        BevelDip = 14f,
        RefractionDip = 6f,
        FrostAmount = 0.22f
    };

    private static readonly GlassOptics FrostedBarOptics = GlassOptics.Frosted with
    {
        BevelDip = 14f,
        RefractionDip = 6f,
        FrostAmount = 1.0f
    };

    private const float LabelLayoutBoxW = 200f;
    private const float LabelLayoutBoxH = 24f;

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private IReadOnlyList<GlassTabItem> _items = DefaultItems;
    private int _selectedIndex;
    private GlassSurface? _surfaceOverride;

    // Separate renderers prevent mutating a shared PixelShaderEffect between bar & lifted lens in one session.
    private GlassRenderer? _barRenderer;
    private GlassRenderer? _lensRenderer;
    private CanvasRenderTarget? _barTarget;
    private CanvasTextFormat? _labelFormat;
    private CanvasTextLayout[]? _itemLayouts;
    private string? _itemLayoutsFont;
    private bool _itemLayoutsDirty = true;
    private string? _cachedFontFamily;
    private GlassBackdropLayout? _backdropLayout;
    private InputSystemCursor? _handCursor;

    private readonly SpringState _posSpring = new(0f, 0f);
    private readonly SpringState _pullXSpring = new(0f, 0f);
    private readonly SpringState _pullYSpring = new(0f, 0f);
    private readonly SpringState _barGrowSpring = new(1f, 0f);
    private readonly SpringState _liftSpring = new(0f, 0f);
    private readonly SpringState _clearSpring = new(0f, 0f);

    private uint? _capturedPointerId;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _held;
    private bool _dragged;
    private bool _raised;
    private float _raisedForSec;
    private float _downX;
    private float _downY;
    private int _downIdx;
    private float _dragPos;
    private float _pullTargetX;
    private float _pullTargetY;

    public IReadOnlyList<GlassTabItem> Items
    {
        get => _items;
        set
        {
            _items = value is { Count: > 0 }
                ? new List<GlassTabItem>(value)
                : new[] { new GlassTabItem("Home", GlassIconType.Home) };
            int clamped = Math.Clamp(_selectedIndex, 0, _items.Count - 1);
            _selectedIndex = clamped;
            _posSpring.Snap(clamped);
            _itemLayoutsDirty = true;
            _canvas.Invalidate();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int next = Math.Clamp(value, 0, Math.Max(0, _items.Count - 1));
            if (_selectedIndex != next)
            {
                _selectedIndex = next;
                if (!_isLoaded || GlassConfig.IsReducedMotion())
                {
                    _posSpring.Snap(next);
                    _canvas.Invalidate();
                }
                else
                {
                    _raised = true;
                    _raisedForSec = 0f;
                    ScheduleTick();
                }

                OnTabSelected?.Invoke(next);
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

    public Action<int>? OnTabSelected { get; set; }

    public GlassTabBar()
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
        _backdropListener = () => _canvas.Invalidate();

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
        AttachBackdropLayout();
        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        GlassConfig.RemoveThemeListener(_themeListener);
        ReleaseHandCursor();
        DetachBackdropLayout();
        _animHandle.Stop();
        _held = false;
        _dragged = false;
        _raised = false;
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

    private void AttachBackdropLayout()
    {
        GlassBackdropLayout? found = GlassBackdropLayout.FindNearest(this);
        if (!ReferenceEquals(found, _backdropLayout))
        {
            _backdropLayout?.UnregisterConsumer(_backdropListener);
            _backdropLayout = found;
            _backdropLayout?.RegisterConsumer(_backdropListener);
        }
    }

    private void DetachBackdropLayout()
    {
        _backdropLayout?.UnregisterConsumer(_backdropListener);
        _backdropLayout = null;
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        DisposeDeviceResources();
    }

    private void DisposeItemLayouts()
    {
        if (_itemLayouts != null)
        {
            for (int i = 0; i < _itemLayouts.Length; i++)
            {
                _itemLayouts[i]?.Dispose();
            }

            _itemLayouts = null;
        }

        _itemLayoutsDirty = true;
    }

    private void DisposeDeviceResources()
    {
        DisposeItemLayouts();
        _barTarget?.Dispose();
        _barTarget = null;
        _barRenderer?.Dispose();
        _barRenderer = null;
        _lensRenderer?.Dispose();
        _lensRenderer = null;
    }

    private void DisposeRenderResources()
    {
        DisposeDeviceResources();
        _labelFormat?.Dispose();
        _labelFormat = null;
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

        float goalPos = (_held && _dragged) ? _dragPos : _held ? _downIdx : _selectedIndex;
        bool m1 = _posSpring.Step(goalPos, (_held && _dragged) ? FollowParams : SettleParams, dt, rm);

        if (_raised)
        {
            _raisedForSec += dt;
        }

        bool nearTarget = Math.Abs(_posSpring.X - goalPos) < 0.10f;
        if (!_held && nearTarget && _raisedForSec >= 0.22f)
        {
            _raised = false;
        }

        bool m2 = _liftSpring.Step(_raised ? 1f : 0f, RiseParams, dt, rm);
        bool m3 = _clearSpring.Step(_raised ? 1f : 0f, _raised ? RiseParams : FadeParams, dt, rm);
        SpringParams barSp = _held ? BarHoldParams : BarReleaseParams;
        bool m4 = _pullXSpring.Step(_held ? _pullTargetX : 0f, barSp, dt, rm);
        bool m5 = _pullYSpring.Step(_held ? _pullTargetY : 0f, barSp, dt, rm);
        bool m6 = _barGrowSpring.Step(_held ? 1.022f : 1f, barSp, dt, rm);

        _canvas.Invalidate();
        return m1 || m2 || m3 || m4 || m5 || m6 || _held || _raised;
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
        float marginH = 18f;
        float innerW = Math.Max(w - marginH * 2f, 1f);
        int count = Math.Max(_items.Count, 1);
        float segW = innerW / count;
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _held = true;
        _dragged = false;
        _downX = x;
        _downY = y;

        float rel = x - marginH;
        float raw = Math.Clamp((rel - segW * 0.5f) / segW, 0f, count - 1);
        _downIdx = Math.Clamp((int)Math.Round(raw), 0, count - 1);
        _dragPos = _downIdx;
        _pullTargetX = 0f;
        _pullTargetY = 0f;
        _raised = true;
        _raisedForSec = 0f;

        _capturedPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_held || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        float w = (float)ActualWidth;
        float h = (float)ActualHeight;
        float marginH = 18f;
        float barH = 62f;
        float barTop = (h - barH) * 0.5f;
        float innerW = Math.Max(w - marginH * 2f, 1f);
        int count = Math.Max(_items.Count, 1);
        float segW = innerW / count;

        Point pos = e.GetCurrentPoint(this).Position;
        float x = (float)pos.X;
        float y = (float)pos.Y;

        if (!_dragged && (Math.Abs(x - _downX) > 3f || Math.Abs(y - _downY) > 3f))
        {
            _dragged = true;
        }

        float relX = x - marginH;
        float relY = y - barTop;
        float raw = (relX - segW * 0.5f) / segW;
        _dragPos = Math.Clamp(raw, 0f, count - 1);

        // Exact pullTo law from glass-tab-bar-motion.ts: 25% inside bar, 100% outside bar, rubber-banded
        float startRelX = _downX - marginH;
        float startRelY = _downY - barTop;
        float wayX = relX - startRelX;
        float insideX = Math.Clamp(relX, 0f, innerW) - Math.Clamp(startRelX, 0f, innerW);
        float effDx = MathF.Sign(wayX) * (Math.Abs(wayX) - 0.75f * Math.Abs(insideX));
        float wayY = relY - startRelY;
        float insideY = Math.Clamp(relY, 0f, barH) - Math.Clamp(startRelY, 0f, barH);
        float effDy = MathF.Sign(wayY) * (Math.Abs(wayY) - 0.75f * Math.Abs(insideY));

        _pullTargetX = GlassMath.RubberBand(effDx, 26f, 0.55f);
        _pullTargetY = GlassMath.RubberBand(effDy, 16f, 0.55f);

        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_held || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        FinishInteraction(choose: true, e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_held || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        FinishInteraction(choose: false, e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_held)
        {
            FinishInteraction(choose: false, null);
        }
    }

    private void FinishInteraction(bool choose, Pointer? pointer)
    {
        int lastIdx = Math.Max(0, _items.Count - 1);
        int nextIdx = _dragged ? Math.Clamp((int)Math.Round(_dragPos), 0, lastIdx) : _downIdx;

        _held = false;
        _dragged = false;
        _pullTargetX = 0f;
        _pullTargetY = 0f;
        _capturedPointerId = null;

        if (pointer != null)
        {
            ReleasePointerCapture(pointer);
        }

        if (choose)
        {
            if (nextIdx != _selectedIndex)
            {
                SelectedIndex = nextIdx;
            }
            else
            {
                OnTabSelected?.Invoke(nextIdx);
            }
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
        else if (e.Key == VirtualKey.Right && _selectedIndex < _items.Count - 1)
        {
            SelectedIndex = _selectedIndex + 1;
            e.Handled = true;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double desiredW = 348.0;
        double desiredH = 96.0;
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var result = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(result);
        return result;
    }

    private CanvasTextFormat EnsureLabelFormat()
    {
        string fontFamily = GlassConfig.FontFamily;
        if (_labelFormat == null || _cachedFontFamily != fontFamily)
        {
            _labelFormat?.Dispose();
            _labelFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = 10.5f,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
            _cachedFontFamily = fontFamily;
        }

        return _labelFormat;
    }

    private void EnsureBarTarget(ICanvasResourceCreator resourceCreator, float w, float h, float dpi)
    {
        if (_barTarget == null ||
            Math.Abs((float)_barTarget.Size.Width - w) > 0.5f ||
            Math.Abs((float)_barTarget.Size.Height - h) > 0.5f ||
            Math.Abs(_barTarget.Dpi - dpi) > 0.5f)
        {
            _barTarget?.Dispose();
            _barTarget = new CanvasRenderTarget(resourceCreator, w, h, dpi);
        }
    }

    private CanvasTextLayout[] EnsureItemLayouts(
        ICanvasResourceCreator resourceCreator,
        CanvasTextFormat labelFormat)
    {
        if (_itemLayouts == null ||
            _itemLayoutsDirty ||
            _itemLayouts.Length != _items.Count ||
            _itemLayoutsFont != _cachedFontFamily)
        {
            DisposeItemLayouts();
            var layouts = new CanvasTextLayout[_items.Count];
            for (int i = 0; i < _items.Count; i++)
            {
                layouts[i] = new CanvasTextLayout(
                    resourceCreator,
                    _items[i].Label,
                    labelFormat,
                    LabelLayoutBoxW,
                    LabelLayoutBoxH);
            }

            _itemLayouts = layouts;
            _itemLayoutsFont = _cachedFontFamily;
            _itemLayoutsDirty = false;
        }

        return _itemLayouts;
    }

    private void DrawBarAndItems(
        CanvasDrawingSession targetSession,
        ICanvasResourceCreator resourceCreator,
        GlassRenderer barRenderer,
        CanvasTextLayout[] itemLayouts,
        float viewW,
        float viewH,
        float dpi,
        float barCx,
        float barCy,
        float barW,
        float barH,
        float sx,
        float sy,
        float up,
        float pillCx,
        float pillHw,
        float pillHh,
        GlassBackdropLayout.BackdropPair? pair,
        bool forLensTexture)
    {
        GlassPalette p = GlassConfig.Palette;
        GlassSurface barSurface = Surface == GlassSurface.Liquid ? GlassSurface.Liquid : GlassSurface.Frosted;

        // 1. Outer floating glass bar (samples real page backdrop behind the tab bar)
        barRenderer.DrawLens(
            targetSession,
            resourceCreator,
            new GlassDrawParams
            {
                ViewWidth = viewW,
                ViewHeight = viewH,
                CenterX = barCx,
                CenterY = barCy,
                HalfW = barW * 0.5f,
                HalfH = barH * 0.5f,
                StretchX = sx,
                StretchY = sy,
                CornerRadius = barH * 0.5f,
                Dpi = dpi,
                Surface = barSurface,
                Optics = barSurface == GlassSurface.Liquid ? LiquidBarOptics : FrostedBarOptics,
                Palette = p,
                ShadowOffset = 8f,
                ShadowSoft = 18f,
                ShadowOpacity = p.IsDark ? 0.20f : 0.11f
            },
            pair);

        // 2. Resting selection pill (flat translucent fill — never punches through to raw page backdrop)
        float pillOpacity = Math.Clamp(1f - up, 0f, 1f);
        if (pillOpacity > 0.01f && pillHw > 0.5f && pillHh > 0.5f)
        {
            Color pillColor = (barSurface == GlassSurface.Liquid && p.IsDark)
                ? GlassColor.WithAlpha(GlassColor.White, 0.12f * pillOpacity)
                : GlassColor.WithAlpha(GlassColor.Black, (p.IsDark ? 0.34f : 0.075f) * pillOpacity);
            targetSession.FillRoundedRectangle(
                pillCx - pillHw,
                barCy - pillHh,
                pillHw * 2f,
                pillHh * 2f,
                pillHh,
                pillHh,
                pillColor);
        }

        // 3. Tab icons & labels (#0055B3 light / #7AC0FF dark per glass-tab-bar.tsx)
        Color accentCol = p.IsDark ? GlassColor.FromHex(0x7AC0FF) : GlassColor.FromHex(0x0055B3);
        Color inactiveCol = GlassColor.WithAlpha(p.Text, p.IsDark ? 0.68f : 0.62f);
        float rowIn = 8f * sx;
        int count = Math.Max(_items.Count, 1);
        float segW = (barW * sx - rowIn * 2f) / count;
        float rowLeft = barCx - (barW * sx) * 0.5f + rowIn;
        float labelTop = barCy + 13f - LabelLayoutBoxH * 0.5f;

        for (int i = 0; i < _items.Count; i++)
        {
            GlassTabItem item = _items[i];
            float cx = rowLeft + segW * (i + 0.5f);
            float dist = Math.Abs(_posSpring.X - i);
            float active;
            if (forLensTexture)
            {
                // Inside the lens texture, nearby item takes vibrant accent so the lens magnifies it in color
                active = Math.Clamp(1f - dist * 0.9f, 0f, 1f);
            }
            else if (up >= 0.25f)
            {
                // Outside the lifted lens, unchosen tabs stay neutral so only the lens highlights
                active = 0f;
            }
            else
            {
                active = Math.Clamp(1f - dist, 0f, 1f);
            }

            Color col = GlassColor.Blend(inactiveCol, accentCol, active);
            GlassIcons.Draw(
                targetSession,
                resourceCreator,
                item.Icon,
                cx,
                barCy - 8.5f,
                21f,
                col,
                1.9f);

            targetSession.DrawTextLayout(
                itemLayouts[i],
                cx - LabelLayoutBoxW * 0.5f,
                labelTop,
                col);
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

        if (_backdropLayout == null && _isLoaded)
        {
            AttachBackdropLayout();
        }

        CanvasDrawingSession session = args.DrawingSession;
        GlassPalette p = GlassConfig.Palette;
        CanvasTextFormat labelFormat = EnsureLabelFormat();
        CanvasTextLayout[] itemLayouts = EnsureItemLayouts(sender, labelFormat);
        float dpi = sender.Dpi;

        float marginH = 18f;
        float barH = 62f;
        float barW = Math.Max(w - marginH * 2f, 120f);

        float pxOff = _pullXSpring.X;
        float pyOff = _pullYSpring.X;
        float strain = Math.Clamp((Math.Abs(pxOff) - Math.Abs(pyOff)) / barW, -0.08f, 0.08f);
        float sx = Math.Max(_barGrowSpring.X + strain, 0.9f);
        float sy = Math.Max(_barGrowSpring.X - strain, 0.9f);
        float barCx = w * 0.5f + pxOff;
        float barCy = h * 0.5f + pyOff;

        float rowIn = 8f * sx;
        float pillOver = 4f;
        int count = Math.Max(_items.Count, 1);
        float segW = (barW * sx - rowIn * 2f) / count;
        float rowLeft = barCx - (barW * sx) * 0.5f + rowIn;

        float up = Math.Clamp(_clearSpring.X, 0f, 1f);
        float lift = Math.Clamp(_liftSpring.X, 0f, 1.15f);
        float vel = Math.Min(Math.Abs(_posSpring.V), 3.5f);
        float flexX = 1f + vel * 0.032f;
        float flexY = 1f - vel * 0.016f;

        float lensCx = rowLeft + segW * (_posSpring.X + 0.5f);
        float basePillHw = segW * 0.5f + pillOver * 0.5f;
        float basePillHh = Math.Max(1f, (barH * sy - 8f) * 0.5f);
        float liftGrow = 14f * lift;
        float lensHw = (basePillHw + liftGrow * 0.5f) * flexX;
        float lensHh = (basePillHh + liftGrow * 0.5f) * flexY;

        GlassBackdropLayout.BackdropPair? pair = _backdropLayout?.GetBackdropPairFor(this, sender, forceRefresh: false);

        _barRenderer ??= new GlassRenderer();

        // Render offscreen lens texture FIRST (so its CanvasDrawingSession flushes before main session draws).
        bool drawLifted = up > 0.015f;
        if (drawLifted)
        {
            EnsureBarTarget(sender, w, h, dpi);
            if (_barTarget != null)
            {
                using CanvasDrawingSession bc = _barTarget.CreateDrawingSession();
                bc.Clear(GlassColor.Transparent);
                DrawBarAndItems(
                    bc, sender, _barRenderer, itemLayouts,
                    w, h, dpi, barCx, barCy, barW, barH, sx, sy, up,
                    lensCx, basePillHw, basePillHh, pair, forLensTexture: true);
            }
        }

        // Draw the bar + resting pill + tabs onto main session
        DrawBarAndItems(
            session, sender, _barRenderer, itemLayouts,
            w, h, dpi, barCx, barCy, barW, barH, sx, sy, up,
            lensCx, basePillHw, basePillHh, pair, forLensTexture: false);

        // When lifted, refract _barTarget through the overhanging magnifying lens using a dedicated renderer
        if (drawLifted && _barTarget != null)
        {
            _lensRenderer ??= new GlassRenderer();
            _lensRenderer.DrawLens(
                session,
                sender,
                new GlassDrawParams
                {
                    ViewWidth = w,
                    ViewHeight = h,
                    CenterX = lensCx,
                    CenterY = barCy,
                    HalfW = lensHw,
                    HalfH = lensHh,
                    CornerRadius = lensHh,
                    Dpi = dpi,
                    Surface = GlassSurface.Clear,
                    Optics = GlassOptics.LensCapsule with
                    {
                        BevelDip = 14f,
                        RefractionDip = 6.5f * up,
                        Magnification = 0.12f * Math.Clamp(lift, 0f, 1f),
                        Dispersion = 0.16f * up,
                        FrostAmount = 0f,
                        BlurPx = 0f
                    },
                    Palette = p,
                    PointerStrength = 0.08f * up,
                    PointerRadius = lensHw * 1.4f,
                    ShadowOffset = 5f * up,
                    ShadowSoft = 10f * up,
                    ShadowOpacity = (p.IsDark ? 0.18f : 0.10f) * up,
                    BackFallbackColor = p.IsDark ? GlassColor.FromHex(0x1D1F24) : GlassColor.FromHex(0xECEEF2)
                },
                _barTarget);
        }
    }
}
