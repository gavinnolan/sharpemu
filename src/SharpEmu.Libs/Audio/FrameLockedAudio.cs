// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.Libs.Audio;

// LOCAL DIAGNOSTIC (SHARPEMU_DIAG_AUDIO_PER_FLIP_MS=<ms>): ties guest audio to rendered frames. Below a few frames a second
// GTA VI's cutscenes and credits advance one capped step per frame (~1/3 s) while its audio, and the dialogue and
// subtitles that follow it, keep real time, so the conversation runs minutes ahead of the pictures. Each guest flip lets
// every audio context play that many more milliseconds; a push past that waits for the next flip. Real-time pacing still
// applies on top, so at full speed nothing changes.
internal static class FrameLockedAudio
{
    private static readonly double PerFlipSeconds =
        double.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_DIAG_AUDIO_PER_FLIP_MS"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? ms / 1000.0
            : 0;

    private static readonly object Gate = new();
    private static double _allowed;
    private static long _flips;

    public static bool Enabled => PerFlipSeconds > 0;

    public static void NoteFlip()
    {
        if (!Enabled)
        {
            return;
        }

        lock (Gate)
        {
            _allowed += PerFlipSeconds;
            if (++_flips == 1)
            {
                Console.Error.WriteLine(
                    $"[LOADER][INFO] Frame-locked audio: each guest flip lets audio play {PerFlipSeconds * 1000:F0} ms.");
            }

            Monitor.PulseAll(Gate);
        }
    }

    // A context that has played `played` seconds asks to play `duration` more: waits until the flips so far allow it
    // (one frame of slack) and returns the new total. A context that fell behind (silent, or new) restarts two frames
    // back, so it never bursts through a backlog.
    public static double Wait(double played, double duration)
    {
        lock (Gate)
        {
            played = Math.Max(played, _allowed - 2 * PerFlipSeconds);
            while (played + duration > _allowed + PerFlipSeconds)
            {
                Monitor.Wait(Gate, 250);
            }

            return played + duration;
        }
    }
}
