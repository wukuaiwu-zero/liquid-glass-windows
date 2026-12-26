using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Rolling digit drum display matching Liquid Glass UI's <c>GlassCounter</c>.
/// Every digit spins independently on its own damped spring drum (<c>omega = 13, zeta = 0.88</c>)
/// using cached tabular-figure <see cref="CanvasTextLayout"/> glyphs for zero per-frame allocations at 120Hz.
/// </summary>
public class GlassCounter : UserControl
{
    private static readonly SpringParams DrumSpring = new(13f, 0.88f);
    private static readonly string[] DigitStrings = { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9" };

    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly List<SpringState> _digitSprings = new() { new SpringState(0f, 0f) };
    private readonly List<float> _digitTargets = new() { 0f };
    private readonly Action _themeListener;

    private readonly CanvasTextLayout?[] _digitLayouts = new CanvasTextLayout?[10];
    private readonly Dictionary<char, CanvasTextLayout> _punctLayouts = new();
    private CanvasDevice? _cachedDevice;
    private CanvasTextFormat? _mainFormat;
    private CanvasTextFormat? _suffixFormat;
    private CanvasTypography? _typography;
    private CanvasTextLayout? _suffixLayout;
    private string? _cachedFontFamily;
    private float _cachedFontSize = -1f;
    private float _cachedSuffixScale = -1f;
    private string? _cachedSuffix;
    private float _digitW;
    private float _lineH;
    private float _mainBaseline;
    private float _suffixW;
    private float _suffixBaseline;

    private float _fontSizeDip = 44f;
    private Color? _customTextColor;
    private string _suffix = string.Empty;
    private float _suffixScale = 0.44f;
    private int _decimalPlaces;
    private string _formatted = "0";
    private bool _canvasHooked;

    public float FontSizeDip
    {
        get => _fontSizeDip;
        set
        {
            float clamped = Math.Max(6f, value);
            if (MathF.Abs(_fontSizeDip - clamped) > 0.0001f)
            {
                _fontSizeDip = clamped;
                InvalidateMeasure();
                _canvas.Invalidate();
            }
        }
    }

    public Color TextColor
    {
        get => _customTextColor ?? GlassConfig.Palette.Text;
        set
        {
            _customTextColor = value;
            _canvas.Invalidate();
        }
    }

    public string Suffix
    {
        get => _suffix;
        set
        {
            string normalized = value ?? string.Empty;
            if (!string.Equals(_suffix, normalized, StringComparison.Ordinal))
            {
                _suffix = normalized;
                InvalidateMeasure();
                _canvas.Invalidate();
            }
        }
    }

    public float SuffixScale
    {
        get => _suffixScale;
        set
        {
            float clamped = Math.Clamp(value, 0.1f, 2f);
            if (MathF.Abs(_suffixScale - clamped) > 0.0001f)
            {
                _suffixScale = clamped;
                InvalidateMeasure();
                _canvas.Invalidate();
            }
        }
    }

    public int DecimalPlaces
    {
        get => _decimalPlaces;
        set => _decimalPlaces = Math.Clamp(value, 0, 8);
    }

    public GlassCounter()
    {
        _themeListener = OnThemeChanged;
        _animHandle = GlassFrameLoop.Create(OnTick);

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        Content = _canvas;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.AddThemeListener(_themeListener);
        if (!_canvasHooked)
        {
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }
        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.RemoveThemeListener(_themeListener);
        _animHandle.Stop();
        if (_canvasHooked)
        {
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }
        DisposeTextCache();
    }

    private void OnThemeChanged()
    {
        _canvas.Invalidate();
    }

    public void SetValue(double value, bool animate = true)
    {
        string next = _decimalPlaces > 0
            ? value.ToString($"N{_decimalPlaces}", CultureInfo.InvariantCulture)
            : value.ToString("N0", CultureInfo.InvariantCulture);

        if (string.Equals(next, _formatted, StringComparison.Ordinal) && _digitSprings.Count == next.Length)
        {
            return;
        }

        _formatted = next;
        _digitTargets.Clear();
        for (int i = 0; i < next.Length; i++)
        {
            char ch = next[i];
            _digitTargets.Add(char.IsDigit(ch) ? (float)(ch - '0') : -1f);
        }

        while (_digitSprings.Count < _digitTargets.Count)
        {
            int idx = _digitSprings.Count;
            float initVal = (!animate || _digitTargets[idx] < 0f) ? _digitTargets[idx] : 0f;
            _digitSprings.Add(new SpringState(initVal, 0f));
        }

        if (_digitSprings.Count > _digitTargets.Count)
        {
            int removeCount = _digitSprings.Count - _digitTargets.Count;
            _digitSprings.RemoveRange(0, removeCount);
        }

        if (!animate || GlassConfig.IsReducedMotion())
        {
            for (int i = 0; i < _digitTargets.Count; i++)
            {
                _digitSprings[i].Snap(_digitTargets[i]);
            }
            _animHandle.Stop();
            InvalidateMeasure();
            _canvas.Invalidate();
            return;
        }

        InvalidateMeasure();
        _animHandle.Schedule();
    }

    private bool OnTick(float dt)
    {
        bool moving = false;
        bool reduced = GlassConfig.IsReducedMotion();
        for (int i = 0; i < _digitTargets.Count && i < _digitSprings.Count; i++)
        {
            float target = _digitTargets[i];
            if (target >= 0f)
            {
                if (_digitSprings[i].Step(target, DrumSpring, dt, reduced))
                {
                    moving = true;
                }
            }
            else
            {
                _digitSprings[i].Snap(target);
            }
        }

        _canvas.Invalidate();
        return moving;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        float measuredW;
        float measuredH;
        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            EnsureTextCache(device);
            measuredW = ComputeTotalWidth(device) + 4f;
            measuredH = _lineH * 1.15f;
        }
        catch
        {
            measuredW = _formatted.Length * _fontSizeDip * 0.62f
                + (string.IsNullOrEmpty(_suffix) ? 0f : 6f + _suffix.Length * _fontSizeDip * _suffixScale * 0.58f)
                + 4f;
            measuredH = _fontSizeDip * 1.32f;
        }

        float padW = (float)(Padding.Left + Padding.Right);
        float padH = (float)(Padding.Top + Padding.Bottom);
        double totalW = measuredW + padW;
        double totalH = measuredH + padH;
        double w = double.IsInfinity(availableSize.Width) ? totalW : Math.Min(totalW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? totalH : Math.Min(totalH, availableSize.Height);
        var desired = new Size(Math.Max(1.0, w), Math.Max(1.0, h));
        base.MeasureOverride(desired);
        return desired;
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 0f || h <= 0f) return;

        EnsureTextCache(sender);

        CanvasDrawingSession session = args.DrawingSession;
        Color color = TextColor;
        float baseAlpha = color.A * (1f / 255f);

        float totalW = ComputeTotalWidth(sender);
        float x = (w - totalW) * 0.5f;
        float topY = (h - _lineH) * 0.5f;
        float mainBaselineY = topY + _mainBaseline;

        var clipRect = new Rect(0, h * 0.5f - _lineH * 0.62f, w, _lineH * 1.24f);
        using (session.CreateLayer(1.0f, clipRect))
        {
            for (int i = 0; i < _formatted.Length; i++)
            {
                char ch = _formatted[i];
                if (char.IsDigit(ch) && i < _digitSprings.Count)
                {
                    float v = Math.Clamp(_digitSprings[i].X, 0f, 9f);
                    int baseDigit = (int)v;
                    float frac = v - baseDigit;

                    if (frac < 0.999f)
                    {
                        CanvasTextLayout? layout = _digitLayouts[baseDigit];
                        if (layout != null)
                        {
                            session.DrawTextLayout(
                                layout,
                                x,
                                topY - frac * _lineH,
                                GlassColor.WithAlpha(color, baseAlpha * (1f - frac * 0.6f)));
                        }
                    }

                    if (frac > 0.001f && baseDigit < 9)
                    {
                        CanvasTextLayout? nextLayout = _digitLayouts[baseDigit + 1];
                        if (nextLayout != null)
                        {
                            session.DrawTextLayout(
                                nextLayout,
                                x,
                                topY + (1f - frac) * _lineH,
                                GlassColor.WithAlpha(color, baseAlpha * (0.4f + frac * 0.6f)));
                        }
                    }

                    x += _digitW;
                }
                else
                {
                    CanvasTextLayout chLayout = GetOrCreatePunctLayout(sender, ch);
                    session.DrawTextLayout(chLayout, x, topY, color);
                    x += (float)chLayout.LayoutBoundsIncludingTrailingWhitespace.Width;
                }
            }
        }

        if (_suffixLayout != null)
        {
            x += 6f;
            session.DrawTextLayout(_suffixLayout, x, mainBaselineY - _suffixBaseline, GlassConfig.Palette.TextMuted);
        }
    }

    private void EnsureTextCache(ICanvasResourceCreator creator)
    {
        CanvasDevice device = creator.Device;
        string fontFamily = GlassConfig.FontFamily;
        bool mainChanged = !ReferenceEquals(_cachedDevice, device)
            || !string.Equals(_cachedFontFamily, fontFamily, StringComparison.Ordinal)
            || MathF.Abs(_cachedFontSize - _fontSizeDip) > 0.0001f
            || _mainFormat == null
            || _digitLayouts[0] == null;

        if (mainChanged)
        {
            DisposeTextCache();
            _cachedDevice = device;
            _cachedFontFamily = fontFamily;
            _cachedFontSize = _fontSizeDip;

            _typography = new CanvasTypography();
            _typography.AddFeature(CanvasTypographyFeatureName.TabularFigures, 1);

            _mainFormat = new CanvasTextFormat
            {
                FontFamily = fontFamily,
                FontSize = _fontSizeDip,
                FontWeight = FontWeights.Bold,
                WordWrapping = CanvasWordWrapping.NoWrap
            };

            for (int d = 0; d < 10; d++)
            {
                var layout = new CanvasTextLayout(creator, DigitStrings[d], _mainFormat, 0f, 0f);
                layout.SetTypography(0, 1, _typography);
                _digitLayouts[d] = layout;
            }

            CanvasTextLayout zero = _digitLayouts[0]!;
            _digitW = (float)zero.LayoutBoundsIncludingTrailingWhitespace.Width;
            _lineH = zero.LineMetrics.Length > 0
                ? zero.LineMetrics[0].Height
                : Math.Max(_fontSizeDip * 1.15f, (float)zero.LayoutBounds.Height);
            _mainBaseline = zero.LineMetrics.Length > 0
                ? zero.LineMetrics[0].Baseline
                : _lineH * 0.8f;
        }

        bool suffixChanged = mainChanged
            || MathF.Abs(_cachedSuffixScale - _suffixScale) > 0.0001f
            || !string.Equals(_cachedSuffix, _suffix, StringComparison.Ordinal);

        if (suffixChanged)
        {
            _suffixLayout?.Dispose();
            _suffixLayout = null;
            _suffixFormat?.Dispose();
            _suffixFormat = null;
            _cachedSuffixScale = _suffixScale;
            _cachedSuffix = _suffix;
            _suffixW = 0f;
            _suffixBaseline = 0f;

            if (!string.IsNullOrEmpty(_suffix))
            {
                _suffixFormat = new CanvasTextFormat
                {
                    FontFamily = fontFamily,
                    FontSize = Math.Max(4f, _fontSizeDip * _suffixScale),
                    FontWeight = FontWeights.Normal,
                    WordWrapping = CanvasWordWrapping.NoWrap
                };
                _suffixLayout = new CanvasTextLayout(creator, _suffix, _suffixFormat, 0f, 0f);
                _suffixW = (float)_suffixLayout.LayoutBoundsIncludingTrailingWhitespace.Width;
                _suffixBaseline = _suffixLayout.LineMetrics.Length > 0
                    ? _suffixLayout.LineMetrics[0].Baseline
                    : (float)_suffixLayout.LayoutBounds.Height * 0.8f;
            }
        }
    }

    private float ComputeTotalWidth(ICanvasResourceCreator creator)
    {
        float totalW = 0f;
        for (int i = 0; i < _formatted.Length; i++)
        {
            char ch = _formatted[i];
            if (char.IsDigit(ch))
            {
                totalW += _digitW;
            }
            else
            {
                CanvasTextLayout chLayout = GetOrCreatePunctLayout(creator, ch);
                totalW += (float)chLayout.LayoutBoundsIncludingTrailingWhitespace.Width;
            }
        }

        if (_suffixLayout != null)
        {
            totalW += 6f + _suffixW;
        }

        return totalW;
    }

    private CanvasTextLayout GetOrCreatePunctLayout(ICanvasResourceCreator creator, char ch)
    {
        if (!_punctLayouts.TryGetValue(ch, out CanvasTextLayout? layout))
        {
            layout = new CanvasTextLayout(creator, ch.ToString(), _mainFormat!, 0f, 0f);
            layout.SetTypography(0, 1, _typography!);
            _punctLayouts[ch] = layout;
        }
        return layout;
    }

    private void DisposeTextCache()
    {
        for (int i = 0; i < 10; i++)
        {
            _digitLayouts[i]?.Dispose();
            _digitLayouts[i] = null;
        }

        foreach (CanvasTextLayout layout in _punctLayouts.Values)
        {
            layout.Dispose();
        }
        _punctLayouts.Clear();

        _suffixLayout?.Dispose();
        _suffixLayout = null;
        _suffixFormat?.Dispose();
        _suffixFormat = null;
        _mainFormat?.Dispose();
        _mainFormat = null;
        _typography?.Dispose();
        _typography = null;
        _cachedDevice = null;
    }
}

/// <summary>
/// Reveals text letter-by-letter out of a soft fade and upward rise whenever the label changes.
/// Caches per-glyph <see cref="CanvasTextLayout"/> instances for zero per-frame allocations at 120Hz.
/// Matches <c>GlassSwapText</c> in liquid-glass-android.
/// </summary>
public class GlassSwapText : UserControl
{
    private readonly CanvasControl _canvas;
    private readonly GlassFrameLoop.GlassAnimationHandle _animHandle;
    private readonly Action _themeListener;

    private CanvasDevice? _cachedDevice;
    private CanvasTextFormat? _format;
    private CanvasTextLayout? _fullLayout;
    private CanvasTextLayout?[] _charLayouts = Array.Empty<CanvasTextLayout?>();
    private float[] _charX = Array.Empty<float>();
    private string? _cachedText;
    private string? _cachedFontFamily;
    private float _cachedFontSize = -1f;
    private bool _cachedBold;
    private float _totalW;
    private float _lineH;

    private float _fontSizeDip = 15f;
    private Color? _customTextColor;
    private bool _isBold = true;
    private string _text = string.Empty;
    private double _swapStartSec;
    private bool _animating;
    private bool _canvasHooked;

    public float FontSizeDip
    {
        get => _fontSizeDip;
        set
        {
            float clamped = Math.Max(6f, value);
            if (MathF.Abs(_fontSizeDip - clamped) > 0.0001f)
            {
                _fontSizeDip = clamped;
                InvalidateMeasure();
                _canvas.Invalidate();
            }
        }
    }

    public Color TextColor
    {
        get => _customTextColor ?? GlassConfig.Palette.Text;
        set
        {
            _customTextColor = value;
            _canvas.Invalidate();
        }
    }

    public bool IsBold
    {
        get => _isBold;
        set
        {
            if (_isBold != value)
            {
                _isBold = value;
                InvalidateMeasure();
                _canvas.Invalidate();
            }
        }
    }

    public string Text
    {
        get => _text;
        set => SetTextAnimated(value ?? string.Empty, animate: false);
    }

    public GlassSwapText()
    {
        _themeListener = OnThemeChanged;
        _animHandle = GlassFrameLoop.Create(OnTick);

        _canvas = new CanvasControl
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        Content = _canvas;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.AddThemeListener(_themeListener);
        if (!_canvasHooked)
        {
            _canvas.Draw += OnCanvasDraw;
            _canvasHooked = true;
        }
        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        GlassConfig.RemoveThemeListener(_themeListener);
        _animating = false;
        _animHandle.Stop();
        if (_canvasHooked)
        {
            _canvas.Draw -= OnCanvasDraw;
            _canvasHooked = false;
        }
        DisposeTextCache();
    }

    private void OnThemeChanged()
    {
        _canvas.Invalidate();
    }

    public void SetTextAnimated(string value, bool animate = true)
    {
        string normalized = value ?? string.Empty;
        if (string.Equals(normalized, _text, StringComparison.Ordinal))
        {
            return;
        }

        _text = normalized;
        InvalidateMeasure();
        if (!animate || GlassConfig.IsReducedMotion() || _text.Length == 0)
        {
            _animating = false;
            _animHandle.Stop();
            _canvas.Invalidate();
            return;
        }

        _swapStartSec = GlassFrameLoop.NowSeconds;
        _animating = true;
        _animHandle.Schedule();
    }

    private bool OnTick(float dt)
    {
        double elapsed = GlassFrameLoop.NowSeconds - _swapStartSec;
        double total = 0.36 + _text.Length * 0.012;
        _canvas.Invalidate();
        if (elapsed < total)
        {
            return true;
        }

        _animating = false;
        return false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        float measuredW;
        float measuredH;
        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            EnsureTextCache(device);
            measuredW = _totalW;
            measuredH = _lineH * 1.25f;
        }
        catch
        {
            measuredW = _text.Length * _fontSizeDip * 0.58f;
            measuredH = _fontSizeDip * 1.45f;
        }

        float padW = (float)(Padding.Left + Padding.Right);
        float padH = (float)(Padding.Top + Padding.Bottom);
        double totalW = measuredW + padW;
        double totalH = measuredH + padH;
        double w = double.IsInfinity(availableSize.Width) ? totalW : Math.Min(totalW, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? totalH : Math.Min(totalH, availableSize.Height);
        var desired = new Size(Math.Max(1.0, w), Math.Max(1.0, h));
        base.MeasureOverride(desired);
        return desired;
    }

    private void OnCanvasDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_text.Length == 0) return;

        float w = (float)sender.Size.Width;
        float h = (float)sender.Size.Height;
        if (w <= 0f || h <= 0f) return;

        EnsureTextCache(sender);
        if (_fullLayout == null) return;

        CanvasDrawingSession session = args.DrawingSession;
        Color color = TextColor;
        float startX = (w - _totalW) * 0.5f;
        float topY = (h - _lineH) * 0.5f;

        if (!_animating)
        {
            session.DrawTextLayout(_fullLayout, startX, topY, color);
            return;
        }

        double elapsed = GlassFrameLoop.NowSeconds - _swapStartSec;
        float baseAlpha = color.A * (1f / 255f);

        for (int i = 0; i < _charLayouts.Length; i++)
        {
            CanvasTextLayout? glyph = _charLayouts[i];
            if (glyph == null) continue;

            float delay = i * 0.012f;
            float p = Math.Clamp((float)((elapsed - delay) / 0.28), 0f, 1f);
            float inv = 1f - p;
            float ease = 1f - inv * inv * inv;
            float dy = (1f - ease) * 6f;

            session.DrawTextLayout(
                glyph,
                startX + _charX[i],
                topY + dy,
                GlassColor.WithAlpha(color, baseAlpha * ease));
        }
    }

    private void EnsureTextCache(ICanvasResourceCreator creator)
    {
        CanvasDevice device = creator.Device;
        string fontFamily = GlassConfig.FontFamily;
        bool changed = !ReferenceEquals(_cachedDevice, device)
            || !string.Equals(_cachedText, _text, StringComparison.Ordinal)
            || !string.Equals(_cachedFontFamily, fontFamily, StringComparison.Ordinal)
            || MathF.Abs(_cachedFontSize - _fontSizeDip) > 0.0001f
            || _cachedBold != _isBold
            || _format == null;

        if (!changed) return;

        DisposeTextCache();
        _cachedDevice = device;
        _cachedText = _text;
        _cachedFontFamily = fontFamily;
        _cachedFontSize = _fontSizeDip;
        _cachedBold = _isBold;

        _format = new CanvasTextFormat
        {
            FontFamily = fontFamily,
            FontSize = _fontSizeDip,
            FontWeight = _isBold ? FontWeights.Bold : FontWeights.Normal,
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        if (_text.Length == 0)
        {
            using var spaceLayout = new CanvasTextLayout(creator, " ", _format, 0f, 0f);
            _totalW = 0f;
            _lineH = spaceLayout.LineMetrics.Length > 0
                ? spaceLayout.LineMetrics[0].Height
                : _fontSizeDip * 1.2f;
            return;
        }

        _fullLayout = new CanvasTextLayout(creator, _text, _format, 0f, 0f);
        _totalW = (float)_fullLayout.LayoutBoundsIncludingTrailingWhitespace.Width;
        _lineH = _fullLayout.LineMetrics.Length > 0
            ? _fullLayout.LineMetrics[0].Height
            : Math.Max(_fontSizeDip * 1.2f, (float)_fullLayout.LayoutBounds.Height);

        _charLayouts = new CanvasTextLayout?[_text.Length];
        _charX = new float[_text.Length];
        for (int i = 0; i < _text.Length; i++)
        {
            char ch = _text[i];
            int charLen = char.IsHighSurrogate(ch) && i + 1 < _text.Length && char.IsLowSurrogate(_text[i + 1]) ? 2 : 1;
            if (charLen == 1 && char.IsWhiteSpace(ch)) continue;

            Vector2 caret = _fullLayout.GetCaretPosition(i, trailingSideOfCharacter: false);
            _charX[i] = caret.X;
            _charLayouts[i] = new CanvasTextLayout(creator, _text.Substring(i, charLen), _format, 0f, 0f);
            if (charLen == 2)
            {
                i++;
            }
        }
    }

    private void DisposeTextCache()
    {
        for (int i = 0; i < _charLayouts.Length; i++)
        {
            _charLayouts[i]?.Dispose();
        }
        _charLayouts = Array.Empty<CanvasTextLayout?>();
        _charX = Array.Empty<float>();

        _fullLayout?.Dispose();
        _fullLayout = null;
        _format?.Dispose();
        _format = null;
        _cachedDevice = null;
    }
}
