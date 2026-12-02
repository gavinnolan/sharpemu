// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpEmu.HLE;

namespace SharpEmu.Libs.Diagnostics;

// LOCAL DIAGNOSTIC: SHARPEMU_DIAG_SMALL_WRITES=<max bytes>[@<every N frames>] logs the contents of every small guest range a
// shader writes (storage buffers and device-address ranges up to max bytes), read back after the GPU finishes, each time it
// changes. GTA VI's cutscene close-ups wash out to white while the exposure climbs every frame; its auto-exposure state lives
// in a few GPU-written floats, and this shows which ones run away and which shader writes them, without a frame capture.
internal static class SmallWriteTrace
{
    // GTA VI writes tens of thousands of small transient ranges (a fresh address each time); the auto-exposure state is
    // rewritten at one address frame after frame. Ranges are kept while they are written again within StaleFlips flips, and
    // only those written in at least StableFlips different flips are read back and logged.
    private const int MaxRanges = 16384;
    private const long StaleFlips = 8;
    private const int StableFlips = 4;
    private const int MaxLinesPerTake = 300;
    private const int ShownDwords = 16;
    private static readonly long MinTakeTicks = System.Diagnostics.Stopwatch.Frequency * 2;
    private static readonly (ulong MaxBytes, long Every) Settings = Parse(Environment.GetEnvironmentVariable("SHARPEMU_DIAG_SMALL_WRITES"));
    public static readonly bool Enabled = Settings.MaxBytes != 0;

    private sealed class Range(ulong address, ulong size, string? image = null)
    {
        public readonly ulong Address = address;
        public readonly ulong Size = size;
        public readonly string? Image = image;
        public ulong Writer;
        public int Slot;
        public int Writers;
        public long LastWriteFlip = -1;
        public int WriteFlips;
        public bool Announced;
        public byte[]? Last;
    }

    private static readonly Dictionary<ulong, Range> Ranges = new();
    private static long _flips;
    private static long _takenFlip = -1;
    private static long _takenTicks;
    private static long _dropped;

    // A guest flip was queued: the next Take reads the ranges again.
    public static void NoteFlip()
    {
        if (Enabled) Interlocked.Increment(ref _flips);
    }

    private static (ulong, long) Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (0, 1);
        var at = text.IndexOf('@');
        var bytes = ulong.TryParse(at < 0 ? text : text[..at], out var parsed) ? parsed : 0;
        var every = at >= 0 && long.TryParse(text[(at + 1)..], out var frames) && frames > 0 ? frames : 1;
        return (bytes, every);
    }

    // A shader binds [address, address + size) for writing (slot -1: a device-address range).
    public static void Record(ulong address, ulong size, ulong shader, int slot)
    {
        if (size == 0 || size > Settings.MaxBytes) return;
        Note(address, size, null, shader, slot);
    }

    // A GPU-written image of at most MaxImagePixels pixels (the first MaxBytes of its guest range are shown; a tiled image's
    // first pixel is at its start).
    private const uint MaxImagePixels = 1024;

    public static void RecordImage(ulong address, ulong size, uint width, uint height, string format)
    {
        if (size == 0 || (ulong)width * height > MaxImagePixels) return;
        Note(address, Math.Min(size, Settings.MaxBytes), FormattableString.Invariant($"{width}x{height}:{format}"), 0, -2);
    }

    private static void Note(ulong address, ulong size, string? image, ulong shader, int slot)
    {
        var flip = Interlocked.Read(ref _flips);
        lock (Ranges)
        {
            if (!Ranges.TryGetValue(address, out var range) || range.Size != size)
            {
                if (Ranges.Count >= MaxRanges && !Evict(flip))
                {
                    _dropped++;
                    return;
                }

                range = new Range(address, size, image);
                Ranges[address] = range;
            }

            if (range.LastWriteFlip != flip)
            {
                range.LastWriteFlip = flip;
                range.WriteFlips++;
            }

            if (image is null && range.Writer != shader)
            {
                range.Writers++;
                range.Writer = shader;
                range.Slot = slot;
            }
        }
    }

    // Removes the ranges not written for StaleFlips flips; true when room was made. The caller holds the lock.
    private static bool Evict(long flip)
    {
        List<ulong>? stale = null;
        foreach (var (address, range) in Ranges)
        {
            if (flip - range.LastWriteFlip > StaleFlips) (stale ??= []).Add(address);
        }

        foreach (var address in stale ?? []) Ranges.Remove(address);
        return Ranges.Count < MaxRanges;
    }

    // Render thread, after completed submissions are collected: the stable ranges written since the last look, brought back from
    // the GPU and logged when their bytes changed. At most one look every 2 s (menus run at 30 fps).
    public static void Take(Action<ulong, ulong> publishImages, Func<ulong, ulong, bool> synchronize, IGuestBackedSpace backing, long frame)
    {
        var flips = Interlocked.Read(ref _flips);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!Enabled || flips == _takenFlip || flips % Settings.Every != 0 || now - _takenTicks < MinTakeTicks) return;
        var since = _takenFlip;
        _takenFlip = flips;
        _takenTicks = now;
        List<Range> ranges = [];
        lock (Ranges)
        {
            foreach (var range in Ranges.Values)
            {
                // An image is noted only when it becomes GPU-modified again after a publish, so it never counts StableFlips writes.
                if ((range.Image is not null || range.WriteFlips >= StableFlips) && range.LastWriteFlip > since) ranges.Add(range);
            }
        }

        var lines = 0;
        foreach (var range in ranges)
        {
            if (range.Image is not null) publishImages(range.Address, range.Size);
            if (!synchronize(range.Address, range.Size)) continue;
            var bytes = new byte[range.Size];
            if (!backing.TryReadBacking(range.Address, bytes)) continue;
            var previous = range.Last;
            if (previous is not null && previous.AsSpan().SequenceEqual(bytes)) continue;
            range.Last = bytes;
            if (lines++ >= MaxLinesPerTake) continue;
            if (!range.Announced)
            {
                range.Announced = true;
                Console.Error.WriteLine(FormattableString.Invariant(
                    $"[PERF][SMALL_WRITE] stable addr=0x{range.Address:X} size=0x{range.Size:X} {range.Image ?? "buffer"} shader=0x{range.Writer:X16} slot={range.Slot} write_flips={range.WriteFlips}"));
            }

            Console.Error.WriteLine(FormattableString.Invariant(
                $"[PERF][SMALL_WRITE] f={flips} {DateTime.Now:HH:mm:ss} addr=0x{range.Address:X} shader=0x{range.Writer:X16} writers={range.Writers} v={(previous is null || bytes.Length <= ShownDwords * 4 ? Format(bytes) : Changes(previous, bytes))}"));
        }

        Console.Error.WriteLine(FormattableString.Invariant(
            $"[PERF][SMALL_WRITE] f={flips} took={ranges.Count} changed={lines} tracked={Ranges.Count} dropped={Interlocked.Read(ref _dropped)}"));
    }

    // A larger range: the dwords that changed since the last look, as +offset:value (the first ShownDwords of them).
    private static string Changes(byte[] previous, byte[] bytes)
    {
        var text = new StringBuilder();
        var changed = 0;
        for (var offset = 0; offset + 4 <= bytes.Length; offset += 4)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            if (BinaryPrimitives.ReadUInt32LittleEndian(previous.AsSpan(offset)) == bits) continue;
            if (changed++ < ShownDwords)
            {
                if (text.Length > 0) text.Append(',');
                text.Append('+').Append(offset.ToString("X", CultureInfo.InvariantCulture)).Append(':').Append(Dword(bits));
            }
        }

        return FormattableString.Invariant($"changed_dwords={changed} ") + text;
    }

    private static string Dword(uint bits)
    {
        var value = BitConverter.UInt32BitsToSingle(bits);
        if (bits == 0) return "0";
        return float.IsFinite(value) && Math.Abs(value) is >= 1e-8f and <= 1e8f
            ? value.ToString("G5", CultureInfo.InvariantCulture)
            : "x" + bits.ToString("X8", CultureInfo.InvariantCulture);
    }

    private static string Format(byte[] bytes)
    {
        var text = new StringBuilder();
        var count = Math.Min(ShownDwords, bytes.Length / 4);
        for (var index = 0; index < count; index++)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index * 4));
            var value = BitConverter.UInt32BitsToSingle(bits);
            if (index > 0) text.Append(',');
            if (bits == 0)
            {
                text.Append('0');
            }
            else if (float.IsFinite(value) && Math.Abs(value) is >= 1e-8f and <= 1e8f)
            {
                text.Append(value.ToString("G5", CultureInfo.InvariantCulture));
            }
            else
            {
                text.Append('x').Append(bits.ToString("X8", CultureInfo.InvariantCulture));
            }
        }

        if (bytes.Length / 4 > count) text.Append(",..");
        return text.ToString();
    }
}
