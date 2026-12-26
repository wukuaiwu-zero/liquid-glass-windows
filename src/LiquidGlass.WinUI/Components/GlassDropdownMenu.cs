using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

public sealed record GlassMenuItem(
    string Title,
    string? Subtitle = null,
    bool Destructive = false,
    Action? OnSelect = null);

/// <summary>
/// <c>GlassDropdownMenu</c> (13 Open) — actions pour smoothly out of the button that opens them,
/// using the shared liquid stretch neck popup engine with staggered per-item reveal.
/// </summary>
public class GlassDropdownMenu : GlassButton
{
    private IReadOnlyList<GlassMenuItem> _items = new GlassMenuItem[]
    {
        new("Duplicate"),
        new("Share link"),
        new("Archive"),
        new("Delete", Destructive: true)
    };

    private GlassPopupOverlay? _activeOverlay;

    public IReadOnlyList<GlassMenuItem> Items
    {
        get => _items;
        set => _items = value ?? Array.Empty<GlassMenuItem>();
    }

    public GlassDropdownMenu()
    {
        Text = "Options";
        Icon = GlassIconType.ChevronDown;
        IconAtStart = false;
        Unloaded += OnDropdownUnloaded;
    }

    protected override void OnClicked()
    {
        base.OnClicked();
        Toggle();
    }

    private void OnDropdownUnloaded(object sender, RoutedEventArgs e)
    {
        _activeOverlay?.DismissImmediate();
        _activeOverlay = null;
    }

    public void Toggle()
    {
        if (_activeOverlay != null)
        {
            _activeOverlay.Dismiss();
            return;
        }

        if (_items.Count == 0) return;

        GlassPalette p = GlassConfig.Palette;
        var box = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Padding = new Thickness(6)
        };

        const float rowH = 42f;
        Color chromeTint = p.IsDark ? GlassColor.White : GlassColor.Black;
        Color hoverBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.11f : 0.06f);
        Color pressBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.17f : 0.11f);
        var fontFamily = new FontFamily(GlassConfig.FontFamily);
        var textBrush = new SolidColorBrush(p.Text);
        var dangerBrush = new SolidColorBrush(p.Danger);

        GlassPopupOverlay? overlayRef = null;
        for (int i = 0; i < _items.Count; i++)
        {
            GlassMenuItem item = _items[i];
            var label = new TextBlock
            {
                Text = item.Title,
                FontFamily = fontFamily,
                FontSize = 14.5,
                FontWeight = item.Destructive ? FontWeights.Bold : FontWeights.Normal,
                Foreground = item.Destructive ? dangerBrush : textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var row = new GlassPopupRow(
                baseColor: GlassColor.Transparent,
                hoverColor: hoverBg,
                pressColor: pressBg,
                cornerRadius: 14.0,
                onClick: () =>
                {
                    item.OnSelect?.Invoke();
                    overlayRef?.Dismiss();
                })
            {
                Height = rowH,
                Padding = new Thickness(14, 0, 14, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = label
            };

            box.Children.Add(row);
        }

        overlayRef = new GlassPopupOverlay(
            anchorView: this,
            opening: GlassPopupOpening.Stretch,
            panelWidthDip: 196f,
            panelHeightDip: rowH * _items.Count + 12f,
            contentView: box,
            onDismissed: () => _activeOverlay = null);

        _activeOverlay = overlayRef;
        overlayRef.Show();
    }
}
