using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Storage.Streams;
using Windows.UI;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Provides BOTH sharp and smoothly gamma-weighted Gaussian-blurred backdrop images to descendant
/// and popup-overlay Liquid Glass controls — matching <c>GlassBackdropLayout</c> in liquid-glass-android
/// and <c>engine.ts</c>'s dual-texture architecture (<c>uBack</c> + <c>uFrostPic</c>) with ping-pong
/// double buffering and non-blocking async <see cref="RenderTargetBitmap"/> capture.
/// </summary>
public class GlassBackdropLayout : Grid
{
    public sealed class BackdropPair
    {
        public ICanvasImage SharpImage { get; }
        public ICanvasImage FrostImage { get; }
        public CanvasBitmap? SharpBitmap { get; }
        public CanvasBitmap? FrostBitmap { get; }
        public Matrix3x2 SharpTransform { get; }
        public Matrix3x2 FrostTransform { get; }
        public bool IsFullScreen { get; }
        public long Generation { get; }

        public BackdropPair(
            ICanvasImage sharpImage,
            ICanvasImage frostImage,
            CanvasBitmap? sharpBitmap,
            CanvasBitmap? frostBitmap,
            Matrix3x2 sharpTransform,
            Matrix3x2 frostTransform,
            bool isFullScreen = true,
            long generation = 0)
        {
            SharpImage = sharpImage;
            FrostImage = frostImage;
            SharpBitmap = sharpBitmap;
            FrostBitmap = frostBitmap;
            SharpTransform = sharpTransform;
            FrostTransform = frostTransform;
            IsFullScreen = isFullScreen;
            Generation = generation;
        }

        public static BackdropPair FromLocalImage(ICanvasImage image, bool isFullScreen = false, long generation = 0)
        {
            CanvasBitmap? bmp = image as CanvasBitmap;
            return new BackdropPair(
                sharpImage: image,
                frostImage: image,
                sharpBitmap: bmp,
                frostBitmap: bmp,
                sharpTransform: Matrix3x2.Identity,
                frostTransform: Matrix3x2.Identity,
                isFullScreen: isFullScreen,
                generation: generation);
        }
    }

    private sealed class CaptureSlotState : IDisposable
    {
        public readonly CanvasBitmap?[] SharpBitmaps = new CanvasBitmap?[2];
        public readonly CanvasBitmap?[] FrostBitmaps = new CanvasBitmap?[2];
        public CanvasBitmap? RetiringSharp;
        public CanvasBitmap? RetiringFrost;
        public CanvasDevice? Device;
        public int ActiveSlot;
        public bool HasValidSlot;
        public bool Dirty = true;
        public bool IsCapturing;
        public bool LastDark;
        public float LastCaptureScale;
        public float LastFrostBlurDip;
        public float SourceWidthDip;
        public float SourceHeightDip;
        public long LastCaptureMs;
        public long Generation;

        // Reusable capture & blur buffers (single capture runs at a time per state)
        public RenderTargetBitmap? RenderTarget;
        public byte[] SharpBytes = Array.Empty<byte>();
        public byte[] FrostBytes = Array.Empty<byte>();
        public int[] RA = Array.Empty<int>();
        public int[] GA = Array.Empty<int>();
        public int[] BA = Array.Empty<int>();
        public int[] RB = Array.Empty<int>();
        public int[] GB = Array.Empty<int>();
        public int[] BB = Array.Empty<int>();

        public void Dispose()
        {
            RetiringSharp?.Dispose();
            RetiringSharp = null;
            RetiringFrost?.Dispose();
            RetiringFrost = null;
            for (int i = 0; i < 2; i++)
            {
                SharpBitmaps[i]?.Dispose();
                SharpBitmaps[i] = null;
                FrostBitmaps[i]?.Dispose();
                FrostBitmaps[i] = null;
            }
            HasValidSlot = false;
            Dirty = true;
            Device = null;
            RenderTarget = null;
            SharpBytes = Array.Empty<byte>();
            FrostBytes = Array.Empty<byte>();
            RA = Array.Empty<int>();
            GA = Array.Empty<int>();
            BA = Array.Empty<int>();
            RB = Array.Empty<int>();
            GB = Array.Empty<int>();
            BB = Array.Empty<int>();
        }
    }

    private sealed class RequesterEffectCache : IDisposable
    {
        public readonly BorderEffect SharpBorder;
        public readonly Transform2DEffect SharpTransform;
        public readonly CropEffect SharpCrop;

        public readonly BorderEffect FrostBorder;
        public readonly Transform2DEffect FrostTransform;
        public readonly CropEffect FrostCrop;

        public BackdropPair? CachedPair;
        public long CachedGeneration = -1;
        public Matrix3x2 CachedSharpMatrix;
        public Matrix3x2 CachedFrostMatrix;
        public Rect CachedCropRect;
        public bool HasTransformState;

        public RequesterEffectCache(CanvasBitmap sharpBmp, CanvasBitmap frostBmp)
        {
            SharpBorder = new BorderEffect
            {
                Source = sharpBmp,
                ExtendX = CanvasEdgeBehavior.Clamp,
                ExtendY = CanvasEdgeBehavior.Clamp
            };
            SharpTransform = new Transform2DEffect
            {
                Source = SharpBorder,
                InterpolationMode = CanvasImageInterpolation.Linear,
                BorderMode = EffectBorderMode.Hard
            };
            SharpCrop = new CropEffect
            {
                Source = SharpTransform,
                BorderMode = EffectBorderMode.Hard
            };

            FrostBorder = new BorderEffect
            {
                Source = frostBmp,
                ExtendX = CanvasEdgeBehavior.Clamp,
                ExtendY = CanvasEdgeBehavior.Clamp
            };
            FrostTransform = new Transform2DEffect
            {
                Source = FrostBorder,
                InterpolationMode = CanvasImageInterpolation.Linear,
                BorderMode = EffectBorderMode.Hard
            };
            FrostCrop = new CropEffect
            {
                Source = FrostTransform,
                BorderMode = EffectBorderMode.Hard
            };
        }

        public void Dispose()
        {
            SharpCrop.Dispose();
            SharpTransform.Dispose();
            SharpBorder.Dispose();
            FrostCrop.Dispose();
            FrostTransform.Dispose();
            FrostBorder.Dispose();
        }
    }

    // Precomputed 12-bit gamma LUTs matching FROSTED.light.gamma = 1.4 and FROSTED.dark.gamma = 0.8
    private static readonly int[] LightToGamma = BuildToGammaLut(1.4);
    private static readonly int[] LightFromGamma = BuildFromGammaLut(1.4);
    private static readonly int[] DarkToGamma = BuildToGammaLut(0.8);
    private static readonly int[] DarkFromGamma = BuildFromGammaLut(0.8);

    private static readonly ConditionalWeakTable<XamlRoot, WeakReference<GlassBackdropLayout>> s_rootCache = new();

    private readonly Dictionary<UIElement, CaptureSlotState> _slots = new();
    private readonly ConditionalWeakTable<FrameworkElement, RequesterEffectCache> _requesterCaches = new();
    private readonly List<WeakReference<RequesterEffectCache>> _trackedCaches = new();
    private readonly List<Action> _consumers = new();
    private Action[] _consumerSnapshot = Array.Empty<Action>();
    private readonly List<ScrollViewer> _observedScrollViewers = new();
    private readonly List<ScrollViewer> _scrollScratch = new();
    private readonly Action _themeListener;

    private DispatcherQueueTimer? _scrollSettleTimer;
    private long _lastScrollDirtyMs;
    private float _captureScale = 0.5f;
    private float _frostBlurDip = 10f;
    private UIElement? _backdropSource;

    public float CaptureScale
    {
        get => _captureScale;
        set
        {
            float clamped = Math.Clamp(value, 0.25f, 0.75f);
            if (MathF.Abs(_captureScale - clamped) > 0.0001f)
            {
                _captureScale = clamped;
                MarkBackdropDirty();
            }
        }
    }

    /// <summary>Target frosted blur sigma in DIPs (matches <c>FROSTED.frost = 10</c> in glass-surface.tsx).</summary>
    public float FrostBlurDip
    {
        get => _frostBlurDip;
        set
        {
            if (MathF.Abs(_frostBlurDip - value) > 0.0001f)
            {
                _frostBlurDip = value;
                MarkBackdropDirty();
            }
        }
    }

    /// <summary>
    /// Optional explicit backdrop visual to capture instead of the layout itself (recommended when
    /// placing glass controls inside the same subtree to eliminate any capture feedback loop).
    /// </summary>
    public UIElement? BackdropSource
    {
        get => _backdropSource;
        set
        {
            if (!ReferenceEquals(_backdropSource, value))
            {
                _backdropSource = value;
                MarkBackdropDirty();
            }
        }
    }

    public GlassBackdropLayout()
    {
        _themeListener = OnThemeChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSelfSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.AddThemeListener(_themeListener);
        if (XamlRoot != null)
        {
            s_rootCache.AddOrUpdate(XamlRoot, new WeakReference<GlassBackdropLayout>(this));
        }

        RefreshObservedScrollViewers();
        MarkBackdropDirty();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.RemoveThemeListener(_themeListener);
        DetachScrollViewers();
        if (_scrollSettleTimer != null)
        {
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Tick -= OnScrollSettleTick;
            _scrollSettleTimer = null;
        }

        ReleaseAll();
    }

    private void OnSelfSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
        {
            ReleaseAll();
            return;
        }

        RefreshObservedScrollViewers();
        MarkBackdropDirty();
        NotifyConsumers();
    }

    private void OnThemeChanged()
    {
        MarkBackdropDirty();
        NotifyConsumers();
    }

    public void MarkBackdropDirty()
    {
        foreach (CaptureSlotState state in _slots.Values)
        {
            state.Dirty = true;
        }
    }

    public void RegisterConsumer(Action onBackdropUpdated)
    {
        if (!_consumers.Contains(onBackdropUpdated))
        {
            _consumers.Add(onBackdropUpdated);
            _consumerSnapshot = _consumers.ToArray();
        }

        if (IsLoaded)
        {
            RefreshObservedScrollViewers();
        }
    }

    public void UnregisterConsumer(Action onBackdropUpdated)
    {
        if (_consumers.Remove(onBackdropUpdated))
        {
            _consumerSnapshot = _consumers.Count == 0 ? Array.Empty<Action>() : _consumers.ToArray();
        }
    }

    private void NotifyConsumers()
    {
        Action[] snapshot = _consumerSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i]();
            }
            catch
            {
                // Keep notifying remaining consumers even if one has unloaded.
            }
        }
    }

    /// <summary>
    /// Returns both sharp and silky gamma-blurred backdrop images mapped into <paramref name="requester"/>'s
    /// local DIP space. Never blocks <c>CanvasControl.Draw</c>: when stale or uncaptured, schedules an
    /// asynchronous <see cref="RenderTargetBitmap"/> capture on the dispatcher and notifies consumers on completion.
    /// </summary>
    public BackdropPair? GetBackdropPairFor(
        FrameworkElement requester,
        ICanvasResourceCreator resourceCreator,
        bool forceRefresh = false)
    {
        if (!IsLoaded || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return null;
        }

        UIElement target = ResolveCaptureTarget(requester);
        if (!_slots.TryGetValue(target, out CaptureSlotState? state))
        {
            state = new CaptureSlotState();
            _slots[target] = state;
        }

        CanvasDevice device = resourceCreator.Device;
        bool isDark = GlassConfig.Palette.IsDark;
        long nowMs = GlassFrameLoop.NowMilliseconds;
        bool deviceChanged = state.Device != null && !ReferenceEquals(state.Device, device);
        if (deviceChanged)
        {
            state.Dispose();
        }

        bool needsCapture = state.Dirty
            || !state.HasValidSlot
            || state.LastDark != isDark
            || MathF.Abs(state.LastCaptureScale - _captureScale) > 0.001f
            || MathF.Abs(state.LastFrostBlurDip - _frostBlurDip) > 0.001f
            || (forceRefresh && (nowMs - state.LastCaptureMs >= 33));

        if (needsCapture && !state.IsCapturing)
        {
            ScheduleAsyncCapture(state, target, device, isDark);
        }

        if (!state.HasValidSlot)
        {
            return null;
        }

        int slot = state.ActiveSlot;
        CanvasBitmap? sharpBmp = state.SharpBitmaps[slot];
        CanvasBitmap? frostBmp = state.FrostBitmaps[slot];
        if (sharpBmp == null || frostBmp == null)
        {
            return null;
        }

        float srcW = state.SourceWidthDip > 0f ? state.SourceWidthDip : (float)ActualWidth;
        float srcH = state.SourceHeightDip > 0f ? state.SourceHeightDip : (float)ActualHeight;
        if (srcW <= 0f || srcH <= 0f)
        {
            return null;
        }

        TryGetRequesterOffset(requester, target, out float reqX, out float reqY);

        float sharpScaleX = srcW / Math.Max(1u, sharpBmp.SizeInPixels.Width);
        float sharpScaleY = srcH / Math.Max(1u, sharpBmp.SizeInPixels.Height);
        Matrix3x2 sharpMatrix = Matrix3x2.CreateScale(sharpScaleX, sharpScaleY)
            * Matrix3x2.CreateTranslation(-reqX, -reqY);

        float frostScaleX = srcW / Math.Max(1u, frostBmp.SizeInPixels.Width);
        float frostScaleY = srcH / Math.Max(1u, frostBmp.SizeInPixels.Height);
        Matrix3x2 frostMatrix = Matrix3x2.CreateScale(frostScaleX, frostScaleY)
            * Matrix3x2.CreateTranslation(-reqX, -reqY);

        double reqW = requester.ActualWidth > 0 ? requester.ActualWidth : ActualWidth;
        double reqH = requester.ActualHeight > 0 ? requester.ActualHeight : ActualHeight;
        const double cropPad = 128.0;
        Rect cropRect = new(
            -cropPad,
            -cropPad,
            Math.Max(reqW, 1.0) + cropPad * 2.0,
            Math.Max(reqH, 1.0) + cropPad * 2.0);

        return GetOrUpdateRequesterPair(
            requester,
            sharpBmp,
            frostBmp,
            sharpMatrix,
            frostMatrix,
            cropRect,
            state.Generation);
    }

    /// <summary>Captures a fresh full-layout snapshot for <c>GlassSweep</c>.</summary>
    public async Task<CanvasBitmap?> CaptureFullSnapshotAsync(
        ICanvasResourceCreator resourceCreator,
        float scaleFactor = 0.5f)
    {
        if (!IsLoaded || Visibility != Visibility.Visible || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return null;
        }

        try
        {
            float s = Math.Clamp(scaleFactor, 0.25f, 1f);
            float rasterScale = (float)(XamlRoot?.RasterizationScale ?? 1.0);
            int reqW = Math.Max(1, (int)MathF.Round((float)ActualWidth * rasterScale * s));
            int reqH = Math.Max(1, (int)MathF.Round((float)ActualHeight * rasterScale * s));

            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(this, reqW, reqH);
            int pw = rtb.PixelWidth;
            int ph = rtb.PixelHeight;
            if (pw <= 0 || ph <= 0)
            {
                return null;
            }

            IBuffer buffer = await rtb.GetPixelsAsync();
            if (buffer == null || buffer.Length == 0)
            {
                return null;
            }

            byte[] bytes = buffer.ToArray();
            if (bytes.Length < pw * ph * 4)
            {
                return null;
            }

            return CanvasBitmap.CreateFromBytes(
                resourceCreator,
                bytes,
                pw,
                ph,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                96f,
                CanvasAlphaMode.Premultiplied);
        }
        catch
        {
            return null;
        }
    }

    private void ScheduleAsyncCapture(CaptureSlotState state, UIElement target, CanvasDevice device, bool isDark)
    {
        state.IsCapturing = true;
        DispatcherQueue? dq = DispatcherQueue;
        if (dq != null)
        {
            bool enqueued = dq.TryEnqueue(() => _ = CaptureTargetAsync(state, target, device, isDark));
            if (!enqueued)
            {
                state.IsCapturing = false;
            }
        }
        else
        {
            _ = CaptureTargetAsync(state, target, device, isDark);
        }
    }

    private async Task CaptureTargetAsync(CaptureSlotState state, UIElement target, CanvasDevice device, bool isDark)
    {
        try
        {
            if (!IsLoaded || Visibility != Visibility.Visible)
            {
                return;
            }

            double targetW = target is FrameworkElement fe && fe.ActualWidth > 0 ? fe.ActualWidth : ActualWidth;
            double targetH = target is FrameworkElement fe2 && fe2.ActualHeight > 0 ? fe2.ActualHeight : ActualHeight;
            if (targetW <= 0 || targetH <= 0 || target.Visibility != Visibility.Visible)
            {
                return;
            }

            float scale = Math.Clamp(_captureScale, 0.25f, 0.75f);
            float frostBlurDip = _frostBlurDip;
            float rasterScale = Math.Max(1f, (float)(XamlRoot?.RasterizationScale ?? 1.0));
            Color surfaceColor = GlassConfig.Palette.Surface;

            int reqBw = Math.Max(1, (int)MathF.Round((float)targetW * rasterScale * scale));
            int reqBh = Math.Max(1, (int)MathF.Round((float)targetH * rasterScale * scale));
            // Cap maximum capture dimension to avoid multi-megapixel allocations on ultra-wide displays
            const int maxCapDim = 2048;
            if (reqBw > maxCapDim || reqBh > maxCapDim)
            {
                float shrink = (float)maxCapDim / Math.Max(reqBw, reqBh);
                reqBw = Math.Max(1, (int)MathF.Round(reqBw * shrink));
                reqBh = Math.Max(1, (int)MathF.Round(reqBh * shrink));
            }

            // Clear dirty BEFORE awaiting so new dirty signals arriving mid-capture are preserved.
            state.Dirty = false;

            RenderTargetBitmap rtb = state.RenderTarget ??= new RenderTargetBitmap();
            await rtb.RenderAsync(target, reqBw, reqBh);
            int bw = rtb.PixelWidth;
            int bh = rtb.PixelHeight;
            if (bw <= 0 || bh <= 0 || !IsLoaded)
            {
                return;
            }

            IBuffer buffer = await rtb.GetPixelsAsync();
            int expectedSharpBytes = bw * bh * 4;
            if (buffer == null || buffer.Length < (uint)expectedSharpBytes || !IsLoaded)
            {
                return;
            }

            if (state.SharpBytes.Length != expectedSharpBytes)
            {
                state.SharpBytes = new byte[expectedSharpBytes];
            }
            buffer.CopyTo(0u, state.SharpBytes, 0, expectedSharpBytes);
            byte[] sharpBytes = state.SharpBytes;

            float fScale = Math.Clamp(0.55f / rasterScale, 0.125f, 0.25f);
            int fw = Math.Clamp((int)MathF.Round((float)targetW * rasterScale * fScale), 1, bw);
            int fh = Math.Clamp((int)MathF.Round((float)targetH * rasterScale * fScale), 1, bh);

            float actualFrostScale = fw / Math.Max(1f, (float)targetW * rasterScale);
            float sigmaSmall = Math.Max(0.5f, frostBlurDip * rasterScale * actualFrostScale);
            // Variance = passes * ((2R+1)^2 - 1) / 12  =>  (2R+1)^2 = 4 * sigmaSmall^2 + 1 (3 passes)
            int radius = Math.Clamp((int)Math.Round((Math.Sqrt(4.0 * sigmaSmall * sigmaSmall + 1.0) - 1.0) * 0.5), 1, 14);

            int expectedFrostBytes = fw * fh * 4;
            if (state.FrostBytes.Length != expectedFrostBytes)
            {
                state.FrostBytes = new byte[expectedFrostBytes];
            }
            byte[] frostBytes = state.FrostBytes;

            // Ensure blur scratch arrays on UI thread and snapshot local refs before Task.Run
            // so a concurrent ReleaseAll() / state.Dispose() on the UI thread can never race.
            int frostPixelCount = fw * fh;
            if (state.RA.Length < frostPixelCount)
            {
                state.RA = new int[frostPixelCount];
                state.GA = new int[frostPixelCount];
                state.BA = new int[frostPixelCount];
                state.RB = new int[frostPixelCount];
                state.GB = new int[frostPixelCount];
                state.BB = new int[frostPixelCount];
            }
            int[] rA = state.RA;
            int[] gA = state.GA;
            int[] bA = state.BA;
            int[] rB = state.RB;
            int[] gB = state.GB;
            int[] bB = state.BB;

            await Task.Run(() =>
            {
                DownsampleAndComposite(sharpBytes, bw, bh, frostBytes, fw, fh, surfaceColor);
                FastGammaBoxBlur(frostBytes, fw, fh, radius, passes: 3, isDark, rA, gA, bA, rB, gB, bB);
            });

            if (!IsLoaded || !_slots.TryGetValue(target, out CaptureSlotState? currentState) || !ReferenceEquals(currentState, state))
            {
                return;
            }

            CanvasBitmap newSharp = CanvasBitmap.CreateFromBytes(
                device,
                sharpBytes,
                bw,
                bh,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                96f,
                CanvasAlphaMode.Premultiplied);

            CanvasBitmap newFrost;
            try
            {
                newFrost = CanvasBitmap.CreateFromBytes(
                    device,
                    frostBytes,
                    fw,
                    fh,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    96f,
                    CanvasAlphaMode.Premultiplied);
            }
            catch
            {
                newSharp.Dispose();
                throw;
            }

            int nextSlot = (state.ActiveSlot + 1) & 1;
            // Defer disposal by one full swap cycle so in-flight GPU command queues never touch a disposed bitmap
            state.RetiringSharp?.Dispose();
            state.RetiringFrost?.Dispose();
            state.RetiringSharp = state.SharpBitmaps[nextSlot];
            state.RetiringFrost = state.FrostBitmaps[nextSlot];

            state.SharpBitmaps[nextSlot] = newSharp;
            state.FrostBitmaps[nextSlot] = newFrost;
            state.ActiveSlot = nextSlot;
            state.Device = device;
            state.HasValidSlot = true;
            state.LastDark = isDark;
            state.LastCaptureScale = scale;
            state.LastFrostBlurDip = frostBlurDip;
            state.SourceWidthDip = (float)targetW;
            state.SourceHeightDip = (float)targetH;
            state.LastCaptureMs = GlassFrameLoop.NowMilliseconds;
            state.Generation++;
            state.IsCapturing = false;

            NotifyConsumers();
        }
        catch
        {
            // Ignore transient capture errors (e.g. element collapsed, minimized window, device lost).
        }
        finally
        {
            state.IsCapturing = false;
        }
    }

    private UIElement ResolveCaptureTarget(FrameworkElement requester)
    {
        if (_backdropSource != null)
        {
            return _backdropSource;
        }

        UIElement? topChild = FindDirectChildContaining(requester);
        if (topChild != null && Children.Count > 1 && Background == null)
        {
            int idx = Children.IndexOf(topChild);
            if (idx == 1 && Children[0] is FrameworkElement first && first.ActualWidth > 0 && first.ActualHeight > 0)
            {
                return first;
            }
        }

        return this;
    }

    private UIElement? FindDirectChildContaining(DependencyObject element)
    {
        DependencyObject? cur = element;
        while (cur != null)
        {
            DependencyObject? parent = VisualTreeHelper.GetParent(cur);
            if (ReferenceEquals(parent, this))
            {
                return cur as UIElement;
            }

            cur = parent;
        }

        return null;
    }

    private static bool TryGetRequesterOffset(FrameworkElement requester, UIElement sourceElement, out float reqX, out float reqY)
    {
        try
        {
            GeneralTransform transform = requester.TransformToVisual(sourceElement);
            Point pt = transform.TransformPoint(new Point(0, 0));
            reqX = (float)pt.X;
            reqY = (float)pt.Y;
            return true;
        }
        catch
        {
            try
            {
                Point reqPt = requester.TransformToVisual(null).TransformPoint(new Point(0, 0));
                Point srcPt = sourceElement.TransformToVisual(null).TransformPoint(new Point(0, 0));
                reqX = (float)(reqPt.X - srcPt.X);
                reqY = (float)(reqPt.Y - srcPt.Y);
                return true;
            }
            catch
            {
                reqX = 0f;
                reqY = 0f;
                return false;
            }
        }
    }

    private BackdropPair GetOrUpdateRequesterPair(
        FrameworkElement requester,
        CanvasBitmap sharpBmp,
        CanvasBitmap frostBmp,
        Matrix3x2 sharpMatrix,
        Matrix3x2 frostMatrix,
        Rect cropRect,
        long generation)
    {
        bool dirtyPair = false;
        if (!_requesterCaches.TryGetValue(requester, out RequesterEffectCache? cache))
        {
            cache = new RequesterEffectCache(sharpBmp, frostBmp);
            _requesterCaches.Add(requester, cache);
            _trackedCaches.Add(new WeakReference<RequesterEffectCache>(cache));
            dirtyPair = true;
        }
        else
        {
            if (!ReferenceEquals(cache.SharpBorder.Source, sharpBmp))
            {
                cache.SharpBorder.Source = sharpBmp;
                dirtyPair = true;
            }
            if (!ReferenceEquals(cache.FrostBorder.Source, frostBmp))
            {
                cache.FrostBorder.Source = frostBmp;
                dirtyPair = true;
            }
        }

        if (!cache.HasTransformState || cache.CachedSharpMatrix != sharpMatrix)
        {
            cache.SharpTransform.TransformMatrix = sharpMatrix;
            cache.CachedSharpMatrix = sharpMatrix;
            dirtyPair = true;
        }

        if (!cache.HasTransformState || cache.CachedFrostMatrix != frostMatrix)
        {
            cache.FrostTransform.TransformMatrix = frostMatrix;
            cache.CachedFrostMatrix = frostMatrix;
            dirtyPair = true;
        }

        if (!cache.HasTransformState || cache.CachedCropRect != cropRect)
        {
            cache.SharpCrop.SourceRectangle = cropRect;
            cache.FrostCrop.SourceRectangle = cropRect;
            cache.CachedCropRect = cropRect;
        }

        cache.HasTransformState = true;

        if (dirtyPair || cache.CachedPair == null || cache.CachedGeneration != generation)
        {
            cache.CachedGeneration = generation;
            cache.CachedPair = new BackdropPair(
                sharpImage: cache.SharpCrop,
                frostImage: cache.FrostCrop,
                sharpBitmap: sharpBmp,
                frostBitmap: frostBmp,
                sharpTransform: sharpMatrix,
                frostTransform: frostMatrix,
                isFullScreen: true,
                generation: generation);
        }

        return cache.CachedPair;
    }

    private void RefreshObservedScrollViewers()
    {
        _scrollScratch.Clear();
        CollectScrollViewers(this, _scrollScratch);

        for (int i = _observedScrollViewers.Count - 1; i >= 0; i--)
        {
            ScrollViewer existing = _observedScrollViewers[i];
            if (!_scrollScratch.Contains(existing))
            {
                existing.ViewChanged -= OnScrollViewerViewChanged;
                _observedScrollViewers.RemoveAt(i);
            }
        }

        for (int i = 0; i < _scrollScratch.Count; i++)
        {
            ScrollViewer sv = _scrollScratch[i];
            if (!_observedScrollViewers.Contains(sv))
            {
                sv.ViewChanged += OnScrollViewerViewChanged;
                _observedScrollViewers.Add(sv);
            }
        }
        _scrollScratch.Clear();
    }

    private void DetachScrollViewers()
    {
        for (int i = 0; i < _observedScrollViewers.Count; i++)
        {
            _observedScrollViewers[i].ViewChanged -= OnScrollViewerViewChanged;
        }
        _observedScrollViewers.Clear();
    }

    private static void CollectScrollViewers(DependencyObject root, List<ScrollViewer> result)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
            {
                result.Add(sv);
            }
            CollectScrollViewers(child, result);
        }
    }

    private void OnScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        long now = GlassFrameLoop.NowMilliseconds;
        if (!e.IsIntermediate || now - _lastScrollDirtyMs >= 16)
        {
            _lastScrollDirtyMs = now;
            MarkBackdropDirty();
            NotifyConsumers();
        }

        if (e.IsIntermediate)
        {
            ScheduleScrollSettle();
        }
        else
        {
            _scrollSettleTimer?.Stop();
        }
    }

    private void ScheduleScrollSettle()
    {
        DispatcherQueue? dq = DispatcherQueue;
        if (dq == null) return;
        if (_scrollSettleTimer == null)
        {
            _scrollSettleTimer = dq.CreateTimer();
            _scrollSettleTimer.Interval = TimeSpan.FromMilliseconds(90);
            _scrollSettleTimer.IsRepeating = false;
            _scrollSettleTimer.Tick += OnScrollSettleTick;
        }

        if (!_scrollSettleTimer.IsRunning)
        {
            _scrollSettleTimer.Start();
        }
    }

    private void OnScrollSettleTick(DispatcherQueueTimer sender, object args)
    {
        MarkBackdropDirty();
        NotifyConsumers();
    }

    private void ReleaseAll()
    {
        for (int i = 0; i < _trackedCaches.Count; i++)
        {
            if (_trackedCaches[i].TryGetTarget(out RequesterEffectCache? cache))
            {
                cache.Dispose();
            }
        }
        _trackedCaches.Clear();
        _requesterCaches.Clear();

        foreach (CaptureSlotState state in _slots.Values)
        {
            state.Dispose();
        }
        _slots.Clear();
    }

    private static void DownsampleAndComposite(
        byte[] sharpBgra,
        int bw,
        int bh,
        byte[] dst,
        int fw,
        int fh,
        Color surfaceColor)
    {
        int surfB = surfaceColor.B;
        int surfG = surfaceColor.G;
        int surfR = surfaceColor.R;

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
    private static void FastGammaBoxBlur(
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
        int[] bB)
    {
        int count = w * h;
        if (w <= 2 || h <= 2 || radius <= 0)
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
        bool branchlessH = w > radius * 2 + 2;
        bool branchlessV = h > radius * 2 + 2;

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

    private static int[] BuildToGammaLut(double gamma)
    {
        var lut = new int[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = Math.Clamp((int)(Math.Pow(i / 255.0, gamma) * 4095.0 + 0.5), 0, 4095);
        }
        return lut;
    }

    private static int[] BuildFromGammaLut(double gamma)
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
    /// Finds the nearest ancestor <see cref="GlassBackdropLayout"/>, or falls back to searching the
    /// element's <see cref="XamlRoot"/> so popup overlays (<c>GlassDialog</c>, <c>GlassToaster</c>,
    /// <c>GlassPopupOverlay</c>) also receive live frosted backdrops.
    /// </summary>
    public static GlassBackdropLayout? FindNearest(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current != null)
        {
            if (current is GlassBackdropLayout layout)
            {
                return layout;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (element is FrameworkElement fe && fe.XamlRoot != null)
        {
            return FindInXamlRoot(fe.XamlRoot);
        }

        return null;
    }

    /// <summary>Searches a <see cref="XamlRoot"/>'s visual tree for a <see cref="GlassBackdropLayout"/>.</summary>
    public static GlassBackdropLayout? FindInXamlRoot(XamlRoot? xamlRoot)
    {
        if (xamlRoot == null)
        {
            return null;
        }

        if (s_rootCache.TryGetValue(xamlRoot, out WeakReference<GlassBackdropLayout>? cachedRef)
            && cachedRef.TryGetTarget(out GlassBackdropLayout? cached)
            && cached.IsLoaded
            && ReferenceEquals(cached.XamlRoot, xamlRoot))
        {
            return cached;
        }

        UIElement? rootContent = xamlRoot.Content;
        if (rootContent == null)
        {
            return null;
        }

        GlassBackdropLayout? found = FindInTree(rootContent);
        if (found != null)
        {
            s_rootCache.AddOrUpdate(xamlRoot, new WeakReference<GlassBackdropLayout>(found));
        }

        return found;
    }

    private static GlassBackdropLayout? FindInTree(DependencyObject root)
    {
        if (root is GlassBackdropLayout layout)
        {
            return layout;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is GlassBackdropLayout childLayout)
            {
                return childLayout;
            }

            GlassBackdropLayout? nested = FindInTree(child);
            if (nested != null)
            {
                return nested;
            }
        }

        return null;
    }
}
