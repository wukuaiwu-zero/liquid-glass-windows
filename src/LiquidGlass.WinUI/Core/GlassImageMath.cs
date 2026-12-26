using System;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Pure, platform-independent image downsampling and gamma-weighted separable box blur utilities
/// shared by <c>GlassBackdropLayout</c> (WinUI 3) and cross-platform unit tests.
/// </summary>
public static class GlassImageMath
{
    // Precomputed 12-bit gamma LUTs matching FROSTED.light.gamma = 1.4 and FROSTED.dark.gamma = 0.8
    public static readonly int[] LightToGamma = BuildToGammaLut(1.4);
    public static readonly int[] LightFromGamma = BuildFromGammaLut(1.4);
    public static readonly int[] DarkToGamma = BuildToGammaLut(0.8);
    public static readonly int[] DarkFromGamma = BuildFromGammaLut(0.8);

    public static int[] BuildToGammaLut(double gamma)
    {
        var lut = new int[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = Math.Clamp((int)(Math.Pow(i / 255.0, gamma) * 4095.0 + 0.5), 0, 4095);
        }

        return lut;
    }

    public static int[] BuildFromGammaLut(double gamma)
    {
        var lut = new int[4096];
        double invGamma = 1.0 / gamma;
        for (int j = 0; j < 4096; j++)
        {
            lut[j] = Math.Clamp((int)(Math.Pow(j / 4095.0, invGamma) * 255.0 + 0.5), 0, 255);
        }

        return lut;
    }

    /// <summary>
    /// Bilinearly downsamples premultiplied BGRA8 <paramref name="sharpBgra"/> into <paramref name="dst"/>
    /// while compositing transparent regions over the fallback surface RGB color.
    /// </summary>
    public static void DownsampleAndComposite(
        byte[] sharpBgra,
        int bw,
        int bh,
        byte[] dst,
        int fw,
        int fh,
        byte surfB,
        byte surfG,
        byte surfR)
    {
        if (bw <= 0 || bh <= 0 || fw <= 0 || fh <= 0)
        {
            return;
        }

        float scaleX = (float)bw / fw;
        float scaleY = (float)bh / fh;
        int maxSx = bw - 1;
        int maxSy = bh - 1;

        for (int y = 0; y < fh; y++)
        {
            float fy = (y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, maxSy);
            int y1 = Math.Min(y0 + 1, maxSy);
            float wy = Math.Clamp(fy - y0, 0f, 1f);
            float iwy = 1f - wy;
            int row0 = y0 * bw;
            int row1 = y1 * bw;
            int dstRow = y * fw;

            for (int x = 0; x < fw; x++)
            {
                float fx = (x + 0.5f) * scaleX - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, maxSx);
                int x1 = Math.Min(x0 + 1, maxSx);
                float wx = Math.Clamp(fx - x0, 0f, 1f);
                float iwx = 1f - wx;

                float w00 = iwx * iwy;
                float w10 = wx * iwy;
                float w01 = iwx * wy;
                float w11 = wx * wy;

                int o00 = (row0 + x0) * 4;
                int o10 = (row0 + x1) * 4;
                int o01 = (row1 + x0) * 4;
                int o11 = (row1 + x1) * 4;

                float b = sharpBgra[o00 + 0] * w00 + sharpBgra[o10 + 0] * w10 + sharpBgra[o01 + 0] * w01 + sharpBgra[o11 + 0] * w11;
                float g = sharpBgra[o00 + 1] * w00 + sharpBgra[o10 + 1] * w10 + sharpBgra[o01 + 1] * w01 + sharpBgra[o11 + 1] * w11;
                float r = sharpBgra[o00 + 2] * w00 + sharpBgra[o10 + 2] * w10 + sharpBgra[o01 + 2] * w01 + sharpBgra[o11 + 2] * w11;
                float a = sharpBgra[o00 + 3] * w00 + sharpBgra[o10 + 3] * w10 + sharpBgra[o01 + 3] * w01 + sharpBgra[o11 + 3] * w11;

                float invA = Math.Clamp(1f - a * (1f / 255f), 0f, 1f);
                int outOff = (dstRow + x) * 4;
                dst[outOff + 0] = (byte)Math.Clamp((int)(b + surfB * invA + 0.5f), 0, 255);
                dst[outOff + 1] = (byte)Math.Clamp((int)(g + surfG * invA + 0.5f), 0, 255);
                dst[outOff + 2] = (byte)Math.Clamp((int)(r + surfR * invA + 0.5f), 0, 255);
                dst[outOff + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Exact O(W*H) 3-pass separable box blur ported 1:1 from <c>GlassBackdrop.kt</c>:
    /// <list type="bullet">
    ///   <item>Exact <c>FROSTED</c> gamma weighting (<c>gamma = 1.4</c> light / <c>0.8</c> dark)</item>
    ///   <item>12-bit intermediate precision (<c>0..4095</c>) with half-up reciprocal multiply rounding</item>
    ///   <item>Operates directly on BGRA8 byte buffer (<c>[B, G, R, A]</c>)</item>
    /// </list>
    /// </summary>
    public static void FastGammaBoxBlur(
        byte[] bgra,
        int w,
        int h,
        int radius,
        int passes,
        bool isDark,
        int[] rA,
        int[] gA,
        int[] bA,
        int[] rB,
        int[] gB,
        int[] bB,
        bool forceClampedFallback = false)
    {
        int count = w * h;
        if (w <= 2 || h <= 2 || radius <= 0 || passes <= 0)
        {
            return;
        }

        int[] toLut = isDark ? DarkToGamma : LightToGamma;
        int[] fromLut = isDark ? DarkFromGamma : LightFromGamma;

        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            bA[i] = toLut[bgra[o + 0]];
            gA[i] = toLut[bgra[o + 1]];
            rA[i] = toLut[bgra[o + 2]];
        }

        int div = radius * 2 + 1;
        int halfDiv = div >> 1;
        ulong invMul = ((1UL << 24) + (ulong)div - 1UL) / (ulong)div;
        int wm1 = w - 1;
        int hm1 = h - 1;
        bool branchlessH = !forceClampedFallback && w > radius * 2 + 2;
        bool branchlessV = !forceClampedFallback && h > radius * 2 + 2;

        for (int pass = 0; pass < passes; pass++)
        {
            // Horizontal pass: A -> B
            if (branchlessH)
            {
                int rEnd = radius;
                int midEnd = wm1 - radius;
                for (int y = 0; y < h; y++)
                {
                    int rowOff = y * w;
                    int firstR = rA[rowOff];
                    int firstG = gA[rowOff];
                    int firstB = bA[rowOff];
                    int rSum = firstR * (radius + 1);
                    int gSum = firstG * (radius + 1);
                    int bSum = firstB * (radius + 1);
                    for (int i = 1; i <= radius; i++)
                    {
                        int idx = rowOff + i;
                        rSum += rA[idx];
                        gSum += gA[idx];
                        bSum += bA[idx];
                    }

                    for (int x = 0; x <= rEnd; x++)
                    {
                        int dstIdx = rowOff + x;
                        rB[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gB[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bB[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        int inIdx = rowOff + x + radius + 1;
                        rSum += rA[inIdx] - firstR;
                        gSum += gA[inIdx] - firstG;
                        bSum += bA[inIdx] - firstB;
                    }

                    for (int x = rEnd + 1; x < midEnd; x++)
                    {
                        int dstIdx = rowOff + x;
                        rB[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gB[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bB[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        int outIdx = dstIdx - radius;
                        int inIdx = dstIdx + radius + 1;
                        rSum += rA[inIdx] - rA[outIdx];
                        gSum += gA[inIdx] - gA[outIdx];
                        bSum += bA[inIdx] - bA[outIdx];
                    }

                    int lastIdx = rowOff + wm1;
                    int lastR = rA[lastIdx];
                    int lastG = gA[lastIdx];
                    int lastB = bA[lastIdx];
                    for (int x = midEnd; x < w; x++)
                    {
                        int dstIdx = rowOff + x;
                        rB[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gB[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bB[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        int outIdx = dstIdx - radius;
                        rSum += lastR - rA[outIdx];
                        gSum += lastG - gA[outIdx];
                        bSum += lastB - bA[outIdx];
                    }
                }
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int rowOff = y * w;
                    int rSum = 0;
                    int gSum = 0;
                    int bSum = 0;
                    for (int i = -radius; i <= radius; i++)
                    {
                        int idx = rowOff + Math.Clamp(i, 0, wm1);
                        rSum += rA[idx];
                        gSum += gA[idx];
                        bSum += bA[idx];
                    }

                    for (int x = 0; x < w; x++)
                    {
                        int dstIdx = rowOff + x;
                        rB[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gB[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bB[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        int outIdx = rowOff + Math.Clamp(x - radius, 0, wm1);
                        int inIdx = rowOff + Math.Clamp(x + radius + 1, 0, wm1);
                        rSum += rA[inIdx] - rA[outIdx];
                        gSum += gA[inIdx] - gA[outIdx];
                        bSum += bA[inIdx] - bA[outIdx];
                    }
                }
            }

            // Vertical pass: B -> A
            if (branchlessV)
            {
                int rEnd = radius;
                int midEnd = hm1 - radius;
                int radW = radius * w;
                int rad1W = (radius + 1) * w;
                int lastRowOff = hm1 * w;
                for (int x = 0; x < w; x++)
                {
                    int firstR = rB[x];
                    int firstG = gB[x];
                    int firstB = bB[x];
                    int rSum = firstR * (radius + 1);
                    int gSum = firstG * (radius + 1);
                    int bSum = firstB * (radius + 1);
                    int idx = x + w;
                    for (int i = 1; i <= radius; i++)
                    {
                        rSum += rB[idx];
                        gSum += gB[idx];
                        bSum += bB[idx];
                        idx += w;
                    }

                    int dstIdx = x;
                    int inIdx = x + rad1W;
                    for (int y = 0; y <= rEnd; y++)
                    {
                        rA[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gA[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bA[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        rSum += rB[inIdx] - firstR;
                        gSum += gB[inIdx] - firstG;
                        bSum += bB[inIdx] - firstB;
                        dstIdx += w;
                        inIdx += w;
                    }

                    int outIdx = dstIdx - radW;
                    for (int y = rEnd + 1; y < midEnd; y++)
                    {
                        rA[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gA[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bA[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        rSum += rB[inIdx] - rB[outIdx];
                        gSum += gB[inIdx] - gB[outIdx];
                        bSum += bB[inIdx] - bB[outIdx];
                        dstIdx += w;
                        inIdx += w;
                        outIdx += w;
                    }

                    int lastIdx = lastRowOff + x;
                    int lastR = rB[lastIdx];
                    int lastG = gB[lastIdx];
                    int lastB = bB[lastIdx];
                    for (int y = midEnd; y < h; y++)
                    {
                        rA[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gA[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bA[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        rSum += lastR - rB[outIdx];
                        gSum += lastG - gB[outIdx];
                        bSum += lastB - bB[outIdx];
                        dstIdx += w;
                        outIdx += w;
                    }
                }
            }
            else
            {
                for (int x = 0; x < w; x++)
                {
                    int rSum = 0;
                    int gSum = 0;
                    int bSum = 0;
                    for (int i = -radius; i <= radius; i++)
                    {
                        int idx = Math.Clamp(i, 0, hm1) * w + x;
                        rSum += rB[idx];
                        gSum += gB[idx];
                        bSum += bB[idx];
                    }

                    for (int y = 0; y < h; y++)
                    {
                        int dstIdx = y * w + x;
                        rA[dstIdx] = (int)(((ulong)(rSum + halfDiv) * invMul) >> 24);
                        gA[dstIdx] = (int)(((ulong)(gSum + halfDiv) * invMul) >> 24);
                        bA[dstIdx] = (int)(((ulong)(bSum + halfDiv) * invMul) >> 24);
                        int outIdx = Math.Clamp(y - radius, 0, hm1) * w + x;
                        int inIdx = Math.Clamp(y + radius + 1, 0, hm1) * w + x;
                        rSum += rB[inIdx] - rB[outIdx];
                        gSum += gB[inIdx] - gB[outIdx];
                        bSum += bB[inIdx] - bB[outIdx];
                    }
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            bgra[o + 0] = (byte)fromLut[Math.Clamp(bA[i], 0, 4095)];
            bgra[o + 1] = (byte)fromLut[Math.Clamp(gA[i], 0, 4095)];
            bgra[o + 2] = (byte)fromLut[Math.Clamp(rA[i], 0, 4095)];
            bgra[o + 3] = 255;
        }
    }
}
