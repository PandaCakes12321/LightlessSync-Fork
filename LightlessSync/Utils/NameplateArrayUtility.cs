using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace LightlessSync.Utils;

internal static unsafe class NameplateArrayUtility
{
    /// <summary> Requests text, color and baked texture updates on the framework thread. </summary>
    internal static void RequestRedraw(NumberArrayData* numbers)
    {
        if (numbers == null || numbers->IntArray == null || numbers->Size < sizeof(NamePlateNumberArray) / sizeof(int))
            return;

        var data = (NamePlateNumberArray*)numbers->IntArray;
        var count = Math.Clamp(data->ActiveNamePlateCount, 0, AddonNamePlate.NumNamePlateObjects);
        for (var i = 0; i < count; ++i)
            data->ObjectData[i].UpdateFlags |= 3;
        data->ForceNamePlateRebake = true;
        numbers->UpdateState = 2;
    }

    /// <summary> Requests a normal nameplate pass without flagging any plate.</summary>
    internal static void RequestUpdate(NumberArrayData* numbers)
    {
        if (numbers == null || numbers->IntArray == null || numbers->Size < sizeof(NamePlateNumberArray) / sizeof(int))
            return;

        if (numbers->UpdateState == 0)
            numbers->UpdateState = 1;
    }
}
