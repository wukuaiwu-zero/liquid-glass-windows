using System;
using System.Numerics;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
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

public enum GlassPopupOpening
{
    /// <summary>Select / Dropdown: stretches a liquid neck between trigger and panel before snapping.</summary>
    Stretch,

    /// <summary>Popover: trigger smoothly unfolds into a compact panel right where it is.</summary>
    Morph,

    /// <summary>Menu: grows smoothly into a full menu toward whichever side has more room.</summary>
    Grow
}

/// <summary>
/// Shared floating overlay container powering <see cref="GlassSelect"/>, <see cref="GlassDropdownMenu"/>,
/// <see cref="GlassPopover"/>, and <see cref="GlassMenu"/>. Hosts a full-window WinUI 3 <see cref="Popup"/>
/// sized to the anchor's <see cref="XamlRoot"/>, handles outside clicks and Escape dismissal cleanly, and
/// renders liquid neck stretching, morphing, growing, and staggered option arrival via <see cref="GlassRenderer.DrawMetaball"/>.
/// </summary>
internal sealed class GlassPopupOverlay : Grid
{
    private static readonly SpringParams GrowEdgeParams = new(24f, 0.78f);
    private static readonly SpringParams GrowSizeParams = new(20f, 0.84f);

    private readonly FrameworkElement _anchorView;
    private readonly GlassPopupOpening _opening;
    private readonly float _panelWidthDip;
    private readonly float _panelHeightDip;
    private readonly UIElement _contentView;
    private readonly Action? _onDismissed;

    private readonly Popup _popup = new()
    {
        IsLightDismissEnabled = false,
        ShouldConstrainToRootBounds = true,
        HorizontalOffset = 0,
        VerticalOffset = 0
    };

    private readonly CanvasControl _canvas = new()
    {
        IsHitTestVisible = false
    };

    private readonly ScaleTransform _contentScaleTransform = new()
    {
        ScaleX = 1.0,
        ScaleY = 1.0
    };

    private readonly ContentControl _focusHost;
    private readonly GlassRenderer _renderer = new();
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;

    private readonly SpringState _progressSpring = new(0f, 0f);
    private readonly SpringState _edgeSpring = new(0f, 0f);
    private readonly SpringState _sizeSpring = new(0f, 0f);

    private float _target = 1f;
    private bool _closing;
    private bool _dismissed;
    private bool _disposed;
    private float _revealElapsedSec;
    private float _currentAnchorSagDip;

    private Rect _anchorRect;
    private Rect _targetRect;
    private bool _openBelow = true;

    private XamlRoot? _xamlRoot;
    private GlassBackdropLayout? _backdropLayout;
    private WeakReference<Control>? _previousFocus;

    private bool _anchorStateSaved;
    private Transform? _savedAnchorTransform;
    private double _savedAnchorTranslateY;
    private double _savedAnchorOpacity = 1.0;
    private TranslateTransform? _anchorSagTransform;
    private TransformGroup? _anchorSagGroup;

    private readonly Action _themeListener;
    private readonly Action _backdropConsumer;

    public GlassPopupOverlay(
        FrameworkElement anchorView,
        GlassPopupOpening opening,
        float panelWidthDip,
        float panelHeightDip,
        UIElement contentView,
        Action? onDismissed = null)
    {
        _anchorView = anchorView ?? throw new ArgumentNullException(nameof(anchorView));
        _opening = opening;
        _panelWidthDip = Math.Max(panelWidthDip, 48f);
        _panelHeightDip = Math.Max(panelHeightDip, 48f);
        _contentView = contentView ?? throw new ArgumentNullException(nameof(contentView));
        _onDismissed = onDismissed;

        Background = new SolidColorBrush(GlassColor.Transparent);

        _focusHost = new ContentControl
        {
            IsTabStop = true,
            UseSystemFocusVisuals = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Width = _panelWidthDip,
            Height = _panelHeightDip,
            Opacity = 0.0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _contentScaleTransform,
            Content = _contentView
        };

        Children.Add(_canvas);
        Children.Add(_focusHost);

        _canvas.Draw += OnCanvasDraw;
        PointerPressed += OnOverlayPointerPressed;
        KeyDown += OnOverlayKeyDown;
        _focusHost.KeyDown += OnOverlayKeyDown;
        Loaded += OnOverlayLoaded;
        Unloaded += OnOverlayUnloaded;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = InvalidateCanvas;
        _backdropConsumer = InvalidateCanvas;
    }

    public void Show()
    {
        if (_dismissed) return;

        XamlRoot? xamlRoot = _anchorView.XamlRoot;
        if (xamlRoot == null)
        {
            _dismissed = true;
            DisposeResources();
            _onDismissed?.Invoke();
            return;
        }

        Size rootSize = xamlRoot.Size;
        if (rootSize.Width <= 0 || rootSize.Height <= 0)
        {
            _dismissed = true;
            DisposeResources();
            _onDismissed?.Invoke();
            return;
        }

        _xamlRoot = xamlRoot;
        Width = rootSize.Width;
        Height = rootSize.Height;

        if (!ComputeRects(rootSize))
        {
            _dismissed = true;
            DisposeResources();
            _onDismissed?.Invoke();
            return;
        }

        ApplyContentHostPosition();
        SaveAnchorState();

        try
        {
            if (FocusManager.GetFocusedElement(xamlRoot) is Control prevControl)
            {
                _previousFocus = new WeakReference<Control>(prevControl);
            }
        }
        catch
        {
            _previousFocus = null;
        }

        GlassConfig.AddThemeListener(_themeListener);
        _xamlRoot.Changed += OnXamlRootChanged;

        _backdropLayout = GlassBackdropLayout.FindNearest(_anchorView)
            ?? GlassBackdropLayout.FindInXamlRoot(xamlRoot);
        _backdropLayout?.RegisterConsumer(_backdropConsumer);

        try
        {
            _popup.XamlRoot = xamlRoot;
            _popup.Child = this;
            _popup.IsOpen = true;
        }
        catch
        {
            FinishDismiss(triggerReveal: false, restoreFocus: false);
            return;
        }

        _target = 1f;
        _closing = false;
        _revealElapsedSec = 0f;
        _animHandle.Schedule();
    }

    public void Dismiss()
    {
        if (_closing || _dismissed) return;
        _closing = true;
        _target = 0f;
        _animHandle.Schedule();
    }

    public void DismissImmediate()
    {
        FinishDismiss(triggerReveal: false, restoreFocus: false);
    }

    private void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        if (_dismissed) return;
        _focusHost.Focus(FocusState.Programmatic);
        InvalidateCanvas();
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_dismissed)
        {
            FinishDismiss(triggerReveal: false, restoreFocus: false);
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_dismissed) return;
        Size rootSize = sender.Size;
        if (rootSize.Width <= 0 || rootSize.Height <= 0) return;
        Width = rootSize.Width;
        Height = rootSize.Height;
        if (ComputeRects(rootSize))
        {
            ApplyContentHostPosition();
        }
        InvalidateCanvas();
    }

    private void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (!_closing)
            {
                Dismiss();
            }
        }
    }

    private void OnOverlayPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dismissed) return;
        Point pt = e.GetCurrentPoint(this).Position;
        bool insideTarget = pt.X >= _targetRect.Left
            && pt.X <= _targetRect.Right
            && pt.Y >= _targetRect.Top
            && pt.Y <= _targetRect.Bottom;

        if (!insideTarget)
        {
            e.Handled = true;
            Dismiss();
        }
    }

    private void SaveAnchorState()
    {
        if (_anchorStateSaved) return;
        _anchorStateSaved = true;
        _savedAnchorOpacity = _anchorView.Opacity;
        _savedAnchorTransform = _anchorView.RenderTransform;
        _savedAnchorTranslateY = _savedAnchorTransform is TranslateTransform existingTt ? existingTt.Y : 0.0;
    }

    private void ApplyAnchorSag(float sagDip)
    {
        _currentAnchorSagDip = sagDip;
        if (_savedAnchorTransform is TranslateTransform existingTt)
        {
            existingTt.Y = _savedAnchorTranslateY + sagDip;
            return;
        }

        if (_anchorSagTransform == null)
        {
            _anchorSagTransform = new TranslateTransform();
            if (_savedAnchorTransform != null)
            {
                _anchorView.RenderTransform = null;
                _anchorSagGroup = new TransformGroup();
                _anchorSagGroup.Children.Add(_savedAnchorTransform);
                _anchorSagGroup.Children.Add(_anchorSagTransform);
                _anchorView.RenderTransform = _anchorSagGroup;
            }
            else
            {
                _anchorView.RenderTransform = _anchorSagTransform;
            }
        }

        _anchorSagTransform.Y = sagDip;
    }

    private void RestoreAnchorState(bool triggerReveal)
    {
        _currentAnchorSagDip = 0f;
        if (_anchorStateSaved)
        {
            _anchorStateSaved = false;
            if (_anchorSagGroup != null)
            {
                _anchorView.RenderTransform = null;
                _anchorSagGroup.Children.Clear();
                _anchorSagGroup = null;
            }
            if (_savedAnchorTransform is TranslateTransform existingTt)
            {
                existingTt.Y = _savedAnchorTranslateY;
            }
            _anchorView.RenderTransform = _savedAnchorTransform;
            _savedAnchorTransform = null;
            _anchorSagTransform = null;
            _anchorView.Opacity = _savedAnchorOpacity;
        }

        if (triggerReveal && _opening == GlassPopupOpening.Morph && _anchorView is GlassButton btn)
        {
            btn.TriggerTextReveal();
        }
    }

    private bool ComputeRects(Size rootSize)
    {
        double aw = _anchorView.ActualWidth;
        double ah = _anchorView.ActualHeight;
        if (aw <= 0 || ah <= 0) return false;

        Rect bounds;
        try
        {
            bounds = _anchorView.TransformToVisual(null).TransformBounds(new Rect(0, 0, aw, ah));
        }
        catch
        {
            return false;
        }

        if (bounds.IsEmpty) return false;
        _anchorRect = bounds;

        float rootW = (float)rootSize.Width;
        float rootH = (float)rootSize.Height;
        float anchorLeft = (float)_anchorRect.Left;
        float anchorTop = (float)_anchorRect.Top;
        float anchorRight = (float)_anchorRect.Right;
        float anchorBottom = (float)_anchorRect.Bottom;
        float anchorCx = (anchorLeft + anchorRight) * 0.5f;
        float anchorCy = (anchorTop + anchorBottom) * 0.5f;

        float spaceBelow = rootH - anchorBottom - 16f;
        float spaceAbove = anchorTop - 16f;
        _openBelow = spaceBelow >= _panelHeightDip || spaceBelow >= spaceAbove;

        float gap = _opening == GlassPopupOpening.Stretch ? 12f : 8f;
        float maxLeft = Math.Max(14f, rootW - _panelWidthDip - 14f);
        float left = Math.Clamp(anchorCx - _panelWidthDip * 0.5f, 14f, maxLeft);

        float maxTop = Math.Max(14f, rootH - _panelHeightDip - 14f);
        float top;
        if (_opening == GlassPopupOpening.Morph)
        {
            top = Math.Clamp(anchorCy - _panelHeightDip * 0.5f, 14f, maxTop);
        }
        else if (_openBelow)
        {
            top = Math.Clamp(anchorBottom + gap, 14f, maxTop);
        }
        else
        {
            top = Math.Clamp(anchorTop - gap - _panelHeightDip, 14f, maxTop);
        }

        _targetRect = new Rect(left, top, _panelWidthDip, _panelHeightDip);
        return true;
    }

    private void ApplyContentHostPosition()
    {
        _focusHost.Margin = new Thickness(_targetRect.Left, _targetRect.Top, 0, 0);
        _focusHost.Width = _panelWidthDip;
        _focusHost.Height = _panelHeightDip;
    }

    private void ApplyStaggeredItemReveal(float tc, float dt, bool reducedMotion)
    {
        if (_contentView is not Panel panel) return;

        if (_opening != GlassPopupOpening.Stretch || reducedMotion)
        {
            double targetOpacity = reducedMotion && _closing ? 0.0 : 1.0;
            for (int i = 0; i < panel.Children.Count; i++)
            {
                UIElement ch = panel.Children[i];
                ch.Opacity = targetOpacity;
                if (ch.RenderTransform is TranslateTransform tt)
                {
                    tt.Y = 0.0;
                }
            }
            return;
        }

        if (!_closing && tc > 0.28f)
        {
            _revealElapsedSec += dt;
        }

        for (int i = 0; i < panel.Children.Count; i++)
        {
            UIElement ch = panel.Children[i];
            TranslateTransform? tt = ch.RenderTransform as TranslateTransform;
            if (_closing)
            {
                ch.Opacity = Math.Clamp((tc - 0.55f) / 0.45f, 0f, 1f);
                if (tt != null)
                {
                    tt.Y = 0.0;
                }
            }
            else
            {
                int slot = Math.Min(i, 7);
                float prog = Math.Clamp((_revealElapsedSec - slot * 0.028f) / 0.16f, 0f, 1f);
                float ease = 1f - (1f - prog) * (1f - prog);
                ch.Opacity = ease;
                if (tt == null)
                {
                    tt = new TranslateTransform();
                    ch.RenderTransform = tt;
                }
                tt.Y = (1f - ease) * 6.0;
            }
        }
    }

    private bool OnTick(float dt)
    {
        if (_dismissed) return false;

        bool rm = GlassConfig.IsReducedMotion();
        SpringParams sp = _closing ? GlassSprings.QuickPopupClose : GlassSprings.QuickPopupOpen;
        bool m1 = _progressSpring.Step(_target, sp, dt, rm);
        bool m2 = _edgeSpring.Step(_target, _closing ? sp : GrowEdgeParams, dt, rm);
        bool m3 = _sizeSpring.Step(_target, _closing ? sp : GrowSizeParams, dt, rm);

        float t = Math.Clamp(_progressSpring.X, 0f, 1.08f);
        float tc = Math.Clamp(t, 0f, 1f);

        switch (_opening)
        {
            case GlassPopupOpening.Stretch:
            {
                float dir = _openBelow ? 1f : -1f;
                float sag = (!_closing && !rm && tc < 0.72f)
                    ? MathF.Sin(tc / 0.72f * MathF.PI) * 3.2f
                    : 0f;
                ApplyAnchorSag(dir * sag);
                _focusHost.Opacity = Math.Clamp((tc - 0.25f) / 0.45f, 0f, 1f);
                float s = 0.94f + 0.06f * Math.Clamp(t, 0f, 1.03f);
                _contentScaleTransform.ScaleX = s;
                _contentScaleTransform.ScaleY = s;
                break;
            }
            case GlassPopupOpening.Morph:
            {
                _anchorView.Opacity = Math.Clamp(1f - tc * 3.0f, 0f, 1f);
                _focusHost.Opacity = Math.Clamp((tc - 0.30f) / 0.55f, 0f, 1f);
                float s = 0.84f + 0.16f * Math.Clamp(t, 0f, 1.04f);
                _contentScaleTransform.ScaleX = s;
                _contentScaleTransform.ScaleY = s;
                break;
            }
            case GlassPopupOpening.Grow:
            {
                _anchorView.Opacity = Math.Clamp(1f - tc * 3.5f, 0f, 1f);
                _focusHost.Opacity = Math.Clamp((tc - 0.28f) / 0.52f, 0f, 1f);
                float s = 0.92f + 0.08f * Math.Clamp(_sizeSpring.X, 0f, 1.04f);
                _contentScaleTransform.ScaleX = s;
                _contentScaleTransform.ScaleY = s;
                break;
            }
        }

        ApplyStaggeredItemReveal(tc, dt, rm);

        bool itemsStillRevealing = !rm
            && !_closing
            && _opening == GlassPopupOpening.Stretch
            && _contentView is Panel panel
            && _revealElapsedSec < Math.Min(panel.Children.Count, 7) * 0.028f + 0.18f;

        InvalidateCanvas();

        if (m1 || m2 || m3 || itemsStillRevealing)
        {
            return true;
        }

        if (_closing && !_dismissed)
        {
            FinishDismiss(triggerReveal: true, restoreFocus: true);
        }

        return false;
    }

    private void FinishDismiss(bool triggerReveal, bool restoreFocus)
    {
        if (_dismissed) return;
        _dismissed = true;
        _closing = true;
        _animHandle.Stop();

        GlassConfig.RemoveThemeListener(_themeListener);
        if (_xamlRoot != null)
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
            _xamlRoot = null;
        }

        if (_backdropLayout != null)
        {
            _backdropLayout.UnregisterConsumer(_backdropConsumer);
            _backdropLayout.ReleaseRequesterCache(_canvas);
            _backdropLayout = null;
        }

        RestoreAnchorState(triggerReveal);

        _popup.IsOpen = false;
        _popup.Child = null;

        DisposeResources();

        if (restoreFocus && _previousFocus != null && _previousFocus.TryGetTarget(out Control? prev) && prev.IsLoaded)
        {
            try
            {
                prev.Focus(FocusState.Programmatic);
            }
            catch
            {
            }
        }
        _previousFocus = null;

        _onDismissed?.Invoke();
    }

    private void DisposeResources()
    {
        if (_disposed) return;
        _disposed = true;

        _canvas.Draw -= OnCanvasDraw;
        PointerPressed -= OnOverlayPointerPressed;
        KeyDown -= OnOverlayKeyDown;
        _focusHost.KeyDown -= OnOverlayKeyDown;
        Loaded -= OnOverlayLoaded;
        Unloaded -= OnOverlayUnloaded;

        try
        {
            _canvas.RemoveFromVisualTree();
        }
        catch
        {
        }

        _renderer.Dispose();
    }

    private void InvalidateCanvas()
    {
        if (!_disposed)
        {
            _canvas.Invalidate();
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_disposed || _targetRect.IsEmpty || _targetRect.Width <= 0 || _targetRect.Height <= 0) return;

        float viewW = (float)sender.Size.Width;
        float viewH = (float)sender.Size.Height;
        if (viewW <= 0f || viewH <= 0f) return;

        float t = Math.Clamp(_progressSpring.X, 0f, 1.08f);
        float tc = Math.Clamp(t, 0f, 1f);

        float eT = _opening == GlassPopupOpening.Grow ? Math.Clamp(_edgeSpring.X, 0f, 1.08f) : t;
        float sT = _opening == GlassPopupOpening.Grow ? Math.Clamp(_sizeSpring.X, 0f, 1.08f) : t;

        float anchorCx = (float)(_anchorRect.X + _anchorRect.Width * 0.5);
        float anchorCy = (float)(_anchorRect.Y + _anchorRect.Height * 0.5);
        float anchorW = (float)_anchorRect.Width;
        float anchorH = (float)_anchorRect.Height;

        float targetCx = (float)(_targetRect.X + _targetRect.Width * 0.5);
        float targetCy = (float)(_targetRect.Y + _targetRect.Height * 0.5);
        float targetW = (float)_targetRect.Width;
        float targetH = (float)_targetRect.Height;

        float curCx = anchorCx + (targetCx - anchorCx) * eT;
        float curCy = anchorCy + (targetCy - anchorCy) * eT;
        float curW = anchorW + (targetW - anchorW) * sT;
        float curH = anchorH + (targetH - anchorH) * sT;

        float hx = Math.Max(curW * 0.5f, 12f);
        float hy = Math.Max(curH * 0.5f, 12f);

        // Corner radius: stays pill-round during early morph/grow, then settles into 24dip card corners.
        float pillR = Math.Min(hx, hy);
        float cardR = Math.Min(24f, pillR);
        float cornerBlend = Math.Clamp((tc - 0.45f) / 0.55f, 0f, 1f);
        float bodyR = pillR + (cardR - pillR) * cornerBlend;

        Vector4 neckDrop = Vector4.Zero;
        Vector4 anchorDrop = Vector4.Zero;

        // Liquid stretching waist neck between anchor and popup during STRETCH (tc in 0.03..0.74).
        if (_opening == GlassPopupOpening.Stretch && tc >= 0.03f && tc <= 0.74f)
        {
            float phase = Math.Clamp(tc / 0.74f, 0f, 1f);
            float neckStrength = MathF.Sin(phase * MathF.PI);
            float curTop = curCy - hy;
            float curBottom = curCy + hy;
            float anchorTop = (float)_anchorRect.Top;
            float anchorBottom = (float)_anchorRect.Bottom;
            float ny = _openBelow
                ? (anchorBottom + curTop) * 0.5f
                : (anchorTop + curBottom) * 0.5f;
            float spanHalfY = (_openBelow
                ? MathF.Abs(curTop - anchorBottom)
                : MathF.Abs(anchorTop - curBottom)) * 0.55f + 8f;

            float neckHx = Math.Max(anchorW * 0.24f * (1f - phase * 0.72f), 4f) * neckStrength;
            float neckHy = spanHalfY * neckStrength;
            neckDrop = new Vector4(anchorCx, ny, neckHx, neckHy);

            float anchorDropHx = anchorW * 0.36f * (1f - phase * 0.45f);
            float anchorDropHy = anchorH * 0.36f * (1f - phase * 0.45f);
            anchorDrop = new Vector4(anchorCx, anchorCy + _currentAnchorSagDip, anchorDropHx, anchorDropHy);
        }

        GlassBackdropLayout.BackdropPair? pair = _backdropLayout?.GetBackdropPairFor(_canvas, sender);

        _renderer.DrawMetaball(
            args.DrawingSession,
            sender,
            viewW,
            viewH,
            curCx,
            curCy,
            hx,
            hy,
            bodyR,
            neckDrop,
            anchorDrop,
            Vector4.Zero,
            _opening == GlassPopupOpening.Stretch ? 18f : 6f,
            sender.Dpi,
            GlassSurface.Frosted,
            GlassColor.Transparent,
            0f,
            curCx,
            curCy,
            0f,
            pair);
    }
}

/// <summary>
/// Lightweight hit-testable row for popup options and action pills with hand cursor and hover/press feedback.
/// Inherits from <see cref="UserControl"/> (since <see cref="Border"/> is sealed in WinUI 3) and forwards
/// <see cref="Border"/> layout/visual properties to an internal <see cref="Border"/>.
/// </summary>
internal sealed class GlassPopupRow : UserControl
{
    private readonly Border _border;
    private readonly SolidColorBrush _bgBrush;
    private readonly Color _baseColor;
    private readonly Color _hoverColor;
    private readonly Color _pressColor;
    private readonly Action _onClick;
    private InputSystemCursor? _handCursor;
    private bool _isPointerOver;

    public UIElement? Child
    {
        get => _border.Child;
        set => _border.Child = value;
    }

    public new Thickness Padding
    {
        get => _border.Padding;
        set => _border.Padding = value;
    }

    public new CornerRadius CornerRadius
    {
        get => _border.CornerRadius;
        set => _border.CornerRadius = value;
    }

    public new Brush? Background
    {
        get => _border.Background;
        set => _border.Background = value;
    }

    public new Brush? BorderBrush
    {
        get => _border.BorderBrush;
        set => _border.BorderBrush = value;
    }

    public new Thickness BorderThickness
    {
        get => _border.BorderThickness;
        set => _border.BorderThickness = value;
    }

    public GlassPopupRow(
        Color baseColor,
        Color hoverColor,
        Color pressColor,
        double cornerRadius,
        Action onClick)
    {
        _baseColor = baseColor;
        _hoverColor = hoverColor;
        _pressColor = pressColor;
        _onClick = onClick;

        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        _bgBrush = new SolidColorBrush(baseColor);
        _border = new Border
        {
            Background = _bgBrush,
            CornerRadius = new CornerRadius(cornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Content = _border;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        Tapped += OnTapped;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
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
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = true;
        _bgBrush.Color = _hoverColor;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        _bgBrush.Color = _baseColor;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        _bgBrush.Color = _pressColor;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _bgBrush.Color = _isPointerOver ? _hoverColor : _baseColor;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        _bgBrush.Color = _baseColor;
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        _onClick();
    }
}
