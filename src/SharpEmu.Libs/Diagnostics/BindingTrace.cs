// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Diagnostics;

// LOCAL DIAGNOSTIC: SHARPEMU_DIAG_BINDINGS_HASH=<hex hash> logs each buffer that program binds (first 64, then 1 in 512) with
// what guest memory holds there: the share of zero dwords and the dword pairs whose high word is negative (the end marker of
// a list whose loop runs until it reads one).
internal static class BindingTrace
{
    private const int MaxScanBytes = 256 * 1024;
    private static readonly ulong Hash = ulong.TryParse(
        Environment.GetEnvironmentVariable("SHARPEMU_DIAG_BINDINGS_HASH")?.Replace("0x", "", StringComparison.OrdinalIgnoreCase),
        System.Globalization.NumberStyles.HexNumber, null, out var hash) ? hash : 0;
    private static long _count;
    public static long CurrentFrame;

    public static bool Selects(ulong shaderHash) => Hash != 0 && shaderHash == Hash;

    // SHARPEMU_DIAG_BINDINGS_DUMP_DIR: the first DumpBindings bindings are written there as files once the GPU has finished
    // with them (TakeDumps on the render thread, outside a stage preparation), so their contents can be read offline.
    private const int DumpBindings = 64;
    private static readonly string? DumpDirectory = Environment.GetEnvironmentVariable("SHARPEMU_DIAG_BINDINGS_DUMP_DIR");
    private static readonly List<(long Count, int Slot, ulong Address, ulong Size)> PendingDumps = new();
    private static long _dumpAfterTick = -1;

    public static bool HasPendingDumps => DumpDirectory is not null && Volatile.Read(ref _dumpAfterTick) >= 0;

    // Writes the queued bindings: each range is first brought back from the GPU (synchronize), then read from guest memory.
    public static void TakeDumps(Func<ulong, ulong, bool> synchronize, IGuestBackedSpace backing, long frame)
    {
        if (DumpDirectory is null || frame < Volatile.Read(ref _dumpAfterTick) + 2) return;
        (long Count, int Slot, ulong Address, ulong Size)[] dumps;
        lock (PendingDumps) { dumps = [.. PendingDumps]; PendingDumps.Clear(); _dumpAfterTick = -1; }
        Directory.CreateDirectory(DumpDirectory);
        foreach (var (count, slot, address, size) in dumps)
        {
            var synced = synchronize(address, size);
            var bytes = new byte[size];
            var read = backing.TryReadBacking(address, bytes);
            File.WriteAllBytes(Path.Combine(DumpDirectory, FormattableString.Invariant($"n{count:D3}-slot{slot}-0x{address:X}.bin")), bytes);
            Console.Error.WriteLine(FormattableString.Invariant($"[PERF][BINDING_DUMP] n={count} slot={slot} addr=0x{address:X} size=0x{size:X} synced={synced} read={read}"));
        }
    }


    public static void Record(IGuestBackedSpace backing, int slot, ulong address, ulong size, bool written, string gpuDirty)
    {
        var count = Interlocked.Increment(ref _count);
        if (DumpDirectory is not null && count <= DumpBindings && size <= 64UL << 20)
        {
            lock (PendingDumps) { PendingDumps.Add((count, slot, address, size)); _dumpAfterTick = Math.Max(_dumpAfterTick, CurrentFrame); }
        }

        if (count > 64 && count % 512 != 0) return;
        var scanned = (int)Math.Min(size, MaxScanBytes) & ~7;
        var bytes = new byte[scanned];
        if (!backing.TryReadBacking(address, bytes))
        {
            Console.Error.WriteLine(FormattableString.Invariant(
                $"[PERF][BINDING_TRACE] n={count} hash=0x{Hash:X16} slot={slot} addr=0x{address:X} size=0x{size:X} written={written} gpu_dirty={gpuDirty} writers={GpuWriteLog.DescribeWriters(address, size)} unreadable"));
            return;
        }

        var zeros = 0;
        var negativePairs = 0;
        var firstNegativePair = -1;
        for (var offset = 0; offset < scanned; offset += 8)
        {
            var low = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            var high = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
            if (low == 0) zeros++;
            if (high == 0) zeros++;
            if (high < 0)
            {
                negativePairs++;
                if (firstNegativePair < 0) firstNegativePair = offset / 8;
            }
        }

        var head = string.Join(",", Enumerable.Range(0, Math.Min(8, scanned / 4))
            .Select(index => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4)).ToString("X8")));
        Console.Error.WriteLine(FormattableString.Invariant(
            $"[PERF][BINDING_TRACE] n={count} hash=0x{Hash:X16} slot={slot} addr=0x{address:X} size=0x{size:X} written={written} gpu_dirty={gpuDirty} writers={GpuWriteLog.DescribeWriters(address, size)} scanned=0x{scanned:X} zero_pct={(scanned == 0 ? 0 : zeros * 400.0 / scanned):F0} neg_hi_pairs={negativePairs} first_neg_pair={firstNegativePair} head={head}"));
    }
}
