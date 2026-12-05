using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.NativeWrapper;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace LightlessSync.UI.ServerInfoBar;

[SuppressMessage("Code Smell", "S6640", Justification = "Refreshing a visible game tooltip requires CS. Node pointers stay within the current framework callback.")]
internal static unsafe class ServerInfoBarTooltip
{
    private enum TargetMatch { Unrelated, Overlap, Owned }

    internal static bool TryUpdate(AtkUnitBasePtr handle, IDtrBarEntry entry, SeString? tooltip)
    {
        if (!handle.IsReady || !handle.IsVisible || entry.UserHidden)
            return true;

        var stage = AtkStage.Instance();
        if (stage == null)
            return true;
        var addon = (AtkUnitBase*)handle.Address;
        ref var manager = ref stage->TooltipManager;
        var target = manager.TargetNode;
        if (target == null || manager.ParentAddonId != addon->Id || manager.TooltipType != (byte)AtkTooltipType.Text)
            return true;

        var match = MatchTarget(addon, target, entry);
        if (match != TargetMatch.Owned)
            return match != TargetMatch.Overlap;

        if (tooltip is null)
            manager.HideTooltip(addon->Id);
        else
            manager.ShowTooltip(addon->Id, target, tooltip.EncodeWithNullTerminator());
        return true;
    }

    private static TargetMatch MatchTarget(AtkUnitBase* addon, AtkResNode* target, IDtrBarEntry entry)
    {
        // Only dereference nodes in this draw list.
        if (addon->RootNode == null || addon->UldManager.NodeList == null)
            return TargetMatch.Unrelated;

        var nodes = addon->UldManager.Nodes;
        if (!nodes.Contains((Pointer<AtkResNode>)target) || !IsVisibleEntryNode(target, addon->RootNode)
            || target->Width == 0 || target->Height == 0)
            return TargetMatch.Unrelated;

        var (min, max) = entry.ScreenBounds;
        if (min != new Vector2(target->ScreenX, target->ScreenY) || max != min + new Vector2(target->Width, target->Height))
            return TargetMatch.Unrelated;

        // Two entries can briefly overlap during layout. Leave the current tooltip alone until they separate.
        foreach (var candidate in nodes)
        {
            var node = candidate.Value;
            if (node != target && IsVisibleEntryNode(node, addon->RootNode) && new Vector2(node->ScreenX, node->ScreenY) == min
                && node->Width == target->Width && node->Height == target->Height)
                return TargetMatch.Overlap;
        }
        return TargetMatch.Owned;
    }

    private static bool IsVisibleEntryNode(AtkResNode* node, AtkResNode* root)
        => node != null && node->ParentNode == root && node->Type == NodeType.Text && (node->NodeFlags & NodeFlags.Visible) != 0;
}
