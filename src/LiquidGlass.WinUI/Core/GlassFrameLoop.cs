using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Zero-cost-at-rest WinUI 3 animation driver backed by <see cref="CompositionTarget.Rendering"/>.
/// Hooks <c>CompositionTarget.Rendering</c> only while at least one control has unsettled springs
/// or active motion, and immediately detaches when all callbacks report settled (<see langword="false"/>).
/// </summary>
public static class GlassFrameLoop
{
    private sealed class Entry
    {
        public required Func<float, bool> Callback;
        public long LastTicks;
        public bool Active;
    }

    private static readonly List<Entry> s_active = new();
    private static readonly List<Entry> s_scratch = new();
    private static readonly double s_invFreq = 1.0 / Stopwatch.Frequency;
    private static bool s_hooked;

    /// <summary>Monotonic high-resolution timestamp in seconds.</summary>
    public static double NowSeconds => Stopwatch.GetTimestamp() * s_invFreq;

    /// <summary>Monotonic high-resolution timestamp in milliseconds.</summary>
    public static long NowMilliseconds => (long)(Stopwatch.GetTimestamp() * s_invFreq * 1000.0);

    public static GlassAnimationHandle Create(Func<float, bool> onTick) => new(onTick);

    internal static void Activate(GlassAnimationHandle handle)
    {
        if (handle.Entry.Active) return;
        handle.Entry.Active = true;
        handle.Entry.LastTicks = 0;
        s_active.Add(handle.Entry);
        EnsureHooked();
    }

    internal static void Deactivate(GlassAnimationHandle handle)
    {
        if (!handle.Entry.Active) return;
        handle.Entry.Active = false;
        handle.Entry.LastTicks = 0;
        s_active.Remove(handle.Entry);
        if (s_active.Count == 0 && s_hooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            s_hooked = false;
        }
    }

    private static void EnsureHooked()
    {
        if (!s_hooked && s_active.Count > 0)
        {
            CompositionTarget.Rendering += OnRendering;
            s_hooked = true;
        }
    }

    private static void OnRendering(object? sender, object e)
    {
        if (s_active.Count == 0)
        {
            CompositionTarget.Rendering -= OnRendering;
            s_hooked = false;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        s_scratch.Clear();
        s_scratch.AddRange(s_active);
        try
        {
            for (int i = 0; i < s_scratch.Count; i++)
            {
                var entry = s_scratch[i];
                if (!entry.Active) continue;

                float dt = entry.LastTicks == 0
                    ? 1f / 60f
                    : Math.Clamp((float)((now - entry.LastTicks) * s_invFreq), 0f, 1f / 30f);
                entry.LastTicks = now;

                bool keepRunning;
                try
                {
                    keepRunning = entry.Callback(dt);
                }
                catch
                {
                    keepRunning = false;
                }

                if (!keepRunning)
                {
                    entry.Active = false;
                    entry.LastTicks = 0;
                    s_active.Remove(entry);
                }
            }
        }
        finally
        {
            s_scratch.Clear();
        }

        if (s_active.Count == 0 && s_hooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            s_hooked = false;
        }
    }

    public sealed class GlassAnimationHandle
    {
        internal readonly Entry Entry;

        internal GlassAnimationHandle(Func<float, bool> callback)
        {
            Entry = new Entry { Callback = callback };
        }

        public bool IsRunning => Entry.Active;

        public void Schedule() => Activate(this);

        public void Stop() => Deactivate(this);
    }
}
