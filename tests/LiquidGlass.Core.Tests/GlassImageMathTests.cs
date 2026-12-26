using System;
using LiquidGlass.WinUI.Core;
using Xunit;

namespace LiquidGlass.Core.Tests;

public sealed class GlassImageMathTests
{
    [Theory]
    [InlineData(1.4)]
    [InlineData(0.8)]
    public void GammaLuts_AreMonotonicBoundedAndRoundTripWithinOneLsb(double gamma)
    {
        int[] toLut = GlassImageMath.BuildToGammaLut(gamma);
        int[] fromLut = GlassImageMath.BuildFromGammaLut(gamma);

        Assert.Equal(256, toLut.Length);
        Assert.Equal(4096, fromLut.Length);
        Assert.Equal(0, toLut[0]);
        Assert.Equal(4095, toLut[255]);
        Assert.Equal(0, fromLut[0]);
        Assert.Equal(255, fromLut[4095]);

        for (int i = 1; i < toLut.Length; i++)
        {
            Assert.True(toLut[i] >= toLut[i - 1], $"toLut not monotonic at {i}");
        }

        for (int j = 1; j < fromLut.Length; j++)
        {
            Assert.True(fromLut[j] >= fromLut[j - 1], $"fromLut not monotonic at {j}");
        }

        for (int i = 0; i < 256; i++)
        {
            int roundTripped = fromLut[toLut[i]];
            Assert.InRange(roundTripped, i - 1, i + 1);
        }
    }

    [Fact]
    public void DownsampleAndComposite_CompositesTransparentAlphaOverSurfaceColor()
    {
        const int bw = 8, bh = 8, fw = 4, fh = 4;
        var src = new byte[bw * bh * 4]; // all zeros (transparent)
        var dst = new byte[fw * fh * 4];

        GlassImageMath.DownsampleAndComposite(src, bw, bh, dst, fw, fh, surfB: 0x30, surfG: 0x60, surfR: 0x90);

        for (int i = 0; i < fw * fh; i++)
        {
            Assert.Equal(0x30, dst[i * 4 + 0]);
            Assert.Equal(0x60, dst[i * 4 + 1]);
            Assert.Equal(0x90, dst[i * 4 + 2]);
            Assert.Equal(255, dst[i * 4 + 3]);
        }
    }

    [Fact]
    public void DownsampleAndComposite_BlendsPremultipliedHalfAlphaOverSurface()
    {
        const int bw = 4, bh = 4, fw = 2, fh = 2;
        var src = new byte[bw * bh * 4];
        // Premultiplied (R=100, G=50, B=20, A=128) over surface (R=200, G=100, B=40)
        for (int i = 0; i < bw * bh; i++)
        {
            src[i * 4 + 0] = 20;
            src[i * 4 + 1] = 50;
            src[i * 4 + 2] = 100;
            src[i * 4 + 3] = 128;
        }

        var dst = new byte[fw * fh * 4];
        GlassImageMath.DownsampleAndComposite(src, bw, bh, dst, fw, fh, surfB: 40, surfG: 100, surfR: 200);

        float invA = 1f - 128f / 255f;
        byte expB = (byte)(20 + 40 * invA + 0.5f);
        byte expG = (byte)(50 + 100 * invA + 0.5f);
        byte expR = (byte)(100 + 200 * invA + 0.5f);

        for (int i = 0; i < fw * fh; i++)
        {
            Assert.InRange(dst[i * 4 + 0], expB - 1, expB + 1);
            Assert.InRange(dst[i * 4 + 1], expG - 1, expG + 1);
            Assert.InRange(dst[i * 4 + 2], expR - 1, expR + 1);
            Assert.Equal(255, dst[i * 4 + 3]);
        }
    }

    [Theory]
    [InlineData(32, 24, 1, 3, false)]
    [InlineData(32, 24, 3, 3, true)]
    [InlineData(41, 29, 5, 3, false)]
    [InlineData(41, 29, 7, 3, true)]
    [InlineData(19, 17, 4, 2, false)]
    public void FastGammaBoxBlur_FastPathEqualsClampedFallbackBitForBit(
        int w, int h, int radius, int passes, bool isDark)
    {
        var rng = new Random(w * 997 + h * 31 + radius * 7 + (isDark ? 1 : 0));
        var original = new byte[w * h * 4];
        rng.NextBytes(original);
        for (int i = 0; i < w * h; i++)
        {
            original[i * 4 + 3] = 255;
        }

        var fastBuf = (byte[])original.Clone();
        var fallbackBuf = (byte[])original.Clone();

        int n = w * h;
        int[] rA = new int[n], gA = new int[n], bA = new int[n];
        int[] rB = new int[n], gB = new int[n], bB = new int[n];

        GlassImageMath.FastGammaBoxBlur(fastBuf, w, h, radius, passes, isDark, rA, gA, bA, rB, gB, bB, forceClampedFallback: false);
        GlassImageMath.FastGammaBoxBlur(fallbackBuf, w, h, radius, passes, isDark, rA, gA, bA, rB, gB, bB, forceClampedFallback: true);

        Assert.Equal(fallbackBuf, fastBuf);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FastGammaBoxBlur_PreservesConstantDcColor(bool isDark)
    {
        const int w = 24, h = 20, n = w * h;
        var buf = new byte[n * 4];
        for (int i = 0; i < n; i++)
        {
            buf[i * 4 + 0] = 73;
            buf[i * 4 + 1] = 148;
            buf[i * 4 + 2] = 211;
            buf[i * 4 + 3] = 255;
        }

        int[] rA = new int[n], gA = new int[n], bA = new int[n];
        int[] rB = new int[n], gB = new int[n], bB = new int[n];
        GlassImageMath.FastGammaBoxBlur(buf, w, h, radius: 4, passes: 3, isDark, rA, gA, bA, rB, gB, bB);

        for (int i = 0; i < n; i++)
        {
            Assert.InRange(buf[i * 4 + 0], 72, 74);
            Assert.InRange(buf[i * 4 + 1], 147, 149);
            Assert.InRange(buf[i * 4 + 2], 210, 212);
            Assert.Equal(255, buf[i * 4 + 3]);
        }
    }

    [Theory]
    [InlineData(1, 1, 3)]
    [InlineData(2, 2, 3)]
    [InlineData(3, 3, 5)]
    [InlineData(5, 4, 6)]
    [InlineData(10, 10, 0)]
    public void FastGammaBoxBlur_HandlesEdgeDimensionsSafely(int w, int h, int radius)
    {
        int n = w * h;
        var buf = new byte[n * 4];
        for (int i = 0; i < n; i++)
        {
            buf[i * 4 + 0] = (byte)(i * 23);
            buf[i * 4 + 1] = (byte)(i * 47);
            buf[i * 4 + 2] = (byte)(i * 71);
            buf[i * 4 + 3] = 255;
        }

        int[] rA = new int[n], gA = new int[n], bA = new int[n];
        int[] rB = new int[n], gB = new int[n], bB = new int[n];

        GlassImageMath.FastGammaBoxBlur(buf, w, h, radius, passes: 3, isDark: false, rA, gA, bA, rB, gB, bB);

        for (int i = 0; i < n; i++)
        {
            Assert.Equal(255, buf[i * 4 + 3]);
        }
    }

    [Fact]
    public void FastGammaBoxBlur_SmoothsImpulsePeak()
    {
        const int w = 21, h = 21, n = w * h;
        var buf = new byte[n * 4];
        for (int i = 0; i < n; i++) buf[i * 4 + 3] = 255;

        int center = (h / 2) * w + (w / 2);
        buf[center * 4 + 0] = 255;
        buf[center * 4 + 1] = 255;
        buf[center * 4 + 2] = 255;

        int[] rA = new int[n], gA = new int[n], bA = new int[n];
        int[] rB = new int[n], gB = new int[n], bB = new int[n];

        GlassImageMath.FastGammaBoxBlur(buf, w, h, radius: 2, passes: 3, isDark: false, rA, gA, bA, rB, gB, bB);

        // Peak at center drops sharply while immediate neighbor gains energy
        int neighbor = (h / 2) * w + (w / 2 + 1);
        Assert.True(buf[center * 4 + 2] < 200, $"Expected blurred center peak < 200, got {buf[center * 4 + 2]}");
        Assert.True(buf[neighbor * 4 + 2] > 0, "Expected impulse energy to spread to neighbor");
        Assert.True(buf[center * 4 + 2] >= buf[neighbor * 4 + 2], "Center should remain >= neighbor");
    }
}
