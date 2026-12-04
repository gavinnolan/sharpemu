// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.Core.Loader;
using SharpEmu.HLE;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Libs.Tests.Loader;

// The held guest TSC routine returns the guest TSC in edx:eax as RDTSC would, and keeps rcx, rsi and the flags.
public sealed unsafe class GuestTscThunkTests
{
    private const ulong RcxMarker = 0x0123_4567_89AB_CDEF;
    private const ulong RsiMarker = 0x0BAD_F00D_0BAD_F00D;

    [Theory]
    [InlineData(0UL)]
    [InlineData(1UL << 31)]
    public void APausedClockReturnsTheValueAtThePauseLessTheHeldTicks(ulong multiplier)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var harness = new Harness(multiplier);
        harness.State[1] = 1;
        harness.State[2] = 0x1234_5678_9ABCUL;
        harness.State[3] = 0x1000;
        harness.Run();
        Assert.Equal(0x1234_5678_8ABCUL, harness.Result);
        harness.AssertRegistersKept();
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(1UL << 31)]
    [InlineData(2_013_542_468UL)]
    public void ARunningClockReturnsTheScaledCounterLessTheHeldTicks(ulong multiplier)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var harness = new Harness(multiplier);
        const ulong held = 0x10_0000;
        harness.State[3] = held;
        var before = Scale(ReadCounter(), multiplier);
        harness.Run();
        var after = Scale(ReadCounter(), multiplier);
        Assert.InRange(harness.Result, before - held, after - held);
        harness.AssertRegistersKept();
    }

    private static ulong Scale(ulong counter, ulong multiplier) =>
        multiplier == 0 ? counter : (ulong)(((UInt128)counter * multiplier) >> 32);

    private static ulong ReadCounter()
    {
        using var harness = new Harness(0);
        harness.Run();
        return harness.Result;
    }

    private sealed class Harness : IDisposable
    {
        private readonly nint _code;
        private readonly ulong* _output;

        public ulong* State { get; }

        public Harness(ulong multiplier)
        {
            State = (ulong*)NativeMemory.AlignedAlloc(64, 64);
            NativeMemory.Clear(State, 64);
            _output = (ulong*)NativeMemory.AlignedAlloc(8 * 8, 64);
            var a = new Assembler(64);
            var thunk = a.CreateLabel();
            a.mov(r11, OperatingSystem.IsWindows() ? rcx : rdi);
            a.mov(rcx, RcxMarker);
            a.mov(rsi, RsiMarker);
            a.cmp(rcx, rsi);
            a.pushfq();
            a.pop(r9);
            a.call(thunk);
            a.pushfq();
            a.pop(r10);
            a.mov(__qword_ptr[r11], rax);
            a.mov(__qword_ptr[r11 + 8], rdx);
            a.mov(__qword_ptr[r11 + 16], rcx);
            a.mov(__qword_ptr[r11 + 24], rsi);
            a.mov(__qword_ptr[r11 + 32], r9);
            a.mov(__qword_ptr[r11 + 40], r10);
            a.ret();
            a.Label(ref thunk);
            GuestTscThunk.Emit(a, (ulong)State, multiplier);
            _code = (nint)HostMemory.Alloc(null, 0x1000, HostMemory.MEM_RESERVE | HostMemory.MEM_COMMIT, HostMemory.PAGE_EXECUTE_READWRITE);
            Assert.NotEqual(0, _code);
            var writer = new BufferWriter();
            a.Assemble(writer, (ulong)_code);
            Marshal.Copy(writer.Bytes.ToArray(), 0, _code, writer.Bytes.Count);
        }

        // edx:eax joined, as the caller of a rewritten RDTSC reads it; both halves come back zero-extended.
        public ulong Result
        {
            get
            {
                Assert.Equal(0UL, _output[0] >> 32);
                Assert.Equal(0UL, _output[1] >> 32);
                return (_output[1] << 32) | _output[0];
            }
        }

        public void Run()
        {
            for (var i = 0; i < 8; i++) _output[i] = 0;
            ((delegate* unmanaged<ulong*, void>)_code)(_output);
        }

        public void AssertRegistersKept()
        {
            Assert.Equal(RcxMarker, _output[2]);
            Assert.Equal(RsiMarker, _output[3]);
            Assert.Equal(_output[4], _output[5]);
        }

        public void Dispose()
        {
            HostMemory.Free((void*)_code, 0, HostMemory.MEM_RELEASE);
            NativeMemory.AlignedFree(_output);
            NativeMemory.AlignedFree(State);
        }
    }

    private sealed class BufferWriter : CodeWriter
    {
        public List<byte> Bytes { get; } = new();

        public override void WriteByte(byte value) => Bytes.Add(value);
    }
}
