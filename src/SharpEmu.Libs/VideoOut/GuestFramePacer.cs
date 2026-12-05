// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using SharpEmu.HLE;

namespace SharpEmu.Libs.VideoOut;

// Once a frame has taken longer than its budget (250 ms of wall time by default) while the GPU command
// stream is still producing it, the guest clock stands still until that frame's flip (GuestClockHold, as while the stream
// waits for shader programs). A title whose scenes run on the clock (a cutscene's shots, a streamer that advances one stage
// per presented frame, exposure that adapts per frame) then has four frames per guest second (MinGuestFps) as its target: emulation slower than
// that plays its scenes in slow motion instead of skipping the streaming and per-frame work between their shots. Blocking
// audio outputs wait while it holds, as they do for the compile hold. The hold ends as soon as the stream stops producing
// (no queued work, or every queue blocked on a label), so a guest thread that waits on the clock before it submits more
// work cannot stall the frame it would complete. A stream blocked on a label while the GPU still runs work it submitted
// (gpuProducing) is producing as well: that frame waits on the emulated GPU, not on the guest, and the GPU finishes its work
// whatever the guest clock does. Without that, GPU-bound frames ran the clock for every second the stream waited on the
// GPU's labels: under one frame per guest second.
internal sealed class GuestFramePacer : IDisposable
{
    public const double DefaultMinGuestFps = 4;

    // SHARPEMU_MIN_GUEST_FPS: 0 turns the pacer off; another number sets the target (30 gives the guest one console frame of
    // time per frame, so scenes and their movies play frame for frame however slow the emulation is).
    public static double MinGuestFps { get; } = ParseMinGuestFps(Environment.GetEnvironmentVariable("SHARPEMU_MIN_GUEST_FPS"));

    internal static double ParseMinGuestFps(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out var fps) && double.IsFinite(fps) && fps >= 0
            ? fps
            : DefaultMinGuestFps;

    // SHARPEMU_GUEST_PACER_STRICT=1: a frame past its budget holds the clock until its flip whether or not the command stream
    // is producing, so the time the guest's own threads spend between submissions (HLE calls, guarded writes, its CPU work
    // slowed by the host) is not the game's either, and scenes and movies keep one budget of guest time per frame. A guest
    // thread may wait on the clock before it submits the rest of the frame (a timed sleep, a spin on the TSC): while the
    // stream does not produce, the held clock creeps, running for one pacer poll in every CreepPeriod, so such a wait still
    // ends, many times slower than its length, instead of never. The time a frame takes past its budget, creeps included,
    // comes off the next frames' running time (the frame's allowance, measured on the guest clock), so the guest clock
    // averages one budget per flip: a scene timed by the clock stays in step with a movie that decodes a frame per flip.
    public static bool Strict { get; } = Environment.GetEnvironmentVariable("SHARPEMU_GUEST_PACER_STRICT") == "1";
    private static readonly long CreepPeriod = Stopwatch.Frequency / 20;

    // SHARPEMU_CARD_FPS: while the title plays a movie the pacer can see (cardActive: GTA VI's credit cards, through
    // GtaMovieCommandWatch), the pacer runs strict at this rate, so the movie decodes frame for frame, and the rest of the
    // game keeps its usual pace. A movie paced only by the default four frames per guest second skips most of its frames
    // when the emulation is slow, and pacing the whole game at the movie's rate slows everything else as much.
    public static double CardFps { get; } = ParseCardFps(Environment.GetEnvironmentVariable("SHARPEMU_CARD_FPS"));

    internal static double ParseCardFps(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
            out var fps) && double.IsFinite(fps) && fps > 0
            ? fps
            : 0;

    public static long Holds;
    public static long HeldTicks;
    // Held time in which only the GPU was producing (the stream blocked on a label).
    public static long GpuHeldTicks;
    public static long Creeps;
    public static long CardSwitches;

    private bool _strict;
    private readonly bool _baseStrict;
    private readonly long _baseBudget;
    private readonly long _cardBudget;
    private readonly Func<bool>? _cardActive;
    private bool _inCard;
    // Strict: the guest clock at the last flip, the guest time the frame may run before it holds, and the guest time past
    // their budgets earlier frames took (negative: time they had less), which the next allowances pay back.
    private long _guestAtFlip;
    private long _allowance;
    private long _debt;
    private readonly Func<bool> _producing;
    private readonly Func<bool>? _gpuProducing;
    private long _budget;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private long _lastFlip;
    private long _heldSince;
    private long _lastCreep;
    private long _lastPoll;
    private bool _held;
    private bool _gpuOnly;
    private volatile bool _stopping;

    public GuestFramePacer(Func<bool> producing, double minGuestFps, Func<bool>? gpuProducing = null, bool? strict = null,
        Func<bool>? cardActive = null, double cardFps = 0)
    {
        _producing = producing;
        _gpuProducing = gpuProducing;
        _strict = strict ?? Strict;
        _baseStrict = _strict;
        _budget = (long)(Stopwatch.Frequency / minGuestFps);
        _baseBudget = _budget;
        if (cardActive is not null && cardFps > 0)
        {
            _cardActive = cardActive;
            _cardBudget = (long)(Stopwatch.Frequency / cardFps);
        }

        _allowance = _budget;
        _guestAtFlip = GuestClockHold.GuestStopwatchTicks();
        _lastFlip = Stopwatch.GetTimestamp();
        _lastPoll = _lastFlip;
        _thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu guest frame pacer" };
        _thread.Start();
    }

    public bool Holding
    {
        get
        {
            lock (_gate) return _held;
        }
    }

    // The command stream reached a guest flip: the next frame's budget starts now.
    public bool InCardMode
    {
        get
        {
            lock (_gate) return _inCard;
        }
    }

    // Enters or leaves card mode as soon as the movie starts or ends, not at the next flip: a slow frame can last longer
    // than a card. Either way the frame starts over in the new mode, with no debt and no hold carried across.
    private void UpdateCardMode()
    {
        if (_cardActive is null) return;
        var card = _cardActive();
        if (card == _inCard) return;
        _inCard = card;
        Release();
        _strict = card || _baseStrict;
        _budget = card ? _cardBudget : _baseBudget;
        _guestAtFlip = GuestClockHold.GuestStopwatchTicks();
        _lastFlip = Stopwatch.GetTimestamp();
        _debt = 0;
        _allowance = _budget;
        Interlocked.Increment(ref CardSwitches);
        Console.Error.WriteLine(FormattableString.Invariant(
            $"[LOADER][INFO] Guest frame pacer: {(card ? "a card plays, strict" : "no card, back to")} {Stopwatch.Frequency / (double)_budget:F0} frames per guest second."));
    }

    public void OnGuestFlip()
    {
        lock (_gate)
        {
            UpdateCardMode();
            _lastFlip = Stopwatch.GetTimestamp();
            if (_strict)
            {
                var guest = GuestClockHold.GuestStopwatchTicks();
                _debt = Math.Clamp(_debt + (guest - _guestAtFlip) - _budget, -_budget, 8 * _budget);
                _allowance = Math.Max(0, _budget - _debt);
                _guestAtFlip = guest;
            }

            Release();
        }
    }

    // One check, as the pacer thread runs it every 2 ms.
    internal void Poll()
    {
        lock (_gate)
        {
            if (_stopping) return;
            UpdateCardMode();
            var now = Stopwatch.GetTimestamp();
            if (_held && _gpuOnly) Interlocked.Add(ref GpuHeldTicks, now - _lastPoll);
            _lastPoll = now;
            var producing = _producing();
            _gpuOnly = !producing && _gpuProducing?.Invoke() == true;
            producing |= _gpuOnly;
            var overBudget = _strict
                ? GuestClockHold.GuestStopwatchTicks() - _guestAtFlip >= _allowance
                : now - _lastFlip > _budget;
            if (!_held && (producing || _strict) && overBudget)
            {
                _held = true;
                _heldSince = now;
                Interlocked.Increment(ref Holds);
                GuestClockHold.Pause();
            }
            else if (_held && !producing && (!_strict || now - _lastCreep >= CreepPeriod))
            {
                // Strict: one poll of running time; the next poll holds again while the frame is still over its budget.
                if (_strict)
                {
                    _lastCreep = now;
                    Interlocked.Increment(ref Creeps);
                }

                Release();
            }
        }
    }

    private void Run()
    {
        while (!_stopping)
        {
            Thread.Sleep(2);
            Poll();
        }
    }

    private void Release()
    {
        if (!_held) return;
        _held = false;
        Interlocked.Add(ref HeldTicks, Stopwatch.GetTimestamp() - _heldSince);
        GuestClockHold.Resume();
    }

    public static string TakeReport()
    {
        var holds = Interlocked.Exchange(ref Holds, 0);
        var ticks = Interlocked.Exchange(ref HeldTicks, 0);
        var gpuTicks = Interlocked.Exchange(ref GpuHeldTicks, 0);
        var creeps = Interlocked.Exchange(ref Creeps, 0);
        var switches = Interlocked.Exchange(ref CardSwitches, 0);
        return FormattableString.Invariant(
            $"guest_pacer=holds:{holds},held_ms:{ticks * 1000 / Stopwatch.Frequency},gpu_held_ms:{gpuTicks * 1000 / Stopwatch.Frequency},creeps:{creeps},card_switches:{switches}");
    }

    public void Dispose()
    {
        _stopping = true;
        _thread.Join(1000);
        lock (_gate) Release();
    }
}
