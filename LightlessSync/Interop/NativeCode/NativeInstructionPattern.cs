using Iced.Intel;

namespace LightlessSync.Interop.NativeCode;

internal enum NativeInstructionRule
{
    Exact,
    MemoryDisplacement,
    CallTarget,
    InternalBranch,
}

internal sealed class NativeInstructionPattern
{
    private readonly Instruction[] _instructions;
    private readonly NativeInstructionRule[] _rules;
    private readonly int[] _branchTargets;
    private readonly bool _allowNopPadding;

    public NativeInstructionPattern(IReadOnlyList<Instruction> template, (int Index, NativeInstructionRule Rule)[]? rules = null, bool allowNopPadding = false)
    {
        Instruction[] instructions = template.ToArray();
        if (instructions.Any(instruction => instruction.IsInvalid))
            throw new ArgumentException("An executable instruction pattern contains an invalid instruction", nameof(template));
        _allowNopPadding = allowNopPadding;
        _instructions = allowNopPadding ? instructions.Where(instruction => instruction.Mnemonic != Mnemonic.Nop).ToArray() : instructions;
        if (_instructions.Length == 0)
            throw new ArgumentException("An executable instruction pattern cannot be empty", nameof(template));
        _rules = new NativeInstructionRule[_instructions.Length];
        _branchTargets = new int[_instructions.Length];
        HashSet<int> assigned = [];
        foreach ((int index, NativeInstructionRule rule) in rules ?? [])
        {
            if ((uint)index >= _instructions.Length || !assigned.Add(index))
                throw new ArgumentException("Native instruction rule index is invalid or repeated", nameof(rules));
            Instruction instruction = _instructions[index];
            bool valid = rule switch
            {
                NativeInstructionRule.Exact => true,
                NativeInstructionRule.CallTarget => instruction.Code == Code.Call_rel32_64,
                NativeInstructionRule.MemoryDisplacement => Enumerable.Range(0, instruction.OpCount).Any(i => instruction.GetOpKind(i) == OpKind.Memory),
                NativeInstructionRule.InternalBranch => instruction.FlowControl is FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch,
                _ => false,
            };
            if (!valid)
                throw new ArgumentException("Native instruction rule does not describe this operand", nameof(rules));
            if (rule == NativeInstructionRule.InternalBranch)
            {
                if (instructions.Count(candidate => candidate.IP == instruction.NearBranchTarget) != 1)
                    throw new ArgumentException("Native branch target is missing or ambiguous", nameof(template));
                int target = ResolveBranchTarget(instructions, instruction.NearBranchTarget, allowNopPadding);
                int mapped = target < 0 ? -1 : Array.FindIndex(_instructions, candidate => candidate.IP == instructions[target].IP);
                if (mapped < 0)
                    throw new ArgumentException("Native branch target is outside its instruction pattern", nameof(rules));
                _branchTargets[index] = mapped;
            }
            _rules[index] = rule;
        }
    }

    public Instruction[] MatchUnique(Instruction[] code)
    {
        Instruction[]? found = null;
        int[] positions = new int[_instructions.Length];
        for (int start = 0; start < code.Length; ++start)
        {
            if (_allowNopPadding && code[start].Mnemonic == Mnemonic.Nop)
                continue;
            int current = start;
            int i = 0;
            for (; i < _instructions.Length; ++i, ++current)
            {
                while (_allowNopPadding && current < code.Length && code[current].Mnemonic == Mnemonic.Nop)
                    ++current;
                if (current == code.Length)
                    break;
                Instruction actual = code[current];
                Instruction wanted = _instructions[i];
                Normalize(ref actual, _rules[i]);
                Normalize(ref wanted, _rules[i]);
                if (!actual.Equals(wanted))
                    break;
                positions[i] = current;
            }
            if (i != _instructions.Length)
                continue;
            for (i = 0; i < _instructions.Length; ++i)
                if (_rules[i] == NativeInstructionRule.InternalBranch
                    && ResolveBranchTarget(code, code[positions[i]].NearBranchTarget, _allowNopPadding) != positions[_branchTargets[i]])
                    break;
            if (i != _instructions.Length)
                continue;
            if (found != null)
                throw new InvalidOperationException("Executable instruction pattern is ambiguous");
            found = positions.Select(position => code[position]).ToArray();
        }
        return found ?? throw new InvalidOperationException("Executable instruction contract has changed");
    }

    private static int ResolveBranchTarget(Instruction[] code, ulong address, bool allowNopPadding)
    {
        int target = Array.FindIndex(code, instruction => instruction.IP == address);
        while (allowNopPadding && target >= 0 && target < code.Length && code[target].Mnemonic == Mnemonic.Nop)
            ++target;
        return target < code.Length ? target : -1;
    }

    private static void Normalize(ref Instruction instruction, NativeInstructionRule rule)
    {
        switch (rule)
        {
            case NativeInstructionRule.MemoryDisplacement:
                instruction.MemoryDisplacement64 = 0;
                break;
            case NativeInstructionRule.InternalBranch:
                instruction.ToNearBranch();
                instruction.NearBranch64 = 0;
                break;
            case NativeInstructionRule.CallTarget:
                instruction.NearBranch64 = 0;
                break;
        }
        instruction.MemoryDisplSize = 0;
        instruction.CodeSize = CodeSize.Unknown;
        instruction.Length = 0;
        instruction.IP = 0;
    }
}
