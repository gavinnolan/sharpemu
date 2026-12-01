// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SharpEmu.Libs.Kernel;

// LOCAL DIAGNOSTIC (SHARPEMU_DIAG_GUEST_FRAME_CLOCK=1): a guest clock that can be held to one small step per rendered frame.
// GTA VI decodes one Bink frame of a credit card per frame it renders and advances its cutscene by the time it measures
// between frames (capped near 1/3 s); at a frame every few seconds a card's slot passes in a handful of frames, so only its
// first frames are ever shown. While FrameLockedAudio's movie mode is on (a card decodes, or its open waits in the movie
// queue), every guest time source - the rewritten RDTSC (GuestFrameClockThunk), sceKernelReadTsc,
// sceKernelGetProcessTimeCounter, process time and the monotonic clocks - advances at most one movie step
// (SHARPEMU_DIAG_AUDIO_PER_FLIP_MS_DURING_MOVIE, default 33 ms) per guest flip; at all other times it is real time.
// The value is min(baseValue + (hostTsc - baseHost), cap) in host TSC ticks, rebased at every flip, so it stays continuous
// and monotonic; a cap held for over 30 s without a flip creeps forward at 2% of real time so a wait on guest time cannot
// stall the frame that would lift it.
internal static unsafe class GuestFrameClock
{
    public static readonly bool Enabled =
        Environment.GetEnvironmentVariable("SHARPEMU_DIAG_GUEST_FRAME_CLOCK") == "1" && KernelRuntimeCompatExports.HostTscIsRdtsc;

    // Read lock-free by the native thunk: +0 sequence (int, odd while written), +8 base host TSC, +16 value at the base,
    // +24 cap, +32 guest TSC multiplier (32.32; 1 << 32 when the guest reads the host rate).
    public static readonly ulong* State;

    // What the thunk returns: guest TSC ticks at this rate.
    public static readonly ulong ThunkFrequency;

    private static readonly object Gate = new();
    private static readonly ulong StepHostTicks;
    private static readonly ulong StartValue;
    private static ulong _lastFlipHost;
    private static bool _movieMode;

    static GuestFrameClock()
    {
        if (!Enabled)
        {
            return;
        }

        State = (ulong*)NativeMemory.AlignedAlloc(64, 64);
        NativeMemory.Clear(State, 64);
        KernelRuntimeCompatExports.TryReadHostTsc(out var now);
        State[1] = now;
        State[2] = now;
        State[3] = ulong.MaxValue;
        var multiplier = KernelRuntimeCompatExports.GuestTscMultiplier;
        State[4] = multiplier != 0 ? multiplier : 1UL << 32;
        ThunkFrequency = multiplier != 0 ? KernelRuntimeCompatExports.GuestTscFrequency : KernelRuntimeCompatExports.HostTscFrequency;
        StartValue = now;
        _lastFlipHost = now;
        var stepMs = double.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_DIAG_AUDIO_PER_FLIP_MS_DURING_MOVIE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0 ? ms : 33;
        StepHostTicks = (ulong)(stepMs / 1000.0 * KernelRuntimeCompatExports.HostTscFrequency);
        Console.Error.WriteLine($"[LOADER][INFO] Guest frame clock: {stepMs:F0} ms of guest time per flip while a credit card plays.");
        new Thread(Creep) { IsBackground = true, Name = "SharpEmu-GuestFrameClock" }.Start();
    }

    public static ulong HostFrequency => KernelRuntimeCompatExports.HostTscFrequency;

    // The clock in host TSC ticks.
    public static ulong ReadHost()
    {
        var sequence = (int*)State;
        while (true)
        {
            var before = Volatile.Read(ref *sequence);
            if ((before & 1) != 0)
            {
                Thread.SpinWait(4);
                continue;
            }

            KernelRuntimeCompatExports.TryReadHostTsc(out var now);
            var baseHost = State[1];
            var baseValue = State[2];
            var cap = State[3];
            if (Volatile.Read(ref *sequence) == before)
            {
                var linear = baseValue + (now >= baseHost ? now - baseHost : 0);
                return Math.Min(linear, cap);
            }
        }
    }

    public static ulong ReadGuestTsc() => KernelRuntimeCompatExports.ScaleTsc(ReadHost(), State[4]);

    // Host ticks since the clock started, for process time and the monotonic clocks.
    public static ulong ElapsedHostTicks() => ReadHost() - StartValue;

    public static void NoteFlip(bool movieMode)
    {
        if (!Enabled)
        {
            return;
        }

        lock (Gate)
        {
            KernelRuntimeCompatExports.TryReadHostTsc(out var now);
            var current = Math.Min(State[2] + (now >= State[1] ? now - State[1] : 0), State[3]);
            Write(now, current, movieMode ? current + StepHostTicks : ulong.MaxValue);
            _lastFlipHost = now;
            if (movieMode != _movieMode)
            {
                _movieMode = movieMode;
                Console.Error.WriteLine($"[LOADER][INFO] Guest frame clock: {(movieMode ? "held to the movie step" : "real time")}.");
            }
        }
    }

    private static void Write(ulong baseHost, ulong baseValue, ulong cap)
    {
        var sequence = (int*)State;
        Interlocked.Increment(ref *sequence);
        State[1] = baseHost;
        State[2] = baseValue;
        State[3] = cap;
        Volatile.Write(ref *sequence, *sequence + 1);
    }

    private static void Creep()
    {
        var hostPerSecond = KernelRuntimeCompatExports.HostTscFrequency;
        while (true)
        {
            Thread.Sleep(100);
            lock (Gate)
            {
                if (State[3] == ulong.MaxValue)
                {
                    continue;
                }

                KernelRuntimeCompatExports.TryReadHostTsc(out var now);
                if (now - _lastFlipHost < 30 * hostPerSecond)
                {
                    continue;
                }

                var current = Math.Min(State[2] + (now >= State[1] ? now - State[1] : 0), State[3]);
                Write(now, current, State[3] + hostPerSecond / 500);
            }
        }
    }
}
