using System;
using System.Numerics;
using LiquidGlass.WinUI.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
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

/// <summary>
/// <c>GlassCheckbox</c> (10 Tick) — ported 1:1 from <c>GlassCheckbox.kt</c>:
/// Always glass! The recessed well (with inset depth gradient), animated accent fill (<c>ω=18, ζ=1</c>),
/// and self-drawing white checkmark are painted beneath an overhanging <c>1.20×</c> clear refractive glass
/// cap that bends the box edges at rest and swells <c>1.18×</c> under press. Supports Space/Enter toggle.
/// </summary>
public class GlassCheckbox : UserControl
{
    private static readonly SpringParams FillParams = new(18f, 1.0f);

    private static readonly CanvasGradientStop[] DepthStops =
    {
        new() { Position = 0f, Color = Color.FromArgb(0x36, 0, 0, 0) },
        new() { Position = 0.18f, Color = Color.FromArgb(0x08, 0, 0, 0) },
        new() { Position = 0.72f, Color = Color.FromArgb(0x00, 0, 0, 0) },
        new() { Position = 1f, Color = Color.FromArgb(0x26, 255, 255, 255) }
    };

    private static readonly CanvasGradientStop[] RimStops =
    {
        new() { Position = 0f, Color = Color.FromArgb(0xA0, 255, 255, 255) },
        new() { Position = 0.32f, Color = Color.FromArgb(0x10, 255, 255, 255) },
        new() { Position = 0.72f, Color = Color.FromArgb(0x08, 255, 255, 255) },
        new() { Position = 1f, Color = Color.FromArgb(0x52, 255, 255, 255) }
    };

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private string _label = "Remember this device";
    private bool _checked;
    private bool _circular;
    private Color _accentColor = GlassColor.FromHex(0x3291FF);

    private GlassRenderer? _renderer;
    private CanvasRenderTarget? _capTarget;
    private CanvasLinearGradientBrush? _depthBrush;
    private CanvasLinearGradientBrush? _rimBrush;
    private CanvasTextFormat? _textFormat;
    private CanvasTextLayout? _labelLayout;
    private string? _labelLayoutText;
    private float _labelLayoutW;
    private float _labelLayoutH;
    private string? _labelLayoutFont;
    private string? _measuredLabelText;
    private string? _measuredLabelFont;
    private float _measuredLabelWidth;
    private string? _cachedFontFamily;
    private GlassBackdropLayout? _backdropLayout;
    private InputSystemCursor? _handCursor;

    private float _capKeyW;
    private float _capKeyH;
    private float _capKeyDpi;
    private float _capKeyCk = -1f;
    private bool _capKeyCircular;
    private Color _capKeyAccent;
    private bool _capKeyDark;
    private long _capKeyGen = long.MinValue;
    private int _capKeyLocX = int.MinValue;
    private int _capKeyLocY = int.MinValue;

    private readonly SpringState _checkSpring = new(0f, 0f);
    private readonly SpringState _pressSpring = new(0f, 0f);

    private uint? _capturedPointerId;
    private bool _canvasHooked;
    private bool _isLoaded;
    private bool _pressed;

    public string Label
    {
        get => _label;
        set
        {
            _label = value ?? string.Empty;
            InvalidateMeasure();
            _canvas.Invalidate();
        }
    }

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
                    _checkSpring.Snap(value ? 1f : 0f);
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

    public bool Circular
    {
        get => _circular;
        set
        {
            _circular = value;
            _canvas.Invalidate();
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

    public Action<bool>? OnCheckedChanged { get; set; }

    public GlassCheckbox()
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
        _themeListener = () =>
        {
            _capKeyGen = long.MinValue;
            _canvas.Invalidate();
        };
        _backdropListener = () =>
        {
            _capKeyGen = long.MinValue;
            _canvas.Invalidate();
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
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
        AttachBackdropLayout();
        if (!_animHandle.IsRunning)
        {
            _checkSpring.Snap(_checked ? 1f : 0f);
        }

        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        GlassConfig.RemoveThemeListener(_themeListener);
        ReleaseHandCursor();
        DetachBackdropLayout();
        _animHandle.Stop();
        _pressed = false;
        _pressSpring.Snap(0f);
        _capturedPointerId = null;
        _capKeyGen = long.MinValue;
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
        InvalidateMeasure();
    }

    private void DisposeDeviceResources()
    {
        _labelLayout?.Dispose();
        _labelLayout = null;
        _labelLayoutText = null;
        _measuredLabelText = null;
        _depthBrush?.Dispose();
        _depthBrush = null;
        _rimBrush?.Dispose();
        _rimBrush = null;
        _capTarget?.Dispose();
        _capTarget = null;
        _renderer?.Dispose();
        _renderer = null;
        _capKeyGen = long.MinValue;
    }

    private void DisposeRenderResources()
    {
        DisposeDeviceResources();
        _textFormat?.Dispose();
        _textFormat = null;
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
        bool m1 = _checkSpring.Step(_checked ? 1f : 0f, FillParams, dt, rm);
        bool m2 = _pressSpring.Step(_pressed ? 1f : 0f, GlassSprings.Press, dt, rm);
        _canvas.Invalidate();
        return m1 || m2;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.PointerDeviceType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus(FocusState.Pointer);
        _pressed = true;
        _capturedPointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);
        ScheduleTick();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed || (_capturedPointerId.HasValue && e.Pointer.PointerId != _capturedPointerId.Value))
        {
            return;
        }

        Point pos = e.GetCurrentPoint(this).Position;
        _pressed = false;
        _capturedPointerId = null;
        ReleasePointerCapture(e.Pointer);

        if (pos.X >= 0 && pos.X <= ActualWidth && pos.Y >= 0 && pos.Y <= ActualHeight)
        {
            Checked = !_checked;
        }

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

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space || e.Key == VirtualKey.Enter)
        {
            Checked = !_checked;
            e.Handled = true;
        }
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
                FontSize = 14.5f,
                FontWeight = FontWeights.Normal,
                HorizontalAlignment = CanvasHorizontalAlignment.Left,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
            _cachedFontFamily = fontFamily;
        }

        return _textFormat;
    }

    private float MeasureLabelWidth()
    {
        if (string.IsNullOrEmpty(_label))
        {
            return 0f;
        }

        string fontFamily = GlassConfig.FontFamily;
        if (_measuredLabelText == _label && _measuredLabelFont == fontFamily)
        {
            return _measuredLabelWidth;
        }

        try
        {
            ICanvasResourceCreator creator = _canvas.ReadyToDraw
                ? (ICanvasResourceCreator)_canvas
                : CanvasDevice.GetSharedDevice();
            CanvasTextFormat format = EnsureTextFormat();
            using var layout = new CanvasTextLayout(creator, _label, format, 10000f, 44f);
            _measuredLabelWidth = (float)Math.Ceiling(layout.LayoutBounds.Width);
            _measuredLabelText = _label;
            _measuredLabelFont = fontFamily;
            return _measuredLabelWidth;
        }
        catch
        {
            return _label.Length * 8.2f;
        }
    }

    private CanvasTextLayout EnsureLabelLayout(
        ICanvasResourceCreator resourceCreator,
        CanvasTextFormat textFormat,
        float labelW,
        float h)
    {
        float reqW = Math.Max(1f, labelW);
        float reqH = Math.Max(1f, h);
        if (_labelLayout == null ||
            _labelLayoutText != _label ||
            _labelLayoutFont != _cachedFontFamily ||
            Math.Abs(_labelLayoutW - reqW) > 0.5f ||
            Math.Abs(_labelLayoutH - reqH) > 0.5f)
        {
            _labelLayout?.Dispose();
            _labelLayout = new CanvasTextLayout(resourceCreator, _label, textFormat, reqW, reqH);
            _labelLayoutText = _label;
            _labelLayoutFont = _cachedFontFamily;
            _labelLayoutW = reqW;
            _labelLayoutH = reqH;
        }

        return _labelLayout;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        const double capSlot = 34.0;
        double gap = !string.IsNullOrEmpty(_label) ? 10.0 : 0.0;
        double textW = MeasureLabelWidth();
        double desiredW = 8.0 + capSlot + gap + textW + 8.0;
        double desiredH = 44.0;
        double w = double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height);
        var result = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(result);
        return result;
    }

    private (int X, int Y) ComputeVisualOrigin()
    {
        try
        {
            UIElement? reference = (UIElement?)_backdropLayout ?? XamlRoot?.Content;
            if (reference != null)
            {
                GeneralTransform gt = TransformToVisual(reference);
                Point pt = gt.TransformPoint(new Point(0, 0));
                return ((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
            }
        }
        catch
        {
            // Visual tree may be disconnecting; fall back to sentinel origin.
        }

        return (0, 0);
    }

    private void DrawBoxContent(
        CanvasDrawingSession target,
        ICanvasResourceCreator resourceCreator,
        GlassPalette p,
        float cx,
        float cy,
        float boxHalf,
        float boxR,
        float ck,
        float mark)
    {
        float left = cx - boxHalf;
        float top = cy - boxHalf;
        float size = boxHalf * 2f;

        Color wellColor = p.IsDark
            ? Color.FromArgb(32, 255, 255, 255)
            : Color.FromArgb(20, 0, 0, 0);
        target.FillRoundedRectangle(left, top, size, size, boxR, boxR, wellColor);

        if (ck < 0.98f)
        {
            Color borderColor = GlassColor.WithAlpha(
                p.IsDark ? GlassColor.White : GlassColor.Black,
                (p.IsDark ? 0.22f : 0.16f) * (1f - ck));
            target.DrawRoundedRectangle(left, top, size, size, boxR, boxR, borderColor, 1f);
        }

        if (ck > 0.01f)
        {
            target.FillRoundedRectangle(left, top, size, size, boxR, boxR, GlassColor.WithAlpha(_accentColor, ck));
        }

        // Top inset shadow + bottom reflected light along the recessed well
        _depthBrush ??= new CanvasLinearGradientBrush(resourceCreator, DepthStops);
        _depthBrush.StartPoint = new Vector2(cx, cy - boxHalf);
        _depthBrush.EndPoint = new Vector2(cx, cy + boxHalf);
        _depthBrush.Opacity = Math.Clamp((255f - 145f * ck) / 255f, 0f, 1f);
        target.FillRoundedRectangle(left, top, size, size, boxR, boxR, _depthBrush);

        if (mark > 0f)
        {
            GlassIcons.Draw(
                target,
                resourceCreator,
                GlassIconType.Check,
                cx,
                cy,
                18f,
                GlassColor.WithAlpha(GlassColor.White, Math.Min(mark * 5f, 1f)),
                2.2f,
                mark);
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
        float dpi = sender.Dpi;

        float cy = h * 0.5f;
        const float boxHalf = 11f;
        const float capBaseHalf = boxHalf * 1.20f; // CAP = 1.2 overhanging clear glass cap
        const float cx = 8f + 17f;

        float pr = Math.Clamp(_pressSpring.X, -0.10f, 1.18f);
        float swell = 1f + pr * 0.18f; // swell = 1.18 under press
        float ck = Math.Clamp(_checkSpring.X, 0f, 1f);
        // Let the accent establish contrast before tracing the mark
        float mark = Math.Clamp((ck - 0.18f) / 0.82f, 0f, 1f);
        float boxR = _circular ? boxHalf : boxHalf * 0.60f;
        float capR = _circular ? capBaseHalf : capBaseHalf * 0.60f;

        float texW = Math.Max(1f, Math.Min(50f, w));
        GlassBackdropLayout.BackdropPair? pair = _backdropLayout?.GetBackdropPairFor(this, sender);
        long gen = pair?.Generation ?? -1L;
        (int lx, int ly) = ComputeVisualOrigin();

        bool cacheDirty = _capTarget == null ||
                          Math.Abs(_capKeyW - texW) > 0.5f ||
                          Math.Abs(_capKeyH - h) > 0.5f ||
                          Math.Abs(_capKeyDpi - dpi) > 0.5f ||
                          Math.Abs(_capKeyCk - ck) > 0.0005f ||
                          _capKeyCircular != _circular ||
                          _capKeyAccent != _accentColor ||
                          _capKeyDark != p.IsDark ||
                          _capKeyGen != gen ||
                          _capKeyLocX != lx ||
                          _capKeyLocY != ly;

        if (cacheDirty)
        {
            if (_capTarget == null ||
                Math.Abs((float)_capTarget.Size.Width - texW) > 0.5f ||
                Math.Abs((float)_capTarget.Size.Height - h) > 0.5f ||
                Math.Abs(_capTarget.Dpi - dpi) > 0.5f)
            {
                _capTarget?.Dispose();
                _capTarget = new CanvasRenderTarget(sender, texW, h, dpi);
            }

            using (CanvasDrawingSession cc = _capTarget.CreateDrawingSession())
            {
                cc.Clear(p.Surface);
                if (pair != null)
                {
                    var capBounds = new Rect(0, 0, texW, h);
                    cc.DrawImage(pair.SharpImage, capBounds, capBounds);
                }

                DrawBoxContent(cc, sender, p, cx, cy, boxHalf, boxR, ck, mark);
            }

            _capKeyW = texW;
            _capKeyH = h;
            _capKeyDpi = dpi;
            _capKeyCk = ck;
            _capKeyCircular = _circular;
            _capKeyAccent = _accentColor;
            _capKeyDark = p.IsDark;
            _capKeyGen = gen;
            _capKeyLocX = lx;
            _capKeyLocY = ly;
        }

        // 1. Paint recessed box directly onto canvas before overhanging lens so outer anti-aliased edge blends cleanly
        DrawBoxContent(session, sender, p, cx, cy, boxHalf, boxR, ck, mark);

        // 2. Overhanging clear glass cap (CAP = 1.2, REST_BEND = 0.55, swell = 1.18 on press)
        float pc = Math.Clamp(pr, 0f, 1f);
        _renderer ??= new GlassRenderer();
        _renderer.DrawLens(
            session,
            sender,
            new GlassDrawParams
            {
                ViewWidth = texW,
                ViewHeight = h,
                CenterX = cx,
                CenterY = cy,
                HalfW = capBaseHalf,
                HalfH = capBaseHalf,
                StretchX = swell,
                StretchY = swell,
                CornerRadius = capR,
                Dpi = dpi,
                Surface = GlassSurface.Clear,
                Optics = GlassOptics.Clear with
                {
                    BevelDip = 8f + 3f * pc,
                    RefractionDip = 2.75f + 2.25f * pc,
                    Magnification = 0.035f + 0.045f * pc,
                    Dispersion = 0.10f + 0.10f * pc,
                    FrostAmount = 0f,
                    BlurPx = 0f
                },
                Palette = p,
                PointerStrength = pc * 0.16f,
                PointerRadius = capBaseHalf * 2.2f,
                ShadowOffset = 2.5f + 2f * pc,
                ShadowSoft = 5f + 3f * pc,
                ShadowOpacity = p.IsDark ? 0.16f : 0.07f,
                BackFallbackColor = p.Surface
            },
            _capTarget);

        // Specular rim highlight around the overhanging cap
        Matrix3x2 savedTransform = session.Transform;
        try
        {
            session.Transform = Matrix3x2.CreateScale(swell, swell, new Vector2(cx, cy)) * savedTransform;
            const float rimStroke = 0.7f;
            float edge = capBaseHalf - rimStroke * 0.5f;
            _rimBrush ??= new CanvasLinearGradientBrush(sender, RimStops);
            _rimBrush.StartPoint = new Vector2(cx, cy - capBaseHalf);
            _rimBrush.EndPoint = new Vector2(cx, cy + capBaseHalf);
            _rimBrush.Opacity = Math.Clamp((120f + 70f * pc) / 255f, 0f, 1f);
            session.DrawRoundedRectangle(cx - edge, cy - edge, edge * 2f, edge * 2f, capR, capR, _rimBrush, rimStroke);
        }
        finally
        {
            session.Transform = savedTransform;
        }

        // 3. Label
        if (!string.IsNullOrEmpty(_label))
        {
            const float labelX = 8f + 34f + 10f;
            float labelW = Math.Max(1f, w - labelX);
            CanvasTextFormat textFormat = EnsureTextFormat();
            CanvasTextLayout labelLayout = EnsureLabelLayout(sender, textFormat, labelW, h);
            session.DrawTextLayout(labelLayout, labelX, 0f, p.Text);
        }
    }
}
