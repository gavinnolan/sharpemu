// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SharpEmu.Libs.Diagnostics;

// LOCAL DIAGNOSTIC (SHARPEMU_DIAG_CPU_READBACKS=1): GPU data the buffer cache downloads into guest memory for the CPU, up to
// 4 KiB a piece, logged the first times and whenever its first 64 bytes change. GTA VI's cutscene exposure runs away; if the
// game reads its scene luminance back on the CPU, the values show up here (CpuReadbackTrace covers reads that fault).
internal static class ReadbackPublishTrace
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("SHARPEMU_DIAG_CPU_READBACKS") == "1";
    private static readonly Dictionary<ulong, (int Count, ulong Digest)> Pieces = new();
    private static int _logged;

    public static void Note(ulong address, ReadOnlySpan<byte> bytes, bool eager)
    {
        if (bytes.Length > 4096) return;
        var shown = bytes[..Math.Min(64, bytes.Length)];
        var digest = 14695981039346656037UL;
        foreach (var value in shown) digest = (digest ^ value) * 1099511628211UL;
        lock (Pieces)
        {
            var known = Pieces.TryGetValue(address, out var entry);
            if (Pieces.Count > 100000) Pieces.Clear();
            Pieces[address] = (entry.Count + 1, digest);
            if ((known && entry.Digest == digest && entry.Count >= 2) || _logged >= 20000) return;
            _logged++;
        }

        var text = new StringBuilder();
        for (var offset = 0; offset + 4 <= shown.Length; offset += 4)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(shown[offset..]);
            var value = BitConverter.UInt32BitsToSingle(bits);
            if (offset > 0) text.Append(',');
            text.Append(bits == 0 ? "0" : float.IsFinite(value) && Math.Abs(value) is >= 1e-6f and <= 1e7f
                ? value.ToString("G5", CultureInfo.InvariantCulture)
                : "x" + bits.ToString("X8", CultureInfo.InvariantCulture));
        }

        Console.Error.WriteLine(FormattableString.Invariant(
            $"[PERF][READBACK_PUBLISH] {DateTime.Now:HH:mm:ss.f} addr=0x{address:X} size=0x{bytes.Length:X} eager={eager} v={text}"));
    }
}
