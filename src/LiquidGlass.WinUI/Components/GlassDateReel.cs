using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using LiquidGlass.WinUI.Core;

namespace LiquidGlass.WinUI.Components;

/// <summary>
/// <c>GlassDateReel</c> (21 Spin) — 3D cylindrical drum date wheel ported 1:1 from
/// <c>liquid-glass-android</c> / <c>glass-date-reel.tsx</c>:
/// <list type="bullet">
///   <item>Month &amp; Day wheels wrap cyclically with automatic <see cref="DateTime.DaysInMonth"/> leap-year
///   clamping, while Year ends with iOS rubber-band stretch (limit 3 rows, resistance 0.5).</item>
///   <item>True 3D cylindrical drum projection: <c>20°</c> per row, <c>radius = 3.36 * row</c>,
///   <c>depth = 4 * radius</c>, <c>scaleX = p</c>, <c>scaleY = p * cos(theta)</c>, <c>opacity = cos(theta)^1.5</c>, <c>sideRows = 5</c>.</item>
///   <item>Quiet rounded selection band using <see cref="CanvasGeometry.CombineWith"/> (<see cref="CanvasGeometryCombine.Exclude"/>)
///   and <c>CreateLayer</c> so center text renders full-contrast while outer rows fade smoothly around the drum.</item>
///   <item>Supports pointer drag + exponential-friction flick (<c>e^-3t</c>) + tap-to-spin (<c>asin(y/R)/angle</c>)
///   + Windows desktop Mouse Wheel (<see cref="UIElement.PointerWheelChanged"/>).</item>
/// </list>
/// </summary>
public class GlassDateReel : UserControl
{
    private const float RowAngleRad = (float)(20.0 * Math.PI / 180.0);
    private const float RadiusRows = 3.36f;
    private const float DepthRadii = 4.0f;
    private const float FadeExp = 1.5f;
    private const int SideRows = 5;
    private const float RowDip = 36f;
    private const float DragRowDip = 40f;
    private const float LabelBoxW = 180f;
    private const float LabelBoxH = 36f;

    private static readonly string[] DefaultMonths =
    {
        "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
    };

    private static readonly string[] DefaultDays = BuildRange(1, 31);
    private static readonly string[] DefaultYears = BuildRange(1990, 2035);

    private readonly Grid _rootGrid;
    private readonly CanvasControl _canvas;
    private InputSystemCursor? _handCursor;
    private CanvasTextFormat? _textFormat;
    private string? _cachedFontFamily;
    private CanvasGeometry? _cachedBandGeom;
    private CanvasGeometry? _cachedOuterGeom;
    private float _cachedGeomW = -1f;
    private float _cachedGeomH = -1f;
    private readonly Dictionary<string, CanvasTextLayout> _labelCache = new(StringComparer.Ordinal);
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;

    // Default selection: Dec (11), 25 (index 24), 2026 (index 36 in 1990..2035)
    private readonly SpringState[] _springs = { new(11f, 0f), new(24f, 0f), new(36f, 0f) };
    private readonly float[] _targets = { 11f, 24f, 36f };
    private readonly int[] _lastTickSlot = { 11, 24, 36 };

    // Lightweight ring buffer for flick velocity estimation
    private readonly (float Y, double TimeSec)[] _velSamples = new (float, double)[8];
    private int _velCount;
    private int _velHead;

    private IReadOnlyList<string> _months = DefaultMonths;
    private IReadOnlyList<string> _days = DefaultDays;
    private IReadOnlyList<string> _years = DefaultYears;

    private int _activeCol = -1;
    private float _downY;
    private float _dragStartPos;
    private float _maxDragDeltaDip;
    private bool _canvasHooked;

    /// <summary>Callback invoked when the selected (Month 1..12, Day 1..31, Year) changes.</summary>
    public Action<int, int, int>? OnDateChanged { get; set; }

    /// <summary>Event raised when the selected date changes.</summary>
    public event EventHandler<(int Month, int Day, int Year)>? DateChanged;

    public GlassDateReel()
    {
        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _rootGrid = new Grid
        {
            Background = new SolidColorBrush(GlassColor.Transparent)
        };
        _rootGrid.Children.Add(_canvas);
        Content = _rootGrid;

        _animHandle = GlassFrameLoop.Create(OnTick);
        _themeListener = InvalidateCanvas;

        Loaded += OnReelLoaded;
        Unloaded += OnReelUnloaded;
        PointerPressed += OnReelPointerPressed;
        PointerMoved += OnReelPointerMoved;
        PointerReleased += OnReelPointerReleased;
        PointerCanceled += OnReelPointerCancelled;
        PointerCaptureLost += OnReelPointerCancelled;
        PointerWheelChanged += OnReelPointerWheelChanged;
    }

    public IReadOnlyList<string> Months
    {
        get => _months;
        set
        {
            _months = value is { Count: > 0 } ? value : new[] { "Jan" };
            DisposeLabelCache();
            InvalidateCanvas();
        }
    }

    public IReadOnlyList<string> Days
    {
        get => _days;
        set
        {
            _days = value is { Count: > 0 } ? value : new[] { "1" };
            DisposeLabelCache();
            InvalidateCanvas();
        }
    }

    public IReadOnlyList<string> Years
    {
        get => _years;
        set
        {
            _years = value is { Count: > 0 } ? value : new[] { "2026" };
            _targets[2] = Math.Clamp(_targets[2], 0f, _years.Count - 1);
            _springs[2].X = Math.Clamp(_springs[2].X, 0f, _years.Count - 1);
            DisposeLabelCache();
            InvalidateCanvas();
        }
    }

    /// <summary>Returns the currently selected <c>(Month 1..12, Day 1..31, Year)</c> tuple.</summary>
    public (int Month, int Day, int Year) GetSelectedDate()
    {
        int m = CurrentMonth1Based();
        int dCount = DaysInCurrentMonth();
        int d = PosMod((int)MathF.Round(_targets[1]), dCount) + 1;
        int y = CurrentYearInt();
        return (m, d, y);
    }

    /// <summary>Programmatically selects a specific date, clamping day to the valid days of the month.</summary>
    public void SetSelectedDate(int month, int day, int year, bool animate = true)
    {
        int mIdx = Math.Clamp(month - 1, 0, Math.Max(_months.Count - 1, 0));
        int yIdx = FindYearIndex(year);
        _targets[0] = mIdx;
        _targets[2] = yIdx;

        int maxDays = DaysInCurrentMonth();
        int dIdx = Math.Clamp(day - 1, 0, Math.Max(maxDays - 1, 0));
        _targets[1] = dIdx;
        _lastTickSlot[0] = mIdx;
        _lastTickSlot[1] = dIdx;
        _lastTickSlot[2] = yIdx;

        if (!animate || !IsLoaded || GlassConfig.IsReducedMotion())
        {
            _springs[0].Snap(_targets[0]);
            _springs[1].Snap(_targets[1]);
            _springs[2].Snap(_targets[2]);
            InvalidateCanvas();
        }
        else
        {
            _animHandle.Schedule();
        }
    }

    private int FindYearIndex(int year)
    {
        string target = year.ToString(CultureInfo.InvariantCulture);
        for (int i = 0; i < _years.Count; i++)
        {
            if (string.Equals(_years[i], target, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return Math.Clamp((int)MathF.Round(_targets[2]), 0, Math.Max(_years.Count - 1, 0));
    }

    private static string[] BuildRange(int start, int endInclusive)
    {
        var arr = new string[endInclusive - start + 1];
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i] = (start + i).ToString(CultureInfo.InvariantCulture);
        }

        return arr;
    }

    private static int PosMod(int a, int n)
    {
        if (n <= 0) return 0;
        int r = a % n;
        return r < 0 ? r + n : r;
    }

    private static bool IsCyclic(int col) => col == 0 || col == 1;

    private int CurrentYearInt()
    {
        int yIdx = Math.Clamp((int)MathF.Round(_targets[2]), 0, Math.Max(_years.Count - 1, 0));
        return int.TryParse(_years[yIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 2026;
    }

    private int CurrentMonth1Based() => PosMod((int)MathF.Round(_targets[0]), Math.Max(_months.Count, 1)) + 1;

    private int DaysInCurrentMonth()
    {
        int maxDefined = Math.Max(_days.Count, 1);
        if (maxDefined != 31)
        {
            return maxDefined;
        }

        int y = Math.Clamp(CurrentYearInt(), 1, 9999);
        int m = Math.Clamp(CurrentMonth1Based(), 1, 12);
        return Math.Min(DateTime.DaysInMonth(y, m), maxDefined);
    }

    private int ColumnCount(int col) => col switch
    {
        0 => Math.Max(_months.Count, 1),
        1 => DaysInCurrentMonth(),
        _ => Math.Max(_years.Count, 1)
    };

    private string LabelAt(int col, int index)
    {
        int count = ColumnCount(col);
        return col switch
        {
            0 => _months[PosMod(index, count)],
            1 => _days[PosMod(index, count)],
            _ => (index >= 0 && index < count) ? _years[index] : string.Empty
        };
    }

    private void ClampDayIfMonthShortened(int prevDayCount)
    {
        int newDayCount = DaysInCurrentMonth();
        if (newDayCount != prevDayCount)
        {
            int rawTarget = (int)MathF.Round(_targets[1]);
            int curSlot = PosMod(rawTarget, Math.Max(prevDayCount, 1));
            float deltaOffset = _springs[1].X - rawTarget;
            int clampedSlot = Math.Min(curSlot, newDayCount - 1);
            _springs[1].X = curSlot + deltaOffset;
            _targets[1] = clampedSlot;
            _lastTickSlot[1] = PosMod((int)MathF.Round(_springs[1].X), newDayCount);
            if (IsLoaded && !GlassConfig.IsReducedMotion())
            {
                _animHandle.Schedule();
            }
            else
            {
                _springs[1].Snap(_targets[1]);
                InvalidateCanvas();
            }
        }
    }

    private void NotifyDateChanged()
    {
        var date = GetSelectedDate();
        OnDateChanged?.Invoke(date.Month, date.Day, date.Year);
        DateChanged?.Invoke(this, date);
    }

    private void OnReelLoaded(object sender, RoutedEventArgs e)
    {
        if (!_canvasHooked)
        {
            _canvas.CreateResources += OnCanvasCreateResources;
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }

        if (_handCursor is null)
        {
            try
            {
                _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
                ProtectedCursor = _handCursor;
            }
            catch
            {
                _handCursor = null;
            }
        }

        GlassConfig.AddThemeListener(_themeListener);
        InvalidateCanvas();
    }

    private void OnReelUnloaded(object sender, RoutedEventArgs e)
    {
        _animHandle.Stop();
        _activeCol = -1;
        GlassConfig.RemoveThemeListener(_themeListener);
        if (_canvasHooked)
        {
            _canvas.CreateResources -= OnCanvasCreateResources;
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }
        DisposeLabelCache();
        DisposeGeometryCache();
        _textFormat?.Dispose();
        _textFormat = null;
        _cachedFontFamily = null;
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _handCursor = null;
    }

    private void OnCanvasCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        DisposeLabelCache();
        DisposeGeometryCache();
        InvalidateCanvas();
    }

    private void DisposeGeometryCache()
    {
        _cachedBandGeom?.Dispose();
        _cachedBandGeom = null;
        _cachedOuterGeom?.Dispose();
        _cachedOuterGeom = null;
        _cachedGeomW = -1f;
        _cachedGeomH = -1f;
    }

    private void EnsureBandGeometries(ICanvasResourceCreator creator, float w, float h)
    {
        if (_cachedBandGeom is not null
            && _cachedOuterGeom is not null
            && MathF.Abs(w - _cachedGeomW) < 0.25f
            && MathF.Abs(h - _cachedGeomH) < 0.25f)
        {
            return;
        }

        DisposeGeometryCache();
        _cachedGeomW = w;
        _cachedGeomH = h;

        float cy = h * 0.5f;
        const float bandInset = 6f;
        const float bandR = 12f;
        float bandW = Math.Max(w - bandInset * 2f, 1f);
        float bandY = cy - RowDip * 0.5f;

        using var fullRect = CanvasGeometry.CreateRectangle(creator, 0f, 0f, w, h);
        _cachedBandGeom = CanvasGeometry.CreateRoundedRectangle(creator, bandInset, bandY, bandW, RowDip, bandR, bandR);
        _cachedOuterGeom = fullRect.CombineWith(_cachedBandGeom, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
    }

    private CanvasTextFormat EnsureTextFormat()
    {
        string family = GlassConfig.FontFamily;
        if (_textFormat is not null && string.Equals(_cachedFontFamily, family, StringComparison.Ordinal))
        {
            return _textFormat;
        }

        DisposeLabelCache();
        _textFormat?.Dispose();
        _cachedFontFamily = family;
        _textFormat = new CanvasTextFormat
        {
            FontFamily = family,
            FontSize = 18f,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap
        };
        return _textFormat;
    }

    private void DisposeLabelCache()
    {
        foreach (var layout in _labelCache.Values)
        {
            layout.Dispose();
        }

        _labelCache.Clear();
    }

    private CanvasTextLayout GetOrCreateLabelLayout(ICanvasResourceCreator creator, string label)
    {
        var format = EnsureTextFormat();
        if (_labelCache.TryGetValue(label, out var cached))
        {
            return cached;
        }

        var layout = new CanvasTextLayout(creator, label, format, LabelBoxW, LabelBoxH);
        if (label.Length > 0)
        {
            using var typography = new CanvasTypography();
            typography.AddFeature(CanvasTypographyFeatureName.TabularFigures, 1);
            layout.SetTypography(0, label.Length, typography);
        }

        _labelCache[label] = layout;
        return layout;
    }

    private bool OnTick(float dt)
    {
        bool rm = GlassConfig.IsReducedMotion();
        bool moving = false;

        for (int c = 0; c < 3; c++)
        {
            if (c != _activeCol)
            {
                if (_springs[c].Step(_targets[c], GlassSprings.ReelSettle, dt, rm))
                {
                    moving = true;
                }
                else if (IsCyclic(c))
                {
                    // Normalize cyclic index once at rest so float precision stays high
                    int cnt = ColumnCount(c);
                    float wrapped = PosMod((int)MathF.Round(_targets[c]), cnt);
                    _springs[c].Snap(wrapped);
                    _targets[c] = wrapped;
                }
            }

            int count = ColumnCount(c);
            int snapped = IsCyclic(c)
                ? PosMod((int)MathF.Round(_springs[c].X), count)
                : Math.Clamp((int)MathF.Round(_springs[c].X), 0, count - 1);
            if (snapped != _lastTickSlot[c])
            {
                _lastTickSlot[c] = snapped;
            }
        }

        InvalidateCanvas();
        return moving || _activeCol >= 0;
    }

    private void RecordVelocitySample(float y)
    {
        _velSamples[_velHead] = (y, GlassFrameLoop.NowSeconds);
        _velHead = (_velHead + 1) % _velSamples.Length;
        if (_velCount < _velSamples.Length)
        {
            _velCount++;
        }
    }

    private float ComputeVelocityDipPerSec()
    {
        if (_velCount < 2)
        {
            return 0f;
        }

        int latestIdx = (_velHead - 1 + _velSamples.Length) % _velSamples.Length;
        var latest = _velSamples[latestIdx];
        var anchor = latest;

        for (int i = 1; i < _velCount; i++)
        {
            int idx = (_velHead - 1 - i + _velSamples.Length) % _velSamples.Length;
            var candidate = _velSamples[idx];
            if (latest.TimeSec - candidate.TimeSec <= 0.11)
            {
                anchor = candidate;
            }
            else
            {
                break;
            }
        }

        double dt = latest.TimeSec - anchor.TimeSec;
        if (dt <= 0.002)
        {
            return 0f;
        }

        float vy = (float)((latest.Y - anchor.Y) / dt);
        return Math.Clamp(vy, -4000f, 4000f);
    }

    private void OnReelPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        float w = (float)ActualWidth;
        if (w <= 1f)
        {
            return;
        }

        PointerPoint pointerPoint = e.GetCurrentPoint(this);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !pointerPoint.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pt = pointerPoint.Position;
        float colW = w / 3f;
        _activeCol = Math.Clamp((int)(pt.X / colW), 0, 2);
        _downY = (float)pt.Y;
        _dragStartPos = _springs[_activeCol].X;
        _maxDragDeltaDip = 0f;
        _velCount = 0;
        _velHead = 0;
        RecordVelocitySample(_downY);

        CapturePointer(e.Pointer);
        _animHandle.Schedule();
        e.Handled = true;
    }

    private void OnReelPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activeCol < 0)
        {
            return;
        }

        float curY = (float)e.GetCurrentPoint(this).Position.Y;
        RecordVelocitySample(curY);

        float totalDy = curY - _downY;
        _maxDragDeltaDip = Math.Max(_maxDragDeltaDip, MathF.Abs(totalDy));

        float raw = _dragStartPos - totalDy / DragRowDip;
        int cnt = ColumnCount(_activeCol);
        float maxIdx = cnt - 1;

        if (IsCyclic(_activeCol))
        {
            _springs[_activeCol].X = raw;
        }
        else
        {
            if (raw < 0f)
            {
                _springs[_activeCol].X = -GlassMath.RubberBand(-raw, 3f, 0.5f);
            }
            else if (raw > maxIdx)
            {
                _springs[_activeCol].X = maxIdx + GlassMath.RubberBand(raw - maxIdx, 3f, 0.5f);
            }
            else
            {
                _springs[_activeCol].X = raw;
            }
        }

        _springs[_activeCol].V = 0f;
        _animHandle.Schedule();
        e.Handled = true;
    }

    private void OnReelPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        FinishPointerInteraction(e, cancelled: false);
    }

    private void OnReelPointerCancelled(object sender, PointerRoutedEventArgs e)
    {
        FinishPointerInteraction(e, cancelled: true);
    }

    private void FinishPointerInteraction(PointerRoutedEventArgs e, bool cancelled)
    {
        if (_activeCol < 0)
        {
            return;
        }

        int col = _activeCol;
        float curY = (float)e.GetCurrentPoint(this).Position.Y;
        RecordVelocitySample(curY);
        float vyDip = ComputeVelocityDipPerSec();
        float vyItems = -vyDip / DragRowDip;

        int cnt = ColumnCount(col);
        float cy = (float)ActualHeight * 0.5f;
        float drumR = RadiusRows * RowDip;
        int prevDayCount = (col == 0 || col == 2) ? DaysInCurrentMonth() : 0;

        if (_maxDragDeltaDip < 4f && !cancelled)
        {
            // Tap above or below the selection band spins that entry smoothly into center
            float normY = Math.Clamp((curY - cy) / drumR, -0.98f, 0.98f);
            int deltaRows = (int)MathF.Round(MathF.Asin(normY) / RowAngleRad);
            int landed = (int)MathF.Round(_springs[col].X + deltaRows);
            _targets[col] = IsCyclic(col) ? landed : Math.Clamp(landed, 0, cnt - 1);
        }
        else
        {
            // Exponential friction landing (integral of v * e^-3t = v / 3.0)
            float predicted = _springs[col].X + vyItems / 3.0f;
            int landed = (int)MathF.Round(predicted);
            _targets[col] = IsCyclic(col) ? landed : Math.Clamp(landed, 0, cnt - 1);
            _springs[col].V = vyItems * 0.55f;
        }

        _activeCol = -1;
        ReleasePointerCapture(e.Pointer);
        if (col == 0 || col == 2)
        {
            ClampDayIfMonthShortened(prevDayCount);
        }

        NotifyDateChanged();
        _animHandle.Schedule();
        e.Handled = true;
    }

    private void OnReelPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        float w = (float)ActualWidth;
        if (w <= 1f)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(this);
        int wheelDelta = point.Properties.MouseWheelDelta;
        if (wheelDelta == 0)
        {
            return;
        }

        int col = Math.Clamp((int)(point.Position.X / (w / 3f)), 0, 2);
        int notches = Math.Max(1, Math.Abs(wheelDelta) / 120);
        int deltaRows = wheelDelta > 0 ? -notches : notches;

        int cnt = ColumnCount(col);
        int prevDayCount = (col == 0 || col == 2) ? DaysInCurrentMonth() : 0;

        int landed = (int)MathF.Round(_targets[col]) + deltaRows;
        _targets[col] = IsCyclic(col) ? landed : Math.Clamp(landed, 0, cnt - 1);

        if (col == 0 || col == 2)
        {
            ClampDayIfMonthShortened(prevDayCount);
        }

        NotifyDateChanged();
        if (GlassConfig.IsReducedMotion())
        {
            _springs[col].Snap(_targets[col]);
            InvalidateCanvas();
        }
        else
        {
            _animHandle.Schedule();
        }

        e.Handled = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double targetW = double.IsNaN(Width) ? 310.0 : Width;
        double targetH = double.IsNaN(Height) ? 228.0 : Height;
        double w = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? targetW
            : Math.Min(targetW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) || availableSize.Height <= 0
            ? targetH
            : Math.Min(targetH, availableSize.Height);

        var desired = new Size(Math.Max(w, 1.0), Math.Max(h, 1.0));
        base.MeasureOverride(desired);
        return desired;
    }

    private void InvalidateCanvas()
    {
        _canvas.Invalidate();
    }

    private void DrawDrumRows(CanvasDrawingSession session, ICanvasResourceCreator creator, float w, float h, bool inLensBand)
    {
        var p = GlassConfig.Palette;
        float drumR = RadiusRows * RowDip;
        float eyeD = DepthRadii * drumR;
        float colW = w / 3f;
        float cy = h * 0.5f;

        for (int c = 0; c < 3; c++)
        {
            float colCx = colW * (c + 0.5f);
            float pos = _springs[c].X;
            int baseIdx = (int)MathF.Round(pos);

            for (int k = -SideRows; k <= SideRows; k++)
            {
                int idx = baseIdx + k;
                string label = LabelAt(c, idx);
                if (string.IsNullOrEmpty(label))
                {
                    continue;
                }

                float off = idx - pos;
                float theta = off * RowAngleRad;
                if (MathF.Abs(theta) >= (MathF.PI * 0.5f - 0.01f))
                {
                    continue;
                }

                float cosT = MathF.Cos(theta);
                float sinT = MathF.Sin(theta);
                float y = cy + drumR * sinT;
                if (inLensBand && MathF.Abs(y - cy) > RowDip * 1.25f)
                {
                    continue;
                }

                float persp = eyeD / (eyeD + drumR * (1f - cosT));
                float sx = persp;
                float sy = Math.Max(persp * cosT, 0.05f);
                float alpha = inLensBand
                    ? 1f
                    : Math.Clamp(MathF.Pow(Math.Max(cosT, 0f), FadeExp), 0f, 1f);
                if (alpha <= 0.01f)
                {
                    continue;
                }

                Color textColor = GlassColor.WithAlpha(inLensBand ? p.Text : p.TextMuted, alpha);
                var layout = GetOrCreateLabelLayout(creator, label);

                Matrix3x2 saved = session.Transform;
                session.Transform = Matrix3x2.CreateScale(sx, sy)
                    * Matrix3x2.CreateTranslation(colCx, y)
                    * saved;
                session.DrawTextLayout(layout, -LabelBoxW * 0.5f, -LabelBoxH * 0.5f, textColor);
                session.Transform = saved;
            }
        }
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 1f || h <= 1f)
        {
            return;
        }

        var session = args.DrawingSession;
        var p = GlassConfig.Palette;

        EnsureBandGeometries(sender, w, h);
        var bandGeom = _cachedBandGeom!;
        var outerGeom = _cachedOuterGeom!;

        // 1. Quiet flat selection band across all 3 reels
        Color bandColor = p.IsDark
            ? GlassColor.WithAlpha(GlassColor.White, 0.10f)
            : GlassColor.WithAlpha(GlassColor.Black, 0.055f);
        session.FillGeometry(bandGeom, bandColor);

        // 2. Outer 3D drum rows (excluded from band so center rows never double-paint)
        using (session.CreateLayer(1f, outerGeom))
        {
            DrawDrumRows(session, sender, w, h, inLensBand: false);
        }

        // 3. Sharp full-contrast copy clipped cleanly inside the selection band
        using (session.CreateLayer(1f, bandGeom))
        {
            DrawDrumRows(session, sender, w, h, inLensBand: true);
        }
    }
}
