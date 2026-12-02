using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System.Numerics;

namespace LightlessSync.Utils;

public enum NativeObjectDrawCondition
{
    None,
    ObjectZero,
    DrawObjectZero,
    RenderFlags,
    ModelInSlotLoaded,
    ModelFilesInSlotLoaded,
}

internal static unsafe class NativeGameObjectUtils
{
    internal static readonly int NameplateVisibilityBit = BitOperations.TrailingZeroCount((ulong)VisibilityFlags.Nameplate);

    public const ulong InvalidGameObjectId = ulong.MaxValue;

    public static bool IsValidObjectTableEntry(GameObject* gameObject, int objectIndex)
        => gameObject != null
            && objectIndex >= 0
            && objectIndex <= ushort.MaxValue
            && gameObject->ObjectIndex == objectIndex;

    public static bool TryGetGameObjectByIndex(ushort objectIndex, nint expectedAddress, out GameObject* gameObject)
    {
        gameObject = null;
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return false;

        var objects = manager->Objects.IndexSorted;
        if (objectIndex >= objects.Length)
            return false;

        var candidate = objects[objectIndex].Value;
        if (!IsValidObjectTableEntry(candidate, objectIndex))
            return false;

        if (expectedAddress != nint.Zero && (nint)candidate != expectedAddress)
            return false;

        gameObject = candidate;
        return true;
    }

    public static bool TryGetLiveGameObjectByAddress(nint address, bool isWine, out GameObject* gameObject)
    {
        gameObject = null;
        if (address == nint.Zero || !PtrGuard.TryRead(address, isWine, out GameObject snapshot))
            return false;

        return TryGetGameObjectByIndex(snapshot.ObjectIndex, address, out gameObject);
    }

    public static bool TryGetLocalPlayer(out Character* character)
    {
        character = null;
        if (!TryGetGameObjectByIndex(0, nint.Zero, out var gameObject))
            return false;

        if (gameObject->ObjectKind != ObjectKind.Pc || !ActorEntityIdUtils.IsValid(gameObject->EntityId))
            return false;

        character = (Character*)gameObject;
        return true;
    }

    public static NativeObjectDrawCondition GetDrawCondition(GameObject* gameObject, bool isWine)
    {
        if (gameObject == null)
            return NativeObjectDrawCondition.ObjectZero;

        var drawObjectAddress = (nint)gameObject->DrawObject;
        if (!PtrGuard.LooksLikePtr(drawObjectAddress, isWine))
            return NativeObjectDrawCondition.DrawObjectZero;

        if (IsLoadingRenderFlags(gameObject->RenderFlags))
            return NativeObjectDrawCondition.RenderFlags;

        if (!PtrGuard.TryRead(drawObjectAddress, isWine, out CharacterBase characterBase))
            return NativeObjectDrawCondition.DrawObjectZero;

        if (characterBase.HasModelInSlotLoaded != 0)
            return NativeObjectDrawCondition.ModelInSlotLoaded;

        if (characterBase.HasModelFilesInSlotLoaded != 0)
            return NativeObjectDrawCondition.ModelFilesInSlotLoaded;

        return NativeObjectDrawCondition.None;
    }

    public static bool IsLoadingRenderFlags(VisibilityFlags renderFlags)
        => (renderFlags & VisibilityFlags.Nameplate) != VisibilityFlags.None;
}
