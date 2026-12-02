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

    // SHARPEMU_DIAG_AUDIO_PER_FLIP_MS_DURING_MOVIE=<ms>: the allowance per flip while a credit card plays
    // (GtaMovieCommandWatch.StoryMoviesPlaying, needs SHARPEMU_LOG_GTA_MOVIES=1). The game decodes one Bink frame per
    // rendered frame, so at 33 ms the card plays every frame of its animation in step with the cutscene instead of
    // showing its first few frames before its slot ends.
    private static readonly double DuringMovieSeconds =
        double.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_DIAG_AUDIO_PER_FLIP_MS_DURING_MOVIE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var movieMs) && movieMs > 0
            ? movieMs / 1000.0
            : 0;

    // A card decodes or its open waits in the movie queue: the cutscene should step one movie frame per rendered frame.
    public static bool MovieMode =>
        DuringMovieSeconds > 0 &&
        (HLE.FileSystem.Pkg.GtaMovieCommandWatch.StoryMoviesPlaying > 0 || HLE.FileSystem.Pkg.GtaMovieCommandWatch.MovieWorkPending);

    // A card is decoding: the guest clock (GuestFrameClock) steps one movie frame per flip too. A card that is only queued
    // or opening holds the audio (the cutscene follows the played audio position) but not the clock: gt205 queued card 01
    // behind the worker's frame-buffer jobs during the loading screen, and a held clock (one flip per 15 s or more there)
    // kept the loading screen up for 20+ minutes.
    public static bool MovieDecoding =>
        DuringMovieSeconds > 0 && HLE.FileSystem.Pkg.GtaMovieCommandWatch.StoryMoviesPlaying > 0;

    private static double CurrentPerFlip =>
        DuringMovieSeconds > 0 &&
        (HLE.FileSystem.Pkg.GtaMovieCommandWatch.StoryMoviesPlaying > 0 || HLE.FileSystem.Pkg.GtaMovieCommandWatch.MovieWorkPending)
            ? DuringMovieSeconds
            : PerFlipSeconds;

    // How far audio may run past the flips' allowance. GTA VI queues audio ahead of what plays and its cutscene waits for the
    // played position each frame, so one 33 ms movie step of slack stalls the game for good (gt196, gt198); 300 ms covers
    // its queue. SHARPEMU_DIAG_AUDIO_SLACK_MS overrides.
    private static readonly double SlackSeconds =
        double.TryParse(Environment.GetEnvironmentVariable("SHARPEMU_DIAG_AUDIO_SLACK_MS"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var slackMs) && slackMs >= 0
            ? slackMs / 1000.0
            : 0.3;

    private static long _lastFlipTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    private static long _stallReleases;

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
            _allowed += CurrentPerFlip;
            _lastFlipTicks = System.Diagnostics.Stopwatch.GetTimestamp();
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
            var step = CurrentPerFlip;
            played = Math.Max(played, _allowed - 2 * Math.Max(step, SlackSeconds));
            while (played + duration > _allowed + Math.Max(step, SlackSeconds))
            {
                Monitor.Wait(Gate, 250);
                // No flip for 15 s: whatever the frame waits for, let audio go one normal step further so it cannot be audio.
                if (System.Diagnostics.Stopwatch.GetElapsedTime(_lastFlipTicks).TotalSeconds >= 15)
                {
                    _allowed += PerFlipSeconds;
                    _lastFlipTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (Interlocked.Increment(ref _stallReleases) <= 20)
                    {
                        Console.Error.WriteLine($"[LOADER][WARN] Frame-locked audio: no flip for 15 s, released {PerFlipSeconds * 1000:F0} ms.");
                    }
                }
            }

            return played + duration;
        }
    }
}
