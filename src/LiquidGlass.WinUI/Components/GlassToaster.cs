using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>Data model for a single notification toast in <see cref="GlassToaster"/>.</summary>
public sealed record GlassToastItem(
    long Id,
    string Title,
    string Description = "",
    string? ActionLabel = null,
    Action? OnAction = null,
    GlassIconType Icon = GlassIconType.Bell);

/// <summary>
/// <c>GlassToaster</c> (20 Arrive) — stacked, swipe-dismissable, live frosted Liquid Glass notifications
/// ported 1:1 from <c>liquid-glass-android</c> / <c>glass-toast.tsx</c>:
/// <list type="bullet">
///   <item>Keyed by <see cref="XamlRoot"/> via <see cref="ConditionalWeakTable{TKey, TValue}"/> with internal
///   <see cref="WeakReference{T}"/> so closed windows leak zero memory.</item>
///   <item>Hosted in a non-modal WinUI 3 <see cref="Popup"/> with click-through transparent empty regions
///   (only toast cards and header controls receive pointer hit-tests).</item>
///   <item>Collapsed pile hides inner text/icon on background cards (<c>idx &gt; 0</c>) so content never
///   bleeds through the front frosted toast; tap pile to expand under <see cref="GlassButton"/> "Show less" &amp; "Clear",
///   or drag horizontally to dismiss.</item>
/// </list>
/// </summary>
public sealed class GlassToaster
{
    private static readonly ConditionalWeakTable<XamlRoot, GlassToaster> s_registry = new();

    private readonly WeakReference<XamlRoot> _xamlRootRef;
    private readonly List<GlassToastItem> _items = new();
    private readonly Dictionary<long, DispatcherQueueTimer> _dismissTimers = new();
    private readonly HashSet<long> _deferredDismissIds = new();
    private long _nextId = 1L;
    private Popup? _popup;
    private GlassToastOverlay? _overlay;

    private GlassToaster(XamlRoot xamlRoot)
    {
        _xamlRootRef = new WeakReference<XamlRoot>(xamlRoot);
    }

    /// <summary>Returns the shared <see cref="GlassToaster"/> bound to <paramref name="xamlRoot"/>.</summary>
    public static GlassToaster Of(XamlRoot xamlRoot)
    {
        ArgumentNullException.ThrowIfNull(xamlRoot);
        return s_registry.GetValue(xamlRoot, static xr => new GlassToaster(xr));
    }

    /// <summary>
    /// Returns the shared <see cref="GlassToaster"/> for the <see cref="XamlRoot"/> of <paramref name="element"/>.
    /// Throws <see cref="InvalidOperationException"/> if <paramref name="element"/> is not yet attached to a <see cref="XamlRoot"/>.
    /// </summary>
    public static GlassToaster Of(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.XamlRoot is null)
        {
            throw new InvalidOperationException("Element must be attached to a XamlRoot before calling GlassToaster.Of(FrameworkElement).");
        }

        return Of(element.XamlRoot);
    }

    /// <summary>Shows a new frosted glass toast at the top of the stack and returns its generated ID.</summary>
    public long Show(
        string title,
        string description = "",
        string? actionLabel = null,
        Action? onAction = null,
        GlassIconType icon = GlassIconType.Bell,
        int durationMs = 5000)
    {
        var overlay = EnsureOverlay();
        if (overlay is null)
        {
            return 0L;
        }

        var item = new GlassToastItem(_nextId++, title ?? string.Empty, description ?? string.Empty, actionLabel, onAction, icon);
        _items.Insert(0, item);
        overlay.Sync(_items, triggerLean: true);

        if (durationMs > 0)
        {
            ScheduleAutoDismiss(item.Id, durationMs);
        }

        return item.Id;
    }

    private void ScheduleAutoDismiss(long itemId, int delayMs)
    {
        var queue = GetDispatcherQueue();
        if (queue is null)
        {
            return;
        }

        if (_dismissTimers.Remove(itemId, out var existing))
        {
            existing.Stop();
        }

        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _dismissTimers.Remove(itemId);
            if (_overlay?.IsItemInteracting(itemId) == true)
            {
                _deferredDismissIds.Add(itemId);
                return;
            }

            Dismiss(itemId);
        };
        _dismissTimers[itemId] = timer;
        timer.Start();
    }

    private void OnItemInteractionEnded(long id)
    {
        if (_deferredDismissIds.Remove(id) && _items.Exists(t => t.Id == id))
        {
            ScheduleAutoDismiss(id, 600);
        }
    }

    /// <summary>Dismisses the toast with the specified <paramref name="id"/>.</summary>
    public void Dismiss(long id)
    {
        _deferredDismissIds.Remove(id);
        if (_dismissTimers.Remove(id, out var timer))
        {
            timer.Stop();
        }

        int removedCount = _items.RemoveAll(t => t.Id == id);
        if (removedCount > 0)
        {
            _overlay?.Sync(_items, triggerLean: false);
            CleanupIfEmpty();
        }
    }

    /// <summary>Dismisses all active toasts and closes the overlay popup.</summary>
    public void Clear()
    {
        _deferredDismissIds.Clear();
        foreach (var timer in _dismissTimers.Values)
        {
            timer.Stop();
        }

        _dismissTimers.Clear();
        _items.Clear();
        _overlay?.Sync(_items, triggerLean: false);
        CleanupIfEmpty();
    }

    private DispatcherQueue? GetDispatcherQueue()
    {
        if (_xamlRootRef.TryGetTarget(out var xr) && xr.Content is FrameworkElement fe)
        {
            return fe.DispatcherQueue;
        }

        return DispatcherQueue.GetForCurrentThread();
    }

    private GlassToastOverlay? EnsureOverlay()
    {
        if (!_xamlRootRef.TryGetTarget(out var xamlRoot))
        {
            return null;
        }

        if (_overlay is not null && _popup is not null && _popup.IsOpen)
        {
            return _overlay;
        }

        var popup = new Popup
        {
            XamlRoot = xamlRoot,
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true
        };

        var overlay = new GlassToastOverlay(xamlRoot, Dismiss, Clear, OnOverlayDetached, OnItemInteractionEnded);
        try
        {
            popup.Child = overlay;
            popup.IsOpen = true;
        }
        catch
        {
            overlay.DisposeOverlay();
            popup.Child = null;
            return null;
        }

        _popup = popup;
        _overlay = overlay;
        return overlay;
    }

    private void OnOverlayDetached()
    {
        _deferredDismissIds.Clear();
        foreach (var timer in _dismissTimers.Values)
        {
            timer.Stop();
        }

        _dismissTimers.Clear();
        _items.Clear();
        _overlay = null;
        _popup = null;
    }

    private void CleanupIfEmpty()
    {
        if (_items.Count == 0)
        {
            var overlay = _overlay;
            var popup = _popup;
            _overlay = null;
            _popup = null;

            overlay?.DisposeOverlay();
            if (popup is not null)
            {
                popup.IsOpen = false;
                popup.Child = null;
            }
        }
    }
}

internal sealed class GlassToastOverlay : Grid
{
    private const double CardHeight = 76.0;
    private const double TopMarginDip = 18.0;

    private static readonly SpringParams LeanParams = new(18f, 0.72f);

    private readonly XamlRoot _xamlRoot;
    private readonly Action<long> _onDismissItem;
    private readonly Action _onClearAll;
    private readonly Action _onExternalUnloaded;
    private readonly Action<long> _onItemInteractionEnded;

    private readonly Grid _columnHost;
    private readonly StackPanel _headerBar;
    private readonly Grid _cardsHost;
    private readonly List<ToastCardView> _cards = new();
    private readonly Action _themeListener;
    private readonly Action _backdropListener;
    private readonly GlassFrameLoop.GlassAnimationHandle _leanAnim;

    private GlassBackdropLayout? _backdropLayout;
    private List<GlassToastItem> _currentItems = new();
    private bool _expanded;
    private bool _wasExpanded;
    private bool _disposed;

    // Subtle host-page lean on arrival
    private readonly SpringState _leanSpring = new(0f, 0f);
    private float _leanTarget;
    private double _leanStartSec;
    private bool _leanHolding;
    private bool _leanActive;
    private WeakReference<FrameworkElement>? _leanHostRef;
    private CompositeTransform? _attachedLeanTransform;
    private bool _ownedLeanTransform;
    private Point _savedHostOrigin;
    private bool _hasSavedHostOrigin;
    private double _baseLeanScaleX = 1.0;
    private double _baseLeanScaleY = 1.0;
    private double _baseLeanTranslateY;

    public GlassToastOverlay(
        XamlRoot xamlRoot,
        Action<long> onDismissItem,
        Action onClearAll,
        Action onExternalUnloaded,
        Action<long> onItemInteractionEnded)
    {
        _xamlRoot = xamlRoot;
        _onDismissItem = onDismissItem;
        _onClearAll = onClearAll;
        _onExternalUnloaded = onExternalUnloaded;
        _onItemInteractionEnded = onItemInteractionEnded;

        // Background MUST stay null so all empty areas outside cards and buttons are 100% click-through!
        Background = null;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;

        _columnHost = new Grid
        {
            Background = null,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };

        _headerBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Spacing = 6,
            Margin = new Thickness(0, TopMarginDip, 0, 0),
            Visibility = Visibility.Collapsed
        };

        _headerBar.Children.Add(new GlassButton
        {
            Text = "Show less",
            ButtonSize = GlassButtonSize.Xs,
            Pull = false,
            OnClick = () =>
            {
                _expanded = false;
                Sync(_currentItems, triggerLean: false);
            }
        });

        _headerBar.Children.Add(new GlassButton
        {
            Text = "Clear",
            ButtonSize = GlassButtonSize.Xs,
            Pull = false,
            OnClick = () =>
            {
                _expanded = false;
                _onClearAll();
            }
        });

        _cardsHost = new Grid
        {
            Background = null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top
        };

        _columnHost.Children.Add(_cardsHost);
        _columnHost.Children.Add(_headerBar);
        Children.Add(_columnHost);

        _themeListener = OnThemeChanged;
        _backdropListener = InvalidateAllCanvases;
        _leanAnim = GlassFrameLoop.Create(OnLeanTick);

        UpdateBoundsForXamlRoot();

        GlassConfig.AddThemeListener(_themeListener);
        _backdropLayout = GlassBackdropLayout.FindInXamlRoot(_xamlRoot);
        _backdropLayout?.RegisterConsumer(_backdropListener);
        _xamlRoot.Changed += OnXamlRootChanged;
        Unloaded += OnOverlayUnloaded;
    }

    public bool IsItemInteracting(long id)
    {
        for (int i = 0; i < _cards.Count; i++)
        {
            if (_cards[i].ItemId == id)
            {
                return _cards[i].IsInteracting;
            }
        }

        return false;
    }

    public void Sync(IReadOnlyList<GlassToastItem> items, bool triggerLean)
    {
        if (_disposed)
        {
            return;
        }

        _currentItems = new List<GlassToastItem>(items);
        if (_currentItems.Count == 0)
        {
            _expanded = false;
            ClearCardViews();
            _headerBar.Visibility = Visibility.Collapsed;
            return;
        }

        if (_currentItems.Count < 2)
        {
            _expanded = false;
        }

        if (triggerLean && !GlassConfig.IsReducedMotion())
        {
            TriggerHostLean();
        }

        // Reuse existing ToastCardView instances by ID so Win2D swapchains & HLSL effects never churn on pile updates
        var existingById = new Dictionary<long, ToastCardView>(_cards.Count);
        for (int i = 0; i < _cards.Count; i++)
        {
            existingById[_cards[i].ItemId] = _cards[i];
        }

        int maxVisible = _expanded ? 5 : 3;
        int visibleCount = Math.Min(_currentItems.Count, maxVisible);
        var nextCards = new List<ToastCardView>(visibleCount);

        for (int idx = 0; idx < visibleCount; idx++)
        {
            var item = _currentItems[idx];
            if (existingById.Remove(item.Id, out var reused))
            {
                Canvas.SetZIndex(reused, (visibleCount - idx) * 4);
                nextCards.Add(reused);
                continue;
            }

            var card = new ToastCardView(
                parentOverlay: this,
                backdropLayout: _backdropLayout,
                item: item,
                onTapPile: () =>
                {
                    if (_currentItems.Count > 1 && !_expanded)
                    {
                        _expanded = true;
                        Sync(_currentItems, triggerLean: false);
                    }
                },
                onDismiss: () => _onDismissItem(item.Id),
                onInteractionEnded: () => _onItemInteractionEnded(item.Id))
            {
                Height = CardHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top
            };

            Canvas.SetZIndex(card, (visibleCount - idx) * 4);
            _cardsHost.Children.Add(card);
            nextCards.Add(card);
        }

        // Dispose only cards that are no longer visible
        foreach (var stale in existingById.Values)
        {
            stale.DisposeCard();
            _cardsHost.Children.Remove(stale);
        }

        _cards.Clear();
        _cards.AddRange(nextCards);

        LayoutCards(animate: true, triggerLean: triggerLean);
        _wasExpanded = _expanded;
    }

    public void DisposeOverlay()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _leanAnim.Stop();
        ResetHostLeanImmediate();

        GlassConfig.RemoveThemeListener(_themeListener);
        _backdropLayout?.UnregisterConsumer(_backdropListener);
        _backdropLayout = null;

        try
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
        }
        catch
        {
            // Ignore during window teardown
        }

        Unloaded -= OnOverlayUnloaded;
        ClearCardViews();
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed)
        {
            DisposeOverlay();
            _onExternalUnloaded();
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateBoundsForXamlRoot();
        InvalidateAllCanvases();
    }

    private void OnThemeChanged()
    {
        if (_disposed)
        {
            return;
        }

        var palette = GlassConfig.Palette;
        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].ApplyPalette(palette);
            _cards[i].InvalidateCanvas();
        }
    }

    private void InvalidateAllCanvases()
    {
        if (_disposed)
        {
            return;
        }

        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].InvalidateCanvas();
        }
    }

    private void UpdateBoundsForXamlRoot()
    {
        double rootW = Math.Max(_xamlRoot.Size.Width, 300.0);
        Width = rootW;
        _columnHost.Width = Math.Min(Math.Max(rootW - 28.0, 260.0), 420.0);
    }

    private void ClearCardViews()
    {
        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].DisposeCard();
        }

        _cards.Clear();
        _cardsHost.Children.Clear();
    }

    private void LayoutCards(bool animate, bool triggerLean)
    {
        bool showHead = _expanded && _currentItems.Count > 1;
        _headerBar.Visibility = showHead ? Visibility.Visible : Visibility.Collapsed;

        float topBase = (float)TopMarginDip;
        float cardsBaseY = showHead ? topBase + 46f : topBase;

        // Size transparent overlay bounds to enclose all translated cards & shadows while remaining click-through outside cards
        double neededHeight = _expanded
            ? (cardsBaseY + _cards.Count * 82.0 + 24.0)
            : (cardsBaseY + CardHeight + Math.Max(0, _cards.Count - 1) * 10.0 + 24.0);
        _cardsHost.Height = neededHeight;
        Height = neededHeight;

        bool transitionToggled = _expanded != _wasExpanded;
        for (int idx = 0; idx < _cards.Count; idx++)
        {
            var card = _cards[idx];
            float targetY = _expanded ? (cardsBaseY + idx * 82f) : (cardsBaseY + idx * 10f);
            float targetScale = _expanded ? 1f : Math.Max(1f - idx * 0.05f, 0.85f);

            float? startY = null;
            float? startScale = null;
            float? startAlpha = null;
            if (triggerLean && idx == 0)
            {
                startY = targetY - 14f;
                startScale = 0.88f;
                startAlpha = 0.4f;
            }
            else if (transitionToggled)
            {
                startY = _expanded
                    ? (topBase + Math.Min(idx, 2) * 10f)
                    : (topBase + 46f + idx * 82f);
                startScale = _expanded
                    ? Math.Max(1f - Math.Min(idx, 2) * 0.05f, 0.85f)
                    : 1f;
                startAlpha = 1f;
            }

            // Background cards hide inner content in collapsed pile so text never bleeds through front toast
            card.SetContentVisible(_expanded || idx == 0);
            card.AnimateToSlot(
                targetY: targetY,
                targetScale: targetScale,
                animate: animate && !GlassConfig.IsReducedMotion(),
                startY: startY,
                startScale: startScale,
                startAlpha: startAlpha);
        }
    }

    private void TriggerHostLean()
    {
        if (_xamlRoot.Content is not FrameworkElement host)
        {
            return;
        }

        if (!_leanActive)
        {
            if (host.RenderTransform is null)
            {
                _attachedLeanTransform = new CompositeTransform();
                _ownedLeanTransform = true;
                _savedHostOrigin = host.RenderTransformOrigin;
                _hasSavedHostOrigin = true;
                _baseLeanScaleX = 1.0;
                _baseLeanScaleY = 1.0;
                _baseLeanTranslateY = 0.0;
                host.RenderTransformOrigin = new Point(0.5, 0.5);
                host.RenderTransform = _attachedLeanTransform;
            }
            else if (host.RenderTransform is CompositeTransform existing)
            {
                _attachedLeanTransform = existing;
                _ownedLeanTransform = false;
                _baseLeanScaleX = existing.ScaleX;
                _baseLeanScaleY = existing.ScaleY;
                _baseLeanTranslateY = existing.TranslateY;
            }
            else
            {
                // Respect user's custom RenderTransform without clobbering it
                return;
            }

            _leanHostRef = new WeakReference<FrameworkElement>(host);
            _leanActive = true;
        }

        _leanTarget = 1f;
        _leanHolding = true;
        _leanStartSec = GlassFrameLoop.NowSeconds;
        _leanAnim.Schedule();
    }

    private bool OnLeanTick(float dt)
    {
        if (_disposed || _attachedLeanTransform is null)
        {
            return false;
        }

        if (_leanHolding && (GlassFrameLoop.NowSeconds - _leanStartSec) >= 0.13)
        {
            _leanHolding = false;
            _leanTarget = 0f;
        }

        bool moving = _leanSpring.Step(_leanTarget, LeanParams, dt, GlassConfig.IsReducedMotion());
        float amount = Math.Clamp(_leanSpring.X, 0f, 1.2f);
        double scale = 1.0 - 0.012 * amount;
        _attachedLeanTransform.ScaleX = _baseLeanScaleX * scale;
        _attachedLeanTransform.ScaleY = _baseLeanScaleY * scale;
        _attachedLeanTransform.TranslateY = _baseLeanTranslateY + 3.0 * amount;

        if (!moving && !_leanHolding)
        {
            ResetHostLeanImmediate();
            return false;
        }

        return moving || _leanHolding;
    }

    private void ResetHostLeanImmediate()
    {
        if (_attachedLeanTransform is not null)
        {
            _attachedLeanTransform.ScaleX = _baseLeanScaleX;
            _attachedLeanTransform.ScaleY = _baseLeanScaleY;
            _attachedLeanTransform.TranslateY = _baseLeanTranslateY;
            if (_ownedLeanTransform
                && _leanHostRef is not null
                && _leanHostRef.TryGetTarget(out var host))
            {
                if (ReferenceEquals(host.RenderTransform, _attachedLeanTransform))
                {
                    host.RenderTransform = null;
                }

                if (_hasSavedHostOrigin)
                {
                    host.RenderTransformOrigin = _savedHostOrigin;
                }
            }
        }

        _leanSpring.Snap(0f);
        _leanHolding = false;
        _leanActive = false;
        _leanTarget = 0f;
        _leanHostRef = null;
        _attachedLeanTransform = null;
        _ownedLeanTransform = false;
        _hasSavedHostOrigin = false;
        _baseLeanScaleX = 1.0;
        _baseLeanScaleY = 1.0;
        _baseLeanTranslateY = 0.0;
    }
}

internal sealed class ToastCardView : Grid
{
    private static readonly SpringParams SlotSpringParams = new(20f, 0.88f);
    private static readonly SpringParams SwipeSpringParams = new(24f, 0.94f);
    private static readonly GlassOptics ToastOptics = GlassOptics.Frosted with
    {
        BlurPx = 11f,
        FrostAmount = 0.92f,
        RefractionDip = 6f,
        Dispersion = 0.12f
    };

    private readonly UIElement _parentOverlay;
    private readonly GlassBackdropLayout? _backdropLayout;
    private readonly GlassToastItem _item;
    private readonly Action _onTapPile;
    private readonly Action _onDismiss;
    private readonly Action _onInteractionEnded;

    public long ItemId => _item.Id;
    public bool IsInteracting => _pointerDown || _draggingSwipe || _actionPressed;

    private readonly CanvasControl _canvas;
    private readonly Grid _contentRow;
    private readonly TextBlock _titleBlock;
    private readonly TextBlock? _descBlock;
    private readonly Border? _actionPill;
    private readonly TextBlock? _actionLabel;
    private readonly SolidColorBrush _titleBrush;
    private readonly SolidColorBrush? _descBrush;
    private readonly SolidColorBrush? _actionBgBrush;
    private readonly SolidColorBrush? _actionFgBrush;
    private readonly CompositeTransform _transform;

    private readonly SpringState _ySpring = new(0f, 0f);
    private readonly SpringState _scaleSpring = new(1f, 0f);
    private readonly SpringState _xSpring = new(0f, 0f);
    private readonly SpringState _alphaSpring = new(1f, 0f);
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;

    private InputSystemCursor? _handCursor;
    private GlassRenderer? _renderer = new();
    private float _targetY;
    private float _targetScale = 1f;
    private float _targetX;
    private float _targetAlpha = 1f;

    private bool _slotInitialized;
    private bool _contentVisible = true;
    private bool _pointerDown;
    private bool _actionPressed;
    private uint? _actionPointerId;
    private bool _draggingSwipe;
    private bool _dismissingSwipe;
    private bool _disposed;
    private double _downOverlayX;

    public ToastCardView(
        UIElement parentOverlay,
        GlassBackdropLayout? backdropLayout,
        GlassToastItem item,
        Action onTapPile,
        Action onDismiss,
        Action onInteractionEnded)
    {
        _parentOverlay = parentOverlay;
        _backdropLayout = backdropLayout;
        _item = item;
        _onTapPile = onTapPile;
        _onDismiss = onDismiss;
        _onInteractionEnded = onInteractionEnded;

        // Card bounds ARE hit-testable while outer overlay remains click-through
        Background = new SolidColorBrush(GlassColor.Transparent);
        try
        {
            _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
            ProtectedCursor = _handCursor;
        }
        catch
        {
            _handCursor = null;
        }

        RenderTransformOrigin = new Point(0.5, 0.5);
        _transform = new CompositeTransform();
        RenderTransform = _transform;

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _canvas.Draw += OnCanvasDraw;
        Children.Add(_canvas);

        var fontFamily = new FontFamily(GlassConfig.FontFamily);

        _contentRow = new Grid
        {
            Padding = new Thickness(18, 10, 16, 10),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textCol = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(30, 0, 10, 0)
        };

        var initialPalette = GlassConfig.Palette;
        _titleBrush = new SolidColorBrush(initialPalette.Text);
        _titleBlock = new TextBlock
        {
            Text = item.Title,
            FontSize = 14.5,
            FontWeight = FontWeights.Bold,
            FontFamily = fontFamily,
            Foreground = _titleBrush,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        textCol.Children.Add(_titleBlock);

        if (!string.IsNullOrEmpty(item.Description))
        {
            _descBrush = new SolidColorBrush(initialPalette.TextMuted);
            _descBlock = new TextBlock
            {
                Text = item.Description,
                FontSize = 12.5,
                FontFamily = fontFamily,
                Foreground = _descBrush,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            textCol.Children.Add(_descBlock);
        }

        Grid.SetColumn(textCol, 0);
        _contentRow.Children.Add(textCol);

        if (!string.IsNullOrEmpty(item.ActionLabel))
        {
            _actionBgBrush = new SolidColorBrush(
                GlassColor.WithAlpha(
                    initialPalette.IsDark ? GlassColor.White : GlassColor.Black,
                    initialPalette.IsDark ? 0.14f : 0.08f));
            _actionFgBrush = new SolidColorBrush(initialPalette.Text);

            _actionLabel = new TextBlock
            {
                Text = item.ActionLabel,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                FontFamily = fontFamily,
                Foreground = _actionFgBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            _actionPill = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Background = _actionBgBrush,
                Padding = new Thickness(14, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _actionLabel
            };
            _actionPill.PointerPressed += OnActionPillPointerPressed;
            _actionPill.PointerReleased += OnActionPillPointerReleased;
            _actionPill.PointerCanceled += OnActionPillPointerCanceled;
            _actionPill.PointerCaptureLost += OnActionPillPointerCanceled;
            _actionPill.PointerExited += OnActionPillPointerExited;
            Grid.SetColumn(_actionPill, 1);
            _contentRow.Children.Add(_actionPill);
        }

        Children.Add(_contentRow);

        _animHandle = GlassFrameLoop.Create(OnTick);
        ApplyPalette(GlassConfig.Palette);

        PointerPressed += OnCardPointerPressed;
        PointerMoved += OnCardPointerMoved;
        PointerReleased += OnCardPointerReleased;
        PointerCanceled += OnCardPointerCancelled;
        PointerCaptureLost += OnCardPointerCancelled;
    }

    public void ApplyPalette(GlassPalette p)
    {
        _titleBrush.Color = p.Text;
        if (_descBrush is not null)
        {
            _descBrush.Color = p.TextMuted;
        }

        if (_actionBgBrush is not null && _actionFgBrush is not null)
        {
            _actionBgBrush.Color = GlassColor.WithAlpha(
                p.IsDark ? GlassColor.White : GlassColor.Black,
                p.IsDark ? 0.14f : 0.08f);
            _actionFgBrush.Color = p.Text;
        }
    }

    public void SetContentVisible(bool visible)
    {
        _contentVisible = visible;
        _contentRow.Opacity = visible ? 1.0 : 0.0;
        _contentRow.IsHitTestVisible = visible;
        InvalidateCanvas();
    }

    public void AnimateToSlot(
        float targetY,
        float targetScale,
        bool animate,
        float? startY = null,
        float? startScale = null,
        float? startAlpha = null)
    {
        _targetY = targetY;
        _targetScale = targetScale;

        if (!animate)
        {
            _ySpring.Snap(targetY);
            _scaleSpring.Snap(targetScale);
            _alphaSpring.Snap(1f);
            _slotInitialized = true;
            ApplyTransforms();
            InvalidateCanvas();
            return;
        }

        if (!_slotInitialized)
        {
            _slotInitialized = true;
            _ySpring.Snap(startY ?? targetY);
            _scaleSpring.Snap(startScale ?? targetScale);
            _alphaSpring.Snap(startAlpha ?? 1f);
            ApplyTransforms();
        }

        _targetAlpha = 1f;
        _animHandle.Schedule();
    }

    public void InvalidateCanvas()
    {
        if (!_disposed)
        {
            _canvas.Invalidate();
        }
    }

    public void DisposeCard()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _animHandle.Stop();
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;

        PointerPressed -= OnCardPointerPressed;
        PointerMoved -= OnCardPointerMoved;
        PointerReleased -= OnCardPointerReleased;
        PointerCanceled -= OnCardPointerCancelled;
        PointerCaptureLost -= OnCardPointerCancelled;

        if (_actionPill is not null)
        {
            _actionPill.PointerPressed -= OnActionPillPointerPressed;
            _actionPill.PointerReleased -= OnActionPillPointerReleased;
            _actionPill.PointerCanceled -= OnActionPillPointerCanceled;
            _actionPill.PointerCaptureLost -= OnActionPillPointerCanceled;
            _actionPill.PointerExited -= OnActionPillPointerExited;
        }

        _backdropLayout?.ReleaseRequesterCache(this);

        _canvas.Draw -= OnCanvasDraw;
        try
        {
            _canvas.RemoveFromVisualTree();
        }
        catch
        {
            // Ignore if already detached
        }

        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnActionPillPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_actionPill is null || _disposed)
        {
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
            && !e.GetCurrentPoint(_actionPill).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _actionPressed = true;
        _actionPointerId = e.Pointer.PointerId;
        _actionPill.CapturePointer(e.Pointer);
        _actionPill.Opacity = 0.78;
        e.Handled = true;
    }

    private void OnActionPillPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_actionPressed || _actionPill is null)
        {
            return;
        }

        if (_actionPointerId.HasValue && e.Pointer.PointerId != _actionPointerId.Value)
        {
            return;
        }

        _actionPressed = false;
        _actionPointerId = null;
        _actionPill.ReleasePointerCapture(e.Pointer);
        _actionPill.Opacity = 1.0;
        e.Handled = true;

        Point pt = e.GetCurrentPoint(_actionPill).Position;
        bool inside = pt.X >= 0 && pt.X <= _actionPill.ActualWidth
            && pt.Y >= 0 && pt.Y <= _actionPill.ActualHeight;
        if (inside)
        {
            _item.OnAction?.Invoke();
            _onDismiss();
        }
        else
        {
            _onInteractionEnded();
        }
    }

    private void OnActionPillPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_actionPressed)
        {
            return;
        }

        if (_actionPointerId.HasValue && e.Pointer.PointerId != _actionPointerId.Value)
        {
            return;
        }

        _actionPressed = false;
        _actionPointerId = null;
        if (_actionPill is not null)
        {
            _actionPill.ReleasePointerCapture(e.Pointer);
            _actionPill.Opacity = 1.0;
        }
        _onInteractionEnded();
    }

    private void OnActionPillPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_actionPill is not null && !_actionPressed)
        {
            _actionPill.Opacity = 1.0;
        }
    }

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dismissingSwipe || _disposed)
        {
            return;
        }

        PointerPoint pointerPoint = e.GetCurrentPoint(_parentOverlay);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pointerPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pointerDown = true;
        _draggingSwipe = false;
        _downOverlayX = pointerPoint.Position.X;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown || _dismissingSwipe || _disposed)
        {
            return;
        }

        double dx = e.GetCurrentPoint(_parentOverlay).Position.X - _downOverlayX;
        if (Math.Abs(dx) > 8.0)
        {
            _draggingSwipe = true;
        }

        if (_draggingSwipe)
        {
            float fx = (float)dx;
            _xSpring.Snap(fx);
            _targetX = fx;
            float fade = Math.Clamp(1f - MathF.Abs(fx) / 240f, 0.2f, 1f);
            _alphaSpring.Snap(fade);
            _targetAlpha = fade;
            ApplyTransforms();
            InvalidateCanvas();
        }

        e.Handled = true;
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown)
        {
            return;
        }

        bool wasDragging = _draggingSwipe;
        _pointerDown = false;
        _draggingSwipe = false;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;

        FinishSwipeOrTap(wasDragging, cancelled: false);
    }

    private void OnCardPointerCancelled(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown)
        {
            return;
        }

        bool wasDragging = _draggingSwipe;
        _pointerDown = false;
        _draggingSwipe = false;
        FinishSwipeOrTap(wasDragging, cancelled: true);
    }

    private void FinishSwipeOrTap(bool wasDragging, bool cancelled)
    {
        if (MathF.Abs(_xSpring.X) > 88f)
        {
            _dismissingSwipe = true;
            _targetX = _xSpring.X > 0f ? 420f : -420f;
            _targetAlpha = 0f;
            if (GlassConfig.IsReducedMotion())
            {
                _onDismiss();
            }
            else
            {
                _animHandle.Schedule();
            }
        }
        else
        {
            _targetX = 0f;
            _targetAlpha = 1f;
            _animHandle.Schedule();
            if (!wasDragging && !cancelled)
            {
                _onTapPile();
            }
            _onInteractionEnded();
        }
    }

    private bool OnTick(float dt)
    {
        if (_disposed)
        {
            return false;
        }

        bool rm = GlassConfig.IsReducedMotion();
        bool moving = false;

        if (_ySpring.Step(_targetY, SlotSpringParams, dt, rm)) moving = true;
        if (_scaleSpring.Step(_targetScale, SlotSpringParams, dt, rm)) moving = true;
        if (!_draggingSwipe)
        {
            if (_xSpring.Step(_targetX, SwipeSpringParams, dt, rm)) moving = true;
            if (_alphaSpring.Step(_targetAlpha, SwipeSpringParams, dt, rm)) moving = true;
        }

        ApplyTransforms();
        InvalidateCanvas();

        if (_dismissingSwipe && (!moving || _alphaSpring.X <= 0.03f || MathF.Abs(_xSpring.X) >= 340f))
        {
            _onDismiss();
            return false;
        }

        return moving;
    }

    private void ApplyTransforms()
    {
        _transform.TranslateX = _xSpring.X;
        _transform.TranslateY = _ySpring.X;
        _transform.ScaleX = _scaleSpring.X;
        _transform.ScaleY = _scaleSpring.X;
        Opacity = Math.Clamp(_alphaSpring.X, 0f, 1f);
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_disposed || _renderer is null)
        {
            return;
        }

        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 1f || h <= 1f)
        {
            return;
        }

        var p = GlassConfig.Palette;
        const float inset = 5f;
        var pair = _backdropLayout?.GetBackdropPairFor(this, sender);

        _renderer.DrawLens(
            args.DrawingSession,
            sender,
            new GlassDrawParams
            {
                ViewWidth = w,
                ViewHeight = h,
                CenterX = w * 0.5f,
                CenterY = h * 0.5f,
                HalfW = Math.Max((w - inset * 2f) * 0.5f, 1f),
                HalfH = Math.Max((h - inset * 2f) * 0.5f, 1f),
                CornerRadius = 22f,
                Dpi = sender.Dpi,
                Surface = GlassSurface.Frosted,
                Optics = ToastOptics,
                Palette = p,
                ShadowOffset = 7f,
                ShadowSoft = 14f,
                ShadowOpacity = p.IsDark ? 0.20f : 0.10f
            },
            pair);

        if (_contentVisible)
        {
            GlassIcons.Draw(args.DrawingSession, sender, _item.Icon, 27f, h * 0.5f, 19f, p.Accent, 1.9f);
        }
    }
}
