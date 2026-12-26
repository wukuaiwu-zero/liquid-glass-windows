using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassMenu</c> (15 Grow) — the button's glass grows continuously into a full contextual menu,
/// automatically choosing above or below depending on available window space.
/// </summary>
public class GlassMenu : GlassButton
{
    private IReadOnlyList<GlassMenuItem> _items = new GlassMenuItem[]
    {
        new("Copy link", "Ctrl+C"),
        new("Save preset", "Ctrl+S"),
        new("Export tokens", "JSON"),
        new("Reset defaults", Destructive: true)
    };

    private GlassPopupOverlay? _activeOverlay;

    public IReadOnlyList<GlassMenuItem> Items
    {
        get => _items;
        set => _items = value ?? Array.Empty<GlassMenuItem>();
    }

    public GlassMenu()
    {
        Text = "Menu";
        Icon = GlassIconType.More;
        IconAtStart = true;
        Unloaded += OnMenuUnloaded;
    }

    protected override void OnClicked()
    {
        base.OnClicked();
        Toggle();
    }

    private void OnMenuUnloaded(object sender, RoutedEventArgs e)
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
            Padding = new Thickness(8)
        };

        const float rowH = 46f;
        Color chromeTint = p.IsDark ? GlassColor.White : GlassColor.Black;
        Color hoverBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.11f : 0.06f);
        Color pressBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.17f : 0.11f);
        var fontFamily = new FontFamily(GlassConfig.FontFamily);
        var textBrush = new SolidColorBrush(p.Text);
        var dangerBrush = new SolidColorBrush(p.Danger);
        var mutedBrush = new SolidColorBrush(p.TextMuted);

        GlassPopupOverlay? overlayRef = null;
        for (int i = 0; i < _items.Count; i++)
        {
            GlassMenuItem item = _items[i];
            var rowGrid = new Grid
            {
                VerticalAlignment = VerticalAlignment.Stretch
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleBlock = new TextBlock
            {
                Text = item.Title,
                FontFamily = fontFamily,
                FontSize = 14.5,
                FontWeight = item.Destructive ? FontWeights.Bold : FontWeights.Normal,
                Foreground = item.Destructive ? dangerBrush : textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(titleBlock, 0);
            rowGrid.Children.Add(titleBlock);

            if (!string.IsNullOrEmpty(item.Subtitle))
            {
                var subtitleBlock = new TextBlock
                {
                    Text = item.Subtitle,
                    FontFamily = fontFamily,
                    FontSize = 12.5,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0)
                };
                Grid.SetColumn(subtitleBlock, 1);
                rowGrid.Children.Add(subtitleBlock);
            }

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
                Child = rowGrid
            };

            box.Children.Add(row);
        }

        overlayRef = new GlassPopupOverlay(
            anchorView: this,
            opening: GlassPopupOpening.Grow,
            panelWidthDip: 236f,
            panelHeightDip: rowH * _items.Count + 16f,
            contentView: box,
            onDismissed: () => _activeOverlay = null);

        _activeOverlay = overlayRef;
        overlayRef.Show();
    }
}
