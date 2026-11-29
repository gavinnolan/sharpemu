// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Silk.NET.Vulkan;

namespace SharpEmu.Libs.Gpu.Buffers;

// One entry per local VkDeviceMemory, including one for a whole slab. Free and priority
// updates share a lock so a delayed touch cannot change the priority of a recycled handle.
internal sealed class GpuResidency(Action<DeviceMemory, float> setPriority, Func<long>? clock = null)
{
    // Scan every eight frames, and at least once a second. Active bindings refresh their age on use.
    internal const long ColdFrames = 120;
    // 120 frames are two seconds at 60 fps but twenty minutes at 0.1 fps, where every allocation the session ever bound then
    // stays high and the driver cannot tell this frame's from an earlier scene's. An allocation two frames and two seconds
    // idle is cold too: the same two seconds at 60 fps, two frames when a frame takes longer.
    internal const long MinColdFrames = 2;
    internal const long ColdMilliseconds = 2000;
    private const long RescanMilliseconds = 1000;
    private readonly Func<long> _clock = clock ?? (static () => Environment.TickCount64);
    private long _lastScan;
    internal const string PriorityExtension = "VK_EXT_memory_priority";
    internal const string PageableExtension = "VK_EXT_pageable_device_local_memory";
    internal static unsafe bool QueryFeatures(Vk vk, PhysicalDevice physical, PhysicalDeviceMemoryPriorityFeaturesEXT* priority,
        PhysicalDevicePageableDeviceLocalMemoryFeaturesEXT* pageable)
    {
        *pageable = new() { SType = StructureType.PhysicalDevicePageableDeviceLocalMemoryFeaturesExt };
        *priority = new() { SType = StructureType.PhysicalDeviceMemoryPriorityFeaturesExt, PNext = pageable };
        var features = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = priority };
        vk.GetPhysicalDeviceFeatures2(physical, &features);
        return priority->MemoryPriority && pageable->PageableDeviceLocalMemory;
    }
    internal enum Role { Other, Buffer, BoundBuffer, Slab, EmptySlab, Upload, Readback, Texture, Color, Depth, WrittenImage, Flip, Scratch, IdleBuffer, IdleImage, IdleScratch }
    internal enum Band { Low, Default, High }
    private readonly Lock _gate = new();
    private readonly Dictionary<DeviceMemory, Entry> _entries = new();
    private long _frame;

    internal sealed class Entry(GpuResidency owner, DeviceMemory memory, Role role, Band applied, ulong size)
    {
        internal readonly DeviceMemory Memory = memory;
        internal readonly ulong Size = size;
        internal Role Kind = role;
        internal Band Applied = applied;
        internal long LastUse = -1;
        internal long LastUseTime;
        internal bool Live = true;

        internal void Use(Role kind)
        {
            var frame = Volatile.Read(ref owner._frame);
            if (Volatile.Read(ref LastUse) == frame && Kind == kind) return;
            lock (owner._gate)
            {
                if (!Live) return;
                Kind = kind;
                if (LastUse != owner._frame) LastUseTime = owner._clock();
                Volatile.Write(ref LastUse, owner._frame);
                owner.Apply(this, LastUseTime);
            }
        }
    }

    internal static Role PresenterBufferRole(BufferUsageFlags usage) => usage switch
    {
        BufferUsageFlags.TransferDstBit => Role.Readback,
        BufferUsageFlags.TransferSrcBit or (BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit) => Role.Upload,
        _ => Role.Buffer,
    };

    private static Band Desired(Role role, bool cold) => role switch
    {
        Role.IdleImage or Role.IdleScratch or Role.IdleBuffer or Role.EmptySlab or Role.Upload or Role.Readback => Band.Low,
        Role.Texture or Role.Color or Role.Depth or Role.WrittenImage when cold => Band.Low,
        Role.Slab or Role.BoundBuffer when cold => Band.Default,
        Role.Color or Role.Depth or Role.WrittenImage or Role.BoundBuffer or Role.Slab or Role.Flip or Role.Scratch => Band.High,
        _ => Band.Default,
    };

    internal static float Value(Band band) => band switch { Band.High => 1f, Band.Low => 0f, _ => 0.5f };
    internal Band Initial(Role role) => Desired(role, false);

    internal Entry Add(DeviceMemory memory, Role role, Band initial, ulong size = 0)
    {
        lock (_gate)
        {
            var entry = new Entry(this, memory, role, initial, size) { LastUse = _frame, LastUseTime = _clock() };
            _entries.Add(memory, entry);
            Apply(entry, entry.LastUseTime);
            return entry;
        }
    }

    internal Entry? Find(DeviceMemory memory)
    {
        lock (_gate) return _entries.GetValueOrDefault(memory);
    }

    internal void Remove(DeviceMemory memory)
    {
        lock (_gate)
            if (_entries.Remove(memory, out var entry)) entry.Live = false;
    }

    // Live local bytes by current role and by applied priority band, for the device-memory report.
    internal string Describe()
    {
        const ulong MiB = 1024 * 1024;
        var roles = new ulong[Enum.GetValues<Role>().Length];
        var bands = new ulong[3];
        lock (_gate)
            foreach (var entry in _entries.Values)
            {
                roles[(int)entry.Kind] += entry.Size;
                bands[(int)entry.Applied] += entry.Size;
            }
        var byRole = Enum.GetValues<Role>().Where(role => roles[(int)role] >= MiB)
            .OrderByDescending(role => roles[(int)role]).Select(role => $"{role}:{roles[(int)role] / MiB}");
        return $" local_by_role_mib={string.Join(',', byRole)} local_by_band_mib=low:{bands[0] / MiB},default:{bands[1] / MiB},high:{bands[2] / MiB}" +
            $" local_total_mib={roles.Aggregate(0UL, static (sum, bytes) => sum + bytes) / MiB}";
    }

    internal void Advance(long frame)
    {
        var now = _clock();
        var due = now - Volatile.Read(ref _lastScan) >= RescanMilliseconds;
        if (frame == Volatile.Read(ref _frame) && !due) return;
        lock (_gate)
        {
            var rescan = frame / 8 != _frame / 8 || now - _lastScan >= RescanMilliseconds;
            Volatile.Write(ref _frame, frame);
            if (!rescan) return;
            Volatile.Write(ref _lastScan, now);
            foreach (var entry in _entries.Values) Apply(entry, now);
        }
    }

    private void Apply(Entry entry, long now)
    {
        var idle = _frame - entry.LastUse;
        var band = Desired(entry.Kind, idle >= ColdFrames || (idle >= MinColdFrames && now - entry.LastUseTime >= ColdMilliseconds));
        if (entry.Applied == band) return;
        setPriority(entry.Memory, Value(band));
        entry.Applied = band;
    }
}
