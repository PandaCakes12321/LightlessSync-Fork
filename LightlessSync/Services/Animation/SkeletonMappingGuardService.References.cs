using Dalamud.Hooking;
using Iced.Intel;
using LightlessSync.Interop.NativeCode;

namespace LightlessSync.Services.Animation;

internal sealed partial class SkeletonMappingGuardService
{
    internal enum ReferencePoseArgument { Third, Fifth, Tenth }

    private const string SamplingWorkerSignature = "E8 ?? ?? ?? ?? 44 0F B6 7D ?? 44 8B 6D";
    private static readonly (string Name, string Signature, string Callee, ReferencePoseArgument Argument)[] ReferencePosePatches =
    [
        ("predictive reference pose", "E8 ?? ?? ?? ?? 41 80 7C 24 ?? 00 0F 84", "48 8B C4 4C 89 48 ?? F3 0F 11 50", ReferencePoseArgument.Fifth),
        ("quantized reference pose", "E8 ?? ?? ?? ?? 41 80 7C 24 ?? 00 0F 85", "48 8B C4 44 89 48 ?? 48 89 48 ?? 53", ReferencePoseArgument.Tenth),
        ("reference animation pose", "E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? 8B 85 ?? ?? ?? ?? 4C 8B CB F3 41 0F 10 4A", "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 8B F1 8B EA", ReferencePoseArgument.Third),
        ("mirrored reference pose", "E8 ?? ?? ?? ?? EB ?? 8B 85 ?? ?? ?? ?? 4C 8B CB F3 41 0F 10 4A", "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC 60 8B E9", ReferencePoseArgument.Fifth),
    ];
    private static readonly NativeInstructionPattern MapperLocalInitialization = new(
        [
            Instruction.Create(Code.Xor_r32_rm32, Register.R8D, Register.R8D),
            Instruction.Create(Code.Mov_rm64_r64, new MemoryOperand(Register.RBP, -0x30), Register.R8),
        ],
        [(1, NativeInstructionRule.MemoryDisplacement)], allowNopPadding: true);
    private static readonly NativeInstructionPattern MapperLocalAssignment = new(
        [
            Instruction.Create(Code.Mov_r64_rm64, Register.R10, new MemoryOperand(Register.RBP, 0x20)),
            Instruction.Create(Code.Mov_r64_rm64, Register.R9, new MemoryOperand(Register.RBP, 0x40)),
            Instruction.Create(Code.Mov_r64_rm64, Register.R8, Register.R10),
            Instruction.Create(Code.Shr_rm32_imm8, Register.ECX, 6),
            Instruction.Create(Code.Mov_rm64_r64, new MemoryOperand(Register.RBP, -0x30), Register.R10),
            Instruction.Create(Code.Mov_rm32_r32, new MemoryOperand(Register.R10, 0x58), Register.ECX),
        ],
        [(0, NativeInstructionRule.MemoryDisplacement), (1, NativeInstructionRule.MemoryDisplacement), (4, NativeInstructionRule.MemoryDisplacement)],
        allowNopPadding: true);

    private readonly List<AsmHook> _samplingHooks = [];
    private volatile bool _samplingCorrectionsEnabled;

    internal readonly record struct SamplingCorrection(nint Address, byte[] Code, string Name)
    {
        public void ValidateHookAddress(nint resolvedAddress)
        {
            // These corrections use registers and stack slots from this exact instruction.
            if (resolvedAddress != Address)
                throw new InvalidOperationException($"Sampling hook for {Name} resolved outside its verified site");
        }
    }

    private List<SamplingCorrection> PrepareSamplingCorrections(CancellationToken token)
    {
        ValidateSamplingLayouts();
        Instruction workerCall = ReadSamplingInstructions(sigScanner.ScanUniqueText(SamplingWorkerSignature, token))[0];
        if (workerCall.Code != Code.Call_rel32_64)
            throw new InvalidOperationException("Animation sampling worker call has changed");
        Instruction[] code = ReadSamplingInstructions((nint)workerCall.NearBranchTarget);
        nint[] calls = ReferencePosePatches.Select(patch => sigScanner.ScanUniqueText(patch.Signature, token)).ToArray();
        int mapperOffset = ValidateReferencePoseFrame(code, calls);
        var corrections = new List<SamplingCorrection>(ReferencePosePatches.Length + TrackMapPatches.Length);
        for (int i = 0; i < ReferencePosePatches.Length; ++i)
        {
            var patch = ReferencePosePatches[i];
            nint call = calls[i];
            Instruction instruction = code.Single(instruction => instruction.IP == (ulong)call);
            if (instruction.NearBranchTarget != (ulong)sigScanner.ScanUniqueText(patch.Callee, token))
                throw new InvalidOperationException($"Unexpected sampling call for {patch.Name}");
            corrections.Add(new(call, BuildReferencePoseCorrection(patch.Argument, mapperOffset), patch.Name));
        }
        PrepareTrackMapCorrections(corrections, token);
        return corrections;
    }

    private void EnableSamplingCorrections(List<SamplingCorrection> corrections)
    {
        try
        {
            foreach (var correction in corrections)
            {
                var hook = new AsmHook(correction.Address, correction.Code, correction.Name);
                _samplingHooks.Add(hook);
                correction.ValidateHookAddress(hook.Address);
            }
            foreach (var hook in _samplingHooks)
                hook.Enable();
            _samplingCorrectionsEnabled = true;
        }
        catch
        {
            DisposeSamplingCorrections();
            throw;
        }
    }

    private Instruction[] ReadSamplingInstructions(nint address)
        => NativeExecutableCodeMemory.ReadInstructions(address,
            sigScanner.Module.BaseAddress + (nint)sigScanner.TextSectionOffset, sigScanner.TextSectionSize, sigScanner.TextSectionBase);

    internal static int ValidateReferencePoseFrame(Instruction[] code, nint[] calls)
    {
        Instruction initialize = MapperLocalInitialization.MatchUnique(code)[1];
        Instruction assign = MapperLocalAssignment.MatchUnique(code)[4];
        int mapperOffset = unchecked((int)initialize.MemoryDisplacement64);
        if (assign.IP <= initialize.IP || unchecked((int)assign.MemoryDisplacement64) != mapperOffset || calls.Length == 0)
            throw new InvalidOperationException("Animation mapper local has changed");
        ulong firstCall = (ulong)calls.Min();
        ulong lastCall = (ulong)calls.Max();
        if (assign.IP >= firstCall || calls.Any(call => !code.Any(instruction =>
                instruction.IP == (ulong)call && instruction.Code == Code.Call_rel32_64)))
            throw new InvalidOperationException("Animation sampling call is outside the verified worker body");

        var infoFactory = new InstructionInfoFactory();
        int frameWrites = 0;
        for (int i = 0; i < code.Length && code[i].IP <= lastCall; ++i)
        {
            Instruction instruction = code[i];
            ref readonly InstructionInfo info = ref infoFactory.GetInfo(in instruction);
            foreach (UsedRegister register in info.GetUsedRegisters())
            {
                if (register.Register.GetFullRegister() != Register.RBP || !Writes(register.Access))
                    continue;
                if (instruction.IP >= initialize.IP || instruction.Code != Code.Lea_r64_m || instruction.Op0Register != Register.RBP
                    || instruction.MemoryBase != Register.RSP || instruction.MemoryIndex != Register.None)
                    throw new InvalidOperationException("Animation sampling frame register has changed");
                ++frameWrites;
            }
            foreach (UsedMemory memory in info.GetUsedMemory())
            {
                if (memory.Base != Register.RBP || memory.Index != Register.None || !Writes(memory.Access))
                    continue;
                long start = unchecked((long)memory.Displacement);
                if (start < (long)mapperOffset + sizeof(long) && start + memory.MemorySize.GetSize() > mapperOffset
                    && instruction.IP != initialize.IP && instruction.IP != assign.IP)
                    throw new InvalidOperationException("Animation mapper local is overwritten before sampling");
            }
        }
        if (frameWrites != 1)
            throw new InvalidOperationException("Animation sampling frame was not established");
        return mapperOffset;

        static bool Writes(OpAccess access)
            => access is OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite;
    }

    internal static byte[] BuildReferencePoseCorrection(ReferencePoseArgument argument, int mapperOffset)
    {
        byte[] write = argument switch
        {
            ReferencePoseArgument.Third => [0x4D, 0x89, 0xD8], // mov r8, r11
            ReferencePoseArgument.Fifth => [0x4C, 0x89, 0x5C, 0x24, 0x20],
            ReferencePoseArgument.Tenth => [0x4C, 0x89, 0x5C, 0x24, 0x48],
            _ => throw new ArgumentOutOfRangeException(nameof(argument)),
        };
        byte[] load = mapperOffset is >= sbyte.MinValue and <= sbyte.MaxValue
            ? [0x4C, 0x8B, 0x5D, unchecked((byte)mapperOffset)]
            : [0x4C, 0x8B, 0x9D, .. BitConverter.GetBytes(mapperOffset)];
        return
        [
            .. load, // mov r11, [rbp+mapperOffset]
            0x4D, 0x85, 0xDB, 0x74, (byte)(18 + write.Length),
            0x4D, 0x8B, 0x5B, 0x10, // mov r11, [r11+10h]: source skeleton
            0x4D, 0x85, 0xDB, 0x74, (byte)(9 + write.Length),
            0x4D, 0x8B, 0x5B, 0x38, // mov r11, [r11+38h]: source reference pose
            0x4D, 0x85, 0xDB, 0x74, (byte)write.Length,
            .. write,
        ];
    }

    private void DisposeSamplingCorrections()
    {
        _samplingCorrectionsEnabled = false;
        foreach (var hook in _samplingHooks)
            hook.Dispose();
        _samplingHooks.Clear();
    }
}
