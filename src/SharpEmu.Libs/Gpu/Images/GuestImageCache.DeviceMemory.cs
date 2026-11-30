// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Images;

public sealed partial class GuestImageCache
{
    private const ulong BudgetQueryInterval = 30;
    private const long MigrationHeadroomBytes = 1024 * (long)MiB;
    private const ulong MigrationBytesPerFrame = 128 * MiB;
    private const ulong MigrationDelayFrames = 4;
    private const ulong MigrationRetryFrames = 30;
    private const int MaxDeviceMemoryReports = 24;

    private enum MigrationOutcome
    {
        Done,
        Progress,
        Waiting,
        Blocked,
    }

    private readonly HashSet<ResourceSlotIdentifier> _systemMemoryImages = new();
    private long _observedExhaustions;
    private bool _reportedExhaustion;
    private ulong _nextMigrationTick;
    private int _deviceMemoryReports;
    private ulong _migratedImages;
    private ulong _migratedBytes;
    private ulong _nextBudgetQueryTick;
    private bool _haveBudget;
    private ulong _budgetUsage;
    private ulong _budget;
    private ulong _migratedSinceBudget;

    public int SystemMemoryImageCount => _systemMemoryImages.Count;

    // Every 30 seconds (frames can take minutes) the log carries where device memory goes (images, buffers, the driver's
    // budget and usage, and what sits in system memory), so an over-committed card shows before an allocation fails.
    private const long DeviceMemoryReportMilliseconds = 30_000;
    private long _nextDeviceMemoryReport;

    private void ManageDeviceMemory(ulong tick)
    {
        var now = Environment.TickCount64;
        if (now >= _nextDeviceMemoryReport)
        {
            _nextDeviceMemoryReport = now + DeviceMemoryReportMilliseconds;
            RefreshBudget(tick, force: true);
            Console.Error.WriteLine($"[PERF][DEVICE_MEMORY] tick={tick}{DescribeDeviceMemory()}{DescribeMemoryBreakdown()}");
            Console.Error.WriteLine($"[PERF][HOST_MEMORY] {DescribeHostMemory()}");
            Console.Error.WriteLine($"[PERF][MANAGED_ALLOCATIONS] {SharpEmu.Libs.Diagnostics.AllocationTally.TakeReport(12)}");
            SharpEmu.Libs.Diagnostics.AllocationTally.Start();
        }

        var exhaustions = _device.DeviceLocalExhaustions;
        if (exhaustions != _observedExhaustions)
        {
            _observedExhaustions = exhaustions;
            RefreshBudget(tick, force: true);
            if (!_reportedExhaustion)
            {
                _reportedExhaustion = true;
                ReportImageMemory("device-local-exhausted", includeLargest: true);
            }

            _nextMigrationTick = tick + MigrationDelayFrames;
            return;
        }

        if (_systemMemoryImages.Count == 0 || tick < _nextMigrationTick)
        {
            return;
        }

        RefreshBudget(tick, force: false);
        var free = FreeDeviceMemory();
        var migratedBefore = _migratedBytes;
        var outcome = MigrateSystemMemoryImages(free);
        _migratedSinceBudget += _migratedBytes - migratedBefore;
        switch (outcome)
        {
            case MigrationOutcome.Progress:
                _nextMigrationTick = tick + 1;
                break;
            case MigrationOutcome.Waiting:
            case MigrationOutcome.Blocked:
                _nextMigrationTick = tick + MigrationRetryFrames;
                break;
            default:
                if (_migratedImages != 0)
                {
                    ReportDeviceMemory($"Images that were placed in system memory are back in device-local memory: moved={_migratedImages} bytes={_migratedBytes}" +
                        DescribeDeviceMemory());
                }

                break;
        }
    }

    // The host side of the same picture: the managed heap after the last collection (live, fragmented, committed by the GC,
    // per generation), the process's private and resident bytes, and the machine's free memory and commit. A 32 GB host ran
    // out (26 GB private, 15 GB of it paged out) while the card was also over its budget.
    private static string DescribeHostMemory()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var generations = info.GenerationInfo;
        var sizes = new System.Text.StringBuilder();
        for (var index = 0; index < generations.Length; index++)
        {
            sizes.Append(index == 0 ? "" : "/").Append(generations[index].SizeAfterBytes / (long)MiB);
        }

        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var host = SharpEmu.Logging.HostSystemInfo.GetMemoryAvailability();
        return
            FormattableString.Invariant($"gc_heap_mib={info.HeapSizeBytes / (long)MiB} gc_fragmented_mib={info.FragmentedBytes / (long)MiB} ") +
            FormattableString.Invariant($"gc_committed_mib={info.TotalCommittedBytes / (long)MiB} gc_gen0/1/2/loh/poh_mib={sizes} ") +
            FormattableString.Invariant($"gc_index={info.Index} gc_pause_pct={info.PauseTimePercentage:F1} ") +
            FormattableString.Invariant($"private_mib={process.PrivateMemorySize64 / (long)MiB} working_set_mib={process.WorkingSet64 / (long)MiB} ") +
            FormattableString.Invariant($"host_available_mib={host.AvailablePhysicalBytes / (long)MiB} host_total_mib={host.TotalPhysicalBytes / (long)MiB} ") +
            FormattableString.Invariant($"host_commit_available_mib={host.AvailableCommitBytes / (long)MiB}");
    }

    // Image bytes by role, the buffers' count and largest sizes, and the image bytes a buffer also holds (one guest range
    // kept twice in device memory).
    private string DescribeMemoryBreakdown()
    {
        var buffers = _bufferCache.SnapshotRegisteredRanges();
        ulong targets = 0, idleTargets = 0, textures = 0, doubled = 0;
        var current = _scheduler.CurrentTick;
        _slots.ForEach((_, image) =>
        {
            var bytes = image.Backing.AllocationSize;
            if (image.Uses.RenderTarget || image.Uses.DepthTarget || image.Uses.Storage)
            {
                targets += bytes;
                // About half a minute of submissions without a use.
                if (current - Math.Min(current, image.LastAccessTick) > 2000)
                    idleTargets += bytes;
            }
            else
                textures += bytes;
            var data = image.Description.Data;
            if (data.Size == 0)
                return;
            var end = data.Address + data.Size;
            // The last buffer that starts at or before the image, then every buffer that starts inside it.
            var low = 0;
            var high = buffers.Length - 1;
            var first = 0;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (buffers[middle].Address <= data.Address) { first = middle; low = middle + 1; }
                else high = middle - 1;
            }

            for (var index = first; index < buffers.Length && buffers[index].Address < end; index++)
            {
                var start = Math.Max(buffers[index].Address, data.Address);
                var stop = Math.Min(buffers[index].Address + buffers[index].Size, end);
                if (stop > start) doubled += stop - start;
            }
        });

        var largest = buffers.Select(static range => range.Size).OrderByDescending(static size => size).Take(3)
            .Select(static size => (size / MiB).ToString());
        return $" target_image_mib={targets / MiB} idle_target_image_mib={idleTargets / MiB} texture_image_mib={textures / MiB} buffers={buffers.Length}" +
            $" largest_buffers_mib={string.Join('/', largest)} image_bytes_also_in_buffers_mib={doubled / MiB}" +
            $" all_buffers_by_usage={SharpEmu.Libs.Gpu.Vulkan.DeviceFaultReport.DescribeLiveBytes()}" +
            (_device.Residency?.Describe() ?? " residency=off");
    }

    private void RefreshBudget(ulong tick, bool force)
    {
        if (!force && tick < _nextBudgetQueryTick)
        {
            return;
        }

        (_budget, _budgetUsage) = SelectBudget(_device.ReadLocalBudget(), _device.DxgiBudget?.Read() ?? default);
        _haveBudget = _budget != 0;
        _nextBudgetQueryTick = tick + BudgetQueryInterval;
        _migratedSinceBudget = 0;
    }

    private long FreeDeviceMemory() =>
        _haveBudget ? (long)_budget - (long)_budgetUsage - (long)_migratedSinceBudget : long.MaxValue;

    private string DescribeDeviceMemory() =>
        (_haveBudget ? $" vram_usage_mib={_budgetUsage / MiB} vram_budget_mib={_budget / MiB}" : string.Empty) +
        $" image_bytes_mib={_totalUsedMemory / MiB} buffer_bytes_mib={_bufferCache.TotalUsedMemory / MiB}" +
        $" system_memory_images={_systemMemoryImages.Count} system_memory_buffers={_device.SystemMemoryBuffers}" +
        $" system_memory_buffer_mib={_device.SystemMemoryBufferBytes / MiB}";

    private MigrationOutcome MigrateSystemMemoryImages(long free)
    {
        if (!_scheduler.Active || _scheduler.Current.IsInvalid)
        {
            return MigrationOutcome.Progress;
        }

        var moved = 0UL;
        var waiting = false;
        foreach (var imageIdentifier in _systemMemoryImages.ToArray())
        {
            var image = _slots.TryGet(imageIdentifier);
            if (image is not { Registered: true } || !image.Backing.InSystemMemory || !CanMoveBacking(image))
            {
                _systemMemoryImages.Remove(imageIdentifier);
                continue;
            }

            if (image.Parked)
            {
                waiting = true;
                continue;
            }

            var size = image.Backing.AllocationSize;
            if (moved != 0 && moved + size > MigrationBytesPerFrame)
            {
                return MigrationOutcome.Progress;
            }

            if (free != long.MaxValue && free - (long)size < MigrationHeadroomBytes)
            {
                waiting = true;
                continue;
            }

            var replacement = new CachedImage(_device, _scheduler, _backing, image.Description, _backingPool, deviceLocalOnly: true);
            if (!replacement.Backing.Exists)
            {
                replacement.Dispose();
                return MigrationOutcome.Blocked;
            }

            replacement.CopyFrom(image);
            image.ExchangeBacking(replacement);
            if (image.Binding.IsBound || image.Binding.IsTarget)
            {
                image.Binding.NeedsRebind = true;
            }

            InvalidateLookups(image.Description.Data.Address, image.Description.Data.End);
            RetireAfterCurrentTick(replacement);
            _systemMemoryImages.Remove(imageIdentifier);
            moved += size;
            if (free != long.MaxValue)
            {
                free -= (long)size;
            }

            _migratedImages++;
            _migratedBytes += size;
        }

        return _systemMemoryImages.Count == 0 ? MigrationOutcome.Done
            : waiting && moved == 0 ? MigrationOutcome.Waiting
            : MigrationOutcome.Progress;
    }

    private static bool CanMoveBacking(CachedImage image) =>
        image.Backing.Exists && (ViewFormatRules.FullAspects(image.Backing.Format) & ImageAspectFlags.StencilBit) == 0;

    private void RetireAfterCurrentTick(CachedImage retired)
    {
        if (_scheduler.Active)
        {
            _scheduler.QueueCompletionAction(retired.Dispose);
        }
        else
        {
            retired.Dispose();
        }
    }

    private void ReportDeviceMemory(string message)
    {
        if (_deviceMemoryReports < MaxDeviceMemoryReports)
        {
            _deviceMemoryReports++;
            Console.Error.WriteLine($"[GPU][INFO] {message}");
        }
    }
}
