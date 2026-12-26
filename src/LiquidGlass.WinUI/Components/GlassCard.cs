using LiquidGlass.WinUI.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using Windows.UI;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassCard</c> (07 Hold) — holds arbitrary WinUI child content on a frosted, clear, hybrid,
/// or liquid glass slab (<c>28dip</c> squircle corners per <c>glass-card.tsx</c>) whose rounded
/// rim refracts whatever sits or scrolls behind it.
/// </summary>
[ContentProperty(Name = nameof(InnerContent))]
public class GlassCard : GlassSurfaceView
{
    public GlassCard()
    {
        CornerRadiusDip = 28f;
        GlassSurface = GlassSurface.Frosted;
        GlassMaterial = GlassMaterial.Clear;
        ShadowOffsetDip = 8f;
        ShadowSoftDip = 12f;
        ShadowOpacity = 0.06f;
        ContentPadding = new Thickness(20);
    }

    public void SetTint(Color color, float mix = 0.25f)
    {
        GlassTintColor = color;
        GlassTintMix = mix;
        GlassMaterial = mix >= 0.45f ? GlassMaterial.Tinted : GlassMaterial.Clear;
    }

    public void SetClearGlass()
    {
        GlassSurface = GlassSurface.Clear;
        GlassMaterial = GlassMaterial.Clear;
        GlassTintColor = GlassColor.Transparent;
        GlassTintMix = 0f;
    }
}
