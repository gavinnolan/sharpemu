// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using SharpEmu.ShaderCompiler;
using SharpEmu.ShaderCompiler.Ir;
using Xunit;

namespace SharpEmu.ShaderCompiler.Tests;

public sealed class Gen5WaterfallRelativeMovesTests
{
    private const uint M0 = 124;
    private const uint Exec = 126;
    private const uint Index = 3;

    private readonly List<Gen5ShaderInstruction> _program = [];
    private uint _pc;

    private uint Add(string opcode, Gen5ShaderEncoding encoding, Gen5Operand[] destinations, Gen5Operand[] sources,
        uint word = 0, Gen5InstructionControl? control = null)
    {
        var pc = _pc;
        _program.Add(new Gen5ShaderInstruction(pc, encoding, opcode, [word], sources, destinations, control));
        _pc += 4;
        return pc;
    }

    private static Gen5Operand Constant(uint value) => Gen5Operand.Source(128 + value);

    private static Gen5Operand S(uint register) => Gen5Operand.Scalar(register);

    private static Gen5Operand V(uint register) => Gen5Operand.Vector(register);

    private void Scalar64(string opcode, uint destination, params Gen5Operand[] sources) =>
        Add(opcode, sources.Length == 1 ? Gen5ShaderEncoding.Sop1 : Gen5ShaderEncoding.Sop2, [S(destination)], sources);

    private uint Branch(string opcode, uint targetPc) =>
        Add(opcode, Gen5ShaderEncoding.Sopp, [], [], 0xBF850000u | (ushort)(short)((int)(targetPc - _pc - 4) / 4));

    // v3 = 3 * bits [1:0] of v2: 0, 3, 6 or 9.
    private void IndexTimesThree(uint width = 2)
    {
        Add("VBfeU32", Gen5ShaderEncoding.Vop3, [V(Index)], [V(2), Constant(0), Constant(width)],
            control: new Gen5Vop3Control(0, 0, 0, false, 0, null));
        Add("VMulU32U24", Gen5ShaderEncoding.Vop2, [V(Index)], [Constant(3), V(Index)]);
    }

    private void SaveExec(uint lanes = 2)
    {
        Scalar64("SMovB64", 0, S(Exec));
        Scalar64("SMovB64", lanes, S(Exec));
    }

    // The loop compilers emit around relative moves; extra runs inside the body, after the moves.
    private void Waterfall(Action moves, uint lanes = 2, Action? extra = null)
    {
        var head = Add("VReadfirstlaneB32", Gen5ShaderEncoding.Vop1, [S(4)], [V(Index)]);
        Add("VCmpxEqU32", Gen5ShaderEncoding.Vopc, [], [S(4), V(Index)]);
        Add("SMovB32", Gen5ShaderEncoding.Sop1, [S(M0)], [S(4)]);
        moves();
        Scalar64("SAndn2B64", lanes, S(lanes), S(Exec));
        extra?.Invoke();
        Scalar64("SMovB64", Exec, S(lanes));
        Branch("SCbranchScc1", head);
        Scalar64("SMovB64", Exec, S(0));
    }

    private void LoadRelative(uint destination, uint source) =>
        Add("VMovrelsB32", Gen5ShaderEncoding.Vop1, [V(destination)], [V(source), S(M0)]);

    private void StoreRelative(uint destination, uint source) =>
        Add("VMovreldB32", Gen5ShaderEncoding.Vop1, [V(destination)], [V(source)]);

    private void End() => Add("SEndpgm", Gen5ShaderEncoding.Sopp, [], [], 0xBF810000u);

    private Gen5ShaderProgram Program => new(0x1000, _program);

    [Fact]
    public void ALoopOfRelativeMoves_BecomesPerLaneMovesWithBoundedIndices()
    {
        IndexTimesThree();
        SaveExec();
        Waterfall(() =>
        {
            LoadRelative(20, 10);
            StoreRelative(30, 20);
        });
        End();

        var program = Program;
        var straight = Gen5WaterfallRelativeMoves.Rewrite(program);

        Assert.NotSame(program, straight);
        Assert.DoesNotContain(straight.Instructions, static instruction =>
            instruction.Opcode is "VReadfirstlaneB32" or "VCmpxEqU32" or "SCbranchScc1" ||
            instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister, Value: M0 }]);
        var load = Assert.Single(straight.Instructions, static instruction => instruction.Opcode == Gen5WaterfallRelativeMoves.LaneSource);
        var store = Assert.Single(straight.Instructions, static instruction => instruction.Opcode == Gen5WaterfallRelativeMoves.LaneDestination);
        Assert.Equal(new[] { V(10), V(Index) }, load.Sources);
        Assert.Equal(new[] { V(20), V(Index) }, store.Sources);
        var mask = Assert.Single(straight.Instructions, static instruction => instruction.Opcode == "SAndn2B64");
        Assert.Equal(new[] { S(2), S(2) }, mask.Sources);

        var offsets = Gen5MoveRelativeOffsets.Analyze(straight);
        Assert.Equal(new uint[] { 0, 3, 6, 9 }, offsets[load.Pc]);
        Assert.Equal(new uint[] { 0, 3, 6, 9 }, offsets[store.Pc]);
    }

    [Fact]
    public void AnIndexReadAfterTheLoop_KeepsTheLoop()
    {
        IndexTimesThree();
        SaveExec();
        Waterfall(() => LoadRelative(20, 10));
        Add("VMovB32", Gen5ShaderEncoding.Vop1, [V(40)], [S(4)]);
        End();

        var program = Program;
        Assert.Same(program, Gen5WaterfallRelativeMoves.Rewrite(program));
    }

    [Fact]
    public void M0ReadAfterTheLoop_KeepsTheLoop()
    {
        IndexTimesThree();
        SaveExec();
        Waterfall(() => LoadRelative(20, 10));
        LoadRelative(41, 10);
        End();

        var program = Program;
        Assert.Same(program, Gen5WaterfallRelativeMoves.Rewrite(program));
    }

    [Fact]
    public void ARemainingMaskOtherThanExec_KeepsTheLoop()
    {
        IndexTimesThree();
        Scalar64("SMovB64", 0, S(Exec));
        Scalar64("SMovB64", 2, S(8));
        Waterfall(() => LoadRelative(20, 10));
        End();

        var program = Program;
        Assert.Same(program, Gen5WaterfallRelativeMoves.Rewrite(program));
    }

    [Fact]
    public void OtherWorkInTheBody_KeepsTheLoop()
    {
        IndexTimesThree();
        SaveExec();
        Waterfall(() => LoadRelative(20, 10), extra: () => Scalar64("SAddU32", 24, S(24), Constant(1)));
        End();

        var program = Program;
        Assert.Same(program, Gen5WaterfallRelativeMoves.Rewrite(program));
    }

    [Fact]
    public void ARelativeStoreThatCanReachTheIndex_KeepsTheLoop()
    {
        // Indices 0-3 from v1 reach v3, the index the per-lane moves would read again.
        IndexTimesThree();
        Add("VAndB32", Gen5ShaderEncoding.Vop2, [V(Index)], [Constant(3), V(2)]);
        SaveExec();
        Waterfall(() => StoreRelative(1, 20));
        End();

        var program = Program;
        Assert.Same(program, Gen5WaterfallRelativeMoves.Rewrite(program));
    }

    [Fact]
    public void ARelativeStoreBelowTheIndex_ThatItsValuesCannotReach_IsRewritten()
    {
        // 0, 3, 6 and 9 from v1 write v1, v4, v7 and v10, never v3.
        IndexTimesThree();
        SaveExec();
        Waterfall(() => StoreRelative(1, 20));
        End();

        var program = Program;
        Assert.NotSame(program, Gen5WaterfallRelativeMoves.Rewrite(program));
    }

    [Fact]
    public void AnExecChangeBetweenTheIndexAndTheMoves_LeavesThemUnbounded()
    {
        IndexTimesThree();
        Add("VCmpxNeU32", Gen5ShaderEncoding.Vopc, [], [Constant(0), V(2)]);
        SaveExec();
        Waterfall(() => LoadRelative(20, 10));
        End();

        var straight = Gen5WaterfallRelativeMoves.Rewrite(Program);
        var load = Assert.Single(straight.Instructions, static instruction => instruction.Opcode == Gen5WaterfallRelativeMoves.LaneSource);
        Assert.False(Gen5MoveRelativeOffsets.Analyze(straight).ContainsKey(load.Pc));
    }
}
