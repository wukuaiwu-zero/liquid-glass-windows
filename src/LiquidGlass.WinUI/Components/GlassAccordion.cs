using System;
using System.Collections.Generic;
using System.Numerics;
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
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>Data model for a single section inside <see cref="GlassAccordion"/>.</summary>
public sealed record GlassAccordionItem(string Title, string Body);

/// <summary>Visual presentation style for <see cref="GlassAccordion"/>.</summary>
public enum GlassAccordionVariant
{
    /// <summary>
    /// Default (<c>glass-accordion.tsx</c>): compact <c>w-fit</c> pills (54 DIP tall, 27 DIP radius, circled <c>+</c>)
    /// that morph in BOTH width and height into rounded glass cards with close <c>×</c> and rising body copy.
    /// </summary>
    Pills,

    /// <summary>Full-width block of tiles that part by 10 DIP with a bouncy spring (<c>omega=17.3, zeta=0.58</c>) and rotating chevron.</summary>
    Tiles
}

/// <summary>
/// <c>GlassAccordion</c> (19 Expand) — 1:1 port of <c>liquid-glass-android</c> / <c>glass-accordion.tsx</c>
/// using Win2D <see cref="CanvasTextLayout"/> for accurate multi-line body wrapping and height measurement.
/// </summary>
public class GlassAccordion : UserControl
{
    private static readonly SpringParams PillSpringParams = new(15.5f, 0.88f);
    private static readonly SpringParams TileSpringParams = new(17.3f, 0.58f); // k=300, c=20 bouncy tile spring

    private static readonly GlassOptics LiquidOptics = GlassOptics.Liquid with { BevelDip = 15f, RefractionDip = 6f, FrostAmount = 0.92f };
    private static readonly GlassOptics FrostedOptics = GlassOptics.Frosted with { BevelDip = 15f, RefractionDip = 6f, FrostAmount = 0.92f };
    private static readonly GlassOptics HybridOptics = GlassOptics.Hybrid with { BevelDip = 15f, RefractionDip = 6f, FrostAmount = 0.92f };
    private static readonly GlassOptics ClearOptics = GlassOptics.Clear with { BevelDip = 15f, RefractionDip = 6f, FrostAmount = 0f };

    private static GlassOptics GetAccordionOptics(GlassSurface surface) => surface switch
    {
        GlassSurface.Liquid => LiquidOptics,
        GlassSurface.Frosted => FrostedOptics,
        GlassSurface.Clear => ClearOptics,
        _ => HybridOptics
    };

    private static readonly IReadOnlyList<GlassAccordionItem> DefaultItems = new[]
    {
        new GlassAccordionItem("Shahada", "The declaration of faith — simple, clear, and timeless."),
        new GlassAccordionItem("Salah", "Five daily pauses that bring rhythm and stillness to the day."),
        new GlassAccordionItem("Zakat", "Sharing a quiet portion of abundance with those around you."),
        new GlassAccordionItem("Sawm", "A season of restraint, reflection, and renewed gratitude."),
        new GlassAccordionItem("Hajj", "A lifelong journey gathering hearts from every corner.")
    };

    private readonly Grid _rootGrid;
    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private InputSystemCursor? _handCursor;
    private InputSystemCursor? _arrowCursor;

    private CanvasTextFormat? _titleFormat;
    private CanvasTextFormat? _cardTitleFormat;
    private CanvasTextFormat? _bodyFormat;
    private string? _cachedFontFamily;

    private readonly List<SpringState> _springs = new();
    private readonly List<Rect> _itemHitRects = new();
    private readonly List<CanvasTextLayout> _cachedBodyLayouts = new();
    private readonly List<CanvasTextLayout> _cachedPillTitleLayouts = new();
    private readonly List<CanvasTextLayout> _cachedCardTitleLayouts = new();
    private readonly List<float> _cachedTitleWidths = new();
    private readonly List<GlassRenderer> _itemRenderers = new();

    private IReadOnlyList<GlassAccordionItem> _items = DefaultItems;
    private int _expandedIndex = 1;
    private GlassAccordionVariant _variant = GlassAccordionVariant.Pills;
    private GlassSurface? _surfaceOverride;

    private GlassBackdropLayout? _backdropLayout;
    private float _cachedLayoutWidth = -1f;
    private bool _usedFallbackHeightEstimate;
    private bool _hoveringItem;
    private bool _canvasHooked;
    private bool _isLoaded;
    private int _pressedIndex = -1;
    private Point _pressPoint;

    /// <summary>Raised whenever <see cref="ExpandedIndex"/> changes.</summary>
    public event EventHandler<int>? ExpandedIndexChanged;

    public GlassAccordion()
    {
        ResetSprings();

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _rootGrid = new Grid
        {
            Background = new SolidColorBrush(GlassColor.Transparent)
        };
        _rootGrid.Children.Add(_canvas);
        Content = _rootGrid;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = InvalidateCanvas;
        _backdropListener = InvalidateCanvas;

        Loaded += OnAccordionLoaded;
        Unloaded += OnAccordionUnloaded;
        PointerPressed += OnAccordionPointerPressed;
        PointerReleased += OnAccordionPointerReleased;
        PointerMoved += OnAccordionPointerMoved;
        PointerExited += OnAccordionPointerExited;
        PointerCanceled += OnAccordionPointerCancelled;
        PointerCaptureLost += OnAccordionPointerCancelled;
    }

    public IReadOnlyList<GlassAccordionItem> Items
    {
        get => _items;
        set
        {
            _items = value ?? Array.Empty<GlassAccordionItem>();
            DisposeTextCaches();
            TrimItemRenderers(_items.Count);
            ResetSprings();
            InvalidateMeasure();
            InvalidateCanvas();
        }
    }

    public int ExpandedIndex
    {
        get => _expandedIndex;
        set
        {
            if (_expandedIndex == value)
            {
                return;
            }

            _expandedIndex = value;
            ExpandedIndexChanged?.Invoke(this, value);

            if (!_isLoaded || GlassConfig.IsReducedMotion())
            {
                for (int i = 0; i < _springs.Count; i++)
                {
                    _springs[i].Snap(i == value ? 1f : 0f);
                }

                InvalidateMeasure();
                InvalidateCanvas();
            }
            else
            {
                _animHandle.Schedule();
            }
        }
    }

    public GlassAccordionVariant Variant
    {
        get => _variant;
        set
        {
            if (_variant == value)
            {
                return;
            }

            _variant = value;
            InvalidateMeasure();
            InvalidateCanvas();
        }
    }

    public GlassSurface Surface
    {
        get => _surfaceOverride ?? GlassSurface.Frosted;
        set
        {
            _surfaceOverride = value;
            InvalidateCanvas();
        }
    }

    public void ClearSurfaceOverride()
    {
        _surfaceOverride = null;
        InvalidateCanvas();
    }

    private void ResetSprings()
    {
        _springs.Clear();
        for (int i = 0; i < _items.Count; i++)
        {
            _springs.Add(new SpringState(i == _expandedIndex ? 1f : 0f, 0f));
        }
    }

    private void OnAccordionLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (!_canvasHooked)
        {
            _canvas.CreateResources += OnCanvasCreateResources;
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }
        EnsureCursors();
        GlassConfig.AddThemeListener(_themeListener);
        _backdropLayout = GlassBackdropLayout.FindNearest(this) ?? GlassBackdropLayout.FindInXamlRoot(XamlRoot);
        _backdropLayout?.RegisterConsumer(_backdropListener);
        InvalidateMeasure();
        InvalidateCanvas();
    }

    private void OnAccordionUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _hoveringItem = false;
        _animHandle.Stop();
        GlassConfig.RemoveThemeListener(_themeListener);
        _backdropLayout?.UnregisterConsumer(_backdropListener);
        _backdropLayout = null;
        if (_canvasHooked)
        {
            _canvas.CreateResources -= OnCanvasCreateResources;
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }
        DisposeTextCaches();
        DisposeTextFormats();
        DisposeItemRenderers();
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;
        _arrowCursor?.Dispose();
        _arrowCursor = null;
    }

    private void EnsureCursors()
    {
        if (_handCursor is null)
        {
            try
            {
                _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
            }
            catch
            {
                _handCursor = null;
            }
        }

        if (_arrowCursor is null)
        {
            try
            {
                _arrowCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
            }
            catch
            {
                _arrowCursor = null;
            }
        }
    }

    private void EnsureTextFormats()
    {
        string family = GlassConfig.FontFamily;
        if (_titleFormat is not null
            && _cardTitleFormat is not null
            && _bodyFormat is not null
            && string.Equals(_cachedFontFamily, family, StringComparison.Ordinal))
        {
            return;
        }

        DisposeTextCaches();
        DisposeTextFormats();
        _cachedFontFamily = family;

        _titleFormat = new CanvasTextFormat
        {
            FontFamily = family,
            FontSize = 15.5f,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        _cardTitleFormat = new CanvasTextFormat
        {
            FontFamily = family,
            FontSize = 16.5f,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        _bodyFormat = new CanvasTextFormat
        {
            FontFamily = family,
            FontSize = 14.5f,
            FontWeight = FontWeights.Normal,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Top,
            WordWrapping = CanvasWordWrapping.Wrap
        };
    }

    private void DisposeTextFormats()
    {
        _titleFormat?.Dispose();
        _titleFormat = null;
        _cardTitleFormat?.Dispose();
        _cardTitleFormat = null;
        _bodyFormat?.Dispose();
        _bodyFormat = null;
        _cachedFontFamily = null;
    }

    private void DisposeItemRenderers()
    {
        for (int i = 0; i < _itemRenderers.Count; i++)
        {
            _itemRenderers[i].Dispose();
        }

        _itemRenderers.Clear();
    }

    private void TrimItemRenderers(int maxCount)
    {
        for (int i = _itemRenderers.Count - 1; i >= maxCount; i--)
        {
            _itemRenderers[i].Dispose();
            _itemRenderers.RemoveAt(i);
        }
    }

    private GlassRenderer GetItemRenderer(int index)
    {
        while (_itemRenderers.Count <= index)
        {
            _itemRenderers.Add(new GlassRenderer());
        }

        return _itemRenderers[index];
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        DisposeTextCaches();
        DisposeItemRenderers();
        InvalidateMeasure();
        InvalidateCanvas();
    }

    private bool OnTick(float dt)
    {
        bool moving = false;
        bool rm = GlassConfig.IsReducedMotion();
        SpringParams parameters = _variant == GlassAccordionVariant.Tiles ? TileSpringParams : PillSpringParams;

        for (int i = 0; i < _springs.Count; i++)
        {
            float goal = i == _expandedIndex ? 1f : 0f;
            if (_springs[i].Step(goal, parameters, dt, rm))
            {
                moving = true;
            }
        }

        InvalidateMeasure();
        InvalidateCanvas();
        return moving;
    }

    private ICanvasResourceCreator? ResolveResourceCreator()
    {
        if (_canvas.ReadyToDraw)
        {
            return _canvas;
        }

        try
        {
            return CanvasDevice.GetSharedDevice();
        }
        catch
        {
            return null;
        }
    }

    private void EnsureTextCaches(ICanvasResourceCreator creator, float contentWidth)
    {
        EnsureTextFormats();
        float safeW = Math.Max(contentWidth, 40f);
        if (_cachedBodyLayouts.Count == _items.Count
            && _cachedPillTitleLayouts.Count == _items.Count
            && _cachedCardTitleLayouts.Count == _items.Count
            && _cachedTitleWidths.Count == _items.Count
            && MathF.Abs(_cachedLayoutWidth - safeW) < 0.5f)
        {
            return;
        }

        DisposeTextCaches();
        _cachedLayoutWidth = safeW;

        float pillTitleBoxW = Math.Max(safeW, 40f);
        float cardTitleBoxW = Math.Max(safeW - 28f, 40f);

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            string title = item.Title ?? string.Empty;
            string body = item.Body ?? string.Empty;

            var bodyLayout = new CanvasTextLayout(creator, body, _bodyFormat!, safeW, 10000f);
            _cachedBodyLayouts.Add(bodyLayout);

            var pillTitleLayout = new CanvasTextLayout(creator, title, _titleFormat!, pillTitleBoxW, 54f);
            _cachedPillTitleLayouts.Add(pillTitleLayout);
            _cachedTitleWidths.Add((float)pillTitleLayout.LayoutBounds.Width);

            var cardTitleLayout = new CanvasTextLayout(creator, title, _cardTitleFormat!, cardTitleBoxW, 36f);
            _cachedCardTitleLayouts.Add(cardTitleLayout);
        }
    }

    private void DisposeTextCaches()
    {
        for (int i = 0; i < _cachedBodyLayouts.Count; i++)
        {
            _cachedBodyLayouts[i].Dispose();
        }

        for (int i = 0; i < _cachedPillTitleLayouts.Count; i++)
        {
            _cachedPillTitleLayouts[i].Dispose();
        }

        for (int i = 0; i < _cachedCardTitleLayouts.Count; i++)
        {
            _cachedCardTitleLayouts[i].Dispose();
        }

        _cachedBodyLayouts.Clear();
        _cachedPillTitleLayouts.Clear();
        _cachedCardTitleLayouts.Clear();
        _cachedTitleWidths.Clear();
        _cachedLayoutWidth = -1f;
    }

    private float GetBodyHeight(int index, float contentWidth)
    {
        if (index < _cachedBodyLayouts.Count)
        {
            return Math.Max((float)_cachedBodyLayouts[index].LayoutBounds.Height, 18f);
        }

        // Conservative fallback estimate if called before any Win2D CanvasDevice is ready
        string body = _items[index].Body ?? string.Empty;
        float approxCharsPerLine = Math.Max(contentWidth / 7.5f, 12f);
        int estLines = Math.Max(1, (int)MathF.Ceiling(body.Length / approxCharsPerLine));
        return estLines * 20f;
    }

    private float ClosedPillWidth(int index, float fullCardW)
    {
        float titleW = index < _cachedTitleWidths.Count
            ? _cachedTitleWidths[index]
            : (_items[index].Title?.Length ?? 0) * 8.5f;

        // Left pad (14) + circled plus (26) + gap (11) + title + right pad (24)
        return Math.Min(14f + 26f + 11f + titleW + 24f, fullCardW);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double targetW = double.IsNaN(Width) ? 412.0 : Width;
        double w = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? targetW
            : Math.Max(Math.Min(availableSize.Width, targetW), 1.0);

        const float padH = 6f;
        const float pillH = 54f;
        float fullCardW = Math.Min((float)w - padH * 2f, 400f);
        float contentW = Math.Max(fullCardW - 44f, 40f);
        float baseGap = _variant == GlassAccordionVariant.Pills ? 10f : 2f;

        var creator = ResolveResourceCreator();
        if (creator is not null)
        {
            EnsureTextCaches(creator, contentW);
            _usedFallbackHeightEstimate = false;
        }
        else
        {
            _usedFallbackHeightEstimate = true;
        }

        float totalH = 12f;
        for (int i = 0; i < _items.Count; i++)
        {
            float open = i < _springs.Count ? Math.Clamp(_springs[i].X, -0.08f, 1.12f) : 0f;
            float posOpen = Math.Max(open, 0f);
            float bodyH = GetBodyHeight(i, contentW) + 22f;
            float extraGap = _variant == GlassAccordionVariant.Tiles ? 10f * posOpen : 2f * posOpen;
            totalH += pillH + bodyH * posOpen + baseGap + extraGap;
        }

        double measuredH = Math.Max(totalH, 12.0);
        var desired = new Size(w, measuredH);
        base.MeasureOverride(desired);
        return desired;
    }

    private int HitTestItem(Point pt)
    {
        for (int i = 0; i < _itemHitRects.Count; i++)
        {
            if (_itemHitRects[i].Contains(pt))
            {
                return i;
            }
        }

        return -1;
    }

    private void OnAccordionPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pointerPoint = e.GetCurrentPoint(this);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pointerPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pt = pointerPoint.Position;
        int hit = HitTestItem(pt);
        if (hit >= 0)
        {
            _pressedIndex = hit;
            _pressPoint = pt;
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnAccordionPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedIndex < 0)
        {
            return;
        }

        int started = _pressedIndex;
        _pressedIndex = -1;
        ReleasePointerCapture(e.Pointer);

        Point pt = e.GetCurrentPoint(this).Position;
        double dx = pt.X - _pressPoint.X;
        double dy = pt.Y - _pressPoint.Y;
        if (dx * dx + dy * dy <= 144.0)
        {
            int hit = HitTestItem(pt);
            if (hit == started && hit >= 0)
            {
                ExpandedIndex = _expandedIndex == hit ? -1 : hit;
                e.Handled = true;
            }
        }
    }

    private void OnAccordionPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        Point pt = e.GetCurrentPoint(this).Position;
        bool hovering = HitTestItem(pt) >= 0;
        if (hovering != _hoveringItem)
        {
            _hoveringItem = hovering;
            ProtectedCursor = hovering ? _handCursor : _arrowCursor;
        }
    }

    private void OnAccordionPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_hoveringItem)
        {
            _hoveringItem = false;
            ProtectedCursor = _arrowCursor;
        }
    }

    private void OnAccordionPointerCancelled(object sender, PointerRoutedEventArgs e)
    {
        _pressedIndex = -1;
    }

    private void InvalidateCanvas()
    {
        _canvas.Invalidate();
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 1f || h <= 1f)
        {
            return;
        }

        var session = args.DrawingSession;
        var p = GlassConfig.Palette;

        const float padH = 6f;
        const float pillH = 54f;
        float fullCardW = Math.Min(w - padH * 2f, 400f);
        float contentW = Math.Max(fullCardW - 44f, 40f);
        float baseGap = _variant == GlassAccordionVariant.Pills ? 10f : 2f;
        GlassSurface effectiveSurface = Surface;

        EnsureTextCaches(sender, contentW);

        var pair = _backdropLayout?.GetBackdropPairFor(this, sender);

        while (_itemHitRects.Count < _items.Count)
        {
            _itemHitRects.Add(default);
        }

        if (_itemHitRects.Count > _items.Count)
        {
            _itemHitRects.RemoveRange(_items.Count, _itemHitRects.Count - _items.Count);
        }

        float y = 6f;

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            float rawOpen = i < _springs.Count ? _springs[i].X : 0f;
            float open = Math.Clamp(rawOpen, 0f, 1.10f);
            float openClamped = Math.Clamp(open, 0f, 1f);
            var layout = _cachedBodyLayouts[i];
            float bodyArea = Math.Max((float)layout.LayoutBounds.Height, 18f) + 22f;
            float curH = pillH + bodyArea * open;

            // In Pills mode, closed items are compact w-fit pills morphing in BOTH width and height into fullCardW
            float closedW = _variant == GlassAccordionVariant.Pills
                ? ClosedPillWidth(i, fullCardW)
                : fullCardW;
            float curW = closedW + (fullCardW - closedW) * openClamped;
            float left = padH;
            float cx = left + curW * 0.5f;
            float cy = y + curH * 0.5f;
            float cr = _variant == GlassAccordionVariant.Pills
                ? (27f - 3f * openClamped)
                : 18f;

            GetItemRenderer(i).DrawLens(
                session,
                sender,
                new GlassDrawParams
                {
                    ViewWidth = w,
                    ViewHeight = h,
                    CenterX = cx,
                    CenterY = cy,
                    HalfW = curW * 0.5f,
                    HalfH = curH * 0.5f,
                    CornerRadius = cr,
                    Dpi = sender.Dpi,
                    Surface = effectiveSurface,
                    Optics = GetAccordionOptics(effectiveSurface),
                    Palette = p,
                    ShadowOffset = 4f,
                    ShadowSoft = 8f,
                    ShadowOpacity = p.IsDark ? 0.16f : 0.055f
                },
                pair);

            if (_variant == GlassAccordionVariant.Pills)
            {
                // 1. Closed pill face: circled '+' icon + title fading/scaling out fast on open
                float pillAlpha = Math.Clamp(1f - openClamped * 2.6f, 0f, 1f);
                if (pillAlpha > 0.01f)
                {
                    float headerCy = y + pillH * 0.5f;
                    float pillScale = 0.92f + 0.08f * pillAlpha;
                    Matrix3x2 saved = session.Transform;
                    session.Transform = Matrix3x2.CreateScale(pillScale, pillScale, new Vector2(left + 20f, headerCy)) * saved;

                    float iconCx = left + 27f;
                    const float iconR = 11.5f;
                    Color fgCol = GlassColor.WithAlpha(p.Text, pillAlpha);
                    session.DrawCircle(iconCx, headerCy, iconR, GlassColor.WithAlpha(p.Text, pillAlpha * 0.72f), 1.5f);
                    GlassIcons.Draw(session, sender, GlassIconType.Plus, iconCx, headerCy, 13f, fgCol, 1.7f);

                    session.DrawTextLayout(_cachedPillTitleLayouts[i], left + 50f, y, fgCol);

                    session.Transform = saved;
                }

                // 2. Expanded card face: bold header + top-right collapse button + rising body
                float cardAlpha = Math.Clamp((openClamped - 0.22f) / 0.78f, 0f, 1f);
                if (cardAlpha > 0.01f)
                {
                    float riseY = (1f - cardAlpha) * 12f;
                    var clipRect = new Rect(left, y, Math.Max(curW, 1f), Math.Max(curH, 1f));
                    using (session.CreateLayer(1f, clipRect))
                    {
                        float headerCy = y + 28f + riseY * 0.4f;
                        session.DrawTextLayout(_cachedCardTitleLayouts[i], left + 22f, headerCy - 18f, GlassColor.WithAlpha(p.Text, cardAlpha));

                        // Circular collapse ('×') control in top-right corner of open card
                        float closeCx = left + curW - 26f;
                        Color closeBg = GlassColor.WithAlpha(
                            p.IsDark ? GlassColor.White : GlassColor.Black,
                            (p.IsDark ? 0.12f : 0.07f) * cardAlpha);
                        session.FillCircle(closeCx, headerCy, 14f, closeBg);
                        GlassIcons.Draw(session, sender, GlassIconType.Close, closeCx, headerCy, 12.5f, GlassColor.WithAlpha(p.Text, cardAlpha * 0.8f), 1.8f);

                        session.DrawTextLayout(layout, left + 22f, y + pillH - 2f + riseY, GlassColor.WithAlpha(p.TextMuted, cardAlpha));
                    }
                }
            }
            else
            {
                // Tiles variant: full-width header + rotating chevron + expanding body
                float headerCy = y + pillH * 0.5f;
                session.DrawTextLayout(_cachedPillTitleLayouts[i], left + 20f, y, p.Text);

                Matrix3x2 saved = session.Transform;
                float chevX = left + curW - 24f;
                session.Transform = Matrix3x2.CreateRotation(MathF.PI * openClamped)
                    * Matrix3x2.CreateTranslation(chevX, headerCy)
                    * saved;
                GlassIcons.Draw(session, sender, GlassIconType.ChevronDown, 0f, 0f, 16f, p.TextMuted, 2f);
                session.Transform = saved;

                if (openClamped > 0.08f)
                {
                    float bAlpha = Math.Clamp((openClamped - 0.12f) / 0.88f, 0f, 1f);
                    float clipTop = y + pillH * 0.85f;
                    float clipH = Math.Max(curH - pillH * 0.85f - 4f, 1f);
                    using (session.CreateLayer(1f, new Rect(left, clipTop, Math.Max(curW, 1f), clipH)))
                    {
                        session.DrawTextLayout(
                            layout,
                            left + 20f,
                            y + pillH + 2f - (1f - openClamped) * 8f,
                            GlassColor.WithAlpha(p.TextMuted, bAlpha));
                    }
                }
            }

            _itemHitRects[i] = new Rect(left, y, Math.Max(curW, 1f), Math.Max(curH, 1f));
            float extraGap = _variant == GlassAccordionVariant.Tiles ? 10f * openClamped : 2f * openClamped;
            y += curH + baseGap + extraGap;
        }

        // If MeasureOverride had to use a pre-device height estimate, re-measure once now that DirectWrite layouts exist
        if (_usedFallbackHeightEstimate)
        {
            _usedFallbackHeightEstimate = false;
            InvalidateMeasure();
        }
    }
}
