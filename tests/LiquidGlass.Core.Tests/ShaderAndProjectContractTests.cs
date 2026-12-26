using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace LiquidGlass.Core.Tests;

public sealed class ShaderAndProjectContractTests
{
    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LiquidGlass.Windows.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate LiquidGlass.Windows.sln from test base directory.");
    }

    private sealed record HlslUniform(string Type, string Name, int ByteOffset, int ByteSize);

    private static List<HlslUniform> ParseCbuffer(string hlslSource)
    {
        Match cbMatch = Regex.Match(hlslSource, @"cbuffer\s+\w+\s*:\s*register\(b0\)\s*\{(?<body>[^}]+)\}", RegexOptions.Singleline);
        Assert.True(cbMatch.Success, "Shader must declare cbuffer constants : register(b0)");

        string body = cbMatch.Groups["body"].Value;
        var uniforms = new List<HlslUniform>();
        int offset = 0;

        foreach (string rawLine in body.Split('\n'))
        {
            string line = Regex.Replace(rawLine, @"//.*$", string.Empty).Trim();
            if (string.IsNullOrEmpty(line)) continue;

            Match fieldMatch = Regex.Match(line, @"^(float[234]?)\s+(\w+)\s*;$");
            Assert.True(fieldMatch.Success, $"Unexpected cbuffer declaration: '{line}'");

            string type = fieldMatch.Groups[1].Value;
            string name = fieldMatch.Groups[2].Value;
            int size = type switch
            {
                "float" => 4,
                "float2" => 8,
                "float3" => 12,
                "float4" => 16,
                _ => throw new InvalidOperationException($"Unsupported HLSL type: {type}")
            };

            // HLSL 16-byte register packing: if field would cross a 16-byte boundary, align to next 16-byte slot
            int regRemainder = 16 - (offset % 16);
            if (size > regRemainder)
            {
                offset += regRemainder;
            }

            Assert.Equal(0, offset % 4);
            Assert.True((offset / 16) == ((offset + size - 1) / 16), $"Uniform '{name}' crossed a 16-byte cbuffer boundary");

            uniforms.Add(new HlslUniform(type, name, offset, size));
            offset += size;
        }

        Assert.NotEmpty(uniforms);
        return uniforms;
    }

    private static Dictionary<string, string> ExtractRendererMethodUniforms(string rendererSource, string methodSignaturePrefix, string nextMethodMarker)
    {
        int start = rendererSource.IndexOf(methodSignaturePrefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find method '{methodSignaturePrefix}'");
        int end = rendererSource.IndexOf(nextMethodMarker, start + methodSignaturePrefix.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Could not find end marker '{nextMethodMarker}'");

        string slice = rendererSource[start..end];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match m in Regex.Matches(slice, @"SetProp\s*\(\s*effect\s*,\s*keys\s*,\s*""(?<name>\w+)""\s*,\s*(?<expr>[^;]+?)\);", RegexOptions.Singleline))
        {
            string name = m.Groups["name"].Value;
            string expr = m.Groups["expr"].Value.Trim();
            string inferredType = InferHlslTypeFromCSharpExpr(expr);
            result[name] = inferredType;
        }

        return result;
    }

    private static string InferHlslTypeFromCSharpExpr(string expr)
    {
        if (expr.Contains("new Vector4(", StringComparison.Ordinal) || Regex.IsMatch(expr, @"^drop[123]\b"))
            return "float4";
        if (expr.Contains("new Vector3(", StringComparison.Ordinal) || expr.Contains("ToVector3(", StringComparison.Ordinal))
            return "float3";
        if (expr.Contains("new Vector2(", StringComparison.Ordinal))
            return "float2";
        return "float";
    }

    [Theory]
    [InlineData("GlassLens.hlsl")]
    [InlineData("GlassMetaball.hlsl")]
    [InlineData("GlassWaveSweep.hlsl")]
    public void Shaders_SatisfySdkAndRuntimeStaticRules(string shaderFile)
    {
        string repoRoot = FindRepoRoot();
        string path = Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Shaders", shaderFile);
        string src = File.ReadAllText(path);

        // 1. No D2DSampleInputAtOffset anywhere (breaks helper functions outside D2D_PS_ENTRY)
        Assert.DoesNotContain("D2DSampleInputAtOffset", src, StringComparison.Ordinal);

        // 2. No mutable static globals (rejected by fxc /T lib_4_0 under D2D_FUNCTION)
        Assert.DoesNotMatch(@"(?m)^\s*static\s+(?!const\b)", src);

        // 3. SDK helper branch uses D2DSampleInput & #pragma warning(disable : 4121)
        Assert.Contains("#ifdef D2D_USE_SDK_HELPERS", src, StringComparison.Ordinal);
        Assert.Contains("#include \"d2d1effecthelpers.hlsli\"", src, StringComparison.Ordinal);
        Assert.Contains("D2DSampleInput(", src, StringComparison.Ordinal);
        Assert.Contains("#pragma warning(disable : 4121)", src, StringComparison.Ordinal);

        // 4. Runtime #else branch uses SampleLevel(..., 0.0), never gradient .Sample(
        Assert.Contains(".SampleLevel(", src, StringComparison.Ordinal);
        Assert.DoesNotContain(".Sample(", src, StringComparison.Ordinal);

        // 5. D2DGetInputCoordinate / D2DGetScenePosition ONLY appear inside D2D_PS_ENTRY(main)
        int entryIdx = src.IndexOf("D2D_PS_ENTRY(main)", StringComparison.Ordinal);
        Assert.True(entryIdx > 0, $"{shaderFile} must define D2D_PS_ENTRY(main)");
        string beforeEntry = src[..entryIdx];
        Assert.DoesNotContain("D2DGetInputCoordinate", beforeEntry, StringComparison.Ordinal);
        Assert.DoesNotContain("D2DGetScenePosition", beforeEntry, StringComparison.Ordinal);

        // 6. Every pow( call wraps base in abs( so fxc /WX never triggers warning X3571
        foreach (Match m in Regex.Matches(src, @"\bpow\s*\(([^,\n]+),"))
        {
            string firstArg = m.Groups[1].Value.Trim();
            Assert.StartsWith("abs(", firstArg, StringComparison.Ordinal);
        }

        // 7. Valid 16-byte HLSL cbuffer packing
        List<HlslUniform> cbuffer = ParseCbuffer(src);
        Assert.True(cbuffer.Count >= 10);
    }

    [Fact]
    public void GlassLens_UniformsMatchGlassRendererDrawLensExactly()
    {
        string repoRoot = FindRepoRoot();
        string hlsl = File.ReadAllText(Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Shaders", "GlassLens.hlsl"));
        string renderer = File.ReadAllText(Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Core", "GlassRenderer.cs"));

        List<HlslUniform> hlslUniforms = ParseCbuffer(hlsl);
        Dictionary<string, string> csUniforms = ExtractRendererMethodUniforms(
            renderer,
            "public void DrawLens(",
            "public void DrawMetaball(");

        // Skip overload 1 by finding the DrawLens method that actually calls SetProp
        int secondDrawLens = renderer.IndexOf("SetProp(effect, keys, \"uSize\"", StringComparison.Ordinal);
        Assert.True(secondDrawLens > 0);

        Assert.Equal(hlslUniforms.Count, csUniforms.Count);
        foreach (HlslUniform u in hlslUniforms)
        {
            Assert.True(csUniforms.TryGetValue(u.Name, out string? csType), $"Missing C# SetProp for GlassLens uniform '{u.Name}'");
            Assert.Equal(u.Type, csType);
        }
    }

    [Fact]
    public void GlassMetaball_UniformsMatchGlassRendererDrawMetaballExactly()
    {
        string repoRoot = FindRepoRoot();
        string hlsl = File.ReadAllText(Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Shaders", "GlassMetaball.hlsl"));
        string renderer = File.ReadAllText(Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Core", "GlassRenderer.cs"));

        List<HlslUniform> hlslUniforms = ParseCbuffer(hlsl);
        Dictionary<string, string> csUniforms = ExtractRendererMethodUniforms(
            renderer,
            "public void DrawMetaball(",
            "private void DrawFallbackLens(");

        Assert.Equal(hlslUniforms.Count, csUniforms.Count);
        foreach (HlslUniform u in hlslUniforms)
        {
            Assert.True(csUniforms.TryGetValue(u.Name, out string? csType), $"Missing C# SetProp for GlassMetaball uniform '{u.Name}'");
            Assert.Equal(u.Type, csType);
        }
    }

    [Fact]
    public void GlassWaveSweep_UniformsMatchGlassSweepExactly()
    {
        string repoRoot = FindRepoRoot();
        string hlsl = File.ReadAllText(Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Shaders", "GlassWaveSweep.hlsl"));
        string sweepCs = File.ReadAllText(Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Components", "GlassSweep.cs"));

        List<HlslUniform> hlslUniforms = ParseCbuffer(hlsl);
        Assert.Contains(hlslUniforms, u => u.Name == "uUnit" && u.Type == "float");

        var csPropAssigns = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(sweepCs, @"props\[""(?<name>\w+)""\]\s*=\s*(?<expr>[^;]+);"))
        {
            string name = m.Groups["name"].Value;
            string expr = m.Groups["expr"].Value.Trim();
            string type = expr.Contains("new Vector2(", StringComparison.Ordinal) ? "float2"
                : expr.StartsWith("_colVec", StringComparison.Ordinal) ? "float3"
                : "float";
            csPropAssigns[name] = type;
        }
        if (sweepCs.Contains("_waveEffect.Properties[\"uProgress\"] = _progress;", StringComparison.Ordinal))
        {
            csPropAssigns["uProgress"] = "float";
        }

        Assert.Equal(hlslUniforms.Count, csPropAssigns.Count);
        foreach (HlslUniform u in hlslUniforms)
        {
            Assert.True(csPropAssigns.TryGetValue(u.Name, out string? csType), $"Missing C# assignment for GlassWaveSweep uniform '{u.Name}'");
            Assert.Equal(u.Type, csType);
            Assert.Contains($"props.ContainsKey(\"{u.Name}\")", sweepCs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Csproj_EmbeddedResourcesAndVersionMatchCodebase()
    {
        string repoRoot = FindRepoRoot();
        string csprojPath = Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "LiquidGlass.WinUI.csproj");
        string glassShadersPath = Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "Core", "GlassShaders.cs");
        string libPath = Path.Combine(repoRoot, "src", "LiquidGlass.WinUI", "LiquidGlass.cs");

        XDocument doc = XDocument.Load(csprojPath);
        string csprojVersion = doc.Descendants("Version").Single().Value.Trim();

        string libSrc = File.ReadAllText(libPath);
        Match verMatch = Regex.Match(libSrc, @"public\s+const\s+string\s+Version\s*=\s*""([^""]+)""");
        Assert.True(verMatch.Success);
        Assert.Equal(csprojVersion, verMatch.Groups[1].Value);

        string shadersSrc = File.ReadAllText(glassShadersPath);
        Match prefixMatch = Regex.Match(shadersSrc, @"ResourcePrefix\s*=\s*""([^""]+)""");
        Assert.True(prefixMatch.Success);
        string prefix = prefixMatch.Groups[1].Value;

        var embeddedLogicalNames = doc.Descendants("EmbeddedResource")
            .Select(e => e.Attribute("LogicalName")?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .ToHashSet(StringComparer.Ordinal);

        foreach (string shader in new[] { "GlassLens", "GlassMetaball", "GlassWaveSweep" })
        {
            Assert.Contains(prefix + shader + ".hlsl", embeddedLogicalNames);
            Assert.Contains(prefix + shader + ".bin", embeddedLogicalNames);
            Assert.Contains($"\"{shader}\"", shadersSrc, StringComparison.Ordinal);
        }

        // Verify NuGet PackageIcon & icon assets exist
        string packageIcon = doc.Descendants("PackageIcon").Single().Value.Trim();
        Assert.Equal("icon.png", packageIcon);
        string pngIconPath = Path.Combine(repoRoot, "assets", "icon.png");
        string icoPath = Path.Combine(repoRoot, "assets", "liquid-glass.ico");
        Assert.True(File.Exists(pngIconPath) && new FileInfo(pngIconPath).Length > 1024, "Missing or empty assets/icon.png");
        Assert.True(File.Exists(icoPath) && new FileInfo(icoPath).Length > 1024, "Missing or empty assets/liquid-glass.ico");

        // Verify AnyCPU platform and two-pass FXC compilation exist in csproj
        string platforms = doc.Descendants("Platforms").Single().Value;
        Assert.Contains("AnyCPU", platforms, StringComparison.Ordinal);
        string csprojText = File.ReadAllText(csprojPath);
        Assert.Contains("/T lib_4_0", csprojText, StringComparison.Ordinal);
        Assert.Contains("/D D2D_FUNCTION", csprojText, StringComparison.Ordinal);
        Assert.Contains("/setprivate", csprojText, StringComparison.Ordinal);
        Assert.Contains("RequireCompiledGlassShaders", csprojText, StringComparison.Ordinal);
    }

    [Fact]
    public void WinUiControls_HaveNoSealedBorderInheritanceOrCanvasEventLeaks()
    {
        string repoRoot = FindRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src", "LiquidGlass.WinUI");
        string[] csFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories);
        Assert.True(csFiles.Length >= 25);

        foreach (string file in csFiles)
        {
            string code = File.ReadAllText(file);
            string rel = Path.GetRelativePath(repoRoot, file);

            // CS0509 guard: Border is sealed in WinUI 3
            Assert.DoesNotMatch(@"class\s+\w+\s*:\s*Border\b", code);

            // Popup bounds guard
            Assert.DoesNotContain("ShouldConstrainToRootBounds = false", code, StringComparison.Ordinal);

            // Consistent sender.Size usage in OnCanvasDraw
            Assert.DoesNotContain("sender.ActualWidth", code, StringComparison.Ordinal);
            Assert.DoesNotContain("sender.ActualHeight", code, StringComparison.Ordinal);

            // Balanced CanvasControl event subscriptions (RCW leak guard)
            int drawAdd = Regex.Matches(code, @"_canvas\.Draw\s*\+=").Count;
            int drawRem = Regex.Matches(code, @"_canvas\.Draw\s*-=").Count;
            Assert.True(drawAdd == drawRem, $"Unbalanced _canvas.Draw += ({drawAdd}) vs -= ({drawRem}) in {rel}");

            int createAdd = Regex.Matches(code, @"_canvas\.CreateResources\s*\+=").Count;
            int createRem = Regex.Matches(code, @"_canvas\.CreateResources\s*-=").Count;
            Assert.True(createAdd == createRem, $"Unbalanced _canvas.CreateResources += ({createAdd}) vs -= ({createRem}) in {rel}");
        }
    }
}
