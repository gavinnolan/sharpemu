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
    // Entries the cache replaced or cleared, the last 1M: a fault through an entry the table no longer has names the guest page
    // it belonged to and how long ago it went (a GPU reading a stale copy of the table, or a garbage entry nobody wrote).
    private const int RetiredRing = 1 << 20;
    private static readonly (ulong Page, ulong Entry, long Tick)[] Retired = new (ulong, ulong, long)[RetiredRing];
    private static long _retiredCount;

    private static void Retire(ulong page, ulong entry)
    {
        Retired[_retiredCount++ & (RetiredRing - 1)] = (page, entry, Environment.TickCount64);
    }

    public static void Write(ulong firstPage, ReadOnlySpan<ulong> entries)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            for (var index = 0; index < entries.Length; index++)
            {
                var page = firstPage + (ulong)index;
                if (Entries.TryGetValue(page, out var old) && old != entries[index]) Retire(page, old);
                if (entries[index] == 0) Entries.Remove(page);
                else Entries[page] = entries[index];
            }
        }
    }

    public static void Clear(ulong firstPage, ulong pageCount)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            for (var page = firstPage; page < firstPage + pageCount; page++)
            {
                if (Entries.Remove(page, out var old)) Retire(page, old);
            }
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

    // The first page of an aligned window of pagesPerWindow pages that holds the round-th entry (cycling through them), or
    // ulong.MaxValue while the table is empty: the window the GPU copy check reads back next.
    public static ulong PickWindow(ulong pagesPerWindow, int round)
    {
        if (!Enabled) return ulong.MaxValue;
        lock (Gate)
        {
            if (Entries.Count == 0) return ulong.MaxValue;
            var skip = (int)((uint)round * 7919u % (uint)Entries.Count);
            foreach (var page in Entries.Keys)
            {
                if (skip-- == 0) return page / pagesPerWindow * pagesPerWindow;
            }
        }

        return ulong.MaxValue;
    }

    // The entries the shadow holds for count pages from firstPage (0 for none).
    public static ulong[] Snapshot(ulong firstPage, int count)
    {
        var entries = new ulong[count];
        if (!Enabled) return entries;
        lock (Gate)
        {
            for (var index = 0; index < count; index++)
            {
                Entries.TryGetValue(firstPage + (ulong)index, out entries[index]);
            }
        }

        return entries;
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

        var retired = new List<string>();
        lock (Gate)
        {
            var now = Environment.TickCount64;
            for (var back = 1L; back <= Math.Min(_retiredCount, RetiredRing) && retired.Count < 6; back++)
            {
                var (page, entry, tick) = Retired[(_retiredCount - back) & (RetiredRing - 1)];
                if (address >= entry && address - entry < pageSize)
                    retired.Add(FormattableString.Invariant(
                        $"guest=0x{page << PageBits:X}+0x{address - entry:X} entry=0x{entry:X} retired {back} changes / {(now - tick) / 1000.0:F1} s ago"));
            }
        }

        var history = retired.Count != 0
            ? "; retired: " + string.Join(" | ", retired)
            : FormattableString.Invariant($"; no retired entry of the last {Math.Min(_retiredCount, RetiredRing)} held it");
        return (found.Count != 0
            ? "page_table: " + string.Join(" | ", found)
            : FormattableString.Invariant($"page_table: no entry; nearest guest=0x{nearest.Page << PageBits:X} entry=0x{nearest.Entry:X} distance=0x{nearest.Distance:X} entries={Entries.Count}")) + history;
    }
}
