// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Vulkan;

// Local diagnostic (SHARPEMU_DEVICE_FAULT_REPORT=1): on a lost device, print the driver's fault report
// (VK_EXT_device_fault) and the buffers whose device address ranges hold or precede each reported address.
internal static unsafe class DeviceFaultReport
{
    internal static readonly bool Requested = Environment.GetEnvironmentVariable("SHARPEMU_DEVICE_FAULT_REPORT") == "1";

    private static readonly ConcurrentDictionary<ulong, (ulong Size, string Usage, ulong CpuAddress, long Created)> Buffers = new();
    private static readonly ConcurrentQueue<(ulong Address, ulong Size, string Usage, ulong CpuAddress, long Created, long Released)> Released = new();
    private static Vk? _vk;
    private static Device _device;
    private static int _written;
    private static long _sequence;

    internal static void Attach(Vk vk, Device device, bool vendorBinary)
    {
        _device = device;
        _written = 0;
        Done.Reset();
        _vk = vk;
        Console.Error.WriteLine($"[GPU][FAULT] VK_EXT_device_fault enabled vendor_binary={(vendorBinary ? 1 : 0)}");
    }

    internal static void Detach(Device device)
    {
        if (_device.Handle != device.Handle) return;
        _vk = null;
        Buffers.Clear();
        Released.Clear();
    }

    internal static void Track(ulong deviceAddress, ulong size, string usage, ulong cpuAddress)
    {
        if (!Requested || deviceAddress == 0) return;
        Buffers[deviceAddress] = (size, usage, cpuAddress, Interlocked.Increment(ref _sequence));
    }

    // Where each large buffer (1 MiB or more) was released, keyed by its release sequence: a fault that reads one names the
    // path that freed it.
    private static readonly ConcurrentDictionary<long, string> ReleaseSites = new();

    // Live tracked buffer bytes by usage, largest first, for the device memory report (empty unless fault reports are on).
    internal static string DescribeLiveBytes() =>
        !Requested ? string.Empty : string.Join(",", Buffers.Values.GroupBy(static buffer => buffer.Usage)
            .Select(static group => (group.Key, Bytes: group.Aggregate(0UL, static (sum, buffer) => sum + buffer.Size), Count: group.Count()))
            .OrderByDescending(static group => group.Bytes)
            .Select(static group => $"{group.Key}:{group.Bytes >> 20}MiB/{group.Count}"));

    internal static void Untrack(ulong deviceAddress)
    {
        if (!Requested || deviceAddress == 0 || !Buffers.TryRemove(deviceAddress, out var buffer)) return;
        var released = Interlocked.Increment(ref _sequence);
        if (buffer.Size >= 1UL << 20)
        {
            var frames = new System.Diagnostics.StackTrace(1, false).GetFrames()
                .Select(static frame => frame.GetMethod() is { } method ? $"{method.DeclaringType?.Name}.{method.Name}" : "?")
                .Take(10);
            ReleaseSites[released] = string.Join(" < ", frames);
            if (ReleaseSites.Count > 4096)
            {
                foreach (var oldest in ReleaseSites.Keys.Order().Take(1024).ToArray()) ReleaseSites.TryRemove(oldest, out _);
            }
        }

        Released.Enqueue((deviceAddress, buffer.Size, buffer.Usage, buffer.CpuAddress, buffer.Created, released));
        while (Released.Count > ReleasedHistory && Released.TryDequeue(out _))
        {
        }
    }

    private static readonly ManualResetEventSlim Done = new(false);

    // Every lost-device fatal waits here, so the first report is complete before any of them stops the process.
    internal static void Write()
    {
        var vk = _vk;
        if (vk is null) return;
        if (Interlocked.Exchange(ref _written, 1) != 0)
        {
            Done.Wait(TimeSpan.FromSeconds(20));
            return;
        }

        var report = new System.Text.StringBuilder();
        try
        {
            var get = (delegate* unmanaged<Device, DeviceFaultCountsEXT*, DeviceFaultInfoEXT*, Result>)
                vk.GetDeviceProcAddr(_device, "vkGetDeviceFaultInfoEXT").Handle;
            if (get is null)
            {
                report.AppendLine("[GPU][FAULT] vkGetDeviceFaultInfoEXT is unavailable");
                return;
            }

            var counts = new DeviceFaultCountsEXT { SType = StructureType.DeviceFaultCountsExt };
            var result = get(_device, &counts, null);
            report.AppendLine($"[GPU][FAULT] counts result={result} addresses={counts.AddressInfoCount} vendor={counts.VendorInfoCount} binary={counts.VendorBinarySize}");
            if (result != Result.Success && result != Result.Incomplete) return;
            var addresses = new DeviceFaultAddressInfoEXT[Math.Max(1, checked((int)counts.AddressInfoCount))];
            var vendors = new DeviceFaultVendorInfoEXT[Math.Max(1, checked((int)counts.VendorInfoCount))];
            var binary = new byte[Math.Max(1, checked((int)counts.VendorBinarySize))];
            fixed (DeviceFaultAddressInfoEXT* addressInfos = addresses)
            fixed (DeviceFaultVendorInfoEXT* vendorInfos = vendors)
            fixed (byte* binaryData = binary)
            {
                var info = new DeviceFaultInfoEXT
                {
                    SType = StructureType.DeviceFaultInfoExt,
                    PAddressInfos = counts.AddressInfoCount != 0 ? addressInfos : null,
                    PVendorInfos = counts.VendorInfoCount != 0 ? vendorInfos : null,
                    PVendorBinaryData = counts.VendorBinarySize != 0 ? binaryData : null,
                };
                result = get(_device, &counts, &info);
                report.AppendLine($"[GPU][FAULT] info result={result} description=\"{Text(info.Description)}\"");
                if (result != Result.Success && result != Result.Incomplete) return;
                var live = Buffers.ToArray();
                Array.Sort(live, (left, right) => left.Key.CompareTo(right.Key));
                var released = Released.ToArray();
                var seen = new HashSet<(DeviceFaultAddressTypeEXT, ulong)>();
                for (var index = 0u; index < counts.AddressInfoCount; index++)
                {
                    var address = addressInfos[index];
                    if (!seen.Add((address.AddressType, address.ReportedAddress))) continue;
                    report.AppendLine(
                        $"[GPU][FAULT] address[{index}] type={address.AddressType} reported=0x{address.ReportedAddress:X16} precision=0x{address.AddressPrecision:X}");
                    DescribeBuffers(report, live, released, address.ReportedAddress);
                    report.AppendLine("[GPU][FAULT]   " + Diagnostics.PageTableShadow.Describe(address.ReportedAddress));
                }

                for (var index = 0u; index < counts.VendorInfoCount; index++)
                {
                    var vendor = vendorInfos[index];
                    report.AppendLine(
                        $"[GPU][FAULT] vendor code=0x{vendor.VendorFaultCode:X} data=0x{vendor.VendorFaultData:X} description=\"{Text(vendor.Description)}\"");
                }

                WriteCheckpoints(report);
                if (counts.VendorBinarySize != 0)
                {
                    var path = Path.Combine(Path.GetTempPath(), $"sharpemu-device-fault-{Environment.ProcessId}.bin");
                    File.WriteAllBytes(path, binary.AsSpan(0, checked((int)counts.VendorBinarySize)).ToArray());
                    report.AppendLine($"[GPU][FAULT] vendor binary written: {path}");
                }
            }
        }
        catch (Exception exception)
        {
            report.AppendLine($"[GPU][FAULT] report failed: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            try
            {
                Console.Error.Write(report.ToString());
                Console.Error.Flush();
            }
            finally
            {
                Done.Set();
            }
        }
    }

    private static void DescribeBuffers(System.Text.StringBuilder report,
        KeyValuePair<ulong, (ulong Size, string Usage, ulong CpuAddress, long Created)>[] live,
        (ulong Address, ulong Size, string Usage, ulong CpuAddress, long Created, long Released)[] released, ulong address)
    {
        var low = 0;
        var high = live.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (live[middle].Key <= address) low = middle + 1;
            else high = middle;
        }

        for (var index = Math.Max(0, low - 2); index < low; index++)
        {
            var (start, buffer) = (live[index].Key, live[index].Value);
            var end = start + buffer.Size;
            var relation = address < end ? "inside" : $"past_end_by=0x{address - end:X}";
            report.AppendLine(
                $"[GPU][FAULT]   buffer 0x{start:X16}..0x{end:X16} size=0x{buffer.Size:X} usage={buffer.Usage} cpu=0x{buffer.CpuAddress:X16} seq={buffer.Created} {relation}");
        }

        if (low < live.Length)
        {
            var (start, buffer) = (live[low].Key, live[low].Value);
            report.AppendLine(
                $"[GPU][FAULT]   next buffer 0x{start:X16} size=0x{buffer.Size:X} usage={buffer.Usage} cpu=0x{buffer.CpuAddress:X16} gap=0x{start - address:X}");
        }

        foreach (var entry in released)
        {
            if (address >= entry.Address && address - entry.Address < entry.Size)
            {
                report.AppendLine(
                    $"[GPU][FAULT]   released buffer 0x{entry.Address:X16} size=0x{entry.Size:X} usage={entry.Usage} cpu=0x{entry.CpuAddress:X16} seq={entry.Created}..{entry.Released} ({Volatile.Read(ref _sequence) - entry.Released} events ago)");
                if (ReleaseSites.TryGetValue(entry.Released, out var site))
                {
                    report.AppendLine($"[GPU][FAULT]     released by {site} (now seq={Volatile.Read(ref _sequence)})");
                }
            }
        }

        DescribeBoundAddresses(report, address);
    }

    // The device addresses table blocks handed to shaders (VulkanVideoPresenter.WriteTableBlock), the last 64k: a fault inside a
    // freed buffer names the program and table slot that bound it, when (tick and buffer sequence), and from which thread.
    // Slot -1 is the table block itself. Torn entries are possible (diagnostics only).
    private const int BoundAddressRing = 1 << 20;
    // Buffers released, the last 1M (about an hour of GTA VI's churn instead of minutes): a fault through a binding that a
    // memoized stage kept after its buffer went still finds the buffer.
    private const int ReleasedHistory = 1 << 20;
    private static readonly (ulong Address, ulong Size, ulong Hash, int Slot, ulong Guest, ulong Tick, long Sequence, bool Worker)[]
        BoundAddresses = new (ulong, ulong, ulong, int, ulong, ulong, long, bool)[BoundAddressRing];
    private static long _boundAddressCount;

    internal static void NoteBoundAddress(ulong address, ulong size, ulong hash, int slot, ulong guest, ulong tick, bool worker)
    {
        if (!Requested || address == 0) return;
        var index = Interlocked.Increment(ref _boundAddressCount) - 1;
        BoundAddresses[index & (BoundAddressRing - 1)] = (address, size, hash, slot, guest, tick, Volatile.Read(ref _sequence), worker);
    }

    private static void DescribeBoundAddresses(System.Text.StringBuilder report, ulong address)
    {
        var count = Volatile.Read(ref _boundAddressCount);
        var shown = 0;
        for (var back = 1L; back <= Math.Min(count, BoundAddressRing) && shown < 8; back++)
        {
            var entry = BoundAddresses[(count - back) & (BoundAddressRing - 1)];
            if (address < entry.Address || address - entry.Address >= Math.Max(entry.Size, 1)) continue;
            report.AppendLine(
                $"[GPU][FAULT]   bound by program 0x{entry.Hash:X16} slot={entry.Slot} at 0x{entry.Address:X16}+0x{entry.Size:X} " +
                $"guest=0x{entry.Guest:X16} tick={entry.Tick} seq={entry.Sequence} worker={entry.Worker} ({back} bindings ago)");
            shown++;
        }

        if (shown == 0)
            report.AppendLine($"[GPU][FAULT]   no table block of the last {Math.Min(count, BoundAddressRing)} bound this address");
    }

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? string.Empty;

    // Local diagnostic (SHARPEMU_GPU_CHECKPOINTS=1, NVIDIA): a VK_NV_device_diagnostic_checkpoints marker before every
    // pipeline bind, so a lost device names the pipelines each queue last reached. A marker is an index into a ring of
    // (kind, hash, hash) records; the driver only stores it.
    internal static readonly bool CheckpointsRequested = Environment.GetEnvironmentVariable("SHARPEMU_GPU_CHECKPOINTS") == "1";
    internal const string CheckpointExtensionName = "VK_NV_device_diagnostic_checkpoints";
    private const int CheckpointRing = 1 << 16;
    private static readonly (char Kind, ulong First, ulong Second)[] CheckpointRecords = new (char, ulong, ulong)[CheckpointRing];
    private static long _checkpointSequence;
    private static delegate* unmanaged<CommandBuffer, void*, void> _setCheckpoint;
    private static delegate* unmanaged<Queue, uint*, CheckpointDataNV*, void> _getCheckpoints;
    private static Queue[] _checkpointQueues = [];

    internal static void AttachCheckpoints(Vk vk, Device device, params Queue[] queues)
    {
        _setCheckpoint = (delegate* unmanaged<CommandBuffer, void*, void>)vk.GetDeviceProcAddr(device, "vkCmdSetCheckpointNV").Handle;
        _getCheckpoints = (delegate* unmanaged<Queue, uint*, CheckpointDataNV*, void>)
            vk.GetDeviceProcAddr(device, "vkGetQueueCheckpointDataNV").Handle;
        _checkpointQueues = queues.Where(static queue => queue.Handle != 0).Distinct().ToArray();
        Console.Error.WriteLine($"[GPU][FAULT] checkpoints enabled={(_setCheckpoint is not null && _getCheckpoints is not null ? 1 : 0)} queues={_checkpointQueues.Length}");
    }

    internal static void Checkpoint(CommandBuffer command, char kind, ulong first, ulong second)
    {
        var set = _setCheckpoint;
        if (set is null) return;
        var sequence = Interlocked.Increment(ref _checkpointSequence);
        CheckpointRecords[(int)(sequence & (CheckpointRing - 1))] = (kind, first, second);
        set(command, (void*)sequence);
    }

    internal static void WriteCheckpointsNow()
    {
        var report = new System.Text.StringBuilder();
        report.AppendLine($"[GPU][FAULT] live checkpoint dump at {DateTime.Now:HH:mm:ss}");
        try { WriteCheckpoints(report); }
        catch (Exception exception) { report.AppendLine($"[GPU][FAULT] live dump failed: {exception.Message}"); }
        Console.Error.Write(report.ToString());
        Console.Error.Flush();
    }

    private static void WriteCheckpoints(System.Text.StringBuilder report)
    {
        var get = _getCheckpoints;
        if (get is null) return;
        var newest = Interlocked.Read(ref _checkpointSequence);
        foreach (var queue in _checkpointQueues)
        {
            uint count = 0;
            get(queue, &count, null);
            var data = new CheckpointDataNV[Math.Max(1, (int)count)];
            for (var index = 0; index < data.Length; index++) data[index].SType = StructureType.CheckpointDataNV;
            fixed (CheckpointDataNV* pointer = data) get(queue, &count, pointer);
            report.AppendLine($"[GPU][FAULT] checkpoints queue=0x{queue.Handle:X} count={count} newest_recorded={newest}");
            var oldest = long.MaxValue;
            for (var index = 0; index < count; index++)
            {
                var sequence = (long)data[index].PCheckpointMarker;
                oldest = Math.Min(oldest, sequence);
                var record = CheckpointRecords[(int)(sequence & (CheckpointRing - 1))];
                report.AppendLine(
                    $"[GPU][FAULT]   stage={data[index].Stage} seq={sequence} kind={record.Kind} a=0x{record.First:X16} b=0x{record.Second:X16}" +
                    (newest - sequence >= CheckpointRing ? " (ring overwritten)" : string.Empty));
            }

            // The records around the stall: the pipeline bound before the last completed marker owns the work in flight.
            if (count != 0 && oldest != long.MaxValue)
            {
                for (var sequence = Math.Max(1, oldest - 8); sequence <= Math.Min(newest, oldest + 4); sequence++)
                {
                    var record = CheckpointRecords[(int)(sequence & (CheckpointRing - 1))];
                    report.AppendLine($"[GPU][FAULT]   ring seq={sequence} kind={record.Kind} a=0x{record.First:X16} b=0x{record.Second:X16}");
                }
            }
        }
    }
}
