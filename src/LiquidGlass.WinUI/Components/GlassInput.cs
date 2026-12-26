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
/// <c>GlassInput</c> (17 Type) — a liquid glass text field whose clear (<c>×</c>) button is a metaball
/// droplet of the field itself: melted seamlessly into the right end while empty, pinching off as its own
/// droplet while filled, with <see cref="TextBox"/> bounds dynamically tracking the body pill width.
/// </summary>
public class GlassInput : UserControl
{
    private const float InsetDip = 8f;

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

    private readonly SpringState _dropSpring = new(0f, 0f); // 0 = melted in, 1 = separated out
    private readonly SpringState _focusSpring = new(0f, 0f);
    private float _dropTarget;
    private float _focusTarget;
    private double _lastRightMargin = -1.0;

    private float _clearCx;
    private float _clearCy;
    private float _clearR;
    private bool _clearPressed;
    private bool _showingHandCursor;
    private bool _canvasHooked;

    private GlassSurface? _surfaceOverride;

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

    public string Hint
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
                _dropTarget = !string.IsNullOrEmpty(next) ? 1f : 0f;
                _dropSpring.Snap(_dropTarget);
                SyncTextBoxRightMargin();
                _canvas.Invalidate();
            }
        }
    }

    public Action<string>? OnTextChanged { get; set; }

    public GlassInput()
    {
        Height = 64.0;
        HorizontalAlignment = HorizontalAlignment.Stretch;

        _textBox = CreateBorderlessTextBox("Email");
        _textBox.Margin = new Thickness(InsetDip + 18.0, InsetDip, InsetDip + 18.0, InsetDip);
        _textBox.GotFocus += OnTextBoxGotFocus;
        _textBox.LostFocus += OnTextBoxLostFocus;
        _textBox.TextChanged += OnInputTextChanged;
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
        SyncTextBoxRightMargin();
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
        SyncTextBoxRightMargin();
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

    private void OnTextBoxGotFocus(object sender, RoutedEventArgs e)
    {
        _focusTarget = 1f;
        if (!IsLoaded || GlassConfig.IsReducedMotion())
        {
            _focusSpring.Snap(_focusTarget);
            _canvas.Invalidate();
        }
        else
        {
            _animHandle.Schedule();
        }
    }

    private void OnTextBoxLostFocus(object sender, RoutedEventArgs e)
    {
        _focusTarget = 0f;
        if (!IsLoaded || GlassConfig.IsReducedMotion())
        {
            _focusSpring.Snap(_focusTarget);
            _canvas.Invalidate();
        }
        else
        {
            _animHandle.Schedule();
        }
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        string txt = _textBox.Text ?? string.Empty;
        _dropTarget = !string.IsNullOrEmpty(txt) ? 1f : 0f;
        if (!IsLoaded || GlassConfig.IsReducedMotion())
        {
            _dropSpring.Snap(_dropTarget);
            SyncTextBoxRightMargin();
            _canvas.Invalidate();
        }
        else
        {
            _animHandle.Schedule();
        }

        OnTextChanged?.Invoke(txt);
    }

    private void SyncTextBoxRightMargin()
    {
        double h = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 64.0 : Height);
        double fieldH = Math.Max(h - InsetDip * 2.0, 36.0);
        double dropletR = fieldH * 0.5 * 0.88;
        const double gap = 8.0;
        double sep = Math.Clamp(_dropSpring.X, 0f, 1.05f);
        double targetRight = Math.Round(InsetDip + (dropletR * 2.0 + gap) * sep + 18.0);
        if (Math.Abs(targetRight - _lastRightMargin) >= 1.5)
        {
            _lastRightMargin = targetRight;
            _textBox.Margin = new Thickness(InsetDip + 18.0, InsetDip, targetRight, InsetDip);
        }
    }

    private bool OnTick(float dt)
    {
        bool rm = GlassConfig.IsReducedMotion();
        bool m1 = _dropSpring.Step(
            _dropTarget,
            _dropTarget > _dropSpring.X ? GlassSprings.DropletOut : GlassSprings.DropletIn,
            dt,
            rm);
        bool m2 = _focusSpring.Step(_focusTarget, GlassSprings.Press, dt, rm);

        SyncTextBoxRightMargin();
        _canvas.Invalidate();
        return m1 || m2;
    }

    private bool HitTestClearDroplet(Point pt)
    {
        if (_dropSpring.X <= 0.45f || _clearR <= 1f) return false;
        float dx = (float)pt.X - _clearCx;
        float dy = (float)pt.Y - _clearCy;
        float hitR = _clearR * 1.45f;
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
        if (HitTestClearDroplet(pt))
        {
            _clearPressed = true;
            _root.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        _textBox.Focus(FocusState.Programmatic);
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_clearPressed) return;

        _clearPressed = false;
        _root.ReleasePointerCapture(e.Pointer);

        Point pt = e.GetCurrentPoint(_root).Position;
        if (HitTestClearDroplet(pt))
        {
            e.Handled = true;
            _textBox.Text = string.Empty;
            _textBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        Point pt = e.GetCurrentPoint(_root).Position;
        bool overClear = HitTestClearDroplet(pt);
        if (overClear == _showingHandCursor) return;

        if (overClear)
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
        _clearPressed = false;
        if (_showingHandCursor)
        {
            ProtectedCursor = null;
            _showingHandCursor = false;
        }
    }

    private void OnRootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _clearPressed = false;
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
        float fieldR = fieldH * 0.5f;
        float sep = Math.Clamp(_dropSpring.X, 0f, 1.12f);
        float sepClamped = Math.Clamp(sep, 0f, 1f);
        const float gap = 8f;
        float dropletR = fieldR * 0.88f;
        float bodyW = Math.Max(viewW - InsetDip * 2f - (dropletR * 2f + gap) * Math.Max(sep, 0f), fieldH);
        float bodyCx = InsetDip + bodyW * 0.5f;
        float bodyHx = bodyW * 0.5f;
        float bodyHy = fieldR;

        _clearR = dropletR * sepClamped;
        _clearCx = InsetDip + bodyW + gap * sep + dropletR * (0.2f + 0.8f * sepClamped);
        _clearCy = cy;
        var clearDrop = new Vector4(_clearCx, _clearCy, _clearR, _clearR);

        _renderer ??= new GlassRenderer();
        GlassBackdropLayout.BackdropPair? pair = _backdropLayout?.GetBackdropPairFor(_canvas, sender);

        _renderer.DrawMetaball(
            args.DrawingSession,
            sender,
            viewW,
            viewH,
            bodyCx,
            cy,
            bodyHx,
            bodyHy,
            bodyHy,
            clearDrop,
            Vector4.Zero,
            Vector4.Zero,
            11f,
            sender.Dpi,
            Surface,
            _focusSpring.X > 0.02f ? p.Accent : GlassColor.Transparent,
            _focusSpring.X * 0.06f,
            bodyCx,
            cy,
            _focusSpring.X * 0.06f,
            pair);

        // Cross fades & scales in out of soft blur once droplet pinches off.
        if (sepClamped > 0.35f)
        {
            float a = Math.Clamp((sepClamped - 0.35f) / 0.65f, 0f, 1f);
            float iconScale = 0.45f + 0.55f * a;
            Color iconColor = GlassColor.WithAlpha(p.Text, a * (195f / 255f));
            GlassIcons.Draw(args.DrawingSession, sender, GlassIconType.Close, _clearCx, _clearCy, 15f * iconScale, iconColor, 2f);
        }
    }
}
