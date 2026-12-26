using System;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>Travel direction of the chromatic refractive wave in <see cref="GlassSweep"/>.</summary>
public enum GlassSweepDirection
{
    TopToBottom = 0,
    BottomToTop = 1,
    LeftToRight = 2,
    RightToLeft = 3,
    Radial = 4
}

/// <summary>
/// <c>GlassSweep</c> (22 Turn) — sweeps a 5-tap chromatic refractive wave of color across the screen
/// using <c>GlassWaveSweep.hlsl</c> (<see cref="PixelShaderEffect"/>) or a smooth luminous gradient band
/// fallback, invoking <c>onSwapPage</c> directly beneath the wave crest (<c>progress &gt;= 0.48</c>).
/// </summary>
public static class GlassSweep
{
    private static readonly Color[] DefaultColors =
    {
        GlassColor.FromHex(0x18C8FF),
        GlassColor.FromHex(0x2F6BFF),
        GlassColor.FromHex(0x5B3DFF),
        GlassColor.FromHex(0x19E0C4)
    };

    /// <summary>
    /// Runs an asynchronous full-window chromatic wave sweep on <paramref name="xamlRoot"/> and completes
    /// once the wave clears the viewport.
    /// </summary>
    public static Task SweepPageAsync(
        XamlRoot xamlRoot,
        GlassSweepDirection direction = GlassSweepDirection.TopToBottom,
        Color[]? colors = null,
        int durationMs = 950,
        Action? onSwapPage = null)
    {
        ArgumentNullException.ThrowIfNull(xamlRoot);
        return SweepInternalAsync(xamlRoot, anchor: null, direction, colors, durationMs, onSwapPage);
    }

    /// <summary>
    /// Overload resolving <see cref="XamlRoot"/> and nearest <see cref="GlassBackdropLayout"/>
    /// from <paramref name="anchor"/>.
    /// </summary>
    public static Task SweepPageAsync(
        FrameworkElement anchor,
        GlassSweepDirection direction = GlassSweepDirection.TopToBottom,
        Color[]? colors = null,
        int durationMs = 950,
        Action? onSwapPage = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.XamlRoot is null)
        {
            onSwapPage?.Invoke();
            return Task.CompletedTask;
        }

        return SweepInternalAsync(anchor.XamlRoot, anchor, direction, colors, durationMs, onSwapPage);
    }

    /// <summary>Synchronous fire-and-forget wrapper around <see cref="SweepPageAsync(XamlRoot, GlassSweepDirection, Color[]?, int, Action?)"/>.</summary>
    public static void SweepPage(
        XamlRoot xamlRoot,
        GlassSweepDirection direction = GlassSweepDirection.TopToBottom,
        Color[]? colors = null,
        int durationMs = 950,
        Action? onSwapPage = null)
    {
        ArgumentNullException.ThrowIfNull(xamlRoot);
        _ = RunFireAndForgetAsync(() => SweepPageAsync(xamlRoot, direction, colors, durationMs, onSwapPage));
    }

    /// <summary>Synchronous fire-and-forget wrapper around <see cref="SweepPageAsync(FrameworkElement, GlassSweepDirection, Color[]?, int, Action?)"/>.</summary>
    public static void SweepPage(
        FrameworkElement anchor,
        GlassSweepDirection direction = GlassSweepDirection.TopToBottom,
        Color[]? colors = null,
        int durationMs = 950,
        Action? onSwapPage = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        _ = RunFireAndForgetAsync(() => SweepPageAsync(anchor, direction, colors, durationMs, onSwapPage));
    }

    private static async Task RunFireAndForgetAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch
        {
            // Prevent unobserved task exceptions for fire-and-forget callers
        }
    }

    private static async Task SweepInternalAsync(
        XamlRoot xamlRoot,
        FrameworkElement? anchor,
        GlassSweepDirection direction,
        Color[]? colors,
        int durationMs,
        Action? onSwapPage)
    {
        if (GlassConfig.IsReducedMotion() || durationMs <= 0)
        {
            onSwapPage?.Invoke();
            return;
        }

        var paletteColors = colors is { Length: > 0 } ? colors : DefaultColors;
        var backdrop = (anchor is not null ? GlassBackdropLayout.FindNearest(anchor) : null)
            ?? GlassBackdropLayout.FindInXamlRoot(xamlRoot);

        CanvasBitmap? snapshot = null;
        if (backdrop is not null)
        {
            try
            {
                var sharedDevice = CanvasDevice.GetSharedDevice();
                snapshot = await backdrop.CaptureFullSnapshotAsync(sharedDevice, 0.5f);
            }
            catch
            {
                snapshot = null;
            }
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var popup = new Popup
        {
            XamlRoot = xamlRoot,
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true
        };

        var overlay = new SweepWaveOverlay(
            xamlRoot: xamlRoot,
            popup: popup,
            snapshot: snapshot,
            direction: direction,
            colors: paletteColors,
            durationMs: durationMs,
            onSwapPage: onSwapPage,
            completion: tcs);

        try
        {
            popup.Child = overlay;
            popup.IsOpen = true;
            overlay.Start();
        }
        catch
        {
            overlay.CancelBeforeStart();
            return;
        }

        await tcs.Task;
    }
}

internal sealed class SweepWaveOverlay : Grid
{
    private readonly XamlRoot _xamlRoot;
    private readonly Popup _popup;
    private readonly GlassSweepDirection _direction;
    private readonly Color[] _colors;
    private readonly int _durationMs;
    private readonly Action? _onSwapPage;
    private readonly TaskCompletionSource<bool> _completion;

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Color _col0;
    private readonly Color _col2;
    private readonly Vector3 _colVec0;
    private readonly Vector3 _colVec1;
    private readonly Vector3 _colVec2;
    private readonly Vector3 _colVec3;

    private CanvasBitmap? _snapshot;
    private BorderEffect? _clampedEffect;
    private Transform2DEffect? _scaledEffect;
    private PixelShaderEffect? _waveEffect;
    private CanvasLinearGradientBrush? _fallbackLinearBrush;
    private float _cachedScaleW = -1f;
    private float _cachedScaleH = -1f;
    private float _cachedDpiScale = -1f;
    private bool _hasUSize;
    private bool _hasUProgress;
    private bool _hasUUnit;
    private bool _hasUOrigin;
    private bool _hasUDir;
    private bool _hasUCol1;
    private bool _hasUCol2;
    private bool _hasUCol3;
    private bool _hasUCol4;
    private bool _hasUBandW;
    private bool _staticUniformsApplied;

    private double _startMs;
    private float _progress;
    private bool _swapped;
    private bool _running;
    private bool _disposed;

    public SweepWaveOverlay(
        XamlRoot xamlRoot,
        Popup popup,
        CanvasBitmap? snapshot,
        GlassSweepDirection direction,
        Color[] colors,
        int durationMs,
        Action? onSwapPage,
        TaskCompletionSource<bool> completion)
    {
        _xamlRoot = xamlRoot;
        _popup = popup;
        _snapshot = snapshot;
        _direction = direction;
        _colors = colors;
        _durationMs = durationMs;
        _onSwapPage = onSwapPage;
        _completion = completion;

        _col0 = ColorAt(0, GlassColor.FromHex(0x18C8FF));
        Color col1 = ColorAt(1, GlassColor.FromHex(0x2F6BFF));
        _col2 = ColorAt(2, GlassColor.FromHex(0x5B3DFF));
        Color col3 = ColorAt(3, GlassColor.FromHex(0x19E0C4));
        _colVec0 = GlassColor.ToVector3(_col0);
        _colVec1 = GlassColor.ToVector3(col1);
        _colVec2 = GlassColor.ToVector3(_col2);
        _colVec3 = GlassColor.ToVector3(col3);

        IsHitTestVisible = false;
        Background = null;

        if (_snapshot is not null)
        {
            _waveEffect = GlassShaders.CreateWaveSweepEffect();
            if (_waveEffect is not null)
            {
                _clampedEffect = new BorderEffect
                {
                    Source = _snapshot,
                    ExtendX = CanvasEdgeBehavior.Clamp,
                    ExtendY = CanvasEdgeBehavior.Clamp
                };
                _scaledEffect = new Transform2DEffect
                {
                    Source = _clampedEffect,
                    TransformMatrix = Matrix3x2.Identity
                };
                _waveEffect.Source1 = _scaledEffect;
                _waveEffect.Source1Mapping = SamplerCoordinateMapping.Offset;

                var props = _waveEffect.Properties;
                _hasUSize = props.ContainsKey("uSize");
                _hasUProgress = props.ContainsKey("uProgress");
                _hasUUnit = props.ContainsKey("uUnit");
                _hasUOrigin = props.ContainsKey("uOrigin");
                _hasUDir = props.ContainsKey("uDir");
                _hasUCol1 = props.ContainsKey("uCol1");
                _hasUCol2 = props.ContainsKey("uCol2");
                _hasUCol3 = props.ContainsKey("uCol3");
                _hasUCol4 = props.ContainsKey("uCol4");
                _hasUBandW = props.ContainsKey("uBandW");
            }
        }

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _canvas.CreateResources += OnCanvasCreateResources;
        _canvas.Draw += OnCanvasDraw;
        Children.Add(_canvas);

        UpdateBoundsForXamlRoot();
        _xamlRoot.Changed += OnXamlRootChanged;
        Unloaded += OnOverlayUnloaded;

        _animHandle = GlassFrameLoop.Create(OnTick);
    }

    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        _running = true;
        _startMs = GlassFrameLoop.NowSeconds * 1000.0;
        _animHandle.Schedule();
    }

    public void CancelBeforeStart()
    {
        FinishAndDispose();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateBoundsForXamlRoot();
    }

    private void UpdateBoundsForXamlRoot()
    {
        Width = Math.Max(_xamlRoot.Size.Width, 1.0);
        Height = Math.Max(_xamlRoot.Size.Height, 1.0);
    }

    private void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        FinishAndDispose();
    }

    private bool OnTick(float dt)
    {
        if (!_running || _disposed)
        {
            return false;
        }

        double elapsedMs = (GlassFrameLoop.NowSeconds * 1000.0) - _startMs;
        float raw = Math.Clamp((float)(elapsedMs / _durationMs), 0f, 1f);
        _progress = raw * raw * (3f - 2f * raw);

        if (!_swapped && _progress >= 0.48f)
        {
            _swapped = true;
            _onSwapPage?.Invoke();
        }

        _canvas.Invalidate();

        if (raw >= 1f)
        {
            FinishAndDispose();
            return false;
        }

        return true;
    }

    private void FinishAndDispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _running = false;
        _animHandle.Stop();

        if (!_swapped)
        {
            _swapped = true;
            _onSwapPage?.Invoke();
        }

        try
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
        }
        catch
        {
            // Ignore during teardown
        }

        Unloaded -= OnOverlayUnloaded;
        _canvas.CreateResources -= OnCanvasCreateResources;
        _canvas.Draw -= OnCanvasDraw;
        try
        {
            _canvas.RemoveFromVisualTree();
        }
        catch
        {
            // Ignore if already detached during teardown
        }

        DisposeWaveResources();

        _popup.IsOpen = false;
        _popup.Child = null;
        _completion.TrySetResult(true);
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        // On DeviceLost, release snapshot & shader bound to the dead CanvasDevice so we degrade cleanly to fallback gradient
        if (_snapshot is not null && !ReferenceEquals(_snapshot.Device, sender.Device))
        {
            DisposeWaveResources();
        }
        else
        {
            _fallbackLinearBrush?.Dispose();
            _fallbackLinearBrush = null;
        }
    }

    private void DisposeWaveResources()
    {
        if (_waveEffect is not null)
        {
            _waveEffect.Source1 = null;
            _waveEffect.Dispose();
            _waveEffect = null;
        }

        if (_scaledEffect is not null)
        {
            _scaledEffect.Source = null;
            _scaledEffect.Dispose();
            _scaledEffect = null;
        }

        if (_clampedEffect is not null)
        {
            _clampedEffect.Source = null;
            _clampedEffect.Dispose();
            _clampedEffect = null;
        }

        _fallbackLinearBrush?.Dispose();
        _fallbackLinearBrush = null;

        _snapshot?.Dispose();
        _snapshot = null;
    }

    private Color ColorAt(int index, Color fallback) =>
        index < _colors.Length ? _colors[index] : fallback;

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 1f || h <= 1f)
        {
            return;
        }

        var session = args.DrawingSession;

        if (_waveEffect is not null
            && _scaledEffect is not null
            && _snapshot is not null
            && ReferenceEquals(_snapshot.Device, sender.Device))
        {
            float dpiScale = Math.Max(sender.Dpi / 96f, 1f);
            if (MathF.Abs(w - _cachedScaleW) > 0.25f
                || MathF.Abs(h - _cachedScaleH) > 0.25f
                || MathF.Abs(dpiScale - _cachedDpiScale) > 0.01f)
            {
                _cachedScaleW = w;
                _cachedScaleH = h;
                _cachedDpiScale = dpiScale;
                float snapW = Math.Max((float)_snapshot.Size.Width, 1f);
                float snapH = Math.Max((float)_snapshot.Size.Height, 1f);
                _scaledEffect.TransformMatrix = Matrix3x2.CreateScale(w / snapW, h / snapH);
                _waveEffect.MaxSamplerOffset = (int)Math.Ceiling(64f * dpiScale);

                var props = _waveEffect.Properties;
                if (_hasUSize) props["uSize"] = new Vector2(w * dpiScale, h * dpiScale);
                if (_hasUUnit) props["uUnit"] = dpiScale;
                if (_hasUOrigin) props["uOrigin"] = new Vector2(w * dpiScale * 0.5f, h * dpiScale * 0.5f);
            }

            if (!_staticUniformsApplied)
            {
                _staticUniformsApplied = true;
                var props = _waveEffect.Properties;
                if (_hasUDir) props["uDir"] = (float)_direction;
                if (_hasUCol1) props["uCol1"] = _colVec0;
                if (_hasUCol2) props["uCol2"] = _colVec1;
                if (_hasUCol3) props["uCol3"] = _colVec2;
                if (_hasUCol4) props["uCol4"] = _colVec3;
                if (_hasUBandW) props["uBandW"] = 0.22f;
            }

            if (_hasUProgress)
            {
                _waveEffect.Properties["uProgress"] = _progress;
            }

            var bounds = new Rect(0, 0, w, h);
            session.DrawImage(_waveEffect, bounds, bounds);
            return;
        }

        // Smooth luminous gradient band fallback when HLSL or backdrop snapshot is unavailable
        float alphaFade = Math.Clamp(MathF.Sin(_progress * MathF.PI), 0f, 1f) * (225f / 255f);
        if (alphaFade <= 0.005f)
        {
            return;
        }

        if (_direction == GlassSweepDirection.Radial)
        {
            float maxR = MathF.Sqrt(w * w + h * h) * 0.65f;
            float ringR = Math.Max(maxR * _progress, 1f);
            float outerR = ringR + maxR * 0.28f;
            float innerStop = Math.Clamp((ringR - maxR * 0.24f) / outerR, 0f, 0.90f);
            float midStop = Math.Clamp(ringR / outerR, innerStop + 0.02f, 0.96f);

            var stops = new[]
            {
                new CanvasGradientStop { Position = innerStop, Color = GlassColor.Transparent },
                new CanvasGradientStop { Position = (innerStop + midStop) * 0.5f, Color = _col0 },
                new CanvasGradientStop { Position = midStop, Color = _col2 },
                new CanvasGradientStop { Position = 1f, Color = GlassColor.Transparent }
            };

            using var radialBrush = new CanvasRadialGradientBrush(sender, stops)
            {
                Center = new Vector2(w * 0.5f, h * 0.5f),
                RadiusX = outerR,
                RadiusY = outerR,
                EdgeBehavior = CanvasEdgeBehavior.Clamp,
                Opacity = alphaFade
            };
            session.FillRectangle(0f, 0f, w, h, radialBrush);
            return;
        }

        bool sideways = _direction == GlassSweepDirection.LeftToRight || _direction == GlassSweepDirection.RightToLeft;
        float pPos = (_direction == GlassSweepDirection.BottomToTop || _direction == GlassSweepDirection.RightToLeft)
            ? (1f - _progress)
            : _progress;

        _fallbackLinearBrush ??= new CanvasLinearGradientBrush(
            sender,
            new[]
            {
                new CanvasGradientStop { Position = 0f, Color = GlassColor.Transparent },
                new CanvasGradientStop { Position = 0.35f, Color = _col0 },
                new CanvasGradientStop { Position = 0.65f, Color = _col2 },
                new CanvasGradientStop { Position = 1f, Color = GlassColor.Transparent }
            })
        {
            EdgeBehavior = CanvasEdgeBehavior.Clamp
        };

        _fallbackLinearBrush.StartPoint = sideways
            ? new Vector2((pPos - 0.35f) * w, 0f)
            : new Vector2(0f, (pPos - 0.35f) * h);
        _fallbackLinearBrush.EndPoint = sideways
            ? new Vector2((pPos + 0.35f) * w, h * 0.15f)
            : new Vector2(w * 0.15f, (pPos + 0.35f) * h);
        _fallbackLinearBrush.Opacity = alphaFade;

        session.FillRectangle(0f, 0f, w, h, _fallbackLinearBrush);
    }
}
