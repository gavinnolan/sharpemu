// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Loader;

// The native routine a rewritten RDTSC or RDTSCP and sceKernelReadTsc's native stub call while the guest TSC holds with the
// guest clock (GuestClockHold.HoldsTsc). It returns GuestClockHold.GuestTsc in edx:eax, as RDTSC would: the host counter at
// the console rate (RdtscRewrite.Multiplier, as KernelRuntimeCompatExports.ScaleTsc), the value at the pause while the clock
// is paused, less the ticks held so far. It keeps every other register and the flags, since a rewritten site only expects
// RDTSC's own writes, and reads GuestClockHold.TscState under its sequence number.
//
// A guest thread that waits for a deadline in a loop on the counter (GTA VI's job workers spin on it before they sleep)
// never reaches it while the clock is paused, and held one core each for the whole pause: in a run whose clock holds for
// most of every frame, three of a six-core host's cores. A thread that reads the paused counter SpinReads times in a row,
// each read within SpinGap of its last, sleeps a millisecond (Sleep) before each further read until it reads the paused
// counter after a longer gap (it did other work, or the clock ran). Each thread counts in its own entry of a small table
// indexed by its thread id (TEB ClientId), so a thread that reads the counter between pieces of work, as a profiler does,
// keeps its speed; two threads that share an entry only restart each other's count. Reads of a running clock pay nothing.
internal static unsafe class GuestTscThunk
{
    internal const ulong DefaultSpinReads = 2048;
    // Half a microsecond: a loop that only reads the counter and compares it reads it every few tens of nanoseconds.
    internal const ulong SpinGapDivisor = 2_000_000;
    internal const int SpinEntries = 256;
    private const int SpinEntryBytes = 32;
    // TEB ClientId.UniqueThread (x64).
    private const int TebThreadId = 0x48;

    // Table: SpinEntries entries of (thread id, last paused read, count) at SpinEntryBytes each.
    internal readonly record struct SpinYield(ulong Table, ulong GapTicks, ulong Reads, ulong SleepAddress);

    private static readonly Lazy<nint> _address = new(Build);

    public static nint Address => _address.Value;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(void* address, nuint size, uint newProtect, out uint oldProtect);

    internal static void Emit(Assembler a, ulong state, ulong multiplier, SpinYield? spin = null)
    {
        var retry = a.CreateLabel();
        var paused = a.CreateLabel();
        var pausedValue = a.CreateLabel();
        var merge = a.CreateLabel();
        var seqSpin = a.CreateLabel();
        a.pushfq();
        a.push(rcx);
        a.push(rsi);
        a.push(r8);
        a.push(r9);
        a.mov(rsi, state);
        a.Label(ref retry);
        a.mov(ecx, __dword_ptr[rsi]);
        a.test(ecx, 1);
        a.jnz(seqSpin);
        a.rdtsc();
        a.shl(rdx, 32);
        a.or(rax, rdx);
        a.mov(r8, rax);
        if (multiplier != 0)
        {
            a.mov(rdx, multiplier);
            a.mul(rdx);
            a.shrd(rax, rdx, 32);
        }

        a.cmp(__qword_ptr[rsi + 8], 0);
        a.jne(spin is null ? pausedValue : paused);
        a.jmp(merge);
        if (spin is { } yield)
        {
            var sameThread = a.CreateLabel();
            var notSpinning = a.CreateLabel();
            a.Label(ref paused);
            // rax and rdx are free until the paused value: rax = this thread's entry, r8 = the raw counter now.
            a.mov(r9, __qword_ptr.gs[TebThreadId]);
            a.mov(rax, r9);
            a.shr(rax, 2);
            a.and(eax, SpinEntries - 1);
            a.shl(rax, 5);
            a.mov(rdx, yield.Table);
            a.add(rax, rdx);
            a.cmp(__qword_ptr[rax], r9);
            a.je(sameThread);
            a.mov(__qword_ptr[rax], r9);
            a.mov(__qword_ptr[rax + 8], r8);
            a.jmp(notSpinning);
            a.Label(ref sameThread);
            a.mov(rdx, r8);
            a.sub(rdx, __qword_ptr[rax + 8]);
            a.mov(__qword_ptr[rax + 8], r8);
            a.mov(r9, yield.GapTicks);
            a.cmp(rdx, r9);
            a.ja(notSpinning);
            a.mov(rdx, __qword_ptr[rax + 16]);
            a.inc(rdx);
            a.mov(__qword_ptr[rax + 16], rdx);
            a.mov(r9, yield.Reads);
            a.cmp(rdx, r9);
            a.jb(pausedValue);

            // Sleep(1) under the Windows x64 convention: every register it may change is saved, the stack is aligned
            // with 32 bytes of shadow space, xmm0-xmm5 are kept below it, and the direction flag is clear (the saved
            // flags come back on return).
            a.push(rax);
            a.push(rcx);
            a.push(rdx);
            a.push(r10);
            a.push(r11);
            a.push(rbp);
            a.mov(rbp, rsp);
            a.and(rsp, -16);
            a.sub(rsp, 32 + 6 * 16);
            for (var index = 0; index < 6; index++)
            {
                a.movdqu(__xmmword_ptr[rsp + 32 + index * 16], XmmRegister(index));
            }

            a.cld();
            a.mov(ecx, 1);
            a.mov(rax, yield.SleepAddress);
            a.call(rax);
            for (var index = 0; index < 6; index++)
            {
                a.movdqu(XmmRegister(index), __xmmword_ptr[rsp + 32 + index * 16]);
            }

            a.mov(rsp, rbp);
            a.pop(rbp);
            a.pop(r11);
            a.pop(r10);
            a.pop(rdx);
            a.pop(rcx);
            a.pop(rax);
            // The next read counts from the end of the sleep, so a thread still spinning sleeps again at once.
            a.mov(r9, rax);
            a.rdtsc();
            a.shl(rdx, 32);
            a.or(rax, rdx);
            a.mov(__qword_ptr[r9 + 8], rax);
            a.jmp(pausedValue);
            a.Label(ref notSpinning);
            a.mov(__qword_ptr[rax + 16], 0);
        }

        a.Label(ref pausedValue);
        a.mov(rax, __qword_ptr[rsi + 16]);
        a.Label(ref merge);
        a.sub(rax, __qword_ptr[rsi + 24]);
        a.cmp(ecx, __dword_ptr[rsi]);
        a.jne(retry);
        a.mov(rdx, rax);
        a.shr(rdx, 32);
        a.mov(eax, eax);
        a.pop(r9);
        a.pop(r8);
        a.pop(rsi);
        a.pop(rcx);
        a.popfq();
        a.ret();
        a.Label(ref seqSpin);
        a.pause();
        a.jmp(retry);
    }

    private static AssemblerRegisterXMM XmmRegister(int index) => index switch
    {
        0 => xmm0,
        1 => xmm1,
        2 => xmm2,
        3 => xmm3,
        4 => xmm4,
        _ => xmm5,
    };

    // The per-thread spin table (zeroed, never freed: the routine lives as long as the process).
    internal static SpinYield AllocateSpinYield(ulong hostTscFrequency, ulong reads)
    {
        var table = (ulong)NativeMemory.AlignedAlloc(SpinEntries * SpinEntryBytes, 64);
        NativeMemory.Clear((void*)table, SpinEntries * SpinEntryBytes);
        var sleep = NativeLibrary.GetExport(NativeLibrary.Load("kernel32.dll"), "Sleep");
        var gap = Math.Max(hostTscFrequency / SpinGapDivisor, 1);
        return new SpinYield(table, gap, reads, (ulong)sleep);
    }

    private static nint Build()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The held guest TSC routine is built for Windows hosts.");
        }

        var a = new Assembler(64);
        var frequency = KernelRuntimeCompatExports.HostTscIsRdtsc ? KernelRuntimeCompatExports.HostTscFrequency : 3_000_000_000UL;
        var spin = AllocateSpinYield(frequency, DefaultSpinReads);
        Emit(a, (ulong)GuestClockHold.TscState, RdtscRewrite.Multiplier, spin);
        const int size = 4096;
        var memory = VirtualAlloc(null, size, 0x3000, 0x04);
        if (memory == null)
        {
            throw new InvalidOperationException("Could not allocate the held guest TSC routine.");
        }

        var writer = new BytesWriter();
        a.Assemble(writer, (ulong)memory);
        var bytes = writer.ToArray();
        bytes.CopyTo(new Span<byte>(memory, bytes.Length));
        if (!VirtualProtect(memory, size, 0x20, out _))
        {
            throw new InvalidOperationException("Could not make the held guest TSC routine executable.");
        }

        Console.Error.WriteLine($"[LOADER][INFO] Held guest TSC routine at 0x{(ulong)memory:X} ({bytes.Length} bytes, a spinning " +
            $"reader sleeps after {spin.Reads} reads under {spin.GapTicks} ticks apart).");
        return (nint)memory;
    }

    private sealed class BytesWriter : CodeWriter
    {
        private readonly List<byte> _bytes = [];

        public override void WriteByte(byte value) => _bytes.Add(value);

        public byte[] ToArray() => [.. _bytes];
    }

    // sceKernelReadTsc: the routine, then edx:eax joined into rax.
    public static byte[] ReadTscStub()
    {
        var code = new List<byte> { 0x48, 0xB8 };
        code.AddRange(BitConverter.GetBytes((ulong)Address));
        code.AddRange([0xFF, 0xD0, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0xC3]);
        return [.. code];
    }
}
