using System;
using System.Numerics;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassSearch</c> (16 Find) — one liquid glass field whose layered droplets bud off in staggered
/// formation (<see cref="GlassBudSpec"/>: wait 117ms, lead 50ms) when idle/empty and melt back into
/// the body when typing, dynamically expanding the embedded <see cref="TextBox"/> across the full field width.
/// </summary>
public class GlassSearch : UserControl
{
    private const float InsetDip = 8f;
    private static readonly GlassIconType[] DropletIcons =
    {
        GlassIconType.Sparkle,
        GlassIconType.Sliders,
        GlassIconType.Close
    };

    private readonly Grid _root = new()
    {
        Background = new SolidColorBrush(GlassColor.Transparent)
    };

    private readonly CanvasControl _canvas = new()
    {
        IsHitTestVisible = false
    };

    private readonly TextBox _textBox;
    private readonly SolidColorBrush _transparentBrush = new(GlassColor.Transparent);
    private readonly SolidColorBrush _textBrush = new();
    private readonly SolidColorBrush _placeholderBrush = new();

    private GlassRenderer? _renderer;
    private GlassBackdropLayout? _backdropLayout;
    private InputSystemCursor? _handCursor;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;

    private Vector4 _drop1;
    private Vector4 _drop2;
    private Vector4 _drop3;

    // 1 = droplets budded out, 0 = melted inside field
    private readonly SpringState _bodySpring = new(1f, 0f);
    private readonly SpringState _d1Spring = new(1f, 0f);
    private readonly SpringState _d2Spring = new(1f, 0f);
    private readonly SpringState _clearSpring = new(0f, 0f);

    private GlassSurface? _surfaceOverride;
    private bool _budOut = true;
    private double _budStartSeconds;
    private double _lastAppliedRightMargin = -1.0;
    private int _pressedDropletIndex = -1;
    private bool _showingHandCursor;
    private bool _canvasHooked;

    private readonly Action _themeListener;
    private readonly Action _backdropConsumer;

    public TextBox TextBox => _textBox;

    public GlassSurface Surface
    {
        get => _surfaceOverride ?? GlassConfig.DefaultSurface;
        set
        {
            _surfaceOverride = value;
            _canvas.Invalidate();
        }
    }

    public void ClearSurfaceOverride()
    {
        _surfaceOverride = null;
        _canvas.Invalidate();
    }

    public string PlaceholderText
    {
        get => _textBox.PlaceholderText;
        set => _textBox.PlaceholderText = value ?? string.Empty;
    }

    public string Text
    {
        get => _textBox.Text;
        set
        {
            string next = value ?? string.Empty;
            if (_textBox.Text != next)
            {
                _textBox.Text = next;
                _textBox.SelectionStart = next.Length;
            }
            if (!IsLoaded || GlassConfig.IsReducedMotion())
            {
                SetBudded(string.IsNullOrEmpty(next));
            }
        }
    }

    public Action<string>? OnQueryChanged { get; set; }
    public Action<int>? OnActionDropletClicked { get; set; }

    public GlassSearch()
    {
        Height = 64.0;
        HorizontalAlignment = HorizontalAlignment.Stretch;

        _textBox = CreateBorderlessTextBox("Search glass\u2026");
        _textBox.Margin = new Thickness(InsetDip + 44.0, InsetDip, InsetDip + 116.0, InsetDip);
        _textBox.TextChanged += OnSearchTextChanged;
        _textBox.Loaded += OnTextBoxLoaded;

        _root.Children.Add(_canvas);
        _root.Children.Add(_textBox);
        Content = _root;

        _root.PointerPressed += OnRootPointerPressed;
        _root.PointerReleased += OnRootPointerReleased;
        _root.PointerMoved += OnRootPointerMoved;
        _root.PointerExited += OnRootPointerExited;
        _root.PointerCanceled += OnRootPointerCanceled;
        _root.PointerCaptureLost += OnRootPointerCaptureLost;

        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        SizeChanged += OnControlSizeChanged;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = OnThemeChanged;
        _backdropConsumer = () => _canvas.Invalidate();

        ApplyColors();
    }

    public void SetBudded(bool budOut)
    {
        bool hasQuery = !string.IsNullOrEmpty(_textBox.Text);
        if (_budOut == budOut && (_clearSpring.X > 0.5f) == hasQuery) return;

        _budOut = budOut;
        _budStartSeconds = GlassFrameLoop.NowSeconds;

        if (!IsLoaded || GlassConfig.IsReducedMotion())
        {
            float v = budOut ? 1f : 0f;
            _bodySpring.Snap(v);
            _d1Spring.Snap(v);
            _d2Spring.Snap(v);
            _clearSpring.Snap(hasQuery ? 1f : 0f);
            SyncTextBoxBounds();
            _canvas.Invalidate();
            return;
        }

        _animHandle.Schedule();
    }

    private TextBox CreateBorderlessTextBox(string placeholder)
    {
        var tb = new TextBox
        {
            PlaceholderText = placeholder,
            FontFamily = new FontFamily(GlassConfig.FontFamily),
            FontSize = 15.5,
            AcceptsReturn = false,
            TextWrapping = TextWrapping.NoWrap,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = _transparentBrush,
            BorderBrush = _transparentBrush,
            Foreground = _textBrush,
            PlaceholderForeground = _placeholderBrush,
            UseSystemFocusVisuals = false,
            FocusVisualPrimaryThickness = new Thickness(0),
            FocusVisualSecondaryThickness = new Thickness(0)
        };

        var res = tb.Resources;
        res["TextControlBackground"] = _transparentBrush;
        res["TextControlBackgroundPointerOver"] = _transparentBrush;
        res["TextControlBackgroundFocused"] = _transparentBrush;
        res["TextControlBackgroundDisabled"] = _transparentBrush;
        res["TextControlBorderBrush"] = _transparentBrush;
        res["TextControlBorderBrushPointerOver"] = _transparentBrush;
        res["TextControlBorderBrushFocused"] = _transparentBrush;
        res["TextControlBorderBrushDisabled"] = _transparentBrush;
        res["TextControlElevationBorderBrush"] = _transparentBrush;
        res["TextControlElevationBorderFocusedBrush"] = _transparentBrush;
        res["TextControlBorderThemeThickness"] = new Thickness(0);
        res["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        res["TextControlFocusedBorderThemeThickness"] = new Thickness(0);
        res["TextControlForeground"] = _textBrush;
        res["TextControlForegroundPointerOver"] = _textBrush;
        res["TextControlForegroundFocused"] = _textBrush;
        res["TextControlPlaceholderForeground"] = _placeholderBrush;
        res["TextControlPlaceholderForegroundPointerOver"] = _placeholderBrush;
        res["TextControlPlaceholderForegroundFocused"] = _placeholderBrush;

        return tb;
    }

    private void OnTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        SuppressBuiltInChrome(_textBox);
    }

    private void SuppressBuiltInChrome(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe)
            {
                if (fe.Name == "DeleteButton")
                {
                    fe.Opacity = 0.0;
                    fe.Width = 0.0;
                    fe.Height = 0.0;
                    fe.MinWidth = 0.0;
                    fe.MinHeight = 0.0;
                    fe.IsHitTestVisible = false;
                    continue;
                }

                if (fe.Name is "ContentElement" or "PlaceholderTextContentPresenter")
                {
                    fe.VerticalAlignment = VerticalAlignment.Center;
                }

                if (fe is Border border && border.Name == "BorderElement")
                {
                    border.Background = _transparentBrush;
                    border.BorderBrush = _transparentBrush;
                    border.BorderThickness = new Thickness(0);
                }
            }

            SuppressBuiltInChrome(child);
        }
    }

    private void ApplyColors()
    {
        GlassPalette p = GlassConfig.Palette;
        _textBrush.Color = p.Text;
        _placeholderBrush.Color = p.TextMuted;
    }

    private void OnThemeChanged()
    {
        ApplyColors();
        _canvas.Invalidate();
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (!_canvasHooked)
        {
            _canvas.CreateResources += OnCanvasCreateResources;
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }
        GlassConfig.AddThemeListener(_themeListener);
        AttachBackdropLayout();
        ApplyColors();
        SyncTextBoxBounds();
        _canvas.Invalidate();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.RemoveThemeListener(_themeListener);
        _animHandle.Stop();

        if (_canvasHooked)
        {
            _canvas.CreateResources -= OnCanvasCreateResources;
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }

        if (_backdropLayout != null)
        {
            _backdropLayout.UnregisterConsumer(_backdropConsumer);
            _backdropLayout = null;
        }

        ProtectedCursor = null;
        _showingHandCursor = false;
        _handCursor?.Dispose();
        _handCursor = null;

        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncTextBoxBounds();
        _canvas.Invalidate();
    }

    private void AttachBackdropLayout()
    {
        GlassBackdropLayout? found = GlassBackdropLayout.FindNearest(this)
            ?? GlassBackdropLayout.FindInXamlRoot(XamlRoot);
        if (ReferenceEquals(found, _backdropLayout)) return;

        _backdropLayout?.UnregisterConsumer(_backdropConsumer);
        _backdropLayout = found;
        _backdropLayout?.RegisterConsumer(_backdropConsumer);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        string q = _textBox.Text ?? string.Empty;
        SetBudded(string.IsNullOrEmpty(q));
        OnQueryChanged?.Invoke(q);
    }

    private void SyncTextBoxBounds()
    {
        double h = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 64.0 : Height);
        if (h <= 0) return;

        double fieldH = Math.Max(h - InsetDip * 2.0, 36.0);
        double dropR = fieldH * 0.5 * 0.88;
        const double gap = 8.0;
        double slot = dropR * 2.0 + gap;
        double b = Math.Clamp(_bodySpring.X, 0f, 1.06f);
        double c = Math.Clamp(_clearSpring.X, 0f, 1.06f);

        // Right space shrinks smoothly from 2 action droplets when idle to 1 clear droplet when typing.
        double rightOccupied = slot * 2.0 * b + (dropR * 2.0 + gap) * c * (1.0 - Math.Clamp(b, 0.0, 1.0));
        double targetRightMargin = Math.Round(InsetDip + rightOccupied + 16.0);
        if (Math.Abs(targetRightMargin - _lastAppliedRightMargin) >= 1.5)
        {
            _lastAppliedRightMargin = targetRightMargin;
            _textBox.Margin = new Thickness(InsetDip + 44.0, InsetDip, targetRightMargin, InsetDip);
        }
    }

    private bool OnTick(float dt)
    {
        float elapsed = (float)(GlassFrameLoop.NowSeconds - _budStartSeconds);
        bool rm = GlassConfig.IsReducedMotion();
        SpringParams sp = _budOut ? GlassSprings.BudOut : GlassSprings.BudIn;
        bool hasQuery = !string.IsNullOrEmpty(_textBox.Text);

        bool mBody = _bodySpring.Step(_budOut ? 1f : 0f, GlassSprings.BudBody, dt, rm);
        float t1 = (_budOut && elapsed >= GlassBudSpec.WaitSec) ? 1f : (!_budOut ? 0f : _d1Spring.X);
        float t2 = (_budOut && elapsed >= GlassBudSpec.WaitSec + GlassBudSpec.LeadSec) ? 1f : (!_budOut ? 0f : _d2Spring.X);

        bool m1 = _d1Spring.Step(t1, sp, dt, rm);
        bool m2 = _d2Spring.Step(t2, sp, dt, rm);
        float clearGoal = (!_budOut && hasQuery) ? 1f : 0f;
        bool mClear = _clearSpring.Step(
            clearGoal,
            clearGoal > _clearSpring.X ? GlassSprings.DropletOut : GlassSprings.DropletIn,
            dt,
            rm);

        bool waitingMore = !rm && _budOut && elapsed < (GlassBudSpec.WaitSec + GlassBudSpec.LeadSec + 0.05f);
        SyncTextBoxBounds();
        _canvas.Invalidate();
        return mBody || m1 || m2 || mClear || waitingMore;
    }

    private int HitTestDroplet(Point pt)
    {
        float px = (float)pt.X;
        float py = (float)pt.Y;
        if (IsInsideDroplet(_drop1, px, py)) return 0;
        if (IsInsideDroplet(_drop2, px, py)) return 1;
        if (IsInsideDroplet(_drop3, px, py)) return 2;
        return -1;
    }

    private static bool IsInsideDroplet(Vector4 dr, float px, float py)
    {
        if (dr.Z <= 10f) return false;
        float dx = px - dr.X;
        float dy = py - dr.Y;
        float hitR = dr.Z * 1.35f;
        return dx * dx + dy * dy <= hitR * hitR;
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_root);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pt = point.Position;
        int hit = HitTestDroplet(pt);
        if (hit >= 0)
        {
            _pressedDropletIndex = hit;
            _root.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        _textBox.Focus(FocusState.Programmatic);
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pressedDropletIndex < 0) return;

        int pressed = _pressedDropletIndex;
        _pressedDropletIndex = -1;
        _root.ReleasePointerCapture(e.Pointer);

        Point pt = e.GetCurrentPoint(_root).Position;
        if (HitTestDroplet(pt) == pressed)
        {
            e.Handled = true;
            if (pressed == 2)
            {
                _textBox.Text = string.Empty;
                _textBox.Focus(FocusState.Programmatic);
            }
            else
            {
                OnActionDropletClicked?.Invoke(pressed);
            }
        }
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        Point pt = e.GetCurrentPoint(_root).Position;
        bool overDroplet = HitTestDroplet(pt) >= 0;
        if (overDroplet == _showingHandCursor) return;

        if (overDroplet)
        {
            if (_handCursor == null)
            {
                try
                {
                    _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
                }
                catch
                {
                }
            }
            ProtectedCursor = _handCursor;
            _showingHandCursor = _handCursor != null;
        }
        else
        {
            ProtectedCursor = null;
            _showingHandCursor = false;
        }
    }

    private void OnRootPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_showingHandCursor)
        {
            ProtectedCursor = null;
            _showingHandCursor = false;
        }
    }

    private void OnRootPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _pressedDropletIndex = -1;
        if (_showingHandCursor)
        {
            ProtectedCursor = null;
            _showingHandCursor = false;
        }
    }

    private void OnRootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _pressedDropletIndex = -1;
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float viewW = (float)sender.Size.Width;
        float viewH = (float)sender.Size.Height;
        if (viewW <= 0f || viewH <= 0f) return;

        if (_backdropLayout == null)
        {
            AttachBackdropLayout();
        }

        GlassPalette p = GlassConfig.Palette;
        float cy = viewH * 0.5f;
        float fieldH = Math.Max(viewH - InsetDip * 2f, 24f);
        float r = fieldH * 0.5f;
        float dropR = r * 0.88f;
        const float gap = 8f;
        float slot = dropR * 2f + gap;

        float b = Math.Clamp(_bodySpring.X, 0f, 1.06f);
        float c = Math.Clamp(_clearSpring.X, 0f, 1.08f);
        float rightOccupied = slot * 2f * b + (dropR * 2f + gap) * c * (1f - Math.Clamp(b, 0f, 1f));
        float bodyW = Math.Max(viewW - InsetDip * 2f - rightOccupied, 120f);
        float bodyCx = InsetDip + bodyW * 0.5f;

        float p1 = Math.Clamp(_d1Spring.X, 0f, 1.08f);
        float p2 = Math.Clamp(_d2Spring.X, 0f, 1.08f);

        float anchorEnd = InsetDip + bodyW;

        float r1 = p1 > 0.02f
            ? dropR * (GlassBudSpec.Seed + (1f - GlassBudSpec.Seed) * Math.Min(p1, 1.04f))
            : 0f;
        _drop1 = new Vector4(anchorEnd + gap * p1 + dropR * p1, cy, r1, r1);

        float r2 = p2 > 0.02f
            ? dropR * (GlassBudSpec.Seed + (1f - GlassBudSpec.Seed) * Math.Min(p2, 1.04f))
            : 0f;
        _drop2 = new Vector4(anchorEnd + slot * p2 + gap * p2 + dropR * p2, cy, r2, r2);

        // Clear ('x') droplet pinches off the right end when user types text.
        float r3 = dropR * Math.Clamp(c, 0f, 1f);
        _drop3 = new Vector4(anchorEnd + gap * c + dropR * (0.2f + 0.8f * c), cy, r3, r3);

        _renderer ??= new GlassRenderer();
        GlassBackdropLayout.BackdropPair? pair = _backdropLayout?.GetBackdropPairFor(_canvas, sender);

        _renderer.DrawMetaball(
            args.DrawingSession,
            sender,
            viewW,
            viewH,
            bodyCx,
            cy,
            bodyW * 0.5f,
            r,
            r,
            _drop1,
            _drop2,
            _drop3,
            fieldH * GlassBudSpec.Softness,
            sender.Dpi,
            Surface,
            GlassColor.Transparent,
            0f,
            bodyCx,
            cy,
            0f,
            pair);

        // Magnifier icon inside field
        GlassIcons.Draw(args.DrawingSession, sender, GlassIconType.Search, InsetDip + 23f, cy, 18f, p.TextMuted, 2f);

        // Droplet icons
        DrawDropletIcon(args, sender, _drop1, Math.Clamp(p1, 0f, 1f), DropletIcons[0], p.Text);
        DrawDropletIcon(args, sender, _drop2, Math.Clamp(p2, 0f, 1f), DropletIcons[1], p.Text);
        DrawDropletIcon(args, sender, _drop3, Math.Clamp(c, 0f, 1f), DropletIcons[2], p.Text);
    }

    private static void DrawDropletIcon(
        CanvasDrawEventArgs args,
        CanvasControl sender,
        Vector4 dr,
        float outProgress,
        GlassIconType iconType,
        Color textColor)
    {
        float focus = Math.Clamp((outProgress - 0.55f) / 0.44f, 0f, 1f);
        if (dr.Z > 10f && focus > 0.02f)
        {
            float iconScale = 0.45f + 0.55f * focus;
            Color col = GlassColor.WithAlpha(textColor, focus * (230f / 255f));
            GlassIcons.Draw(args.DrawingSession, sender, iconType, dr.X, dr.Y, 16f * iconScale, col, 1.85f);
        }
    }
}
