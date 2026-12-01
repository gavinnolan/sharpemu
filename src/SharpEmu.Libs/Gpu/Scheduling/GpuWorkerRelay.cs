// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.Diagnostics;
using SharpEmu.HLE.GpuMemory;
using SharpEmu.HLE.GuestMemory;

namespace SharpEmu.Libs.Gpu.Scheduling;

// Run queued commands on the GPU worker before submissions. The relay does not wait for GPU completion.
public sealed class GpuWorkerRelay : IGpuQueueRelay
{
    [ThreadStatic]
    private static GpuWorkerRelay? _boundWorker;

    private readonly object _gate = new();
    private readonly Queue<Action> _commands = new();
    // Mapping changes also queued in _commands, which the worker may run early while it waits for a pipeline compile
    // (RunMappingChanges): each runs once, from whichever queue reaches it first.
    private readonly Queue<Action> _mappingChanges = new();
    private int _mappingChangeCount;
    private readonly Action _wake;
    private readonly Func<Action, Action, bool>? _tryEnqueueAfterPendingWork;
    private readonly PendingCommandSignal _pending = new();
    private bool _accepting = true;

    private sealed class HandoffTiming
    {
        public long LockStarted;
        public long LockAcquired;
        public long Published;
        public long WakeStarted;
        public long WakeFinished;
        public long CallbackStarted;
        public long CompletionStarted;
    }

    public GpuWorkerRelay(Action wake, Func<Action, Action, bool>? tryEnqueueAfterPendingWork = null)
    {
        _wake = wake;
        _tryEnqueueAfterPendingWork = tryEnqueueAfterPendingWork;
    }

    public bool TryRunAfterPendingWork(Action work) => TryRunOnGpuQueue(work);

    public bool TryRunAfterAcceptedCommandStreams(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsGpuQueueThread || _tryEnqueueAfterPendingWork is null)
        {
            return TryRunOnGpuQueue(work);
        }

        using var done = new SemaphoreSlim(0);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        if (!_tryEnqueueAfterPendingWork(
                () =>
                {
                    try
                    {
                        work();
                    }
                    catch (Exception exception)
                    {
                        failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
                    }
                    finally
                    {
                        done.Release();
                    }
                },
                () =>
                {
                    failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                        new OperationCanceledException(
                            "The command stream stopped before the ordered GPU worker action could run."));
                    done.Release();
                }))
        {
            return false;
        }

        done.Wait();
        failure?.Throw();
        return true;
    }

    public bool IsGpuQueueThread => _boundWorker == this;

    public bool HasPendingCommands => _pending.IsRaised;

    public PendingCommandSignal CommandSignal => _pending;

    public void BindCurrentThread() => _boundWorker = this;

    public void Post(Action work)
    {
        if (!TryPost(work))
        {
            throw SubmissionScheduler.Fatal("The GPU worker relay is closed.");
        }
    }

    public bool TryPost(Action work) => TryPost(work, null);

    private bool TryPost(Action work, HandoffTiming? timing)
    {
        if (IsGpuQueueThread)
        {
            work();
            return true;
        }

        if (timing is not null)
            timing.LockStarted = GuestMemoryProfile.GetTimestamp();
        lock (_gate)
        {
            if (timing is not null)
                timing.LockAcquired = GuestMemoryProfile.GetTimestamp();
            if (!_accepting)
            {
                return false;
            }

            _commands.Enqueue(work);
            _pending.Raise();
            if (timing is not null)
                timing.Published = GuestMemoryProfile.GetTimestamp();
        }

        if (timing is not null)
            timing.WakeStarted = GuestMemoryProfile.GetTimestamp();
        _wake();
        if (timing is not null)
            timing.WakeFinished = GuestMemoryProfile.GetTimestamp();
        return true;
    }

    public void RunPendingCommands()
    {
        if (!IsGpuQueueThread)
        {
            throw SubmissionScheduler.Fatal("Only the GPU worker can run relay commands.");
        }

        while (HasPendingCommands)
        {
            Action command;
            lock (_gate)
            {
                command = _commands.Dequeue();
                _pending.Lower();
                if (_commands.Count == 0)
                {
                    // Every queued mapping change is in _commands as well, so all of them have run or are this one.
                    _mappingChanges.Clear();
                    Volatile.Write(ref _mappingChangeCount, 0);
                }
            }

            command();
        }
    }

    // Like TryRunOnGpuQueue, for a change of the guest memory mappings (an AMPR queue's AMM work, say). The worker runs it in
    // order between command items as any relayed work, or earlier while it waits for a pipeline compile: a compile holds
    // the worker for up to SHARPEMU_PIPELINE_WAIT_SECONDS, and an asset stream that waits for each of its remaps would stall
    // that long per step (GTA VI's credits movies took 16-66 s per header read). A change of mappings touches no
    // command-stream state; work recorded before it stays valid, as it does across the between-items point.
    public bool TryRunMappingChange(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsGpuQueueThread)
        {
            work();
            return true;
        }

        using var done = new SemaphoreSlim(0);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var started = 0;
        void Run()
        {
            if (Interlocked.Exchange(ref started, 1) != 0)
            {
                return;
            }

            try
            {
                work();
            }
            catch (Exception exception)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                done.Release();
            }
        }

        lock (_gate)
        {
            if (!_accepting)
            {
                return false;
            }

            _commands.Enqueue(Run);
            _mappingChanges.Enqueue(Run);
            Volatile.Write(ref _mappingChangeCount, _mappingChanges.Count);
            _pending.Raise();
        }

        _wake();
        WaitSamplingRenderPhases(done);
        failure?.Throw();
        return true;
    }

    // Waits for a relayed mapping change; a wait of a second or more is logged with what the render thread did meanwhile
    // (sampled every 50 ms, with SHARPEMU_PROFILE_RENDER=1), which names what holds the asset streams.
    private static long _slowMappingChanges;

    private static void WaitSamplingRenderPhases(SemaphoreSlim done)
    {
        if (done.Wait(TimeSpan.FromMilliseconds(50)))
        {
            return;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var samples = new int[(int)VideoOut.RenderPhaseProfile.Phase.Count];
        do
        {
            var phase = (int)VideoOut.RenderPhaseProfile.RenderThreadPhase;
            if ((uint)phase < (uint)samples.Length)
            {
                samples[phase]++;
            }
        }
        while (!done.Wait(TimeSpan.FromMilliseconds(50)));

        var waited = System.Diagnostics.Stopwatch.GetElapsedTime(started) + TimeSpan.FromMilliseconds(50);
        if (waited < TimeSpan.FromSeconds(1) || !VideoOut.RenderPhaseProfile.Enabled)
        {
            return;
        }

        var count = Interlocked.Increment(ref _slowMappingChanges);
        if (count > 64 && (count & (count - 1)) != 0)
        {
            return;
        }

        var total = Math.Max(1, samples.Sum());
        var top = samples.Select((hits, phase) => (Hits: hits, Phase: (VideoOut.RenderPhaseProfile.Phase)phase))
            .Where(static entry => entry.Hits > 0).OrderByDescending(static entry => entry.Hits).Take(4)
            .Select(entry => $"{entry.Phase}:{100 * entry.Hits / total}%");
        Console.Error.WriteLine(
            $"[LOADER][WARN] mapping change relay held {waited.TotalMilliseconds:F0} ms: n={count} render_thread={string.Join(',', top)}");
    }

    // Runs the queued mapping changes now; the worker calls it while it waits. Their entries in _commands then do nothing.
    public void RunMappingChanges()
    {
        if (!IsGpuQueueThread)
        {
            return;
        }

        while (Volatile.Read(ref _mappingChangeCount) != 0)
        {
            Action change;
            lock (_gate)
            {
                if (_mappingChanges.Count == 0)
                {
                    Volatile.Write(ref _mappingChangeCount, 0);
                    return;
                }

                change = _mappingChanges.Dequeue();
                Volatile.Write(ref _mappingChangeCount, _mappingChanges.Count);
            }

            using (VideoOut.RenderPhaseProfile.MeasureDetail(VideoOut.RenderPhaseProfile.Phase.QueueRelay))
                change();
        }
    }

    // Waits for a compile the way Task.Wait(timeout) does, running the bound worker's mapping changes every few
    // milliseconds meanwhile. Off the GPU worker it is a plain wait.
    public static bool WaitRunningMappingChanges(Task compile, TimeSpan timeout)
    {
        var worker = _boundWorker;
        if (worker is null)
        {
            return compile.Wait(timeout);
        }

        var slice = TimeSpan.FromMilliseconds(5);
        var deadline = timeout == Timeout.InfiniteTimeSpan
            ? long.MaxValue
            : System.Diagnostics.Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        while (true)
        {
            worker.RunMappingChanges();
            var left = deadline == long.MaxValue
                ? slice
                : TimeSpan.FromSeconds((double)(deadline - System.Diagnostics.Stopwatch.GetTimestamp()) / System.Diagnostics.Stopwatch.Frequency);
            if (left <= TimeSpan.Zero)
            {
                return compile.IsCompleted;
            }

            if (compile.Wait(left < slice ? left : slice))
            {
                return true;
            }
        }
    }

    public void RunOnGpuQueue(Action work)
    {
        if (!TryRunOnGpuQueue(work))
        {
            throw SubmissionScheduler.Fatal("The GPU worker relay is closed.");
        }
    }

    public bool TryRunOnGpuQueue(Action work)
    {
        if (IsGpuQueueThread)
        {
            work();
            return true;
        }

        using var done = new SemaphoreSlim(0);
        var timing = GuestMemoryProfile.GetTimestamp() != 0 ? new HandoffTiming() : null;
        if (!TryPost(() =>
            {
                if (timing is not null)
                    timing.CallbackStarted = GuestMemoryProfile.GetTimestamp();
                work();
                if (timing is not null)
                    timing.CompletionStarted = GuestMemoryProfile.GetTimestamp();
                done.Release();
            }, timing))
        {
            return false;
        }

        WaitForRelayedWork(done);
        if (timing is not null)
        {
            var callerResumed = GuestMemoryProfile.GetTimestamp();
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.RelayQueueLockAcquisition,
                timing.LockStarted, timing.LockAcquired);
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.RelayQueuePublication,
                timing.LockAcquired, timing.Published);
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.RelayWakeCall,
                timing.WakeStarted, timing.WakeFinished);
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.RelayQueueResidence,
                timing.Published, timing.CallbackStarted);
            GuestMemoryProfile.RecordInterval(GuestMemoryProfile.Operation.RelayCallerCompletion,
                timing.CompletionStarted, callerResumed);
        }
        return true;
    }

    private static readonly long RelaySpinTicks = System.Diagnostics.Stopwatch.Frequency / 50_000;
    private static readonly ThreadCounter _spunWaits = new();
    private static readonly ThreadCounter _blockedWaits = new();

    public static string TakeRelayWaitReport() =>
        FormattableString.Invariant($"relay_wait=spun:{_spunWaits.Take()},blocked:{_blockedWaits.Take()}");

    private static void WaitForRelayedWork(SemaphoreSlim done)
    {
        var spinUntil = System.Diagnostics.Stopwatch.GetTimestamp() + RelaySpinTicks;
        while (done.CurrentCount == 0)
        {
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= spinUntil)
            {
                _blockedWaits.Increment();
                done.Wait();
                return;
            }

            Thread.SpinWait(16);
        }

        _spunWaits.Increment();
        done.Wait();
    }

    // Reject new work from other threads. The worker can still run accepted commands.
    public void StopAcceptingWork()
    {
        lock (_gate)
        {
            _accepting = false;
        }
    }
}
