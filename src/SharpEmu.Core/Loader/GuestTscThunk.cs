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
// RDTSC's own writes, reads GuestClockHold.TscState under its sequence number, and calls nothing.
internal static unsafe class GuestTscThunk
{
    private static readonly Lazy<nint> _address = new(Build);

    public static nint Address => _address.Value;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(void* address, nuint size, uint newProtect, out uint oldProtect);

    internal static void Emit(Assembler a, ulong state, ulong multiplier)
    {
        var retry = a.CreateLabel();
        var running = a.CreateLabel();
        var spin = a.CreateLabel();
        a.pushfq();
        a.push(rcx);
        a.push(rsi);
        a.mov(rsi, state);
        a.Label(ref retry);
        a.mov(ecx, __dword_ptr[rsi]);
        a.test(ecx, 1);
        a.jnz(spin);
        a.rdtsc();
        a.shl(rdx, 32);
        a.or(rax, rdx);
        if (multiplier != 0)
        {
            a.mov(rdx, multiplier);
            a.mul(rdx);
            a.shrd(rax, rdx, 32);
        }

        a.cmp(__qword_ptr[rsi + 8], 0);
        a.je(running);
        a.mov(rax, __qword_ptr[rsi + 16]);
        a.Label(ref running);
        a.sub(rax, __qword_ptr[rsi + 24]);
        a.cmp(ecx, __dword_ptr[rsi]);
        a.jne(retry);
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
    }

    private static nint Build()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The held guest TSC routine is built for Windows hosts.");
        }

        var a = new Assembler(64);
        Emit(a, (ulong)GuestClockHold.TscState, RdtscRewrite.Multiplier);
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

        Console.Error.WriteLine($"[LOADER][INFO] Held guest TSC routine at 0x{(ulong)memory:X} ({bytes.Length} bytes).");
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
