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

    // A thread that reads the paused counter in a loop sleeps once it has read it SpinReads times in a row, and every read
    // still returns the held value and keeps the registers a rewritten RDTSC must keep. The count is the thread's own
    // entry in the spin table (thread id, last read, count), read back here rather than timed.
    [Fact]
    public void ASpinningReaderOfAPausedClockSleepsAndKeepsItsRegisters()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !OperatingSystem.IsWindows()) return;
        var spin = GuestTscThunk.AllocateSpinYield(3_000_000_000UL, reads: 4);
        // Generous: the loop's reads are a few hundred nanoseconds apart, well inside the gap.
        using var harness = new Harness(0, spin with { GapTicks = 3_000_000 });
        var entry = (ulong*)spin.Table + ((GetCurrentThreadId() >> 2) & (GuestTscThunk.SpinEntries - 1)) * 4;
        harness.State[1] = 1;
        harness.State[2] = 0x5000;
        harness.State[3] = 0x1000;
        harness.Run(reads: 3);
        Assert.Equal(0x4000UL, harness.Result);
        harness.AssertRegistersKept();
        Assert.Equal((ulong)GetCurrentThreadId(), entry[0]);
        Assert.Equal(2UL, entry[2]);

        // Twelve reads in a row: the count reaches 4 on the fifth and every read from then on sleeps a millisecond.
        Thread.Sleep(5);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        harness.Run(reads: 12);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(4), $"slept {watch.Elapsed.TotalMilliseconds} ms");
        Assert.Equal(11UL, entry[2]);
        Assert.Equal(0x4000UL, harness.Result);
        harness.AssertRegistersKept();

        // A paused read after a longer gap (the clock ran, or the thread worked) restarts the count.
        harness.State[1] = 0;
        harness.Run(reads: 1);
        Thread.Sleep(5);
        harness.State[1] = 1;
        harness.Run(reads: 3);
        Assert.Equal(2UL, entry[2]);
        harness.AssertRegistersKept();
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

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
        private const ulong R8Marker = 0x0808_0808_1234_5678;
        private const ulong R10Marker = 0x1010_1010_8765_4321;
        private const ulong XmmMarker = 0x7EAD_BEEF_7EAD_BEEF;

        private readonly nint _code;
        private readonly ulong* _output;

        public ulong* State { get; }

        // The routine runs `reads` times in a loop (the output's [6]) and the last read's registers are kept, as a guest
        // loop on RDTSC would see them. rsi and the caller's own rbx/rbp/r12-r15 are callee-saved here and preserved.
        public Harness(ulong multiplier, GuestTscThunk.SpinYield? spin = null)
        {
            State = (ulong*)NativeMemory.AlignedAlloc(64, 64);
            NativeMemory.Clear(State, 64);
            _output = (ulong*)NativeMemory.AlignedAlloc(16 * 8, 64);
            var a = new Assembler(64);
            var thunk = a.CreateLabel();
            var loop = a.CreateLabel();
            a.push(rsi);
            a.push(rdi);
            a.push(rbx);
            a.mov(r11, OperatingSystem.IsWindows() ? rcx : rdi);
            a.mov(rbx, __qword_ptr[r11 + 48]);
            a.Label(ref loop);
            a.mov(rcx, RcxMarker);
            a.mov(rsi, RsiMarker);
            a.mov(r8, R8Marker);
            a.mov(r10, R10Marker);
            a.mov(rax, XmmMarker);
            a.movq(xmm0, rax);
            a.movq(xmm5, rax);
            a.cmp(rcx, rsi);
            a.pushfq();
            a.pop(r9);
            a.call(thunk);
            a.pushfq();
            a.pop(rdi);
            a.dec(rbx);
            a.jnz(loop);
            a.mov(__qword_ptr[r11], rax);
            a.mov(__qword_ptr[r11 + 8], rdx);
            a.mov(__qword_ptr[r11 + 16], rcx);
            a.mov(__qword_ptr[r11 + 24], rsi);
            a.mov(__qword_ptr[r11 + 32], r9);
            a.mov(__qword_ptr[r11 + 40], rdi);
            a.mov(__qword_ptr[r11 + 56], r8);
            a.mov(__qword_ptr[r11 + 64], r10);
            a.movq(rax, xmm0);
            a.mov(__qword_ptr[r11 + 72], rax);
            a.movq(rax, xmm5);
            a.mov(__qword_ptr[r11 + 80], rax);
            a.pop(rbx);
            a.pop(rdi);
            a.pop(rsi);
            a.ret();
            a.Label(ref thunk);
            GuestTscThunk.Emit(a, (ulong)State, multiplier, spin);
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

        public void Run(int reads = 1)
        {
            for (var i = 0; i < 16; i++) _output[i] = 0;
            _output[6] = (ulong)reads;
            ((delegate* unmanaged<ulong*, void>)_code)(_output);
        }

        public void AssertRegistersKept()
        {
            Assert.Equal(RcxMarker, _output[2]);
            Assert.Equal(RsiMarker, _output[3]);
            Assert.Equal(_output[4], _output[5]);
            Assert.Equal(R8Marker, _output[7]);
            Assert.Equal(R10Marker, _output[8]);
            Assert.Equal(XmmMarker, _output[9]);
            Assert.Equal(XmmMarker, _output[10]);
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
