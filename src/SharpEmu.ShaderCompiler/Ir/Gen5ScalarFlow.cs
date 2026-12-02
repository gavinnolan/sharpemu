// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.ShaderCompiler.Ir;

// Conservative scalar facts for straight-line reasoning over a decoded program: which 64-bit SGPR pairs (EXEC among them)
// provably hold the same value, and whether a scalar register is dead at a point.
internal static class Gen5ScalarFlow
{
    public const uint M0 = 124;
    public const uint ExecLo = 126;
    private const int PairCount = 64;
    private const int ExecPair = (int)(ExecLo / 2);
    private const int MaxLivenessSteps = 1 << 16;

    // A program whose control can leave the decoded branches (computed jumps, calls, linked bodies) gets no facts.
    public static bool HasOpaqueControl(IReadOnlyList<Gen5ShaderInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.Opcode is "SSetpcB64" or "SSwappcB64" or "SRfeB64" or "SCallB64" ||
                instruction.Control is ShaderLinkedBranchControl or ShaderCallMatchControl or ShaderCallGroupControl or
                    ShaderCallFaultControl)
            {
                return true;
            }
        }

        return false;
    }

    public static HashSet<uint> BranchTargets(IReadOnlyList<Gen5ShaderInstruction> instructions)
    {
        var targets = new HashSet<uint>();
        foreach (var instruction in instructions)
        {
            if (Gen5IrBranchResolver.Instance.TryGetBranchTarget(instruction, out var target))
            {
                targets.Add(target);
            }
        }

        return targets;
    }

    // Value numbers of the SGPR pairs: two pairs with the same number hold the same 64 bits. Numbers restart at every
    // branch target and after every jump, so equal numbers also mean no control flow joined in between.
    public sealed class PairTokens
    {
        private readonly int[] _execBefore;
        private readonly Dictionary<int, int[]> _after;

        private PairTokens(int[] execBefore, Dictionary<int, int[]> after)
        {
            _execBefore = execBefore;
            _after = after;
        }

        // The EXEC value number when the instruction at index starts.
        public int ExecBefore(int index) => _execBefore[index];

        // The value number of an SGPR pair as the instruction at index falls through, for the snapshot indexes.
        public int After(int index, uint register) => _after[index][(int)(register / 2)];

        public bool HasSnapshot(int index) => _after.ContainsKey(index);

        public static PairTokens Build(IReadOnlyList<Gen5ShaderInstruction> instructions, HashSet<uint> targets,
            IReadOnlySet<int>? snapshots = null)
        {
            var execBefore = new int[instructions.Count];
            var after = new Dictionary<int, int[]>();
            var pairs = new int[PairCount];
            var next = 0;
            void Reset()
            {
                for (var pair = 0; pair < PairCount; pair++)
                {
                    pairs[pair] = ++next;
                }
            }

            Reset();
            for (var index = 0; index < instructions.Count; index++)
            {
                var instruction = instructions[index];
                if (index > 0 && (targets.Contains(instruction.Pc) || EndsStraightLine(instructions[index - 1])))
                {
                    Reset();
                }

                execBefore[index] = pairs[ExecPair];
                if (instruction.Opcode == "SMovB64" &&
                    instruction.Destinations is [{ Kind: Gen5OperandKind.ScalarRegister, Value: var destination }] &&
                    instruction.Sources is [{ Kind: Gen5OperandKind.ScalarRegister, Value: var source }] &&
                    destination % 2 == 0 && source % 2 == 0 && destination < 2 * PairCount && source < 2 * PairCount)
                {
                    pairs[destination / 2] = pairs[source / 2];
                }
                else if (!TryVisitScalarWrites(instruction, register =>
                         {
                             if (register < 2 * PairCount)
                             {
                                 pairs[register / 2] = ++next;
                             }
                         }))
                {
                    Reset();
                }

                if (snapshots?.Contains(index) == true)
                {
                    after[index] = (int[])pairs.Clone();
                }
            }

            return new PairTokens(execBefore, after);
        }
    }

    public static bool EndsStraightLine(Gen5ShaderInstruction instruction) =>
        Gen5IrBranchResolver.IsUnconditionalBranch(instruction) || Gen5IrBranchResolver.IsTerminator(instruction);

    private static bool IsWide(Gen5ShaderInstruction instruction) =>
        instruction.Opcode.EndsWith("B64", StringComparison.Ordinal) ||
        instruction.Opcode.EndsWith("U64", StringComparison.Ordinal) ||
        instruction.Opcode.EndsWith("I64", StringComparison.Ordinal) ||
        instruction.Opcode.StartsWith("VCmp", StringComparison.Ordinal);

    private static uint? ScalarDestinationOf(Gen5ShaderInstruction instruction) => instruction.Control switch
    {
        Gen5Vop3Control control => control.ScalarDestination,
        Gen5SdwaControl control => control.ScalarDestination,
        _ => null,
    };

    // Every SGPR the instruction may write, a superset; false when it may write SGPRs picked at run time.
    public static bool TryVisitScalarWrites(Gen5ShaderInstruction instruction, Action<uint> visit)
    {
        var opcode = instruction.Opcode;
        if (opcode.StartsWith("SMovrel", StringComparison.Ordinal) || opcode is "SSwappcB64" or "SRfeB64" or "SCallB64")
        {
            return false;
        }

        var wide = IsWide(instruction);
        foreach (var destination in instruction.Destinations)
        {
            if (destination.Kind == Gen5OperandKind.ScalarRegister)
            {
                visit(destination.Value);
                if (wide)
                {
                    visit(destination.Value + 1);
                }
            }
        }

        if (ScalarDestinationOf(instruction) is { } scalar)
        {
            visit(scalar);
            visit(scalar + 1);
        }

        if (opcode.StartsWith("VCmpx", StringComparison.Ordinal) || opcode.Contains("Saveexec", StringComparison.Ordinal))
        {
            visit(ExecLo);
            visit(ExecLo + 1);
        }

        if (opcode.StartsWith('V') && (opcode.StartsWith("VCmp", StringComparison.Ordinal) ||
            opcode.Contains("Co", StringComparison.Ordinal) || opcode.Contains("Addc", StringComparison.Ordinal) ||
            opcode.Contains("Subb", StringComparison.Ordinal) || opcode.Contains("Div", StringComparison.Ordinal)))
        {
            visit(106);
            visit(107);
        }

        return true;
    }

    // Whether the instruction may read the SGPR. A listed operand is taken as 64 bits, except where a memory instruction
    // names a descriptor: an image resource is eight registers and its sampler four (read only by sampling opcodes), a
    // buffer resource four, and a scalar load reads its 64-bit base or, for S_BUFFER_LOAD, its four-register resource.
    private static bool MayRead(Gen5ShaderInstruction instruction, uint register)
    {
        var opcode = instruction.Opcode;
        if (register == M0 && ReadsM0Implicitly(instruction))
        {
            return true;
        }

        var scalarIndex = 0;
        foreach (var source in instruction.Sources)
        {
            if (source.Kind != Gen5OperandKind.ScalarRegister)
            {
                continue;
            }

            var span = instruction.Encoding switch
            {
                Gen5ShaderEncoding.Mimg => scalarIndex == 0 ? 8u : SamplesImage(opcode) ? 4u : 0u,
                Gen5ShaderEncoding.Mubuf or Gen5ShaderEncoding.Mtbuf => scalarIndex == 0 ? 4u : 2u,
                Gen5ShaderEncoding.Smem or Gen5ShaderEncoding.Smrd =>
                    scalarIndex == 0 && opcode.StartsWith("SBuffer", StringComparison.Ordinal) ? 4u : 2u,
                _ => 2u,
            };
            scalarIndex++;
            if (register >= source.Value && register < source.Value + span)
            {
                return true;
            }
        }

        return instruction.Control is Gen5ScalarMemoryControl { DynamicOffsetRegister: { } offset } && offset == register;
    }

    // The gfx10 instructions that read M0 without naming it: relative moves, messages, interpolation, the DS forms that
    // take a GWS, ordered-count, append/consume or lane-index base from it, and MUBUF loads straight into LDS (bit 16).
    private static bool ReadsM0Implicitly(Gen5ShaderInstruction instruction)
    {
        var opcode = instruction.Opcode;
        return opcode.StartsWith("SMovrel", StringComparison.Ordinal) || opcode.StartsWith("VMovrel", StringComparison.Ordinal) ||
            opcode.StartsWith("SSendmsg", StringComparison.Ordinal) || opcode.StartsWith("STtrace", StringComparison.Ordinal) ||
            opcode.StartsWith("VInterp", StringComparison.Ordinal) || instruction.Encoding == Gen5ShaderEncoding.Vintrp ||
            instruction.Encoding == Gen5ShaderEncoding.Ds &&
                (opcode.Contains("Gws", StringComparison.Ordinal) || opcode.Contains("Ordered", StringComparison.Ordinal) ||
                 opcode.Contains("Append", StringComparison.Ordinal) || opcode.Contains("Consume", StringComparison.Ordinal) ||
                 opcode.Contains("Addtid", StringComparison.Ordinal)) ||
            instruction.Encoding == Gen5ShaderEncoding.Mubuf && instruction.Words.Count != 0 && (instruction.Words[0] & (1u << 16)) != 0;
    }

    private static bool SamplesImage(string opcode) =>
        opcode.StartsWith("ImageSample", StringComparison.Ordinal) || opcode.StartsWith("ImageGather", StringComparison.Ordinal) ||
        opcode.StartsWith("ImageGetLod", StringComparison.Ordinal);

    private static bool WritesFully(Gen5ShaderInstruction instruction, uint register)
    {
        var opcode = instruction.Opcode;
        if (opcode.StartsWith("SCmov", StringComparison.Ordinal) || opcode.StartsWith("SBitset", StringComparison.Ordinal) ||
            opcode.StartsWith("SMovrel", StringComparison.Ordinal) || opcode.StartsWith("SSetreg", StringComparison.Ordinal))
        {
            return false;
        }

        var wide = IsWide(instruction);
        foreach (var destination in instruction.Destinations)
        {
            if (destination.Kind == Gen5OperandKind.ScalarRegister &&
                (destination.Value == register || (wide && destination.Value + 1 == register)))
            {
                return true;
            }
        }

        return false;
    }

    // Whether every path from the instruction at start writes the SGPR before reading it. Falling off the decoded
    // program counts as a read.
    public static bool IsDead(IReadOnlyList<Gen5ShaderInstruction> instructions, IReadOnlyDictionary<uint, int> indexOfPc,
        int start, uint register)
    {
        var pending = new Stack<int>();
        var seen = new HashSet<int>();
        var steps = 0;
        pending.Push(start);
        while (pending.Count > 0)
        {
            var index = pending.Pop();
            while (true)
            {
                if (index >= instructions.Count || ++steps > MaxLivenessSteps)
                {
                    return false;
                }

                if (!seen.Add(index))
                {
                    break;
                }

                var instruction = instructions[index];
                if (MayRead(instruction, register))
                {
                    return false;
                }

                if (WritesFully(instruction, register) || Gen5IrBranchResolver.IsTerminator(instruction))
                {
                    break;
                }

                if (Gen5IrBranchResolver.Instance.TryGetBranchTarget(instruction, out var target))
                {
                    if (!indexOfPc.TryGetValue(target, out var targetIndex))
                    {
                        return false;
                    }

                    if (Gen5IrBranchResolver.IsUnconditionalBranch(instruction))
                    {
                        index = targetIndex;
                        continue;
                    }

                    pending.Push(targetIndex);
                }

                index++;
            }
        }

        return true;
    }
}
