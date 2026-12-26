using System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassPopover</c> (14 Unfold) — trigger button unfolds/morphs right in place into an anchored
/// frosted glass surface, hiding its own label while open and spelling the label back
/// letter-by-letter when closed.
/// </summary>
public class GlassPopover : GlassButton
{
    public string PopoverTitle { get; set; } = "Remind me";
    public string PopoverBody { get; set; } = "Get a gentle nudge when the next release ships.";
    public float PopoverWidthDip { get; set; } = 256f;
    public float PopoverHeightDip { get; set; } = 162f;
    public Func<Action, UIElement>? ContentBuilder { get; set; }

    private GlassPopupOverlay? _activeOverlay;

    public GlassPopover()
    {
        Text = "Remind me";
        Icon = GlassIconType.Bell;
        IconAtStart = true;
        Unloaded += OnPopoverUnloaded;
    }

    protected override void OnClicked()
    {
        base.OnClicked();
        Toggle();
    }

    private void OnPopoverUnloaded(object sender, RoutedEventArgs e)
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

        GlassPopupOverlay? overlayRef = null;
        Action dismiss = () => overlayRef?.Dismiss();
        UIElement view = ContentBuilder?.Invoke(dismiss) ?? BuildDefaultContent(dismiss);

        overlayRef = new GlassPopupOverlay(
            anchorView: this,
            opening: GlassPopupOpening.Morph,
            panelWidthDip: PopoverWidthDip,
            panelHeightDip: PopoverHeightDip,
            contentView: view,
            onDismissed: () => _activeOverlay = null);

        _activeOverlay = overlayRef;
        overlayRef.Show();
    }

    private UIElement BuildDefaultContent(Action dismiss)
    {
        GlassPalette p = GlassConfig.Palette;
        var fontFamily = new FontFamily(GlassConfig.FontFamily);

        var root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(18, 16, 18, 16)
        };

        root.Children.Add(new TextBlock
        {
            Text = PopoverTitle,
            FontFamily = fontFamily,
            FontWeight = FontWeights.Bold,
            FontSize = 15.5,
            Foreground = new SolidColorBrush(p.Text),
            TextWrapping = TextWrapping.Wrap
        });

        root.Children.Add(new TextBlock
        {
            Text = PopoverBody,
            FontFamily = fontFamily,
            FontSize = 13.5,
            Foreground = new SolidColorBrush(p.TextMuted),
            Margin = new Thickness(0, 4, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });

        Color chromeTint = p.IsDark ? GlassColor.White : GlassColor.Black;
        Color pillBase = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.14f : 0.08f);
        Color pillHover = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.20f : 0.12f);
        Color pillPress = GlassColor.WithAlpha(chromeTint, p.IsDark ? 0.26f : 0.17f);

        var pillLabel = new TextBlock
        {
            Text = "Got it",
            FontFamily = fontFamily,
            FontWeight = FontWeights.Bold,
            FontSize = 13.5,
            Foreground = new SolidColorBrush(p.Text),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var actionPill = new GlassPopupRow(
            baseColor: pillBase,
            hoverColor: pillHover,
            pressColor: pillPress,
            cornerRadius: 19.0,
            onClick: dismiss)
        {
            Height = 38.0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = pillLabel
        };

        root.Children.Add(actionPill);
        return root;
    }
}
