// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using SharpEmu.Libs.Gpu.Rendering;

namespace SharpEmu.Libs.Gpu.Pipelines;

// How long a draw or a dispatch waits for its pipeline while the driver compiles it, before the work is skipped
// (SHARPEMU_PIPELINE_WAIT_SECONDS; unset keeps the defaults: draws do not wait, dispatches wait 100 ms).
// Skipping is not free: GTA VI fills lighting, shadow and exposure state once per scene, and one skipped pass left the whole
// session's scenes black. A bound of seconds covers ordinary compiles; only pathological ones (0x59A1AC7F3700DF24: 728 KB of
// SPIR-V, 80 loops, 40+ minutes in NVIDIA's compiler) are still skipped rather than holding the title's frame.
internal static class PipelineWait
{
    internal static readonly TimeSpan WaitBound = Read();

    private static readonly ConcurrentDictionary<(ulong Vertex, ulong Pixel), long> SkippedDraws = new();

    private static TimeSpan Read()
    {
        var text = Environment.GetEnvironmentVariable("SHARPEMU_PIPELINE_WAIT_SECONDS");
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.Zero;
    }

    // A pipeline that already used up its wait is skipped at once until it is ready: a 40-minute compile must not cost the
    // bound on every frame that draws with it.
    internal static bool GaveUp(ShaderProgram vertex, ShaderProgram pixel) => SkippedDraws.ContainsKey((vertex.Id, pixel.Id));

    internal static void NoteSkippedDraw(ShaderProgram vertex, ShaderProgram pixel)
    {
        var skipped = SkippedDraws.AddOrUpdate((vertex.Id, pixel.Id), 1, static (_, count) => count + 1);
        if ((skipped & (skipped - 1)) == 0)
        {
            Console.Error.WriteLine(
                $"[GPU][WARN] Draws are skipped after waiting {WaitBound.TotalSeconds:F0} s for their compiling pipeline: " +
                $"vertex_program={vertex.Id} pixel_program={pixel.Id} skipped={skipped}.");
        }
    }
}
