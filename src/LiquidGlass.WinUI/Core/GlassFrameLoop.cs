using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace LiquidGlass.WinUI.Core;

/// <summary>
/// Zero-cost-at-rest WinUI 3 animation driver backed by <see cref="CompositionTarget.Rendering"/>.
/// Uses per-UI-thread <see cref="ThreadStaticAttribute"/> state for multi-window safety, hooks
/// <c>CompositionTarget.Rendering</c> only while at least one control has unsettled springs or active
/// motion, and immediately detaches when all callbacks report settled (<see langword="false"/>).
/// </summary>
public static class GlassFrameLoop
{
    private sealed class Entry
    {
        public required Func<float, bool> Callback;
        public LoopState? Owner;
        public long LastTicks;
        public int ScheduleGeneration;
        public bool Active;
    }

    private sealed class LoopState
    {
        public readonly List<Entry> Active = new();
        public readonly List<Entry> Scratch = new();
        public bool Hooked;

        public void EnsureHooked()
        {
            if (!Hooked && Active.Count > 0)
            {
                CompositionTarget.Rendering += OnRendering;
                Hooked = true;
            }
        }

        public void UnhookIfIdle()
        {
            if (Active.Count == 0 && Hooked)
            {
                CompositionTarget.Rendering -= OnRendering;
                Hooked = false;
            }
        }

        private void OnRendering(object? sender, object e)
        {
            if (Active.Count == 0)
            {
                UnhookIfIdle();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            Scratch.Clear();
            Scratch.AddRange(Active);
            try
            {
                for (int i = 0; i < Scratch.Count; i++)
                {
                    var entry = Scratch[i];
                    if (!entry.Active) continue;

                    float dt = entry.LastTicks == 0
                        ? 1f / 60f
                        : Math.Clamp((float)((now - entry.LastTicks) * s_invFreq), 0f, 1f / 30f);
                    entry.LastTicks = now;
                    int genBefore = entry.ScheduleGeneration;

                    bool keepRunning;
                    try
                    {
                        keepRunning = entry.Callback(dt);
                    }
                    catch
                    {
                        keepRunning = false;
                    }

                    // Preserve entry if the callback explicitly rescheduled itself before returning false
                    if (!keepRunning && entry.ScheduleGeneration == genBefore)
                    {
                        entry.Active = false;
                        entry.LastTicks = 0;
                        entry.Owner = null;
                        Active.Remove(entry);
                    }
                }
            }
            finally
            {
                Scratch.Clear();
            }

            UnhookIfIdle();
        }
    }

    private static readonly double s_invFreq = 1.0 / Stopwatch.Frequency;

    [ThreadStatic]
    private static LoopState? t_state;

    private static LoopState CurrentState => t_state ??= new LoopState();

    /// <summary>Monotonic high-resolution timestamp in seconds.</summary>
    public static double NowSeconds => Stopwatch.GetTimestamp() * s_invFreq;

    /// <summary>Monotonic high-resolution timestamp in milliseconds.</summary>
    public static long NowMilliseconds => (long)(Stopwatch.GetTimestamp() * s_invFreq * 1000.0);

    public static GlassAnimationHandle Create(Func<float, bool> onTick) => new(onTick);

    internal static void Activate(GlassAnimationHandle handle)
    {
        Entry entry = handle.Entry;
        entry.ScheduleGeneration++;

        LoopState state = CurrentState;
        if (entry.Active)
        {
            if (ReferenceEquals(entry.Owner, state))
            {
                state.EnsureHooked();
                return;
            }

            // Re-homed across UI threads: detach from previous state before adding to current thread
            entry.Owner?.Active.Remove(entry);
            entry.Owner?.UnhookIfIdle();
        }

        entry.Active = true;
        entry.LastTicks = 0;
        entry.Owner = state;
        state.Active.Add(entry);
        state.EnsureHooked();
    }

    internal static void Deactivate(GlassAnimationHandle handle)
    {
        Entry entry = handle.Entry;
        if (!entry.Active) return;

        LoopState? owner = entry.Owner ?? t_state;
        entry.Active = false;
        entry.LastTicks = 0;
        entry.Owner = null;
        if (owner != null)
        {
            owner.Active.Remove(entry);
            owner.UnhookIfIdle();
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
