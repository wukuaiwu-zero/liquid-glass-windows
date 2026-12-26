using System;
using LiquidGlass.WinUI.Core;
using Xunit;

namespace LiquidGlass.Core.Tests;

public sealed class GlassSpringTests
{
    [Fact]
    public void UnderdampedSpring_OvershootsAndSettlesToTarget()
    {
        var spring = new SpringState(0f, 0f);
        float maxVal = 0f;
        int steps = 0;

        while (spring.Step(1f, GlassSprings.Press, 1f / 60f, reducedMotion: false, GlassTempo.Default) && steps < 600)
        {
            if (spring.X > maxVal) maxVal = spring.X;
            steps++;
        }

        Assert.True(maxVal > 1.05f, $"Expected underdamped Press spring to overshoot > 1.05, got {maxVal}");
        Assert.Equal(1f, spring.X);
        Assert.Equal(0f, spring.V);
        Assert.True(spring.IsSettled(1f));
        Assert.True(steps < 300, $"Expected convergence within 5s, took {steps} frames");
    }

    [Fact]
    public void CriticallyDampedSpring_ApproachesMonotonicallyWithoutOvershoot()
    {
        var spring = new SpringState(0f, 0f);
        float prev = 0f;
        int steps = 0;

        while (spring.Step(1f, GlassSprings.LightFade, 1f / 60f, reducedMotion: false, GlassTempo.Default) && steps < 600)
        {
            Assert.True(spring.X >= prev - 1e-6f, $"Expected monotonic rise: prev={prev}, cur={spring.X}");
            Assert.True(spring.X <= 1.0001f, $"Expected zero overshoot for critically damped spring, got {spring.X}");
            prev = spring.X;
            steps++;
        }

        Assert.Equal(1f, spring.X);
        Assert.Equal(0f, spring.V);
        Assert.True(steps < 200);
    }

    [Fact]
    public void OverdampedSpring_ReelSettle_MatchesExactAnalyticSolutionWithoutOvershoot()
    {
        var spring = new SpringState(0f, 0f);
        const float target = 5f;
        const float dt = 1f / 60f;
        double w = GlassSprings.ReelSettle.Omega;
        double z = GlassSprings.ReelSettle.Zeta;
        double s = w * Math.Sqrt(z * z - 1.0);
        double r1 = -z * w + s;
        double r2 = -z * w - s;
        double d0 = 0.0 - target;
        double c1 = (0.0 - r2 * d0) / (2.0 * s);
        double c2 = d0 - c1;

        float prev = 0f;
        int steps = 0;
        for (int i = 1; i <= 15; i++)
        {
            bool moving = spring.Step(target, GlassSprings.ReelSettle, dt, reducedMotion: false, GlassTempo.Default);
            double t = i * (double)dt;
            double expectedX = target + c1 * Math.Exp(r1 * t) + c2 * Math.Exp(r2 * t);
            double expectedV = c1 * r1 * Math.Exp(r1 * t) + c2 * r2 * Math.Exp(r2 * t);

            Assert.True(moving);
            Assert.InRange(spring.X, expectedX - 2e-4, expectedX + 2e-4);
            Assert.InRange(spring.V, expectedV - 2e-3, expectedV + 2e-3);
            Assert.True(spring.X >= prev);
            Assert.True(spring.X <= target);
            prev = spring.X;
            steps++;
        }

        // Strongly overdamped settles strictly slower than critically damped for same omega
        var critical = new SpringState(0f, 0f);
        var overdamped = new SpringState(0f, 0f);
        for (int i = 0; i < 10; i++)
        {
            critical.Step(1f, new SpringParams(16f, 1.0f), dt, reducedMotion: false, GlassTempo.Default);
            overdamped.Step(1f, new SpringParams(16f, 1.8f), dt, reducedMotion: false, GlassTempo.Default);
        }

        Assert.True(overdamped.X < critical.X, $"Expected overdamped ({overdamped.X}) to lag critically damped ({critical.X})");
        Assert.True(overdamped.X > 0f && overdamped.X < 1f);

        // Overdamped eventually settles cleanly to target
        while (spring.Step(target, GlassSprings.ReelSettle, dt, reducedMotion: false, GlassTempo.Default) && steps < 600)
        {
            Assert.True(spring.X <= target + 1e-5f);
            steps++;
        }

        Assert.Equal(target, spring.X);
        Assert.Equal(0f, spring.V);
    }

    [Fact]
    public void ReducedMotion_SnapsImmediatelyAndReturnsFalse()
    {
        var spring = new SpringState(0f, 12.5f);
        bool moving = spring.Step(42f, GlassSprings.Press, 1f / 60f, reducedMotion: true, GlassTempo.Default);

        Assert.False(moving);
        Assert.Equal(42f, spring.X);
        Assert.Equal(0f, spring.V);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-5f)]
    public void NonPositiveOmega_SnapsImmediatelyWithoutNaN(float omega)
    {
        var spring = new SpringState(2f, 4f);
        bool moving = spring.Step(10f, new SpringParams(omega, 0.7f), 1f / 60f, reducedMotion: false, GlassTempo.Default);

        Assert.False(moving);
        Assert.Equal(10f, spring.X);
        Assert.Equal(0f, spring.V);
        Assert.False(float.IsNaN(spring.X));
        Assert.False(float.IsNaN(spring.V));
    }

    [Fact]
    public void DtClamping_CapsLargeDtAndHandlesZeroOrNegativeDt()
    {
        var hugeDt = new SpringState(0f, 0f);
        var maxDt = new SpringState(0f, 0f);
        hugeDt.Step(1f, GlassSprings.Press, 5.0f, reducedMotion: false, GlassTempo.Default);
        maxDt.Step(1f, GlassSprings.Press, 1f / 30f, reducedMotion: false, GlassTempo.Default);

        Assert.Equal(maxDt.X, hugeDt.X);
        Assert.Equal(maxDt.V, hugeDt.V);

        var stationary = new SpringState(0f, 0f);
        Assert.True(stationary.Step(1f, GlassSprings.Press, 0f, reducedMotion: false, GlassTempo.Default));
        Assert.Equal(0f, stationary.X);
        Assert.True(stationary.Step(1f, GlassSprings.Press, -0.5f, reducedMotion: false, GlassTempo.Default));
        Assert.Equal(0f, stationary.X);

        stationary.Snap(1f);
        Assert.False(stationary.Step(1f, GlassSprings.Press, 0f, reducedMotion: false, GlassTempo.Default));
    }

    [Fact]
    public void QuickTempo_AdvancesFasterThanDefaultTempo()
    {
        var normal = new SpringState(0f, 0f);
        var quick = new SpringState(0f, 0f);
        const float dt = 1f / 60f;

        for (int i = 0; i < 6; i++)
        {
            normal.Step(1f, GlassSprings.LightFade, dt, reducedMotion: false, GlassTempo.Default);
            quick.Step(1f, GlassSprings.LightFade, dt, reducedMotion: false, GlassTempo.Quick);
        }

        Assert.True(quick.X > normal.X, $"Expected Quick ({quick.X}) > Default ({normal.X})");

        // Verify global GlassSprings.Tempo forwarding path
        GlassTempo saved = GlassSprings.Tempo;
        try
        {
            GlassSprings.Tempo = GlassTempo.Quick;
            var viaGlobal = new SpringState(0f, 0f);
            for (int i = 0; i < 6; i++)
            {
                viaGlobal.Step(1f, GlassSprings.LightFade, dt, reducedMotion: false);
            }
            Assert.Equal(quick.X, viaGlobal.X);
        }
        finally
        {
            GlassSprings.Tempo = saved;
        }
    }

    [Fact]
    public void IsSettled_ScalesToleranceWithTargetMagnitude()
    {
        var small = new SpringState(1.0002f, 0.002f);
        Assert.True(small.IsSettled(1f));

        var notSettledPos = new SpringState(1.01f, 0f);
        Assert.False(notSettledPos.IsSettled(1f));

        var notSettledVel = new SpringState(1f, 0.05f);
        Assert.False(notSettledVel.IsSettled(1f));

        // For target = 1000, tolerance scales by 1000x: |dx| < 0.5 and |v| < 5.0
        var large = new SpringState(1000.2f, 2.0f);
        Assert.True(large.IsSettled(1000f));
    }
}
