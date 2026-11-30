// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Buffers;

namespace SharpEmu.Libs.Diagnostics;

// LOCAL DIAGNOSTIC (with SHARPEMU_DEVICE_FAULT_REPORT=1): the device-address page table as the buffer cache recorded its writes,
// so a cache buffer that is destroyed while an entry still points into it is logged, and a device fault whose address an entry
// produced names the guest page behind it.
internal static class PageTableShadow
{
    public static readonly bool Enabled = Gpu.Vulkan.DeviceFaultReport.Requested;
    private const int PageBits = GuestBufferCache.CachingPageBits;
    private static readonly Dictionary<ulong, ulong> Entries = new();
    private static readonly object Gate = new();
    private static long _staleReports;

    public static void Write(ulong firstPage, ReadOnlySpan<ulong> entries)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            for (var index = 0; index < entries.Length; index++)
            {
                if (entries[index] == 0) Entries.Remove(firstPage + (ulong)index);
                else Entries[firstPage + (ulong)index] = entries[index];
            }
        }
    }

    public static void Clear(ulong firstPage, ulong pageCount)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            for (var page = firstPage; page < firstPage + pageCount; page++) Entries.Remove(page);
        }
    }

    // When a buffer's memory goes: its own pages are the only ones whose entries point into it.
    public static void CheckDestroyed(ulong cpuAddress, ulong size, ulong deviceAddress, string reason)
    {
        if (!Enabled || size == 0) return;
        var first = cpuAddress >> PageBits;
        var last = (cpuAddress + size - 1) >> PageBits;
        var stale = 0;
        var firstStale = 0UL;
        lock (Gate)
        {
            for (var page = first; page <= last; page++)
            {
                if (Entries.TryGetValue(page, out var entry) && entry >= deviceAddress && entry - deviceAddress < size)
                {
                    if (stale++ == 0) firstStale = page;
                }
            }
        }

        if (stale == 0) return;
        var reports = Interlocked.Increment(ref _staleReports);
        if (reports <= 64 || (reports & (reports - 1)) == 0)
            Console.Error.WriteLine(FormattableString.Invariant(
                $"[GPU][STALE_PAGE_ENTRY] n={reports} reason={reason} buffer cpu=0x{cpuAddress:X} size=0x{size:X} device=0x{deviceAddress:X} stale_pages={stale} first_stale_page=0x{firstStale << PageBits:X}"));
    }

    // Every guest page whose entry window [entry, entry + page) holds the device address.
    public static string Describe(ulong address)
    {
        if (!Enabled) return string.Empty;
        var pageSize = 1UL << PageBits;
        var found = new List<string>();
        var nearest = (Page: 0UL, Entry: 0UL, Distance: ulong.MaxValue);
        lock (Gate)
        {
            foreach (var (page, entry) in Entries)
            {
                if (address >= entry && address - entry < pageSize)
                {
                    if (found.Count < 8) found.Add(FormattableString.Invariant($"guest=0x{page << PageBits:X}+0x{address - entry:X} entry=0x{entry:X}"));
                }
                else
                {
                    var distance = address > entry ? address - entry : entry - address;
                    if (distance < nearest.Distance) nearest = (page, entry, distance);
                }
            }
        }

        return found.Count != 0
            ? "page_table: " + string.Join(" | ", found)
            : FormattableString.Invariant($"page_table: no entry; nearest guest=0x{nearest.Page << PageBits:X} entry=0x{nearest.Entry:X} distance=0x{nearest.Distance:X} entries={Entries.Count}");
    }
}
