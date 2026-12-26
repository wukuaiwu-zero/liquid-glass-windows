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
/// <c>GlassSelect</c> (11 Stretch) — the option list and its trigger button behave as one liquid body:
/// a metaball neck stretches between them, thins, and snaps as options reveal in staggered order.
/// </summary>
public class GlassSelect : GlassButton
{
    private IReadOnlyList<string> _options = new[]
    {
        "Standard (3\u20135 days)",
        "Express (1\u20132 days)",
        "Overnight Air",
        "Pickup"
    };

    private string _placeholder = "Choose a speed";
    private int _selectedIndex = -1;
    private GlassPopupOverlay? _activeOverlay;

    public IReadOnlyList<string> Options
    {
        get => _options;
        set
        {
            _options = value ?? Array.Empty<string>();
            if (_selectedIndex >= 0 && _selectedIndex < _options.Count)
            {
                Text = _options[_selectedIndex];
            }
            else if (_selectedIndex >= _options.Count)
            {
                _selectedIndex = -1;
                Text = _placeholder;
            }
        }
    }

    public string Placeholder
    {
        get => _placeholder;
        set
        {
            _placeholder = value ?? string.Empty;
            if (_selectedIndex < 0 || _selectedIndex >= _options.Count)
            {
                Text = _placeholder;
            }
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            _selectedIndex = value;
            Text = (value >= 0 && value < _options.Count) ? _options[value] : _placeholder;
        }
    }

    public Action<int, string>? OnOptionSelected { get; set; }

    public GlassSelect()
    {
        Text = _placeholder;
        Icon = GlassIconType.ChevronDown;
        IconAtStart = false;
        ButtonSize = GlassButtonSize.Md;
        Unloaded += OnSelectUnloaded;
    }

    protected override void OnClicked()
    {
        base.OnClicked();
        OpenDropdown();
    }

    private void OnSelectUnloaded(object sender, RoutedEventArgs e)
    {
        _activeOverlay?.DismissImmediate();
        _activeOverlay = null;
    }

    public void Toggle() => OpenDropdown();

    private void OpenDropdown()
    {
        if (_activeOverlay != null)
        {
            _activeOverlay.Dismiss();
            return;
        }

        if (_options.Count == 0) return;

        GlassPalette p = GlassConfig.Palette;
        var list = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Padding = new Thickness(6)
        };

        const float itemH = 42f;
        float totalH = itemH * _options.Count + 12f;
        float totalW = Math.Max((float)ActualWidth, 224f);

        Color chromeTint = p.IsDark ? GlassColor.White : GlassColor.Black;
        Color selectedBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.10f : 0.06f);
        Color hoverBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.12f : 0.07f);
        Color pressBg = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.18f : 0.11f);
        var fontFamily = new FontFamily(GlassConfig.FontFamily);
        var textBrush = new SolidColorBrush(p.Text);
        var accentBrush = new SolidColorBrush(p.Accent);

        GlassPopupOverlay? overlayRef = null;
        for (int i = 0; i < _options.Count; i++)
        {
            int index = i;
            string opt = _options[i];
            bool selected = index == _selectedIndex;

            var label = new TextBlock
            {
                Text = selected ? $"\u2713   {opt}" : opt,
                FontFamily = fontFamily,
                FontSize = 14.5,
                FontWeight = selected ? FontWeights.Bold : FontWeights.Normal,
                Foreground = selected ? accentBrush : textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var row = new GlassPopupRow(
                baseColor: selected ? selectedBg : GlassColor.Transparent,
                hoverColor: hoverBg,
                pressColor: pressBg,
                cornerRadius: 14.0,
                onClick: () =>
                {
                    SelectedIndex = index;
                    OnOptionSelected?.Invoke(index, opt);
                    overlayRef?.Dismiss();
                })
            {
                Height = itemH,
                Padding = new Thickness(14, 0, 14, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = label
            };

            list.Children.Add(row);
        }

        overlayRef = new GlassPopupOverlay(
            anchorView: this,
            opening: GlassPopupOpening.Stretch,
            panelWidthDip: totalW,
            panelHeightDip: totalH,
            contentView: list,
            onDismissed: () => _activeOverlay = null);

        _activeOverlay = overlayRef;
        overlayRef.Show();
    }
}
