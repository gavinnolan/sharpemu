// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// Compilers index a register-resident array with a lane-varying index through a waterfall loop:
//
//   loop: V_READFIRSTLANE_B32 sK, vI        ; the index of one active lane
//         V_CMPX_EQ_U32       sK, vI        ; EXEC = the active lanes with that index
//         S_MOV_B32           M0, sK
//         V_MOVREL*_B32       ...           ; the relative moves, M0 = that index
//         S_ANDN2_B64         sA, sA, EXEC  ; (anywhere among the moves) drop the lanes just served
//         S_MOV_B64           EXEC, sA
//         S_CBRANCH_SCC1      loop
//
// When sA equals EXEC on entry, every lane that entered runs the moves exactly once with M0 equal to its own vI, and
// no other lane runs them, so the loop is the same moves made per lane: V_MOVREL*_LANE_B32 (vI as their last source)
// under the entry EXEC. The S_ANDN2_B64 becomes sA = sA & ~sA and the S_MOV_B64 stays, which leaves sA, EXEC and SCC
// zero as the loop leaves them; sK and M0 must be dead after the loop, since their final values depend on which lane
// group ran last. A backend then emits no loop, no wave-wide broadcast or compare, and with vI's values known
// (Gen5MoveRelativeOffsets) a select among a few registers instead of a run-time indexed register file. GTA VI's
// BC1/BC3 texture compressors (0x59A1AC7F3700DF24, 0x8DD5C2DA13BE9B97) run 80 such loops; NVIDIA's compiler did not
// finish their pipelines in 45 minutes.
public static class Gen5WaterfallRelativeMoves
{
    public const string LaneSource = "VMovrelsLaneB32";
    public const string LaneDestination = "VMovreldLaneB32";
    public const string LaneSourceDestination = "VMovrelsdLaneB32";

    private const uint M0 = Gen5ScalarFlow.M0;
    private const uint ExecLo = Gen5ScalarFlow.ExecLo;
    private const uint FirstSpecialScalar = 106;

    public static bool IsLaneMove(string opcode) => opcode is LaneSource or LaneDestination or LaneSourceDestination;

    // The M0 form of a per-lane move.
    public static string RelativeForm(string opcode) => opcode switch
    {
        LaneSource => "VMovrelsB32",
        LaneDestination => "VMovreldB32",
        LaneSourceDestination => "VMovrelsdB32",
        _ => opcode,
    };

    private static string LaneForm(string opcode) => opcode switch
    {
        "VMovrelsB32" => LaneSource,
        "VMovreldB32" => LaneDestination,
        "VMovrelsdB32" => LaneSourceDestination,
        _ => throw new ArgumentException(opcode, nameof(opcode)),
    };

    private sealed record Loop(int Head, int Mask, int Latch, uint Index, uint Lanes, IReadOnlyList<int> Moves, bool NeedsBounds);

    public static Gen5ShaderProgram Rewrite(Gen5ShaderProgram program)
    {
        var instructions = program.Instructions;
        if (!instructions.Any(static instruction => instruction.Opcode == "VReadfirstlaneB32") ||
            !instructions.Any(static instruction => instruction.Opcode.StartsWith("VMovrel", StringComparison.Ordinal)) ||
            Gen5ScalarFlow.HasOpaqueControl(instructions))
        {
            return program;
        }

        var indexOfPc = new Dictionary<uint, int>(instructions.Count);
        for (var index = 0; index < instructions.Count; index++)
        {
            indexOfPc.TryAdd(instructions[index].Pc, index);
        }

        var targets = Gen5ScalarFlow.BranchTargets(instructions);
        var entries = new HashSet<int>();
        for (var index = 1; index < instructions.Count; index++)
        {
            if (instructions[index].Opcode == "VReadfirstlaneB32")
            {
                entries.Add(index - 1);
            }
        }

        var tokens = Gen5ScalarFlow.PairTokens.Build(instructions, targets, entries);
        var loops = new List<Loop>();
        for (var index = 1; index < instructions.Count; index++)
        {
            if (TryMatch(instructions, indexOfPc, tokens, index) is { } loop)
            {
                loops.Add(loop);
                index = loop.Latch;
            }
        }

        // A loop whose moves may write vI through the relative destination keeps its loop unless vI's values show they
        // cannot: the per-lane moves read vI again where the loop read M0 once.
        while (loops.Count != 0)
        {
            var rewritten = program with { Instructions = Apply(instructions, loops) };
            var offsets = Gen5MoveRelativeOffsets.Analyze(rewritten);
            var kept = loops.Where(loop => !loop.NeedsBounds || MissesIndex(instructions, loop, offsets)).ToList();
            if (kept.Count == loops.Count)
            {
                return rewritten;
            }

            loops = kept;
        }

        return program;
    }

    private static Loop? TryMatch(IReadOnlyList<Gen5ShaderInstruction> instructions, IReadOnlyDictionary<uint, int> indexOfPc,
        Gen5ScalarFlow.PairTokens tokens, int head)
    {
        if (head + 5 >= instructions.Count)
        {
            return null;
        }

        var first = instructions[head];
        if (first.Opcode != "VReadfirstlaneB32" || first.Control is not null ||
            first.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister, Value: var uniform }] ||
            first.Sources is not [{ Kind: Gen5OperandKind.VectorRegister, Value: var index }] ||
            uniform >= FirstSpecialScalar)
        {
            return null;
        }

        var compare = instructions[head + 1];
        if (compare.Opcode is not ("VCmpxEqU32" or "VCmpxEqI32") || compare.Control is not null ||
            compare.Destinations.Count != 0 ||
            !(compare.Sources is [{ Kind: Gen5OperandKind.ScalarRegister } left, { Kind: Gen5OperandKind.VectorRegister } right] &&
              left.Value == uniform && right.Value == index ||
              compare.Sources is [{ Kind: Gen5OperandKind.VectorRegister } swappedLeft, { Kind: Gen5OperandKind.ScalarRegister } swappedRight] &&
              swappedLeft.Value == index && swappedRight.Value == uniform))
        {
            return null;
        }

        var setM0 = instructions[head + 2];
        if (setM0.Opcode != "SMovB32" ||
            setM0.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister, Value: M0 }] ||
            setM0.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } m0Source] || m0Source.Value != uniform)
        {
            return null;
        }

        var moves = new List<int>();
        var mask = -1;
        var lanes = 0u;
        var position = head + 3;
        for (; position < instructions.Count; position++)
        {
            var instruction = instructions[position];
            if (instruction.Opcode is "VMovrelsB32" or "VMovreldB32" or "VMovrelsdB32")
            {
                moves.Add(position);
                continue;
            }

            if (mask < 0 && instruction.Opcode == "SAndn2B64" &&
                instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister, Value: var remaining }] &&
                instruction.Sources is [{ Kind: Gen5OperandKind.ScalarRegister } kept, { Kind: Gen5OperandKind.ScalarRegister, Value: ExecLo }] &&
                kept.Value == remaining && remaining % 2 == 0 && remaining < FirstSpecialScalar)
            {
                mask = position;
                lanes = remaining;
                continue;
            }

            break;
        }

        if (mask < 0 || moves.Count == 0 || position + 1 >= instructions.Count || uniform == lanes || uniform == lanes + 1)
        {
            return null;
        }

        var restore = instructions[position];
        var latch = instructions[position + 1];
        if (restore.Opcode != "SMovB64" ||
            restore.Destinations is not [{ Kind: Gen5OperandKind.ScalarRegister, Value: ExecLo }] ||
            restore.Sources is not [{ Kind: Gen5OperandKind.ScalarRegister } restored] || restored.Value != lanes ||
            latch.Opcode != "SCbranchScc1" ||
            !Gen5IrBranchResolver.Instance.TryGetBranchTarget(latch, out var latchTarget) || latchTarget != first.Pc)
        {
            return null;
        }

        // Only the latch enters the loop other than falling into its head, and nothing jumps into its body.
        for (var other = 0; other < instructions.Count; other++)
        {
            if (other != position + 1 && Gen5IrBranchResolver.Instance.TryGetBranchTarget(instructions[other], out var target) &&
                indexOfPc.TryGetValue(target, out var targetIndex) && targetIndex >= head && targetIndex <= position + 1)
            {
                return null;
            }
        }

        var needsBounds = false;
        foreach (var move in moves)
        {
            var instruction = instructions[move];
            if (instruction.Encoding != Gen5ShaderEncoding.Vop1 || instruction.Control is not null ||
                instruction.Destinations is not [{ Kind: Gen5OperandKind.VectorRegister, Value: var destination }] ||
                instruction.Sources.Count == 0)
            {
                return null;
            }

            var source = instruction.Sources[0];
            switch (instruction.Opcode)
            {
                case "VMovrelsB32":
                    // Its destination is an ordinary register: it must not be the index the later moves read.
                    if (source.Kind != Gen5OperandKind.VectorRegister || destination == index ||
                        instruction.Sources.Skip(1).Any(static operand => operand is not { Kind: Gen5OperandKind.ScalarRegister, Value: M0 }))
                    {
                        return null;
                    }

                    break;
                case "VMovreldB32":
                    // The stored value must be the same in every pass: not sK, M0, sA or EXEC, nor SCC, EXECZ or VCCZ.
                    var steady = source.Kind switch
                    {
                        Gen5OperandKind.VectorRegister or Gen5OperandKind.LiteralConstant => true,
                        Gen5OperandKind.ScalarRegister => source.Value != uniform && source.Value < FirstSpecialScalar &&
                            source.Value != lanes && source.Value != lanes + 1,
                        Gen5OperandKind.EncodedConstant => Gen5InlineConstants.TryDecode(source.Value, out _),
                        _ => false,
                    };
                    if (instruction.Sources.Count != 1 || !steady)
                    {
                        return null;
                    }

                    needsBounds |= index >= destination;
                    break;
                default:
                    if (instruction.Sources.Count != 1 || source.Kind != Gen5OperandKind.VectorRegister)
                    {
                        return null;
                    }

                    needsBounds |= index >= destination;
                    break;
            }
        }

        // sA holds EXEC as the loop is entered.
        var entry = head - 1;
        if (!tokens.HasSnapshot(entry) || Gen5ScalarFlow.EndsStraightLine(instructions[entry]) ||
            tokens.After(entry, lanes) != tokens.After(entry, ExecLo))
        {
            return null;
        }

        if (!Gen5ScalarFlow.IsDead(instructions, indexOfPc, position + 2, uniform) ||
            !Gen5ScalarFlow.IsDead(instructions, indexOfPc, position + 2, M0))
        {
            return null;
        }

        return new Loop(head, mask, position + 1, index, lanes, moves, needsBounds);
    }

    private static List<Gen5ShaderInstruction> Apply(IReadOnlyList<Gen5ShaderInstruction> instructions, IReadOnlyList<Loop> loops)
    {
        var result = new List<Gen5ShaderInstruction>(instructions.Count);
        var next = 0;
        foreach (var loop in loops)
        {
            for (; next < loop.Head; next++)
            {
                result.Add(instructions[next]);
            }

            var indexOperand = Gen5Operand.Vector(loop.Index);
            for (var position = loop.Head + 3; position < loop.Latch; position++)
            {
                var instruction = instructions[position];
                if (position == loop.Mask)
                {
                    var lanes = Gen5Operand.Scalar(loop.Lanes);
                    result.Add(instruction with { Sources = [lanes, lanes] });
                }
                else if (loop.Moves.Contains(position))
                {
                    result.Add(instruction with
                    {
                        Opcode = LaneForm(instruction.Opcode),
                        Sources = [instruction.Sources[0], indexOperand],
                    });
                }
                else
                {
                    result.Add(instruction);
                }
            }

            next = loop.Latch + 1;
        }

        for (; next < instructions.Count; next++)
        {
            result.Add(instructions[next]);
        }

        return result;
    }

    // Whether the relative destinations of the loop's moves, at every value vI can hold, miss vI.
    private static bool MissesIndex(IReadOnlyList<Gen5ShaderInstruction> instructions, Loop loop, IReadOnlyDictionary<uint, uint[]> offsets)
    {
        foreach (var move in loop.Moves)
        {
            var instruction = instructions[move];
            if (instruction.Opcode == "VMovrelsB32")
            {
                continue;
            }

            if (!offsets.TryGetValue(instruction.Pc, out var values))
            {
                return false;
            }

            var destination = instruction.Destinations[0].Value;
            if (values.Any(value => ((destination + value) & 0xFF) == loop.Index))
            {
                return false;
            }
        }

        return true;
    }
}
