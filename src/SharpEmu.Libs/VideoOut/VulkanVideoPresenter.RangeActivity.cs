// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.HLE.GpuMemory;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    // GTA VI's asset streams release and remap AMM ranges thousands of times a minute; each change drained the whole GPU
    // (FinishMemoryAccess was a third of the render thread in the open world) although the GPU was done with the released
    // range long before. A range is idle when every cached buffer and image over it was last used by a completed tick, no
    // buffer download or image readback is still to land in it, and no deferred label or write is queued for it.
    private sealed partial class Presenter : IGpuRangeActivity
    {
        public void SettleCompletedWork() => _scheduler.RunCompletedOperations();

        public bool MayAccess(ulong address, ulong size)
        {
            if (size == 0 || address > ulong.MaxValue - size) return true;
            try
            {
                if (_guestPublications.HasOverlap(address, size)) return true;
            }
            catch (Exception)
            {
                // A failed publication fails at its own wait; the drain path reports it.
                return true;
            }

            var bufferTick = _bufferCache.LatestGpuUseTick(address, size);
            if (bufferTick == ulong.MaxValue) return true;
            var imageTick = _imageCache.LatestGpuUseTick(address, size);
            if (imageTick == ulong.MaxValue) return true;
            var tick = Math.Max(bufferTick, imageTick);
            return tick != 0 && !_scheduler.IsTickComplete(tick);
        }
    }
}
