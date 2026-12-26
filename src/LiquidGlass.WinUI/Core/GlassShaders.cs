using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Graphics.Canvas.Effects;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// 3-tier HLSL shader loader for Liquid Glass WinUI:
/// <list type="number">
///   <item>Precompiled <c>fxc.exe</c> bytecode embedded during Windows SDK build (<c>Shaders/*.bin</c>).</item>
///   <item>Zero-setup runtime HLSL compilation via <c>d3dcompiler_47.dll</c> (<c>D3DCompile</c>, <c>ps_4_0</c>).</item>
///   <item>Automatic fallback to Win2D vector/blur glass rendering if shader creation fails.</item>
/// </list>
/// </summary>
public static class GlassShaders
{
    private const string ResourcePrefix = "LiquidGlass.WinUI.Shaders.";

    private static readonly object s_lock = new();
    private static byte[]? s_lensBytes;
    private static byte[]? s_metaballBytes;
    private static byte[]? s_waveSweepBytes;
    private static bool s_lensAttempted;
    private static bool s_metaballAttempted;
    private static bool s_waveAttempted;
    private static bool s_lensEffectFailed;
    private static bool s_metaballEffectFailed;
    private static bool s_waveEffectFailed;

    public static bool IsHlslAvailable => !Volatile.Read(ref s_lensEffectFailed) && GetLensBytecode() != null;

    public static byte[]? GetLensBytecode() => LoadOrCompile("GlassLens", ref s_lensBytes, ref s_lensAttempted, ref s_lensEffectFailed);

    public static byte[]? GetMetaballBytecode() => LoadOrCompile("GlassMetaball", ref s_metaballBytes, ref s_metaballAttempted, ref s_metaballEffectFailed);

    public static byte[]? GetWaveSweepBytecode() => LoadOrCompile("GlassWaveSweep", ref s_waveSweepBytes, ref s_waveAttempted, ref s_waveEffectFailed);

    public static PixelShaderEffect? CreateLensEffect() =>
        CreateEffect("GlassLens", GetLensBytecode(), ref s_lensBytes, ref s_lensEffectFailed);

    public static PixelShaderEffect? CreateMetaballEffect() =>
        CreateEffect("GlassMetaball", GetMetaballBytecode(), ref s_metaballBytes, ref s_metaballEffectFailed);

    public static PixelShaderEffect? CreateWaveSweepEffect() =>
        CreateEffect("GlassWaveSweep", GetWaveSweepBytecode(), ref s_waveSweepBytes, ref s_waveEffectFailed);

    private static PixelShaderEffect? CreateEffect(
        string shaderName,
        byte[]? bytecode,
        ref byte[]? cache,
        ref bool failed)
    {
        if (Volatile.Read(ref failed) || bytecode == null || bytecode.Length == 0)
        {
            return null;
        }

        try
        {
            return new PixelShaderEffect(bytecode);
        }
        catch (Exception ex)
        {
            lock (s_lock)
            {
                Volatile.Write(ref failed, true);
                cache = null;
            }

            System.Diagnostics.Debug.WriteLine($"[LiquidGlass.WinUI] PixelShaderEffect creation failed ({shaderName}): {ex.Message}");
            return null;
        }
    }

    private static byte[]? LoadOrCompile(
        string shaderName,
        ref byte[]? cache,
        ref bool attempted,
        ref bool failed)
    {
        if (Volatile.Read(ref failed)) return null;
        if (Volatile.Read(ref attempted)) return Volatile.Read(ref cache);

        lock (s_lock)
        {
            if (failed) return null;
            if (attempted) return cache;
            attempted = true;

            var asm = typeof(GlassShaders).Assembly;

            // Tier 1: Precompiled FXC .bin embedded resource
            byte[]? precompiled = ReadEmbeddedBytes(asm, ResourcePrefix + shaderName + ".bin");
            if (precompiled != null && precompiled.Length > 0)
            {
                cache = precompiled;
                return cache;
            }

            // Tier 2: Compile embedded .hlsl source at runtime with d3dcompiler_47.dll (ships on all Win10/11)
            byte[]? hlslBytes = ReadEmbeddedBytes(asm, ResourcePrefix + shaderName + ".hlsl");
            if (hlslBytes != null && hlslBytes.Length > 0)
            {
                cache = TryRuntimeCompileHlsl(hlslBytes, shaderName + ".hlsl");
            }

            return cache;
        }
    }

    private static byte[]? ReadEmbeddedBytes(Assembly asm, string logicalName)
    {
        try
        {
            using Stream? stream = asm.GetManifestResourceStream(logicalName);
            if (stream == null) return null;
            using var ms = new MemoryStream((int)stream.Length);
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryRuntimeCompileHlsl(byte[] sourceUtf8, string sourceName)
    {
        ID3DBlob? codeBlob = null;
        ID3DBlob? errorBlob = null;
        try
        {
            // D3DCOMPILE_OPTIMIZATION_LEVEL1 = 0u (avoids multi-second first-draw UI freeze of LEVEL3 when .bin is absent)
            const uint flags1 = 0u;
            int hr = D3DCompile(
                sourceUtf8,
                (nuint)sourceUtf8.Length,
                sourceName,
                IntPtr.Zero,
                IntPtr.Zero,
                "main",
                "ps_4_0",
                flags1,
                0,
                out codeBlob,
                out errorBlob);

            if (hr != 0 || codeBlob == null)
            {
                if (errorBlob != null)
                {
                    nint errPtr = errorBlob.GetBufferPointer();
                    int errLen = (int)errorBlob.GetBufferSize();
                    if (errPtr != IntPtr.Zero && errLen > 0)
                    {
                        var errBytes = new byte[errLen];
                        Marshal.Copy(errPtr, errBytes, 0, errLen);
                        System.Diagnostics.Debug.WriteLine($"[LiquidGlass.WinUI] HLSL compile error ({sourceName}): {Encoding.UTF8.GetString(errBytes)}");
                    }
                }

                return null;
            }

            nint ptr = codeBlob.GetBufferPointer();
            int size = (int)codeBlob.GetBufferSize();
            if (ptr == IntPtr.Zero || size <= 0) return null;

            var bytecode = new byte[size];
            Marshal.Copy(ptr, bytecode, 0, size);
            return bytecode;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LiquidGlass.WinUI] D3DCompile unavailable ({sourceName}): {ex.Message}");
            return null;
        }
        finally
        {
            if (codeBlob != null) Marshal.ReleaseComObject(codeBlob);
            if (errorBlob != null) Marshal.ReleaseComObject(errorBlob);
        }
    }

    [ComImport]
    [Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig]
        nint GetBufferPointer();

        [PreserveSig]
        nuint GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        [In] byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out ID3DBlob? ppCode,
        out ID3DBlob? ppErrorMsgs);
}
