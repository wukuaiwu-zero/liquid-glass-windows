using System;
using LiquidGlass.WinUI.Core;
using Xunit;

namespace LiquidGlass.Core.Tests;

public sealed class GlassMathTests
{
    [Fact]
    public void Clamp_And_Lerp_WorkCorrectly()
    {
        Assert.Equal(0f, GlassMath.Clamp(-5f, 0f, 10f));
        Assert.Equal(5f, GlassMath.Clamp(5f, 0f, 10f));
        Assert.Equal(10f, GlassMath.Clamp(15f, 0f, 10f));

        Assert.Equal(10f, GlassMath.Lerp(10f, 20f, 0f));
        Assert.Equal(15f, GlassMath.Lerp(10f, 20f, 0.5f));
        Assert.Equal(20f, GlassMath.Lerp(10f, 20f, 1f));
        Assert.Equal(30f, GlassMath.Lerp(10f, 20f, 2f));
    }

    [Fact]
    public void SmoothStep_HandlesBoundsMidpointMonotonicityAndDegenerateEdges()
    {
        Assert.Equal(0f, GlassMath.SmoothStep(2f, 6f, 1f));
        Assert.Equal(0f, GlassMath.SmoothStep(2f, 6f, 2f));
        Assert.Equal(0.5f, GlassMath.SmoothStep(2f, 6f, 4f), precision: 5);
        Assert.Equal(1f, GlassMath.SmoothStep(2f, 6f, 6f));
        Assert.Equal(1f, GlassMath.SmoothStep(2f, 6f, 9f));

        float prev = 0f;
        for (int i = 0; i <= 100; i++)
        {
            float v = GlassMath.SmoothStep(0f, 1f, i / 100f);
            Assert.True(v >= prev);
            prev = v;
        }

        // Degenerate edge0 == edge1
        Assert.Equal(0f, GlassMath.SmoothStep(3f, 3f, 2.9f));
        Assert.Equal(1f, GlassMath.SmoothStep(3f, 3f, 3.0f));
        Assert.Equal(1f, GlassMath.SmoothStep(3f, 3f, 3.1f));
    }

    [Fact]
    public void RubberBand_IsSymmetricBoundedAndHandlesNonPositiveDimension()
    {
        Assert.Equal(0f, GlassMath.RubberBand(0f, 100f));
        Assert.Equal(0f, GlassMath.RubberBand(50f, 0f));
        Assert.Equal(0f, GlassMath.RubberBand(50f, -10f));

        float pos = GlassMath.RubberBand(80f, 100f);
        float neg = GlassMath.RubberBand(-80f, 100f);
        Assert.Equal(-pos, neg, precision: 5);
        Assert.True(pos > 0f && pos < 80f);

        float extreme = GlassMath.RubberBand(100000f, 100f);
        Assert.True(extreme > 99f && extreme < 100f);
    }

    [Fact]
    public void Smin_SmoothlyBlendsWithinRadiusAndReducesToMinOutside()
    {
        // Zero / tiny smoothing radius collapses to hard minimum
        Assert.Equal(2f, GlassMath.Smin(2f, 5f, 0f));
        Assert.Equal(2f, GlassMath.Smin(5f, 2f, 0.00005f));

        // Equal values dip smoothly below min by k / 4
        float eq = GlassMath.Smin(4f, 4f, 8f);
        Assert.Equal(2f, eq, precision: 5);

        // Symmetry
        Assert.Equal(GlassMath.Smin(3f, 7f, 10f), GlassMath.Smin(7f, 3f, 10f), precision: 5);

        // Far apart (|a - b| >= k): equals hard min
        Assert.Equal(1f, GlassMath.Smin(1f, 20f, 5f), precision: 5);
    }

    [Fact]
    public void SdRoundedBox_ComputesExactSignedDistances()
    {
        // Box 20x10 (half 10x5), radius 2
        Assert.Equal(-5f, GlassMath.SdRoundedBox(0f, 0f, 10f, 5f, 2f), precision: 5);
        Assert.Equal(0f, GlassMath.SdRoundedBox(10f, 0f, 10f, 5f, 2f), precision: 5);
        Assert.Equal(0f, GlassMath.SdRoundedBox(0f, 5f, 10f, 5f, 2f), precision: 5);
        Assert.Equal(3f, GlassMath.SdRoundedBox(13f, 0f, 10f, 5f, 2f), precision: 5);

        // Corner point (10, 5) sits outside the rounded corner of radius 2 by (sqrt(2) - 1) * 2
        float cornerExpected = (MathF.Sqrt(2f) - 1f) * 2f;
        Assert.Equal(cornerExpected, GlassMath.SdRoundedBox(10f, 5f, 10f, 5f, 2f), precision: 5);

        // Oversized corner radius is clamped to min(hx, hy) -> capsule / circle
        Assert.Equal(GlassMath.SdRoundedBox(8f, 4f, 10f, 5f, 5f), GlassMath.SdRoundedBox(8f, 4f, 10f, 5f, 999f), precision: 5);
    }
}
