// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.Libs.Gpu.Rendering;
using SharpEmu.Libs.Gpu.Scheduling;

namespace SharpEmu.Libs.VideoOut;

internal static unsafe partial class VulkanVideoPresenter
{
    private sealed partial class Presenter
    {
        internal DispatchThreadsPipeline? _dispatchThreadsPipeline;

        // Indirect dispatches that count threads keep their GPU-written counts on the GPU (DispatchThreadsPipeline).
        public bool ResolvesIndirectThreadDispatchOnGpu => ResolvesIndirectDispatchOnGpu;
    }

    private sealed partial class RecordingHost
    {
        public bool ResolvesIndirectThreadDispatchOnGpu => _presenter.ResolvesIndirectThreadDispatchOnGpu;

        // On the render thread the arguments register before the stage's resources, so no later acquisition can merge an
        // owner the dispatch binds. A render worker never merges an owner: its arguments are acquired with the dispatch.
        public IIndirectDispatchArguments PrepareIndirectDispatchArguments(ulong argumentsAddress)
        {
            _ = RequirePreparation();
            return _worker ? new SliceDispatchArguments(argumentsAddress) : new PreparedDispatchArguments(this, argumentsAddress);
        }

        public IThreadDispatch PrepareThreadDispatch(IIndirectDispatchArguments arguments, IPreparedBindings bindings, ReadOnlySpan<uint> groupSize,
            ReadOnlySpan<int> physicalAxis, bool dropOverLimit = false)
        {
            if (_worker)
            {
                throw Serial("thread dispatch", resumable: true);
            }

            _ = RequirePreparation();
            var stage = (PreparedStageBindings)bindings;
            var layout = stage.Layout;
            BufferBinding? limits = null;
            if (layout.UsesDispatchThreadLimits)
            {
                if (layout.UsesPushData)
                {
                    throw SubmissionScheduler.Fatal(
                        $"A dispatch with GPU thread counts keeps its thread limits in push data: hash=0x{stage.Program.Hash:X16}.");
                }

                var shaderData = stage.Descriptors.ShaderData;
                limits = new BufferBinding(shaderData.Buffer.Handle, shaderData.Offset + layout.DispatchThreadLimitsDword * sizeof(uint));
            }

            var retained = (PreparedDispatchArguments)arguments;
            var pipeline = _presenter._dispatchThreadsPipeline ??= new DispatchThreadsPipeline(_deviceInfo);
            var resources = pipeline.Prepare(_scheduler, retained.Use(), limits, groupSize, physicalAxis, dropOverLimit);
            var dispatch = new ThreadDispatch(this, resources, stage.Program.Hash);
            try
            {
                dispatch.Record(BeginBatchedGuestCommands());
                return dispatch;
            }
            catch
            {
                dispatch.Dispose();
                throw;
            }
        }

        // A render worker's arguments: TryDispatchIndirect acquires them from the slice's buffer snapshot.
        private sealed class SliceDispatchArguments(ulong address) : IIndirectDispatchArguments
        {
            public ulong Address => address;

            public bool PreparesOnGpu => false;

            public void Rebind()
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class PreparedDispatchArguments : IIndirectDispatchArguments
        {
            private readonly RecordingHost _owner;
            private readonly ulong _address;
            private RetainedMeshInput? _input;
            private bool _used;
            private bool _disposed;

            public PreparedDispatchArguments(RecordingHost owner, ulong address)
            {
                _owner = owner;
                _address = address;
                _ = owner._bufferCache.FindBuffer(address, 3u * sizeof(uint));
            }

            public void Rebind()
            {
                if (_used || _disposed) throw SubmissionScheduler.Fatal("Indirect arguments cannot be rebound after GPU use or disposal.");
                var replacement = _owner.RetainMeshInput(_address, 3u * sizeof(uint));
                var previous = _input;
                _input = replacement;
                previous?.Dispose();
            }

            public BufferBinding Use()
            {
                var input = _input ?? throw SubmissionScheduler.Fatal("Indirect arguments were already released.");
                _used = true;
                return input.Binding;
            }

            public void Dispose()
            {
                _disposed = true;
                var input = Interlocked.Exchange(ref _input, null);
                if (input is null) return;
                if (_used) _owner._scheduler.QueueCompletionAction(input.Dispose);
                else input.Dispose();
            }
        }

        private sealed class ThreadDispatch(RecordingHost owner, DispatchThreadsPipeline.PreparedDispatch resources, ulong hash) : IThreadDispatch
        {
            private DispatchThreadsPipeline.PreparedDispatch? _resources = resources;
            private bool _recorded;

            public void Record(Silk.NET.Vulkan.CommandBuffer command)
            {
                _recorded = true;
                _resources!.Record(command);
            }

            public void Dispatch()
            {
                var resources = _resources ?? throw SubmissionScheduler.Fatal("The converted dispatch was already released.");
                using var profileScope = RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.DrawRecording);
                var command = owner.BeginBatchedGuestCommands();
                owner._gpuCommandProfile?.WriteMarker(command, SharpEmu.Libs.Gpu.Vulkan.VulkanCommandProfile.IntervalKind.Preparation);
                using (RenderPhaseProfile.MeasureDetail(RenderPhaseProfile.Phase.VulkanCommands))
                {
                    owner._vk.CmdDispatchIndirect(command, resources.GroupsBuffer, 0);
                }

                // A converted dispatch's group counts are on the GPU: its interval carries args uint.MaxValue, 1.
                owner._gpuCommandProfile?.WriteMarker(command, SharpEmu.Libs.Gpu.Vulkan.VulkanCommandProfile.IntervalKind.Dispatch,
                    owner._profileComputePipeline, uint.MaxValue, 1);
                if (owner._gpuCommandProfile is not null && SampleGroups(hash))
                {
                    ReportGroups(command, resources.GroupsBuffer);
                }

                owner.CountDraw();
                owner.NoteShaderMayWriteMappedMemory();
                Dispose();
            }

            // Each report allocates a readback buffer, which cost the render thread about a tenth of a slow frame when every
            // dispatch reported: a shader's first two dispatches, then one in 256.
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, int> _groupReports = new();

            private static bool SampleGroups(ulong hash)
            {
                var count = _groupReports.AddOrUpdate(hash, 1, static (_, value) => value + 1);
                return count <= 2 || count % 256 == 0;
            }

            // Profiling: the group counts the conversion wrote, read back after the GPU work completes, so a slow converted
            // dispatch shows whether it ran an outsized grid.
            private void ReportGroups(Silk.NET.Vulkan.CommandBuffer command, Silk.NET.Vulkan.Buffer groups)
            {
                var readback = new SharpEmu.Libs.Gpu.Buffers.GpuBuffer(owner._deviceInfo, owner._scheduler,
                    SharpEmu.Libs.Gpu.Buffers.GpuBufferUsage.Download, 0, Silk.NET.Vulkan.BufferUsageFlags.TransferDstBit, 16);
                var barrier = new Silk.NET.Vulkan.MemoryBarrier2
                {
                    SType = Silk.NET.Vulkan.StructureType.MemoryBarrier2,
                    SrcAccessMask = Silk.NET.Vulkan.AccessFlags2.ShaderWriteBit,
                    DstAccessMask = Silk.NET.Vulkan.AccessFlags2.TransferReadBit,
                };
                SharpEmu.Libs.Gpu.Vulkan.VulkanSynchronization.PipelineBarrier(owner._vk, command,
                    Silk.NET.Vulkan.PipelineStageFlags.ComputeShaderBit, Silk.NET.Vulkan.PipelineStageFlags.TransferBit,
                    0, 1, &barrier, 0, null, 0, null);
                var region = new Silk.NET.Vulkan.BufferCopy(0, 0, 12);
                owner._vk.CmdCopyBuffer(command, groups, readback.Handle, 1, &region);
                owner._scheduler.QueueCompletionAction(() =>
                {
                    var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(readback.ReadMapped(0, 12));
                    Console.Error.WriteLine($"[PERF][DISPATCH_GROUPS] hash=0x{hash:X16} groups={words[0]},{words[1]},{words[2]}");
                    readback.Dispose();
                });
            }

            public void Dispose()
            {
                var resources = Interlocked.Exchange(ref _resources, null);
                if (resources is null) return;
                // A later consumer may be in a different submission from the conversion.
                // Cancellation also waits for a recorded conversion before returning its pool lease.
                if (_recorded) owner._scheduler.QueueCompletionAction(resources.Dispose);
                else resources.Dispose();
            }
        }
    }
}
