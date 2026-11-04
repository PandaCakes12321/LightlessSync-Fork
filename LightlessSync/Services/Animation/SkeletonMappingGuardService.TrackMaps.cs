using Dalamud.Hooking;
using Iced.Intel;
using LightlessSync.Interop.NativeCode;

namespace LightlessSync.Services.Animation;

internal sealed partial class SkeletonMappingGuardService
{
    internal enum TrackMapRead { Transforms, Floats, BoneMask }

    private const string TrackMapScannerSignature = "48 85 C9 74 ?? 80 7C 24 ?? 00 75 ?? 45 8D 51";

    private static readonly (string Name, string Signature, TrackMapRead Read, NativeInstructionPattern Pattern)[] TrackMapPatches =
    [
        ("transform map read count", "4D 8B 06 49 8B CE 8B D8 41 FF 50 ?? 44 8B 85", TrackMapRead.Transforms,
            CreateTrackMapReadPattern(TrackMapRead.Transforms)),
        ("float map read count", "49 8B 3E 49 8B CE 8B D8", TrackMapRead.Floats,
            CreateTrackMapReadPattern(TrackMapRead.Floats)),
        ("bone mask map read count", "48 8B 06 48 8B CE FF 50 ?? 48 8B 4E ?? 4C 8B D0", TrackMapRead.BoneMask,
            CreateBoneMaskReadPattern()),
    ];

    private static NativeInstructionPattern CreateTrackMapReadPattern(TrackMapRead read)
    {
        bool floats = read == TrackMapRead.Floats;
        Register vtable = floats ? Register.RDI : Register.R8;
        return new NativeInstructionPattern(
            [
                Instruction.Create(Code.Mov_r64_rm64, vtable, new MemoryOperand(Register.R14)),
                Instruction.Create(Code.Mov_r64_rm64, Register.RCX, Register.R14),
                Instruction.Create(Code.Mov_r32_rm32, Register.EBX, Register.EAX),
                Instruction.Create(Code.Call_rm64, new MemoryOperand(vtable, floats ? 0x70 : 0x60)),
                Instruction.Create(Code.Mov_r32_rm32, Register.R8D, new MemoryOperand(Register.RBP, floats ? 0x140 : 0x130)),
                Instruction.Create(Code.Mov_r32_rm32, Register.R9D, Register.EBX),
                Instruction.Create(Code.Mov_r64_rm64, Register.RCX, Register.RAX),
                floats
                    ? Instruction.Create(Code.Mov_rm8_imm8, new MemoryOperand(Register.RSP, 0x20), 0)
                    : Instruction.Create(Code.Mov_rm8_r8, new MemoryOperand(Register.RSP, 0x20), Register.DIL),
                Instruction.Create(Code.Mov_r64_rm64, Register.RDX, Register.RSI),
                Instruction.CreateBranch(Code.Call_rel32_64, 0),
            ],
            [(4, NativeInstructionRule.MemoryDisplacement), (9, NativeInstructionRule.CallTarget)], allowNopPadding: true);
    }

    private static NativeInstructionPattern CreateBoneMaskReadPattern()
    {
        var template = new Assembler(64);
        Label clearWeights = template.CreateLabel();
        Label lookup = template.CreateLabel();
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RAX, new MemoryOperand(Register.RSI)));
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RCX, Register.RSI));
        template.AddInstruction(Instruction.Create(Code.Call_rm64, new MemoryOperand(Register.RAX, 0x60)));
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RCX, new MemoryOperand(Register.RSI, 0x38)));
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.R10, Register.RAX));
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RDX, new MemoryOperand(Register.RCX, 0x18)));
        template.AddInstruction(Instruction.Create(Code.Mov_r32_rm32, Register.R9D, new MemoryOperand(Register.RDX, 0x18)));
        template.AddInstruction(Instruction.Create(Code.Xor_r32_rm32, Register.EDX, Register.EDX));
        template.AddInstruction(Instruction.Create(Code.Mov_r32_rm32, Register.R8D, Register.EDX));
        template.AddInstruction(Instruction.Create(Code.Test_rm32_r32, Register.R9D, Register.R9D));
        int emptyWeightsBranch = template.Instructions.Count;
        template.je(lookup);
        template.Label(ref clearWeights);
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RCX, new MemoryOperand(Register.RSI, 0x18)));
        template.AddInstruction(Instruction.Create(Code.Movsxd_r64_rm32, Register.RDX, Register.R8D));
        template.AddInstruction(Instruction.Create(Code.Inc_rm32, Register.R8D));
        template.AddInstruction(Instruction.Create(Code.Mov_rm8_imm8, new MemoryOperand(Register.RDX, Register.RCX, 1, 0, 0), 0));
        template.AddInstruction(Instruction.Create(Code.Cmp_r32_rm32, Register.R8D, Register.R9D));
        int clearWeightsBranch = template.Instructions.Count;
        template.jb(clearWeights);
        template.AddInstruction(Instruction.Create(Code.Xor_r32_rm32, Register.EDX, Register.EDX));
        template.Label(ref lookup);
        int lookupFrameLoad = template.Instructions.Count;
        template.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RAX, new MemoryOperand(Register.R13, 0x190)));
        return new NativeInstructionPattern(template.Instructions,
            [(emptyWeightsBranch, NativeInstructionRule.InternalBranch), (clearWeightsBranch, NativeInstructionRule.InternalBranch),
                (lookupFrameLoad, NativeInstructionRule.MemoryDisplacement)], allowNopPadding: true);
    }

    private void PrepareTrackMapCorrections(CancellationToken token)
    {
        nint scanner = ResolveUniqueSamplingAddress(TrackMapScannerSignature, token);
        foreach (var patch in TrackMapPatches)
        {
            nint match = ResolveUniqueSamplingAddress(patch.Signature, token);
            Instruction[] code = NativeExecutableCodeMemory.ReadInstructions(match,
                sigScanner.Module.BaseAddress + (nint)sigScanner.TextSectionOffset, sigScanner.TextSectionSize);
            Instruction instruction = FindTrackMapCorrection(code, patch.Read);
            nint address = (nint)instruction.IP;
            if (patch.Read != TrackMapRead.BoneMask)
            {
                nint target = (nint)instruction.NearBranchTarget;
                if (target != scanner)
                    throw new InvalidOperationException("Animation map scan target has changed");
            }
            _samplingHooks.Add(new AsmHook(address, BuildTrackMapCountCorrection(patch.Read), patch.Name));
        }
    }

    internal static Instruction FindTrackMapCorrection(Instruction[] code, TrackMapRead read)
    {
        NativeInstructionPattern pattern = TrackMapPatches.Single(patch => patch.Read == read).Pattern;
        Instruction[] matched = pattern.MatchUnique(code);
        if (matched[0].IP != code[0].IP)
            throw new InvalidOperationException("Animation map correction no longer follows its signature");
        return matched[^1];
    }

    internal static byte[] BuildTrackMapCountCorrection(TrackMapRead read)
    {
        byte[] clamp =
        [
            0x45, 0x85, 0xDB, 0x79, 0x03, 0x45, 0x31, 0xDB, // max(length, 0)
            0x45, 0x39, 0xD9, 0x45, 0x0F, 0x47, 0xCB,       // r9d = min(r9d, r11d)
        ];
        if (read == TrackMapRead.BoneMask)
        {
            return
            [
                0x45, 0x31, 0xDB, 0x4D, 0x85, 0xD2, 0x74, 0x1A, // null map has no readable entries
                0x4C, 0x8B, 0x9E, 0xB8, 0x00, 0x00, 0x00,       // default control mapper data
                0x4D, 0x85, 0xDB, 0x74, 0x06,
                0x45, 0x8B, 0x5B, 0x40, 0xEB, 0x08,             // generated destination map length
                0x4C, 0x8B, 0x5E, 0x38, 0x45, 0x8B, 0x5B, 0x28, // binding transform map length
                .. clamp,
            ];
        }
        if (read is not (TrackMapRead.Transforms or TrackMapRead.Floats))
            throw new ArgumentOutOfRangeException(nameof(read));

        byte dataOffset = read == TrackMapRead.Floats ? (byte)0x30 : (byte)0x20;
        return
        [
            0x48, 0x85, 0xC9, 0x74, (byte)(26 + clamp.Length),             // implicit maps retain native handling
            0x80, 0x7C, 0x24, 0x20, 0x00, 0x75, (byte)(19 + clamp.Length), // partitions bypass transform maps
            0x4D, 0x8B, 0x5E, 0x38, 0x4D, 0x85, 0xDB, 0x74, (byte)(10 + clamp.Length),
            0x49, 0x3B, 0x4B, dataOffset, 0x75, (byte)(4 + clamp.Length),  // bound only the binding's own map
            0x45, 0x8B, 0x5B, (byte)(dataOffset + 8),
            .. clamp,
        ];
    }
}
