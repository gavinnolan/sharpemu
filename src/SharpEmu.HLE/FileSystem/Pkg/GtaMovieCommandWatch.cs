// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;

namespace SharpEmu.HLE.FileSystem.Pkg;

// GTA VI 1.002.001 only (SHARPEMU_CARD_FPS > 0, or SHARPEMU_LOG_GTA_MOVIES=1 to log every command): GTA VI's story movies
// (the credit cards) are opened by a movie worker that drains a 66-slot command ring (0x80E52FC48, 0x3E0 bytes a slot: type
// byte, movie object, path, folder), dispatching on the type at 0x8089E1497; type 0 and 4 open the movie through BinkOpen.
// This polls the ring's read index and each opened movie object's state and Bink frame counter, so the frame pacer can
// play a card frame for frame (GuestFramePacer card mode) and run the rest of the game at its usual pace.
internal static unsafe class GtaMovieCommandWatch
{
    private const ulong Ring = 0x80E52FC48UL;
    private const ulong WriteIndex = 0x80E53FC20UL;
    private const ulong ReadIndex = 0x80E53FC24UL;
    private const ulong Pending = 0x80E53FC28UL;
    private const int Slots = 0x42;
    private const ulong SlotSize = 0x3E0;

    private static int _started;

    // How many story movies (the credit cards) are decoding right now (state 11 and Bink's FrameNum past 1 - the game puts a
    // card in state 11 seconds before its slot and only starts decoding at the slot): FrameLockedAudio slows the cutscene
    // clock to one movie frame per rendered frame while one is, since the game decodes one Bink frame per frame it renders.
    public static volatile int StoryMoviesPlaying;

    // True while a story movie's open (a credit card) waits in the worker's queue. The worker's frame-buffer allocations
    // (type 3) take minutes at one frame every few seconds, and a card's open queued behind them reaches the worker after
    // the card's slot; on a console the queue drains in milliseconds, so FrameLockedAudio holds the cutscene at its movie
    // step until the card's open is taken. (Holding for every queued command froze the lead-in for 15 min: gt195.)
    public static volatile bool MovieWorkPending;

    // A card is decoding or about to be opened: the frame pacer plays it frame for frame.
    public static bool CardActive => StoryMoviesPlaying > 0 || MovieWorkPending;

    private static readonly bool[] StoryPosted = new bool[Slots];

    private static readonly bool Verbose = Environment.GetEnvironmentVariable("SHARPEMU_LOG_GTA_MOVIES") == "1";

    public static void StartOnce()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        var thread = new Thread(Run) { IsBackground = true, Name = "SharpEmu-GtaMovieWatch", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    private sealed class Movie(ulong address, string path)
    {
        public readonly ulong Address = address;
        public readonly string Path = path;
        public int State = -1;
        public int Error = -1;
        public ulong Bink = ulong.MaxValue;
        public uint Frame = uint.MaxValue;
        public uint CurrentFrame;
        public long FrameLogged;
    }

    private static void Run()
    {
        var movies = new List<Movie>();
        var last = ReadInt(ReadIndex) ?? 0;
        var lastPending = -1;
        var posted = ReadInt(WriteIndex) ?? 0;
        Log($"watching the movie command ring: read index {last}");
        while (true)
        {
            Thread.Sleep(50);
            if (ReadInt(ReadIndex) is not { } index || index < 0 || index >= Slots)
            {
                continue;
            }

            var pending = ReadInt(Pending) ?? -1;
            if (pending != lastPending)
            {
                lastPending = pending;
                VerboseLog($"pending={pending} read index={index}");
            }

            // Commands as the game posts them (the worker may take one minutes later): slots up to the write index.
            if (ReadInt(WriteIndex) is { } write and >= 0 and < Slots)
            {
                while (posted != write)
                {
                    posted = (posted + 1) % Slots;
                    var slot = Ring + 8 + (ulong)posted * SlotSize;
                    var type = ReadByte(slot) ?? -1;
                    var request = type == 4 ? ReadULong(slot + 0x2C0) ?? 0 : slot + 0x18;
                    var path = type is 0 or 2 or 4 ? ReadString(request, 0x100) : "";
                    VerboseLog($"posted slot={posted} type={type} path='{path}' pending={pending}");
                    StoryPosted[posted] = path.StartsWith("story", StringComparison.Ordinal);
                }
            }

            while (last != index)
            {
                last = (last + 1) % Slots;
                StoryPosted[last] = false;
                var slot = Ring + 8 + (ulong)last * SlotSize;
                var type = ReadByte(slot) ?? -1;
                var movie = ReadULong(slot + 8) ?? 0;
                // Types 0 and 2 carry the open request inline; type 4 (opened with BINKNOTHREADEDIO) points at it.
                var request = type == 4 ? ReadULong(slot + 0x2C0) ?? 0 : slot + 0x18;
                var path = ReadString(request, 0x100);
                var folder = ReadString(request + 0x100, 0x100);
                VerboseLog($"command slot={last} type={type} movie=0x{movie:X} path='{path}' folder='{folder}'");
                if (movie != 0 && !movies.Exists(known => known.Address == movie))
                {
                    if (movies.Count == 256)
                    {
                        movies.RemoveAt(0);
                    }

                    movies.Add(new Movie(movie, path.Length > 0 ? path : folder));
                }
            }

            var preparing = false;
            var playing = 0;
            foreach (var movie in movies)
            {
                Observe(movie);
                if (movie.State == 11 && movie.CurrentFrame >= 2 && movie.Path.StartsWith("story", StringComparison.Ordinal))
                {
                    playing++;
                }

                // A card the worker took but has not finished opening (7 requested, 8 to open, 9 opened, 10 buffers): the open
                // can take minutes behind the worker's other jobs (gt199's intro_mgfx_sequence_05: 2.5 min in state 8). A card
                // in state 11 that has not decoded past its first frame counts too: paced at the usual four frames per guest
                // second there, the cutscene ran ahead of the card's slot and closed intro_mgfx_sequence_03 after 30 of its
                // 256 frames (gt396).
                if ((movie.State is >= 7 and <= 10 || (movie.State == 11 && movie.CurrentFrame < 2)) &&
                    movie.Path.StartsWith("story", StringComparison.Ordinal))
                {
                    preparing = true;
                }
            }

            var pendingWork = preparing || Array.IndexOf(StoryPosted, true) >= 0;
            if (pendingWork != MovieWorkPending)
            {
                MovieWorkPending = pendingWork;
                Log($"story movie open pending: {pendingWork}");
            }

            if (playing != StoryMoviesPlaying)
            {
                StoryMoviesPlaying = playing;
                Log($"story movies playing: {playing}");
            }
        }
    }

    // The worker's view of one movie: 0x1C4 its state (9 opened, 0xD failed), 0x245 why, 0x50 the Bink handle; then
    // Bink's own Frames/FrameNum/ReadError (BINK +0x8/+0xC/+0x1C) while it has one.
    private static void Observe(Movie movie)
    {
        var state = ReadByte(movie.Address + 0x1C4) ?? -1;
        var error = ReadByte(movie.Address + 0x245) ?? -1;
        var bink = ReadULong(movie.Address + 0x50) ?? 0;
        if (state != movie.State || error != movie.Error || bink != movie.Bink)
        {
            movie.State = state;
            movie.Error = error;
            movie.Bink = bink;
            var size = bink == 0 ? "" : $" {ReadInt(bink) ?? -1}x{ReadInt(bink + 4) ?? -1} frames={ReadInt(bink + 8) ?? -1}";
            VerboseLog($"movie 0x{movie.Address:X} '{movie.Path}' state={state} error={error} bink=0x{bink:X}{size}");
        }

        if (bink == 0 || ReadInt(bink + 0xC) is not { } frameNumber)
        {
            movie.CurrentFrame = 0;
            return;
        }

        var frame = (uint)frameNumber;
        movie.CurrentFrame = frame;
        var now = Environment.TickCount64;
        if (frame != movie.Frame && (movie.Frame == uint.MaxValue || now - movie.FrameLogged >= 2000))
        {
            movie.Frame = frame;
            movie.FrameLogged = now;
            VerboseLog($"movie 0x{movie.Address:X} '{movie.Path}' frame={frame} last={ReadInt(bink + 0x10) ?? -1} read_error={ReadInt(bink + 0x1C) ?? -1}");
        }
    }

    private static void VerboseLog(string text)
    {
        if (Verbose) Log(text);
    }

    private static void Log(string text) =>
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[MEDIA][INFO][MOVIE_CMD] {DateTime.Now:HH:mm:ss.f} {text}"));

    private static bool Readable(ulong address, int length)
    {
        if (address < 0x10000 || HostMemory.Query((void*)address, out var info) == 0)
        {
            return false;
        }

        return info.State == 0x1000 && (info.Protect & 0x101) == 0 && address + (ulong)length <= info.BaseAddress + info.RegionSize;
    }

    private static int? ReadByte(ulong address) => Readable(address, 1) ? *(byte*)address : null;

    private static int? ReadInt(ulong address) => Readable(address, 4) ? *(int*)address : null;

    private static ulong? ReadULong(ulong address) => Readable(address, 8) ? *(ulong*)address : null;

    private static string ReadString(ulong address, int max)
    {
        if (!Readable(address, max))
        {
            return "";
        }

        var bytes = new ReadOnlySpan<byte>((void*)address, max);
        var end = bytes.IndexOf((byte)0);
        bytes = end < 0 ? bytes : bytes[..end];
        foreach (var value in bytes)
        {
            if (value < 0x20 || value > 0x7E)
            {
                return $"<{bytes.Length} bytes>";
            }
        }

        return System.Text.Encoding.ASCII.GetString(bytes);
    }
}
