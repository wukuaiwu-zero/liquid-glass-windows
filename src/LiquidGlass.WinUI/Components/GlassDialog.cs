using System;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassDialog</c> (18 Rise) — Apple HIG concentric frosted glass alert dialog ported 1:1 from
/// <c>liquid-glass-android</c> / <c>glass-dialog.tsx</c>:
/// <list type="bullet">
///   <item>38 DIP concentric pane corners, <c>0.30</c> dim scrim, 17.5 DIP bold title, 15 DIP description,
///   and two equal-width 48 DIP capsule buttons (quiet <c>bg-current/10</c> cancel + solid <c>#0088FF</c>/<c>#0091FF</c> confirm).</item>
///   <item>Rises from <c>0.92</c> scale about its own center (<c>omega=16, zeta=0.60</c>, zero Y shift so
///   backdrop refraction stays aligned) and sinks fast (<c>0.97</c>, <c>omega=26, zeta=1.0</c>) on dismiss.</item>
///   <item>Full <c>Escape</c> key, outside-click dismiss, and focus restoration via WinUI 3 <see cref="Popup"/>.</item>
/// </list>
/// </summary>
public static class GlassDialog
{
    /// <summary>
    /// Shows a modal Liquid Glass dialog attached to the given <paramref name="xamlRoot"/>.
    /// Returns a dismiss handle that programmatically closes the dialog without invoking <paramref name="onCancel"/>.
    /// </summary>
    public static Action Show(
        XamlRoot xamlRoot,
        string title,
        string description,
        string confirmText = "Save",
        string cancelText = "Cancel",
        UIElement? customContent = null,
        Action? onConfirm = null,
        Action? onCancel = null)
    {
        ArgumentNullException.ThrowIfNull(xamlRoot);
        return ShowInternal(
            xamlRoot,
            anchor: null,
            title: title,
            description: description,
            confirmText: confirmText,
            cancelText: cancelText,
            customContent: customContent,
            onConfirm: onConfirm,
            onCancel: onCancel);
    }

    /// <summary>
    /// Convenience overload that resolves <see cref="XamlRoot"/> and nearest <see cref="GlassBackdropLayout"/>
    /// from an attached <paramref name="anchor"/> element.
    /// </summary>
    public static Action Show(
        FrameworkElement anchor,
        string title,
        string description,
        string confirmText = "Save",
        string cancelText = "Cancel",
        UIElement? customContent = null,
        Action? onConfirm = null,
        Action? onCancel = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.XamlRoot is null)
        {
            return static () => { };
        }

        return ShowInternal(
            anchor.XamlRoot,
            anchor: anchor,
            title: title,
            description: description,
            confirmText: confirmText,
            cancelText: cancelText,
            customContent: customContent,
            onConfirm: onConfirm,
            onCancel: onCancel);
    }

    private static Action ShowInternal(
        XamlRoot xamlRoot,
        FrameworkElement? anchor,
        string title,
        string description,
        string confirmText,
        string cancelText,
        UIElement? customContent,
        Action? onConfirm,
        Action? onCancel)
    {
        var popup = new Popup
        {
            XamlRoot = xamlRoot,
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true
        };

        var overlay = new GlassDialogOverlay(
            xamlRoot: xamlRoot,
            popup: popup,
            anchor: anchor,
            title: title,
            description: description,
            confirmText: confirmText,
            cancelText: cancelText,
            customContent: customContent,
            onConfirm: onConfirm,
            onCancel: onCancel);

        try
        {
            popup.Child = overlay;
            popup.IsOpen = true;
            overlay.Open();
        }
        catch
        {
            overlay.CleanupResources();
            popup.Child = null;
            return static () => { };
        }

        return () => overlay.Dismiss(cancelled: false);
    }
}

internal sealed class GlassDialogOverlay : UserControl
{
    private static readonly SpringParams OpenParams = new(16f, 0.60f);
    private static readonly SpringParams CloseParams = new(26f, 1.0f);
    private static readonly GlassOptics DialogOptics = GlassOptics.Frosted with
    {
        BevelDip = 16f,
        RefractionDip = 6f,
        FrostAmount = 0.94f
    };

    private readonly XamlRoot _xamlRoot;
    private readonly Popup _popup;
    private readonly GlassBackdropLayout? _backdropLayout;
    private readonly Action? _onConfirm;
    private readonly Action? _onCancel;

    private readonly Grid _rootGrid;
    private readonly CanvasControl _canvas;
    private readonly StackPanel _paneContainer;
    private readonly ScaleTransform _paneScale;
    private readonly TextBlock _titleBlock;
    private readonly TextBlock? _descBlock;
    private readonly SolidColorBrush _titleBrush;
    private readonly SolidColorBrush? _descBrush;
    private readonly Border? _customHost;
    private readonly CapsuleActionButton _cancelButton;
    private readonly CapsuleActionButton _confirmButton;

    private readonly SpringState _openSpring = new(0f, 0f);
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;
    private readonly Action _backdropListener;

    private GlassRenderer? _renderer = new();
    private WeakReference<Control>? _previousFocusRef;
    private float _target = 1f;
    private bool _closing;
    private bool _closed;
    private bool _cleanedUp;

    public GlassDialogOverlay(
        XamlRoot xamlRoot,
        Popup popup,
        FrameworkElement? anchor,
        string title,
        string description,
        string confirmText,
        string cancelText,
        UIElement? customContent,
        Action? onConfirm,
        Action? onCancel)
    {
        _xamlRoot = xamlRoot;
        _popup = popup;
        _backdropLayout = (anchor is not null ? GlassBackdropLayout.FindNearest(anchor) : null)
            ?? GlassBackdropLayout.FindInXamlRoot(xamlRoot);
        _onConfirm = onConfirm;
        _onCancel = onCancel;

        IsTabStop = true;
        UseSystemFocusVisuals = false;

        _rootGrid = new Grid
        {
            Background = new SolidColorBrush(GlassColor.Transparent)
        };

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _canvas.Draw += OnCanvasDraw;
        _rootGrid.Children.Add(_canvas);

        _paneScale = new ScaleTransform { ScaleX = 0.92, ScaleY = 0.92 };
        _paneContainer = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(22, 23, 22, 15),
            Opacity = 0.0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _paneScale
        };
        _paneContainer.SizeChanged += OnPaneSizeChanged;

        var fontFamily = new FontFamily(GlassConfig.FontFamily);
        _titleBrush = new SolidColorBrush(GlassConfig.Palette.Text);
        _titleBlock = new TextBlock
        {
            Text = title ?? string.Empty,
            FontSize = 17.5,
            FontWeight = FontWeights.Bold,
            FontFamily = fontFamily,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _titleBrush,
            Padding = new Thickness(2, 0, 2, 0)
        };
        _paneContainer.Children.Add(_titleBlock);

        bool hasDescription = !string.IsNullOrEmpty(description);
        if (hasDescription)
        {
            _descBrush = new SolidColorBrush(GlassColor.WithAlpha(GlassConfig.Palette.Text, 0.72f));
            _descBlock = new TextBlock
            {
                Text = description,
                FontSize = 15,
                LineHeight = 22,
                FontFamily = fontFamily,
                TextWrapping = TextWrapping.Wrap,
                Foreground = _descBrush,
                Padding = new Thickness(2, 6, 2, 16)
            };
            _paneContainer.Children.Add(_descBlock);
        }

        if (customContent is not null)
        {
            _customHost = new Border
            {
                Margin = new Thickness(0, hasDescription ? 0 : 12, 0, 14),
                Child = customContent
            };
            _paneContainer.Children.Add(_customHost);
        }

        // Apple HIG equal-width 48 DIP capsule buttons (14 DIP outer inset + 24 DIP radius = 38 DIP concentric pane corners)
        var footer = new Grid
        {
            ColumnSpacing = 10,
            Margin = new Thickness(-6, (hasDescription || customContent is not null) ? 0 : 16, -6, 0)
        };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _cancelButton = new CapsuleActionButton(cancelText ?? "Cancel", solid: false, onTap: () => Dismiss(cancelled: true));
        _confirmButton = new CapsuleActionButton(confirmText ?? "Save", solid: true, onTap: () =>
        {
            _onConfirm?.Invoke();
            Dismiss(cancelled: false);
        });

        Grid.SetColumn(_cancelButton, 0);
        Grid.SetColumn(_confirmButton, 1);
        footer.Children.Add(_cancelButton);
        footer.Children.Add(_confirmButton);
        _paneContainer.Children.Add(footer);

        _rootGrid.Children.Add(_paneContainer);
        Content = _rootGrid;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = ApplyPalette;
        _backdropListener = InvalidateCanvas;

        UpdateLayoutForXamlRoot();
        ApplyPalette();

        _rootGrid.PointerPressed += OnRootPointerPressed;
        PreviewKeyDown += OnOverlayPreviewKeyDown;
        Loaded += OnOverlayLoaded;
        Unloaded += OnOverlayUnloaded;
    }

    public void Open()
    {
        if (FocusManager.GetFocusedElement(_xamlRoot) is Control prevFocus)
        {
            _previousFocusRef = new WeakReference<Control>(prevFocus);
        }

        GlassConfig.AddThemeListener(_themeListener);
        _backdropLayout?.RegisterConsumer(_backdropListener);
        _xamlRoot.Changed += OnXamlRootChanged;

        _target = 1f;
        _closing = false;
        _closed = false;

        if (GlassConfig.IsReducedMotion())
        {
            _openSpring.Snap(1f);
            ApplySpringTransforms(1f);
            InvalidateCanvas();
        }
        else
        {
            _animHandle.Schedule();
        }
    }

    public void Dismiss(bool cancelled = false)
    {
        if (_closing || _closed)
        {
            return;
        }

        if (cancelled)
        {
            _onCancel?.Invoke();
        }

        _closing = true;
        _target = 0f;

        if (GlassConfig.IsReducedMotion())
        {
            _openSpring.Snap(0f);
            FinishClose();
        }
        else
        {
            _animHandle.Schedule();
        }
    }

    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        UpdateLayoutForXamlRoot();
        Focus(FocusState.Programmatic);
        InvalidateCanvas();
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        CleanupResources();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateLayoutForXamlRoot();
        InvalidateCanvas();
    }

    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        InvalidateCanvas();
    }

    private void UpdateLayoutForXamlRoot()
    {
        double rootW = Math.Max(_xamlRoot.Size.Width, 1.0);
        double rootH = Math.Max(_xamlRoot.Size.Height, 1.0);
        Width = rootW;
        Height = rootH;
        _rootGrid.Width = rootW;
        _rootGrid.Height = rootH;
        _paneContainer.Width = Math.Min(Math.Max(rootW - 32.0, 220.0), 372.0);
    }

    private void ApplyPalette()
    {
        var p = GlassConfig.Palette;
        _titleBrush.Color = p.Text;
        if (_descBrush is not null)
        {
            _descBrush.Color = GlassColor.WithAlpha(p.Text, 0.72f);
        }

        _cancelButton.ApplyPalette(p);
        _confirmButton.ApplyPalette(p);
        InvalidateCanvas();
    }

    private void OnOverlayPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !_closing)
        {
            e.Handled = true;
            Dismiss(cancelled: true);
        }
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_closing || _closed)
        {
            return;
        }

        PointerPoint pointerPoint = e.GetCurrentPoint(_rootGrid);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pointerPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pt = pointerPoint.Position;
        if (_paneContainer.ActualWidth > 0 && _paneContainer.ActualHeight > 0)
        {
            try
            {
                GeneralTransform transform = _paneContainer.TransformToVisual(_rootGrid);
                Rect paneBounds = transform.TransformBounds(
                    new Rect(0, 0, _paneContainer.ActualWidth, _paneContainer.ActualHeight));
                if (!paneBounds.Contains(pt))
                {
                    e.Handled = true;
                    Dismiss(cancelled: true);
                }
            }
            catch
            {
                // Fallback to centered bounds calculation if visual transform is transiently unavailable
                double cx = _rootGrid.ActualWidth * 0.5;
                double cy = _rootGrid.ActualHeight * 0.5;
                double hw = _paneContainer.ActualWidth * 0.5 * _paneScale.ScaleX;
                double hh = _paneContainer.ActualHeight * 0.5 * _paneScale.ScaleY;
                if (pt.X < cx - hw || pt.X > cx + hw || pt.Y < cy - hh || pt.Y > cy + hh)
                {
                    e.Handled = true;
                    Dismiss(cancelled: true);
                }
            }
        }
    }

    private bool OnTick(float dt)
    {
        if (_closed)
        {
            return false;
        }

        bool moving = _openSpring.Step(
            _target,
            _closing ? CloseParams : OpenParams,
            dt,
            GlassConfig.IsReducedMotion());

        ApplySpringTransforms(_openSpring.X);
        InvalidateCanvas();

        if (!moving && _closing)
        {
            FinishClose();
            return false;
        }

        return moving;
    }

    private void ApplySpringTransforms(float t)
    {
        float tc = Math.Clamp(t, 0f, 1f);
        // Exact center scale from 0.92 on open (0.97 on close), zero Y translation so refraction stays aligned
        float scale = _closing ? (0.97f + 0.03f * tc) : (0.92f + 0.08f * t);
        _paneScale.ScaleX = scale;
        _paneScale.ScaleY = scale;
        _paneContainer.Opacity = _closing ? tc : Math.Clamp(t / 0.45f, 0f, 1f);
    }

    private void FinishClose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _animHandle.Stop();

        Control? prevFocus = null;
        if (_previousFocusRef is not null && _previousFocusRef.TryGetTarget(out var target) && target.IsLoaded)
        {
            prevFocus = target;
        }

        CleanupResources();

        _popup.IsOpen = false;
        _popup.Child = null;

        prevFocus?.Focus(FocusState.Programmatic);
    }

    internal void CleanupResources()
    {
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;
        _animHandle.Stop();
        GlassConfig.RemoveThemeListener(_themeListener);
        _backdropLayout?.UnregisterConsumer(_backdropListener);
        _backdropLayout?.ReleaseRequesterCache(_rootGrid);

        try
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
        }
        catch
        {
            // Ignore if XamlRoot is already tearing down
        }

        _rootGrid.PointerPressed -= OnRootPointerPressed;
        _paneContainer.SizeChanged -= OnPaneSizeChanged;
        PreviewKeyDown -= OnOverlayPreviewKeyDown;
        Loaded -= OnOverlayLoaded;
        Unloaded -= OnOverlayUnloaded;

        if (_customHost is not null)
        {
            _customHost.Child = null;
        }

        _cancelButton.Cleanup();
        _confirmButton.Cleanup();

        _canvas.Draw -= OnCanvasDraw;
        try
        {
            _canvas.RemoveFromVisualTree();
        }
        catch
        {
            // Ignore if CanvasControl is already detached during teardown
        }

        _renderer?.Dispose();
        _renderer = null;
    }

    private void InvalidateCanvas()
    {
        if (!_cleanedUp)
        {
            _canvas.Invalidate();
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_cleanedUp || _renderer is null)
        {
            return;
        }

        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 1f || h <= 1f)
        {
            return;
        }

        float t = Math.Clamp(_openSpring.X, 0f, 1.12f);
        float tc = Math.Clamp(t, 0f, 1f);
        var p = GlassConfig.Palette;

        // Exact DIM = 0.30 page scrim
        byte scrimAlpha = (byte)Math.Clamp((int)(77f * tc), 0, 120);
        args.DrawingSession.FillRectangle(0f, 0f, w, h, Color.FromArgb(scrimAlpha, 0, 0, 0));

        float paneW = (float)_paneContainer.ActualWidth;
        float paneH = (float)_paneContainer.ActualHeight;
        if (paneW > 0f && paneH > 0f && tc > 0.02f)
        {
            float scale = _closing ? (0.97f + 0.03f * tc) : (0.92f + 0.08f * t);
            float cx = w * 0.5f;
            float cy = h * 0.5f;
            var pair = _backdropLayout?.GetBackdropPairFor(_rootGrid, sender);

            _renderer.DrawLens(
                args.DrawingSession,
                sender,
                new GlassDrawParams
                {
                    ViewWidth = w,
                    ViewHeight = h,
                    CenterX = cx,
                    CenterY = cy,
                    HalfW = paneW * 0.5f,
                    HalfH = paneH * 0.5f,
                    StretchX = scale,
                    StretchY = scale,
                    CornerRadius = 38f,
                    Dpi = sender.Dpi,
                    Surface = GlassSurface.Frosted,
                    Optics = DialogOptics,
                    Palette = p,
                    ShadowOffset = 14f,
                    ShadowSoft = 26f,
                    ShadowOpacity = (p.IsDark ? 0.26f : 0.16f) * tc
                },
                pair);
        }
    }

    private sealed class CapsuleActionButton : UserControl
    {
        private static readonly SpringParams TapScaleParams = new(28f, 0.85f);

        private readonly bool _solid;
        private readonly Action _onTap;
        private readonly Border _pill;
        private readonly TextBlock _label;
        private readonly SolidColorBrush _bgBrush;
        private readonly SolidColorBrush _fgBrush;
        private readonly ScaleTransform _scaleTransform;
        private readonly SpringState _scaleSpring = new(1f, 0f);
        private readonly GlassFrameLoop.GlassAnimationHandle _scaleAnim;

        private InputSystemCursor? _handCursor;
        private float _scaleTarget = 1f;
        private bool _pointerInside;
        private bool _pressed;

        public CapsuleActionButton(string text, bool solid, Action onTap)
        {
            _solid = solid;
            _onTap = onTap;

            Height = 48;
            IsTabStop = true;
            UseSystemFocusVisuals = true;
            try
            {
                _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
                ProtectedCursor = _handCursor;
            }
            catch
            {
                _handCursor = null;
            }

            _bgBrush = new SolidColorBrush(GlassColor.Transparent);
            _fgBrush = new SolidColorBrush(GlassColor.White);
            _scaleTransform = new ScaleTransform { ScaleX = 1.0, ScaleY = 1.0 };
            _label = new TextBlock
            {
                Text = text,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily(GlassConfig.FontFamily),
                Foreground = _fgBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            _pill = new Border
            {
                Height = 48,
                CornerRadius = new CornerRadius(24),
                Background = _bgBrush,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _scaleTransform,
                Child = _label
            };

            Content = _pill;
            _scaleAnim = GlassFrameLoop.Create(OnScaleTick);

            PointerPressed += OnButtonPointerPressed;
            PointerReleased += OnButtonPointerReleased;
            PointerCanceled += OnButtonPointerCancelled;
            PointerCaptureLost += OnButtonPointerCancelled;
            PointerEntered += OnButtonPointerEntered;
            PointerExited += OnButtonPointerExited;
            KeyDown += OnButtonKeyDown;
        }

        public void ApplyPalette(GlassPalette palette)
        {
            _bgBrush.Color = _solid
                ? GlassColor.FromHex(palette.IsDark ? 0x0091FFu : 0x0088FFu)
                : GlassColor.WithAlpha(
                    palette.IsDark ? GlassColor.White : GlassColor.Black,
                    palette.IsDark ? 0.12f : 0.08f);
            _fgBrush.Color = _solid ? GlassColor.White : palette.Text;
        }

        public void Cleanup()
        {
            _scaleAnim.Stop();
            ProtectedCursor = null;
            _handCursor?.Dispose();
            _handCursor = null;
            PointerPressed -= OnButtonPointerPressed;
            PointerReleased -= OnButtonPointerReleased;
            PointerCanceled -= OnButtonPointerCancelled;
            PointerCaptureLost -= OnButtonPointerCancelled;
            PointerEntered -= OnButtonPointerEntered;
            PointerExited -= OnButtonPointerExited;
            KeyDown -= OnButtonKeyDown;
        }

        private void OnButtonPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
                && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                return;
            }

            e.Handled = true;
            _pressed = true;
            _pointerInside = true;
            CapturePointer(e.Pointer);
            SetTargetScale(0.97f);
        }

        private void OnButtonPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_pressed)
            {
                return;
            }

            e.Handled = true;
            _pressed = false;
            ReleasePointerCapture(e.Pointer);
            SetTargetScale(1f);

            Point pt = e.GetCurrentPoint(this).Position;
            bool inside = pt.X >= 0 && pt.X <= ActualWidth && pt.Y >= 0 && pt.Y <= ActualHeight;
            if (inside)
            {
                _onTap();
            }
        }

        private void OnButtonPointerCancelled(object sender, PointerRoutedEventArgs e)
        {
            _pressed = false;
            SetTargetScale(1f);
        }

        private void OnButtonPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _pointerInside = true;
            _pill.Opacity = 0.92;
        }

        private void OnButtonPointerExited(object sender, PointerRoutedEventArgs e)
        {
            _pointerInside = false;
            _pill.Opacity = 1.0;
        }

        private void OnButtonKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Space)
            {
                e.Handled = true;
                _onTap();
            }
        }

        private void SetTargetScale(float target)
        {
            _scaleTarget = target;
            if (GlassConfig.IsReducedMotion())
            {
                _scaleSpring.Snap(target);
                _scaleTransform.ScaleX = target;
                _scaleTransform.ScaleY = target;
            }
            else
            {
                _scaleAnim.Schedule();
            }
        }

        private bool OnScaleTick(float dt)
        {
            bool moving = _scaleSpring.Step(_scaleTarget, TapScaleParams, dt, GlassConfig.IsReducedMotion());
            _scaleTransform.ScaleX = _scaleSpring.X;
            _scaleTransform.ScaleY = _scaleSpring.X;
            if (!moving && !_pointerInside)
            {
                _pill.Opacity = 1.0;
            }

            return moving;
        }
    }
}
