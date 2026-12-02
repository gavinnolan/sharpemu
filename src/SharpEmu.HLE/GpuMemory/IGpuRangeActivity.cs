// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.HLE.GpuMemory;

// What GPU work in flight may still access in guest memory. A mapping change drains the whole GPU so no recorded or
// submitted work, readback or queued guest write can reach memory whose mapping it changes; when the GPU is known to be
// done with every range the change touches, that drain only stalls the guest thread that asked for the change.
// Both members run on the GPU worker.
public interface IGpuRangeActivity
{
    // Runs the completion work of submissions the GPU has finished, without waiting for the GPU. Called before a mapping
    // transaction takes its locks.
    void SettleCompletedWork();

    // False only when no recorded or submitted GPU work, unfinished readback or queued guest write can still read or write
    // [address, address + size).
    bool MayAccess(ulong address, ulong size);
}
