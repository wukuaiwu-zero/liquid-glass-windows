namespace LiquidGlass.WinUI;

/// <summary>
/// Liquid Glass WinUI — complete native C# + WinUI 3 + Win2D + HLSL port of all 22 Liquid Glass UI
/// components plus rolling counter and text swap helpers, powered by Direct2D HLSL <c>PixelShaderEffect</c>
/// (with build-time FXC bytecode, runtime D3DCompile fallback, and automatic Win2D GPU vector fallback).
///
/// Component index (1:1 parity with liquid-glass-android &amp; https://liquidglass.onemorethink.dev/docs):
/// 01. Press    — <see cref="Components.GlassButton"/>
/// 02. Merge    — <see cref="Components.GlassActionButton"/>
/// 03. Travel   — <see cref="Components.GlassTabs"/>
/// 04. Navigate — <see cref="Components.GlassTabBar"/>
/// 05. Flow     — <see cref="Components.GlassBadge"/>
/// 06. Drag     — <see cref="Components.GlassSlideToConfirm"/>
/// 07. Hold     — <see cref="Components.GlassCard"/>
/// 08. Slide    — <see cref="Components.GlassSlider"/>
/// 09. Flip     — <see cref="Components.GlassSwitch"/>
/// 10. Tick     — <see cref="Components.GlassCheckbox"/>
/// 11. Stretch  — <see cref="Components.GlassSelect"/>
/// 12. Share    — <see cref="Components.GlassButtonGroup"/>
/// 13. Open     — <see cref="Components.GlassDropdownMenu"/>
/// 14. Unfold   — <see cref="Components.GlassPopover"/>
/// 15. Grow     — <see cref="Components.GlassMenu"/>
/// 16. Find     — <see cref="Components.GlassSearch"/>
/// 17. Type     — <see cref="Components.GlassInput"/>
/// 18. Rise     — <see cref="Components.GlassDialog"/>
/// 19. Expand   — <see cref="Components.GlassAccordion"/>
/// 20. Arrive   — <see cref="Components.GlassToaster"/>
/// 21. Spin     — <see cref="Components.GlassDateReel"/>
/// 22. Turn     — <see cref="Components.GlassSweep"/>
///
/// Core utilities:
/// - <see cref="Core.GlassBackdropLayout"/>
/// - <see cref="Core.GlassSurfaceView"/>
/// - <see cref="Core.GlassCounter"/>
/// - <see cref="Core.GlassSwapText"/>
/// - <see cref="Core.GlassConfig"/>
/// </summary>
public static class LiquidGlassLibrary
{
    public const string Version = "1.0.2";
}
