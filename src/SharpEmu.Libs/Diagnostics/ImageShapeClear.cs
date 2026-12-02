// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Diagnostics;

// LOCAL DIAGNOSTIC: SHARPEMU_DIAG_CLEAR_IMAGE_SHAPE=<width>x<height>:<guest format> clears every cached color image of that
// shape to zero once per guest flip. GTA VI keeps a 64x2 Bits32Float image (a 64-bucket histogram plus a row of adapted
// values, the shape of an auto-exposure history) whose bytes read back as garbage; resetting it each frame shows whether the
// cutscene's runaway exposure comes from it.
internal static class ImageShapeClear
{
    private static readonly string? Spec = Environment.GetEnvironmentVariable("SHARPEMU_DIAG_CLEAR_IMAGE_SHAPE");
    public static readonly bool Enabled;
    public static readonly uint Width;
    public static readonly uint Height;
    public static readonly string Format = "";
    private static long _flips;
    private static long _taken;
    private static long _cleared;

    static ImageShapeClear()
    {
        if (string.IsNullOrWhiteSpace(Spec)) return;
        var colon = Spec.IndexOf(':');
        var x = Spec.IndexOf('x');
        if (colon < 0 || x < 0 || x > colon) return;
        if (!uint.TryParse(Spec[..x], out Width) || !uint.TryParse(Spec[(x + 1)..colon], out Height)) return;
        Format = Spec[(colon + 1)..];
        Enabled = true;
    }

    public static void NoteFlip()
    {
        if (Enabled) Interlocked.Increment(ref _flips);
    }

    public static bool TakeFlip()
    {
        var flips = Interlocked.Read(ref _flips);
        if (flips == _taken) return false;
        _taken = flips;
        return true;
    }

    private static long _zeroed;
    public static bool ShouldDescribe => Interlocked.Read(ref _zeroed) < 4 || (Interlocked.Read(ref _zeroed) & 63) == 0;

    public static void NoteZeroed(ulong address, bool written, string images)
    {
        var count = Interlocked.Increment(ref _zeroed);
        if (images.Length != 0 || count <= 4)
            Console.Error.WriteLine(FormattableString.Invariant(
                $"[GPU][WARN] DIAG zeroed image bytes addr=0x{address:X} written={written} count={count} images:{images}"));
    }

    public static void Note(ulong address, bool cleared)
    {
        var count = Interlocked.Increment(ref _cleared);
        if (count <= 8 || (count & (count - 1)) == 0)
            Console.Error.WriteLine(FormattableString.Invariant(
                $"[GPU][WARN] DIAG cleared image shape={Width}x{Height}:{Format} addr=0x{address:X} cleared={cleared} count={count} {DateTime.Now:HH:mm:ss}"));
    }
}
