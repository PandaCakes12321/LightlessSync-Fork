using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Iced.Intel;
using LightlessSync.Interop.NativeCode;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.ActorTracking;

[SuppressMessage("Code Smell", "S6640", Justification = "CS exposes the vtable addresses as pointers.")]
internal readonly record struct NativeRedrawHookTargets(nint ModelStaging, nint Visibility)
{
    private const string ModelStagingEntry =
        "40 53 55 41 55 41 56 41 57 48 83 EC 40 48 8B 05 ?? ?? ?? ?? 48 8B D9 41 B6 02 45 0F B6 FE";
    private const string ModelStagingCaller =
        "E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 39 BB F8 02 00 00 75 08 48 8B CB";
    private const string VisibilityEntry =
        "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B D9 BD 01 00 00 00 8B CA 8B F2 48 D3 E5 "
        + "48 8B CB 48 23 AB 18 01 00 00 E8 ?? ?? ?? ?? 0F B6 F8";
    private const int ClearVisibilitySlot = 39;

    internal static unsafe NativeRedrawHookTargets Resolve(ISigScanner scanner, CancellationToken token)
    {
        var model = scanner.ScanUniqueText(ModelStagingEntry, token);
        var modelCaller = scanner.ScanUniqueText(ModelStagingCaller, token);
        var modelCall = ReadCode(modelCaller)[0];
        if (modelCall.Code != Code.Call_rel32_64 || modelCall.NearBranchTarget != (ulong)model
            || Marshal.OffsetOf<CharacterBase>(nameof(CharacterBase.HasModelInSlotLoaded)) != 0x2F8
            || Marshal.OffsetOf<CharacterBase>(nameof(CharacterBase.HasModelFilesInSlotLoaded)) != 0x2FC)
            throw new InvalidOperationException("Native redraw model staging contract has changed.");

        var visibility = scanner.ScanUniqueText(VisibilityEntry, token);
        var gameObjectClear = ReadSlot((nint)GameObject.StaticVirtualTablePointer);
        if (visibility != ReadSlot((nint)Character.StaticVirtualTablePointer)
            || visibility != ReadSlot((nint)BattleChara.StaticVirtualTablePointer)
            || visibility == gameObjectClear
            || Marshal.OffsetOf<GameObject>(nameof(GameObject.RenderFlags)) != 0x118)
            throw new InvalidOperationException("Native redraw visibility vtable or layout has changed.");

        ValidateVisibilityContract(ReadCode(visibility), ReadCode(gameObjectClear), gameObjectClear);
        return new NativeRedrawHookTargets(model, visibility);

        Instruction[] ReadCode(nint address)
            => NativeExecutableCodeMemory.ReadInstructions(address,
                scanner.Module.BaseAddress + (nint)scanner.TextSectionOffset, scanner.TextSectionSize, scanner.TextSectionBase);

        nint ReadSlot(nint table)
        {
            var rdata = scanner.Module.BaseAddress + (nint)scanner.RDataSectionOffset;
            int slotOffset = ClearVisibilitySlot * IntPtr.Size;
            if (rdata == scanner.Module.BaseAddress || table < rdata
                || table - rdata > scanner.RDataSectionSize - slotOffset - IntPtr.Size)
                throw new InvalidOperationException("Native redraw visibility vtable is outside the read-only data section.");

            return Marshal.ReadIntPtr(table, slotOffset);
        }
    }

    internal static void ValidateVisibilityContract(Instruction[] wrapper, Instruction[] gameObjectClear, nint baseTarget)
    {
        var baseCall = Array.Find(wrapper, static instruction => instruction.Code == Code.Call_rel32_64);
        if (baseCall.Code != Code.Call_rel32_64 || baseCall.NearBranchTarget != (ulong)baseTarget
            || !gameObjectClear.Any(static instruction =>
                instruction.Code == Code.Movzx_r32_rm8
                && instruction.Op0Register == Register.EDX && instruction.Op1Register == Register.R8L)
            || !wrapper.Any(static instruction => instruction.Code == Code.Movzx_r32_rm8
                && instruction.Op0Register == Register.EAX && instruction.Op1Register == Register.DIL))
            throw new InvalidOperationException("Native redraw visibility call or return contract has changed.");
    }
}
