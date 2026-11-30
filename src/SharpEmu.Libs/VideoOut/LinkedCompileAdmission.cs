// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Logging;

namespace SharpEmu.Libs.VideoOut;

// Which linked compute compiles may run at once. A linked compile can hold over 10 GB of driver memory for minutes, and
// two of that size at once can exhaust the commit limit and lose the device; running linked compiles strictly one at a
// time instead holds every other one back behind a long one for a whole session, and their programs' dispatches are
// skipped meanwhile. So a compile starts when the free commit, less the estimates of the linked compiles already
// running, still holds its own estimate (0.7 GB per MB of SPIR-V) plus a margin. A compile whose estimate reaches the
// margin starts only while no other one that large runs, and while the free commit cannot be read, one compile runs at
// a time.
// A compile a guest queue waits for (WaitedDemand: a compute dispatch is never skipped, see RenderExecutor) starts
// while no other linked compile runs, whatever the free commit: held back, it holds the queue that would release the
// memory it waits for, and the game stops until something else frees enough.
internal sealed class LinkedCompileAdmission(Func<HostMemoryAvailability> readMemory)
{
    internal enum Result { Admitted, Wait, WaitForRam }
    internal enum Source { Demand, BootPrewarm, BackgroundPrewarm, WaitedDemand }

    internal const long BytesPerSpirvByte = 700;
    // SHARPEMU_LINKED_COMPILE_MARGIN_GB (default 4): the free commit kept beside running linked compiles. A 2 MB module
    // peaked near 1 GB in NVIDIA's compiler on a 32 GB host, so the default keeps the world-start compiles nearly serial
    // there; a smaller margin lets several run at once.
    internal static readonly long MarginBytes =
        double.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_LINKED_COMPILE_MARGIN_GB"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gb) && gb >= 0
            ? (long)(gb * (1L << 30))
            : 4L << 30;

    private readonly object _gate = new();
    private long _reserved;
    private int _running;
    private bool _largeRunning;
    private bool _lowRam;

    internal static long Estimate(long spirvBytes) => Math.Max(0, spirvBytes) * BytesPerSpirvByte;

    // A speculative worker can wait before entering the driver. The first compile and demand work still make progress
    // under the usual commit guard. Both the pressure decision and the reservation use the same admission lock.
    public Result Admit(long spirvBytes, out HostMemoryAvailability memory, out long reserved, Source source = Source.Demand)
    {
        var estimate = Estimate(spirvBytes);
        var large = estimate >= MarginBytes;
        lock (_gate)
        {
            memory = readMemory();
            reserved = _reserved;
            var available = memory.AvailableCommitBytes;
            var backgroundPrewarm = source == Source.BackgroundPrewarm;
            if (backgroundPrewarm)
            {
                var low = Math.Clamp(memory.TotalPhysicalBytes / 16, 512L << 20, 2L << 30);
                _lowRam = memory.TotalPhysicalBytes > 0 && memory.AvailablePhysicalBytes >= 0 &&
                    (_lowRam ? memory.AvailablePhysicalBytes < low + low / 2 : memory.AvailablePhysicalBytes <= low);
            }

            // With none running, a demand compile is admitted whatever the free commit: on a host whose free memory never
            // reaches estimate plus margin the game's dispatches would otherwise wait for a compile that never starts.
            // One at a time keeps such a compile from sharing the driver's memory with another large one.
            var fits = _running == 0 && source != Source.BootPrewarm ||
                (available < 0 ? _running == 0 : available - _reserved >= estimate + MarginBytes);
            if (!fits || (large && _largeRunning))
            {
                return Result.Wait;
            }

            if (backgroundPrewarm && _lowRam && _running != 0)
            {
                return Result.WaitForRam;
            }

            _reserved += estimate;
            _running++;
            _largeRunning |= large;
            return Result.Admitted;
        }
    }

    public void Release(long spirvBytes)
    {
        var estimate = Estimate(spirvBytes);
        lock (_gate)
        {
            _reserved -= estimate;
            _running--;
            if (estimate >= MarginBytes)
            {
                _largeRunning = false;
            }
        }
    }
}
