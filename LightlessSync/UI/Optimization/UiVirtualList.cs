using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ImSharp;
using System.Numerics;

namespace LightlessSync.UI.Optimization;

internal readonly record struct UiVirtualListOptions(float ItemHeight)
{
    public float ItemSpacingY { get; init; }
    public bool DrawTrailingSpacing { get; init; }

    public static UiVirtualListOptions Rows(float itemHeight, float itemSpacingY = 0f)
        => new(MathF.Max(1f, itemHeight))
        {
            ItemSpacingY = MathF.Max(0f, itemSpacingY),
        };

    public static UiVirtualListOptions TableRows(float contentHeight)
        => Rows(MathF.Ceiling(contentHeight + 2f * ImGui.GetStyle().CellPadding.Y));
}

internal readonly record struct UiVirtualListRange(int First, int Last, float LeadingHeight, float TrailingHeight);

internal sealed class UiVariableListLayout
{
    private float[] _offsets = [0f];

    public int Count => _offsets.Length - 1;

    public void Rebuild(int count, Func<int, float> getItemHeight)
    {
        if (_offsets.Length != count + 1)
            _offsets = new float[count + 1];

        _offsets[0] = 0f;
        for (var index = 0; index < count; ++index)
            _offsets[index + 1] = _offsets[index] + MathF.Max(1f, getItemHeight(index));
    }

    public UiVirtualListRange GetVisibleRange(float clipMin, float clipMax)
    {
        if (Count == 0)
            return default;

        var bottomSearch = Array.BinarySearch(_offsets, 1, Count, clipMin);
        var first = Math.Clamp((bottomSearch >= 0 ? bottomSearch : ~bottomSearch) - 1, 0, Count);
        var topSearch = Array.BinarySearch(_offsets, 0, Count, clipMax);
        var last = Math.Clamp(topSearch >= 0 ? topSearch + 1 : ~topSearch, first, Count);
        return new UiVirtualListRange(
            first,
            last,
            _offsets[first],
            _offsets[Count] - _offsets[last]);
    }
}

internal static class UiVirtualList
{
    public static void DrawVariable<TItem>(
        IReadOnlyList<TItem> items,
        UiVariableListLayout layout,
        Action<TItem, int> drawItem)
    {
        if (items.Count == 0)
            return;

        var originY = ImGui.GetCursorScreenPos().Y;
        var drawList = ImGui.GetWindowDrawList();
        var range = layout.GetVisibleRange(
            drawList.GetClipRectMin().Y - originY,
            drawList.GetClipRectMax().Y - originY);

        AddVerticalSpace(range.LeadingHeight);
        for (var index = range.First; index < range.Last; ++index)
            drawItem(items[index], index);
        AddVerticalSpace(range.TrailingHeight);
    }

    private static void AddVerticalSpace(float height)
    {
        if (height <= 0f)
            return;

        Vector2 start = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(0f, height));
        ImGui.SetCursorScreenPos(start with { Y = start.Y + height });
    }

    public static void Draw<TItem>(
        IReadOnlyList<TItem> items,
        UiVirtualListOptions options,
        Action<TItem, int> drawItem)
        => DrawItems(items, options, drawItem, drawTableRows: false);

    public static void DrawTableRows<TItem>(
        IReadOnlyList<TItem> items,
        UiVirtualListOptions options,
        Action<TItem, int> drawColumns)
        => DrawItems(items, options, drawColumns, drawTableRows: true);

    public static void DrawWithFrameStyle<TItem>(
        IReadOnlyList<TItem> items,
        UiVirtualListOptions options,
        Action<TItem, int> drawItem,
        float frameRounding = 8f,
        float frameBorderSize = 1f)
    {
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, frameRounding);
        using var border = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, frameBorderSize);
        Draw(items, options, drawItem);
    }

    public static void DrawChildWithFrameStyle<TItem>(
        string id,
        IReadOnlyList<TItem> items,
        UiVirtualListOptions options,
        Action<TItem, int> drawItem,
        Vector2 size = default,
        bool border = false,
        ImGuiWindowFlags flags = ImGuiWindowFlags.None,
        float frameRounding = 8f,
        float frameBorderSize = 1f)
    {
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, frameRounding);
        using var frameBorder = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, frameBorderSize);
        using var child = ImRaii.Child(id, size, border, flags);
        if (child)
        {
            Draw(items, options, drawItem);
        }
    }

    public static void DrawRemainingChild<TItem>(
        string id,
        IReadOnlyList<TItem> items,
        UiVirtualListOptions options,
        Action<TItem, int> drawItem,
        bool border = true,
        ImGuiWindowFlags flags = ImGuiWindowFlags.None)
    {
        var height = MathF.Max(options.ItemHeight, ImGui.GetContentRegionAvail().Y);
        using var child = ImRaii.Child(id, new Vector2(0f, height), border, flags);
        if (child)
        {
            Draw(items, options, drawItem);
        }
    }

    public static void Draw(
        int count,
        UiVirtualListOptions options,
        Action<int> drawItem)
    {
        if (count <= 0)
        {
            return;
        }

        var itemSpacingY = MathF.Max(0f, options.ItemSpacingY);
        using var zeroItemSpacing = itemSpacingY > 0f
            ? ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f))
            : default;
        using var clipper = new Im.ListClipper(count, MathF.Max(1f, options.ItemHeight + itemSpacingY));
        while (clipper.Step())
        {
            for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; ++index)
            {
                drawItem(index);
                if (itemSpacingY > 0f && (options.DrawTrailingSpacing || index + 1 < count))
                {
                    ImGui.Dummy(new Vector2(0f, itemSpacingY));
                }
            }
        }
    }

    private static void DrawItems<TItem>(
        IReadOnlyList<TItem> items,
        UiVirtualListOptions options,
        Action<TItem, int> drawItem,
        bool drawTableRows)
    {
        var count = items.Count;
        if (count <= 0)
        {
            return;
        }

        var itemSpacingY = MathF.Max(0f, options.ItemSpacingY);
        using var zeroItemSpacing = itemSpacingY > 0f
            ? ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f))
            : default;
        using var clipper = new Im.ListClipper(count, MathF.Max(1f, options.ItemHeight + itemSpacingY));
        while (clipper.Step())
        {
            for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; ++index)
            {
                if (drawTableRows)
                {
                    ImGui.TableNextRow(ImGuiTableRowFlags.None, options.ItemHeight);
                }

                drawItem(items[index], index);
                if (itemSpacingY > 0f && (options.DrawTrailingSpacing || index + 1 < count))
                {
                    ImGui.Dummy(new Vector2(0f, itemSpacingY));
                }
            }
        }
    }
}
