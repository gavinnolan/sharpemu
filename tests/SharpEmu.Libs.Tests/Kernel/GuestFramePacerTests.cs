// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Reflection;
using SharpEmu.HLE;
using SharpEmu.Libs.Gpu.GpuCommands;
using SharpEmu.Libs.Gpu.Scheduling;
using SharpEmu.Libs.Tests.Gpu.Scheduling;
using SharpEmu.Libs.Tests.VideoOut;
using SharpEmu.Libs.VideoOut;
using Xunit;

namespace SharpEmu.Libs.Tests.Kernel;

// SHARPEMU_MIN_GUEST_FPS: the guest clock holds once a frame overruns its budget while the command stream produces it, and
// the hold ends at the frame's flip or as soon as the stream stops producing.
[Collection("GuestClockHold")]
public sealed class GuestFramePacerTests
{
    private static void WaitFor(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 2000;
        while (!condition() && Environment.TickCount64 < deadline) Thread.Sleep(2);
    }

    [Fact]
    public void RejectedDisplaySlotDoesNotStartAnotherPacingBudget()
    {
        using var fatal = new SharpEmu.Libs.Tests.Gpu.Scheduling.FatalScope();
        using var harness = new DeferredSignalHarness();
        using var pacer = new GuestFramePacer(() => true, minGuestFps: 4);
        harness.Set("_framePacer", pacer);
        WaitFor(() => pacer.Holding);
        Assert.True(pacer.Holding);
        Assert.Throws<SharpEmu.Libs.Tests.Gpu.Scheduling.SchedulerFatalException>(
            () => ((ICommandStreamHost)harness.Presenter).PrepareCpuFlip(0, int.MaxValue, 0));
        Assert.True(pacer.Holding);
    }

    [Fact]
    public void ConfiguredDefaultBudgetsAQuarterSecondOfGuestFrameTime()
    {
        Assert.Equal(
            GuestFramePacer.ParseMinGuestFps(Environment.GetEnvironmentVariable("SHARPEMU_MIN_GUEST_FPS")),
            GuestFramePacer.MinGuestFps);
        Assert.Equal(4d, GuestFramePacer.ParseMinGuestFps(null));
    }

    // Strict: while the stream is idle the held clock creeps, and the time a frame runs past its budget, creeps included,
    // comes off the next frame's allowance, so the clock averages one budget per flip.
    [Fact]
    public void StrictPacingChargesAFramesCreepsToTheNextFrame()
    {
        var budget = System.Diagnostics.Stopwatch.Frequency / 20;
        var slack = System.Diagnostics.Stopwatch.Frequency / 50;
        using var pacer = new GuestFramePacer(() => false, minGuestFps: 20, strict: true);
        var start = GuestClockHold.GuestStopwatchTicks();
        WaitFor(() => pacer.Holding);
        Thread.Sleep(600);
        var frame = GuestClockHold.GuestStopwatchTicks() - start;
        Assert.True(frame > budget, $"creeps ran {frame} ticks, budget {budget}");

        pacer.OnGuestFlip();
        var flip = GuestClockHold.GuestStopwatchTicks();
        WaitFor(() => pacer.Holding);
        var next = GuestClockHold.GuestStopwatchTicks() - flip;
        Assert.True(next <= Math.Max(0, 2 * budget - frame) + slack,
            $"next frame ran {next} ticks after a frame of {frame} (budget {budget})");
    }

    // SHARPEMU_CARD_FPS: an idle stream never holds at the usual (non-strict) pace; while a card plays the pacer is strict at
    // the card's rate and holds within that budget; once the card ends it lets the clock run again.
    [Fact]
    public void CardModePacesOnlyWhileACardPlays()
    {
        var card = false;
        using var pacer = new GuestFramePacer(() => false, minGuestFps: 4, cardActive: () => Volatile.Read(ref card), cardFps: 30);
        Thread.Sleep(100);
        Assert.False(pacer.InCardMode);
        Assert.False(pacer.Holding);

        Volatile.Write(ref card, true);
        WaitFor(() => pacer.Holding);
        Assert.True(pacer.InCardMode);
        Assert.True(pacer.Holding);

        Volatile.Write(ref card, false);
        WaitFor(() => !pacer.InCardMode);
        Assert.False(pacer.InCardMode);
        WaitFor(() => !pacer.Holding);
        Assert.False(pacer.Holding);
        Assert.False(GuestClockHold.Paused);
    }

    [Theory]
    [InlineData("30", 30d)]
    [InlineData("", 0d)]
    [InlineData("0", 0d)]
    [InlineData("-5", 0d)]
    [InlineData("fast", 0d)]
    public void TheCardFpsIsReadFromTheVariable(string value, double expected)
    {
        Assert.Equal(expected, GuestFramePacer.ParseCardFps(value));
    }

    [Theory]
    [InlineData("0", 0d)]
    [InlineData("30", 30d)]
    [InlineData("12.5", 12.5d)]
    [InlineData("", 4d)]
    [InlineData("fast", 4d)]
    [InlineData("-1", 4d)]
    [InlineData("NaN", 4d)]
    public void TheGuestFpsTargetIsReadFromTheVariable(string value, double expected)
    {
        Assert.Equal(expected, GuestFramePacer.ParseMinGuestFps(value));
    }

    [Fact]
    public void AFrameThatOverrunsItsBudgetHoldsTheClockUntilItsFlip()
    {
        var producing = true;
        using var pacer = new GuestFramePacer(() => Volatile.Read(ref producing), minGuestFps: 50);
        // A 20 ms budget: still producing after it, the clock holds.
        WaitFor(() => pacer.Holding);
        Assert.True(pacer.Holding);
        Assert.True(GuestClockHold.Paused);
        var held = GuestClockHold.GuestStopwatchTicks();
        Thread.Sleep(30);
        Assert.Equal(held, GuestClockHold.GuestStopwatchTicks());

        pacer.OnGuestFlip();
        Assert.False(pacer.Holding);
        Assert.False(GuestClockHold.Paused);
        Volatile.Write(ref producing, false);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-2)]
    public void NoBufferFlipReleasesAnOverBudgetFrame(int index)
    {
        using var harness = new DeferredSignalHarness();
        using var pacer = new GuestFramePacer(() => true, minGuestFps: 4);
        harness.Set("_framePacer", pacer);
        WaitFor(() => pacer.Holding);
        Assert.True(pacer.Holding);
        ((ICommandStreamHost)harness.Presenter).PrepareCpuFlip(0, index, 0);
        pacer.Poll();
        Assert.False(pacer.Holding);
    }

    // SHARPEMU_PAUSE_ON_COMPILE=0 turns off the compile holds alone: an overrunning frame still holds the clock.
    [Fact]
    public void ThePacerHoldsTheClockWithCompileHoldsOff()
    {
        var compileHolds = GuestClockHold.CompileHolds;
        GuestClockHold.CompileHolds = false;
        try
        {
            using (GuestClockHold.Scope.Begin())
            {
                Assert.False(GuestClockHold.Paused);
            }

            var producing = true;
            using var pacer = new GuestFramePacer(() => Volatile.Read(ref producing), minGuestFps: 50);
            WaitFor(() => pacer.Holding);
            Assert.True(GuestClockHold.Paused);
            var held = GuestClockHold.GuestStopwatchTicks();
            Thread.Sleep(30);
            Assert.Equal(held, GuestClockHold.GuestStopwatchTicks());

            pacer.OnGuestFlip();
            Assert.False(GuestClockHold.Paused);
            Volatile.Write(ref producing, false);
        }
        finally
        {
            GuestClockHold.CompileHolds = compileHolds;
        }
    }

    [Fact]
    public void TheHoldEndsWhenTheStreamStopsProducing()
    {
        var producing = true;
        using var pacer = new GuestFramePacer(() => Volatile.Read(ref producing), minGuestFps: 50);
        WaitFor(() => pacer.Holding);
        Assert.True(pacer.Holding);

        // Waiting for the guest's next submission (or blocked on a label): the guest must be free to run on its clock.
        Volatile.Write(ref producing, false);
        WaitFor(() => !pacer.Holding);
        Assert.False(pacer.Holding);
        Assert.False(GuestClockHold.Paused);
    }

    // A stream blocked on a label while the GPU still runs its work: the frame waits on the emulated GPU, so the clock holds
    // until that work completes, and the report counts the time.
    [Fact]
    public void AStreamBlockedOnTheGpuHoldsTheClockUntilTheGpuFinishes()
    {
        var gpuBusy = true;
        _ = GuestFramePacer.TakeReport();
        using var pacer = new GuestFramePacer(() => false, minGuestFps: 50, gpuProducing: () => Volatile.Read(ref gpuBusy));
        WaitFor(() => pacer.Holding);
        Assert.True(pacer.Holding);
        Assert.True(GuestClockHold.Paused);
        Thread.Sleep(40);
        Assert.True(pacer.Holding);

        Volatile.Write(ref gpuBusy, false);
        WaitFor(() => !pacer.Holding);
        Assert.False(pacer.Holding);
        Assert.False(GuestClockHold.Paused);
        var report = GuestFramePacer.TakeReport();
        var gpuHeld = System.Text.RegularExpressions.Regex.Match(report, @"gpu_held_ms:(\d+)");
        Assert.True(gpuHeld.Success, report);
        Assert.True(int.Parse(gpuHeld.Groups[1].Value) >= 30, report);
    }

    private static readonly Func<TickTimeline, bool> GpuWorkOutstanding = PresenterUnderTest.PresenterType
        .GetMethod("GpuWorkOutstanding", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Func<TickTimeline, bool>>();

    [Fact]
    public void ABlockedStreamHoldsOnlyForSubmittedTicks()
    {
        using var harness = new DeferredSignalHarness();
        var scheduler = harness.Scheduler;
        var first = scheduler.FlushDeferred([]);
        using var pacer = new GuestFramePacer(() => false, minGuestFps: 4, () => GpuWorkOutstanding(scheduler.Timeline));

        Thread.Sleep(300);
        pacer.Poll();
        Assert.Empty(harness.Device.Submits);
        Assert.False(pacer.Holding);

        scheduler.SubmitDeferred();
        pacer.Poll();
        Assert.True(pacer.Holding);

        scheduler.FlushDeferred([]);
        harness.Device.Complete(first);
        pacer.Poll();
        Assert.False(pacer.Holding);

        var folded = scheduler.Flush();
        pacer.Poll();
        Assert.True(pacer.Holding);
        harness.Device.Complete(folded);
        pacer.Poll();
        Assert.False(pacer.Holding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARejectedSubmissionLeavesTheGpuIdle(bool deferred)
    {
        using var fatal = new FatalScope();
        using var harness = new DeferredSignalHarness();
        var scheduler = harness.Scheduler;
        harness.Device.FailSubmit = true;
        try
        {
            if (deferred)
            {
                scheduler.FlushDeferred([]);
                Assert.Throws<SchedulerFatalException>(scheduler.SubmitDeferred);
            }
            else
            {
                Assert.Throws<SchedulerFatalException>(() => scheduler.Submit());
            }
            Assert.False(GpuWorkOutstanding(scheduler.Timeline));
        }
        finally
        {
            harness.Device.FailSubmit = false;
        }
    }

    // With the GPU idle, a blocked stream lets the guest run on its clock as before.
    [Fact]
    public void ABlockedStreamWithAnIdleGpuNeverHoldsTheClock()
    {
        using var pacer = new GuestFramePacer(() => false, minGuestFps: 50, gpuProducing: () => false);
        Thread.Sleep(60);
        Assert.False(pacer.Holding);
        Assert.False(GuestClockHold.Paused);
    }

    [Fact]
    public void AnIdleStreamNeverHoldsTheClock()
    {
        using var pacer = new GuestFramePacer(() => false, minGuestFps: 50);
        Thread.Sleep(60);
        Assert.False(pacer.Holding);
        Assert.False(GuestClockHold.Paused);
    }
}
