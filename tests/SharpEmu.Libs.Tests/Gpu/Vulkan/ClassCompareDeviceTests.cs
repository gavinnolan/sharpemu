// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Buffers.Binary;
using SharpEmu.Libs.Gpu.Buffers;
using SharpEmu.Libs.Tests.Gpu.Images;
using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Resources;
using SharpEmu.ShaderCompiler.Vulkan;
using Xunit;
using static SharpEmu.ShaderCompiler.Tests.Resources.ResourceTestProgram;

namespace SharpEmu.Libs.Tests.Gpu.Vulkan;

// V_CMP_CLASS_F32 tests the class of src0 as its input modifiers leave it: ABS clears the sign bit and NEG flips it, in
// every encoding. A VOP3 compare took the sign of the unmodified bits (an SDWA one already had it right), so -|x| of a
// positive x was not a negative class. Mask bit 0 is the signaling NaN and bit 1 the quiet NaN; both took any NaN.
public sealed class ClassCompareDeviceTests(HeadlessVulkanFixture fixture) : IClassFixture<HeadlessVulkanFixture>
{
    private const uint NegativeNormal = 0x008;
    private const uint PositiveNormal = 0x100;
    private const uint NegativeFinite = 0x038;
    private const uint NegativeInfinity = 0x004;
    private const uint SignalingNan = 0x001;
    private const uint QuietNan = 0x002;
    private const uint NegativeZero = 0x020;
    private const uint PositiveZero = 0x040;
    private const uint PositiveSubnormal = 0x080;

    private sealed record Case(string Label, uint Input, uint Mask, uint Absolute, uint Negate, bool Sdwa, bool Expected);

    private static uint Bits(float value) => BitConverter.SingleToUInt32Bits(value);

    [Fact]
    public void Vop3ModifiersSetTheSign()
    {
        Check(
            new Case("neg 1.0 is a negative normal", Bits(1f), NegativeNormal, 0, 1, false, true),
            new Case("neg 1.0 is not a positive normal", Bits(1f), PositiveNormal, 0, 1, false, false),
            new Case("abs -1.0 is a positive normal", Bits(-1f), PositiveNormal, 1, 0, false, true),
            new Case("neg abs 2.5 is negative and finite", Bits(2.5f), NegativeFinite, 1, 1, false, true),
            new Case("neg abs -2.5 is negative and finite", Bits(-2.5f), NegativeFinite, 1, 1, false, true),
            new Case("neg abs +inf is not finite", Bits(float.PositiveInfinity), NegativeFinite, 1, 1, false, false),
            new Case("neg abs +inf is negative infinity", Bits(float.PositiveInfinity), NegativeInfinity, 1, 1, false, true),
            new Case("neg 0.0 is negative zero", 0, NegativeZero, 0, 1, false, true),
            new Case("neg 0.0 is not positive zero", 0, PositiveZero, 0, 1, false, false));
    }

    [Fact]
    public void SdwaModifiersSetTheSign()
    {
        Check(
            new Case("sdwa neg abs 2.5 is negative and finite", Bits(2.5f), NegativeFinite, 1, 1, true, true),
            new Case("sdwa abs -1.0 is a positive normal", Bits(-1f), PositiveNormal, 1, 0, true, true));
    }

    [Fact]
    public void ClassesComeFromTheBits()
    {
        Check(
            new Case("quiet NaN is not a signaling NaN", 0x7FC0_0000, SignalingNan, 0, 0, false, false),
            new Case("quiet NaN is a quiet NaN", 0x7FC0_0000, QuietNan, 0, 0, false, true),
            new Case("signaling NaN is a signaling NaN", 0x7F80_0001, SignalingNan, 0, 0, false, true),
            new Case("signaling NaN is not a quiet NaN", 0x7F80_0001, QuietNan, 0, 0, false, false),
            new Case("smallest subnormal", 0x0000_0001, PositiveSubnormal, 0, 0, false, true),
            new Case("negative zero", 0x8000_0000, NegativeZero, 0, 0, false, true));
    }

    private void Check(params Case[] cases)
    {
        var vulkan = fixture.Vulkan;
        if (!GatePrerequisites.Ready(vulkan, shaderInt64: true)) return;
        var instructions = new List<Gen5ShaderInstruction>();
        uint pc = 0;
        void Add(Gen5ShaderInstruction instruction)
        {
            instructions.Add(instruction with { Pc = pc });
            pc += 8;
        }

        Add(MoveVector(0, 44, 1));
        for (var index = 0; index < cases.Length; index++)
        {
            var current = cases[index];
            Add(MoveVector(0, 40, current.Input));
            Add(MoveVector(0, 41, current.Mask));
            Add(current.Sdwa
                ? new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vopc, "VCmpClassF32", [0u, 0u],
                    [Gen5Operand.Vector(40), Gen5Operand.Vector(41)], [],
                    new Gen5SdwaControl(6, 0, 6, 6, false, false, current.Absolute, current.Negate, 0, false, null))
                : new Gen5ShaderInstruction(0, Gen5ShaderEncoding.Vop3, "VCmpClassF32", [0u, 0u],
                    [Gen5Operand.Vector(40), Gen5Operand.Vector(41)], [Gen5Operand.Scalar(106)],
                    new Gen5Vop3Control(current.Absolute, current.Negate, 0, false, 0, 106)));
            Add(Vop2(0, "VCndmaskB32", 43, Operand(0), Gen5Operand.Vector(44)));
            Add(BufferAccess(0, "BufferStoreDword", 4, offset: index * 4, vectorData: 43));
        }

        Add(EndProgram(0));
        var size = (uint)(cases.Length * sizeof(uint));
        var (plan, resources, layout) = Prepare(Program([.. instructions]));
        var request = new ShaderCompileRequest(plan, resources, layout) { LocalSizeX = 1, ThreadCountX = 1 };
        Assert.True(Gen5SpirvTranslator.TryCompileProgram(request, out var shader, out var error), error);
        using var harness = new ImageTestHarness(vulkan);
        using var runner = new LayoutComputeRunner(harness, request, shader.Spirv);
        var result = runner.CreateBuffer(size);
        var registers = new uint[256];
        registers[6] = size;
        harness.Run(() => runner.Dispatch(registers,
            new Dictionary<DescriptorBindingKind, GpuBuffer[]> { [DescriptorBindingKind.Buffers] = [result] }, 1));
        var actual = runner.ReadBack(result, 0, size);
        var failures = new List<string>();
        for (var index = 0; index < cases.Length; index++)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(index * sizeof(uint)));
            if (value != (cases[index].Expected ? 1u : 0u))
                failures.Add($"{cases[index].Label}: expected {cases[index].Expected}, got {value}");
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
        harness.AssertNoValidationMessages();
    }
}
