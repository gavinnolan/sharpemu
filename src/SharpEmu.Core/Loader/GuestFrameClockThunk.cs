// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Runtime.InteropServices;
using Iced.Intel;
using SharpEmu.Libs.Kernel;
using static Iced.Intel.AssemblerRegisters;

namespace SharpEmu.Core.Loader;

// LOCAL DIAGNOSTIC: the native routine every rewritten RDTSC, sceKernelReadTsc and sceKernelGetProcessTimeCounter calls
// while SHARPEMU_DIAG_GUEST_FRAME_CLOCK=1 (GuestFrameClock). It returns the frame clock in guest TSC ticks in edx:eax, as
// RDTSC would, and keeps every other register and the flags: a rewritten site only expects RDTSC's own writes. It reads
// GuestFrameClock.State under its sequence number and never calls anything.
internal static unsafe class GuestFrameClockThunk
{
    private static readonly Lazy<nint> _address = new(Build);

    public static nint Address => _address.Value;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(void* address, nuint size, uint newProtect, out uint oldProtect);

    private static nint Build()
    {
        var a = new Assembler(64);
        var retry = a.CreateLabel();
        var notBelow = a.CreateLabel();
        var underCap = a.CreateLabel();
        var spin = a.CreateLabel();
        a.pushfq();
        a.push(rcx);
        a.push(rsi);
        a.mov(rsi, (ulong)GuestFrameClock.State);
        a.Label(ref retry);
        a.mov(ecx, __dword_ptr[rsi]);
        a.test(ecx, 1);
        a.jnz(spin);
        a.rdtsc();
        a.shl(rdx, 32);
        a.or(rax, rdx);
        a.cmp(rax, __qword_ptr[rsi + 8]);
        a.jae(notBelow);
        a.mov(rax, __qword_ptr[rsi + 8]);
        a.Label(ref notBelow);
        a.sub(rax, __qword_ptr[rsi + 8]);
        a.add(rax, __qword_ptr[rsi + 16]);
        a.cmp(rax, __qword_ptr[rsi + 24]);
        a.jbe(underCap);
        a.mov(rax, __qword_ptr[rsi + 24]);
        a.Label(ref underCap);
        a.cmp(ecx, __dword_ptr[rsi]);
        a.jne(retry);
        a.mov(rdx, __qword_ptr[rsi + 32]);
        a.mul(rdx);
        a.shrd(rax, rdx, 32);
        a.mov(rdx, rax);
        a.shr(rdx, 32);
        a.mov(eax, eax);
        a.pop(rsi);
        a.pop(rcx);
        a.popfq();
        a.ret();
        a.Label(ref spin);
        a.pause();
        a.jmp(retry);

        const int size = 4096;
        var memory = VirtualAlloc(null, size, 0x3000, 0x04);
        if (memory == null)
        {
            throw new InvalidOperationException("Could not allocate the guest frame clock thunk.");
        }

        var writer = new BytesWriter();
        a.Assemble(writer, (ulong)memory);
        var bytes = writer.ToArray();
        bytes.CopyTo(new Span<byte>(memory, bytes.Length));
        if (!VirtualProtect(memory, size, 0x20, out _))
        {
            throw new InvalidOperationException("Could not make the guest frame clock thunk executable.");
        }

        Console.Error.WriteLine($"[LOADER][INFO] Guest frame clock thunk at 0x{(ulong)memory:X} ({bytes.Length} bytes).");
        return (nint)memory;
    }

    private sealed class BytesWriter : CodeWriter
    {
        private readonly List<byte> _bytes = [];

        public override void WriteByte(byte value) => _bytes.Add(value);

        public byte[] ToArray() => [.. _bytes];
    }

    // sceKernelReadTsc: the thunk, then edx:eax joined into rax.
    public static byte[] ReadTscStub()
    {
        var code = new List<byte> { 0x48, 0xB8 };
        code.AddRange(BitConverter.GetBytes((ulong)Address));
        code.AddRange([0xFF, 0xD0, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0xC3]);
        return [.. code];
    }

    // sceKernelGetProcessTimeCounter: the thunk's guest TSC scaled to the counter's (Stopwatch) frequency.
    public static byte[] ProcessTimeCounterStub()
    {
        var scale = (ulong)(((UInt128)(ulong)System.Diagnostics.Stopwatch.Frequency << 32) / GuestFrameClock.ThunkFrequency);
        var code = new List<byte> { 0x48, 0xB8 };
        code.AddRange(BitConverter.GetBytes((ulong)Address));
        code.AddRange([0xFF, 0xD0, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0x48, 0xBA]);
        code.AddRange(BitConverter.GetBytes(scale));
        code.AddRange([0x48, 0xF7, 0xE2, 0x48, 0x0F, 0xAC, 0xD0, 0x20, 0xC3]);
        return [.. code];
    }
}
