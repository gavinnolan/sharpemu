// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text;

namespace SharpEmu.Libs.Diagnostics;

// Managed allocation volume by type, from the runtime's own allocation sampling (GCAllocationTick: one event per ~100 KB
// allocated, naming the type of the object that crossed the mark). No heap walk and almost no memory, so it runs where a
// heap snapshot cannot: GTA VI's managed heap grows from 2 to 14 GB while the host is already out of memory.
internal sealed class AllocationTally : EventListener
{
    private const string RuntimeSource = "Microsoft-Windows-DotNETRuntime";
    private const long GcKeyword = 0x1;

    private static readonly Lazy<AllocationTally> Shared = new(() => new AllocationTally());
    private readonly ConcurrentDictionary<string, Tally> _byType = new(StringComparer.Ordinal);

    private sealed class Tally
    {
        public long Bytes;
        public long Samples;
        public long LargestObject;
    }

    internal static void Start() => _ = Shared.Value;

    // The types that allocated most since the previous report, largest first, then the counters restart.
    internal static string TakeReport(int count)
    {
        if (!Shared.IsValueCreated)
        {
            return "none";
        }

        var taken = new List<(string Type, long Bytes, long Samples, long Largest)>();
        foreach (var pair in Shared.Value._byType)
        {
            var bytes = Interlocked.Exchange(ref pair.Value.Bytes, 0);
            var samples = Interlocked.Exchange(ref pair.Value.Samples, 0);
            var largest = Interlocked.Exchange(ref pair.Value.LargestObject, 0);
            if (bytes != 0)
            {
                taken.Add((pair.Key, bytes, samples, largest));
            }
        }

        if (taken.Count == 0)
        {
            return "none";
        }

        taken.Sort(static (left, right) => right.Bytes.CompareTo(left.Bytes));
        var total = taken.Sum(static entry => entry.Bytes);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"total_mib={total >> 20}");
        foreach (var entry in taken.Take(count))
        {
            text.Append(CultureInfo.InvariantCulture, $" {entry.Type}={entry.Bytes >> 20}MiB/n{entry.Samples}/max{entry.Largest >> 10}KiB");
        }

        return text.ToString();
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == RuntimeSource)
        {
            EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)GcKeyword);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        // OnEventSourceCreated can run inside the base constructor, before this instance's fields exist.
        if (_byType is null || eventData.EventName is not { } name ||
            !name.StartsWith("GCAllocationTick", StringComparison.Ordinal) || eventData.Payload is not { } payload ||
            eventData.PayloadNames is not { } names)
        {
            return;
        }

        string? type = null;
        long amount = 0, objectSize = 0;
        for (var index = 0; index < names.Count && index < payload.Count; index++)
        {
            switch (names[index])
            {
                case "TypeName":
                    type = payload[index] as string;
                    break;
                case "AllocationAmount64":
                    amount = Convert.ToInt64(payload[index], CultureInfo.InvariantCulture);
                    break;
                case "AllocationAmount" when amount == 0:
                    amount = Convert.ToInt64(payload[index], CultureInfo.InvariantCulture);
                    break;
                case "ObjectSize":
                    objectSize = Convert.ToInt64(payload[index], CultureInfo.InvariantCulture);
                    break;
            }
        }

        var tally = _byType.GetOrAdd(string.IsNullOrEmpty(type) ? "?" : type, static _ => new Tally());
        Interlocked.Add(ref tally.Bytes, amount);
        Interlocked.Increment(ref tally.Samples);
        long largest;
        while (objectSize > (largest = Volatile.Read(ref tally.LargestObject)) &&
               Interlocked.CompareExchange(ref tally.LargestObject, objectSize, largest) != largest)
        {
        }
    }
}
