// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Diagnostics;

// LOCAL DIAGNOSTIC: the latest large guest ranges marked GPU-written, with the shader that bound them, so an indirect buffer
// that needed a round trip without changing names the write that made its page dirty.
internal static class GpuWriteLog
{
    private const int Capacity = 8192;
    private const ulong MinimumBytes = 64 * 1024;
    private static readonly (ulong Address, ulong Size, ulong Shader, string Kind)[] Entries = new (ulong, ulong, ulong, string)[Capacity];
    private static long _next;

    public static void Record(ulong address, ulong size, ulong shader, string kind)
    {
        if (!CommandThreadTally.Enabled || size < MinimumBytes) return;
        var slot = (int)((ulong)Interlocked.Increment(ref _next) % Capacity);
        Entries[slot] = (address, size, shader, kind);
    }

    public static string Describe(ulong address)
    {
        var last = Interlocked.Read(ref _next);
        for (var back = 0L; back < Capacity && back < last; back++)
        {
            var (start, size, shader, kind) = Entries[(int)((ulong)(last - back) % Capacity)];
            if (address >= start && address - start < size)
                return FormattableString.Invariant($"{kind} base=0x{start:X} size=0x{size:X} shader=0x{shader:X16} age={back}");
        }

        return "none";
    }

    // Every distinct shader whose large write overlaps [address, address + size), newest first, with its newest age.
    public static string DescribeWriters(ulong address, ulong size)
    {
        var last = Interlocked.Read(ref _next);
        var seen = new List<string>();
        var shaders = new HashSet<ulong>();
        for (var back = 0L; back < Capacity && back < last && shaders.Count < 6; back++)
        {
            var (start, length, shader, kind) = Entries[(int)((ulong)(last - back) % Capacity)];
            if (length == 0 || start >= address + size || address >= start + length || !shaders.Add(shader)) continue;
            seen.Add(FormattableString.Invariant($"{kind}:0x{shader:X16}@{back}"));
        }

        return seen.Count == 0 ? "none" : string.Join("|", seen);
    }
}
