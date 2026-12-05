using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Style;
using System.Numerics;
using static LightlessSync.UI.Style.PopupSurfaceStyle;

namespace LightlessSync.UI.Tooltips;

internal static class TooltipRenderer
{
    public static void Draw(TooltipContent content, float maximumWidth = 380f)
    {
        if (content.Title.Length == 0 && content.Blocks.Count == 0)
            return;

        float scale = ImGuiHelpers.GlobalScale;
        using var font = ImRaii.PushFont(UiBuilder.DefaultFont);
        float padding = 10f * scale;
        float gap = 20f * scale;
        float iconWidth = ImGui.GetFontSize() + 7f * scale;
        float limit = MathF.Min(maximumWidth * scale, ImGui.GetMainViewport().WorkSize.X - 16f * scale);
        float width = TooltipSizing.ContentWidth(content, Measure, limit - padding * 2f, gap, iconWidth, TooltipTable.ColumnGap * scale);

        DrawWindow(() => DrawBody(content, width, scale, iconWidth), width + padding * 2f);
    }

    public static void DrawCustom(Action body, float fixedWidth = 0f, Vector2? padding = null, Vector2? spacing = null)
    {
        using var font = ImRaii.PushFont(UiBuilder.DefaultFont);
        DrawWindow(body, fixedWidth * ImGuiHelpers.GlobalScale, padding, spacing);
    }

    private static void DrawWindow(Action body, float width, Vector2? padding = null, Vector2? spacing = null)
    {
        float scale = ImGuiHelpers.GlobalScale;
        using var surface = new PopupSurfaceStyle();
        using var windowPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, (padding ?? new Vector2(10f, 8f)) * scale);
        using var itemSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, (spacing ?? new Vector2(8f, 3f)) * scale);
        using var colors = ImRaii.PushColor(ImGuiCol.Text, TextColor).Push(ImGuiCol.Separator, Rule);

        // Set the next window size if a fixed width is provided
        if (width > 0f)
            ImGui.SetNextWindowSize(new Vector2(width, 0f));
        using var tooltip = ImRaii.Tooltip();

        if (tooltip.Alive)
            body();
    }

    private static void DrawBody(TooltipContent content, float width, float scale, float iconWidth)
    {
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector2 start = ImGui.GetCursorScreenPos();
        Vector2 cursor = start;

        if (content.Title.Length > 0)
        {
            float inset = content.Icon == FontAwesomeIcon.None ? 0f : iconWidth;
            float statusWidth = MathF.Min(Measure(content.Status), width * 0.4f);
            float titleWidth = MathF.Max(1f, width - inset - (statusWidth > 0f ? statusWidth + 14f * scale : 0f));
            float height = MathF.Max(MeasureWrapped(content.Title, titleWidth).Y,
                content.Status.Length > 0 ? MeasureWrapped(content.Status, MathF.Max(1f, statusWidth)).Y : 0f);
            Vector2 min = start - new Vector2(10f, 8f) * scale + new Vector2(scale);
            Vector2 max = new(start.X + width + 9f * scale, min.Y + height + 14f * scale);
            DrawHeaderBackground(draw, min, max);
            cursor.Y = min.Y + 7f * scale;

            if (content.Icon != FontAwesomeIcon.None)
            {
                using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
                draw.AddText(cursor, Color(TooltipTone.Accent), content.Icon.ToIconString());
            }

            Vector2 title = cursor + new Vector2(inset, 0f);
            Text(draw, content.Title, ref title, titleWidth, TooltipTone.Normal);
            Vector2 status = cursor + new Vector2(width - statusWidth, 0f);
            Text(draw, content.Status, ref status, statusWidth, content.StatusTone);
            cursor.Y = max.Y + (content.Blocks.Count > 0 ? 8f * scale : 0f);
        }

        int i = 0;
        while (i < content.Blocks.Count)
        {
            TooltipBlock block = content.Blocks[i];

            if (i > 0)
                cursor.Y += (block.Kind is TooltipBlockKind.Section or TooltipBlockKind.Separator ? 9f : 4f) * scale;

            if (block.Kind == TooltipBlockKind.Row)
            {
                int end = i;
                float labels = 0f;
                float values = 0f;

                while (end < content.Blocks.Count && content.Blocks[end].Kind == TooltipBlockKind.Row)
                {
                    TooltipBlock row = content.Blocks[end++];
                    labels = MathF.Max(labels, Measure(row.Text) + (row.Secondary ? 10f * scale : 0f));
                    values = MathF.Max(values, Measure(row.Value) + Measure(row.ValueSuffix));
                }

                var columns = TooltipSizing.Columns(width, labels, values, 20f * scale);

                for (; i < end; ++i)
                {
                    TooltipBlock row = content.Blocks[i];
                    float indent = row.Secondary ? 10f * scale : 0f;
                    Vector2 left = cursor + new Vector2(indent, 0f);
                    float valueWidth = Measure(row.Value);
                    float fullValueWidth = valueWidth + Measure(row.ValueSuffix);
                    Vector2 right = cursor + new Vector2(width - MathF.Min(columns.Value, fullValueWidth), 0f);
                    Vector2 suffix = right;

                    Text(draw, row.Text, ref left, MathF.Max(1f, columns.Label - indent), TooltipTone.Muted);
                    Text(draw, row.Value, ref right, columns.Value, row.Tone);

                    if (row.ValueSuffix.Length > 0)
                    {
                        if (fullValueWidth <= columns.Value)
                            suffix.X += valueWidth;
                        else
                            suffix.Y = right.Y;
                        Text(draw, row.ValueSuffix, ref suffix,
                            fullValueWidth <= columns.Value ? columns.Value - valueWidth : columns.Value, TooltipTone.Muted);
                        right.Y = MathF.Max(right.Y, suffix.Y);
                    }

                    if (row.Secondary)
                        draw.AddLine(cursor, new Vector2(cursor.X, MathF.Max(left.Y, right.Y)), ImGui.GetColorU32(Rule), scale);
                    cursor.Y = MathF.Max(left.Y, right.Y);

                    if (i + 1 < end)
                        cursor.Y += 3f * scale;
                }
                continue;
            }
            else if (block.Kind is TooltipBlockKind.Section or TooltipBlockKind.Separator)
            {
                float offset = block.Kind == TooltipBlockKind.Section ? MathF.Min(width, Measure(block.Text) + 8f * scale) : 0f;
                float y = cursor.Y + (block.Kind == TooltipBlockKind.Section ? ImGui.GetFontSize() / 2f : 0f);
                draw.AddLine(new Vector2(cursor.X + offset, y), new Vector2(cursor.X + width, y), ImGui.GetColorU32(Rule), scale);
                Text(draw, block.Text, ref cursor, width, TooltipTone.Accent);

                if (block.Kind == TooltipBlockKind.Separator)
                    cursor.Y += 4f * scale;
            }
            else if (block.Kind == TooltipBlockKind.Shortcut)
            {
                if (i > 0 && content.Blocks[i - 1].Kind != TooltipBlockKind.Shortcut)
                {
                    cursor.Y += 6f * scale;
                }

                float inputWidth = TooltipSizing.ShortcutInputWidth(Measure(block.Text), width, scale);
                float keyWidth = inputWidth + 10f * scale;
                float keyHeight = MeasureWrapped(block.Text, MathF.Max(1f, inputWidth)).Y + 4f * scale;
                draw.AddRectFilled(cursor, cursor + new Vector2(keyWidth, keyHeight), ImGui.GetColorU32(Header), 3f * scale);
                draw.AddRect(cursor, cursor + new Vector2(keyWidth, keyHeight), ImGui.GetColorU32(Rule), 3f * scale);
                Vector2 input = cursor + new Vector2(5f, 2f) * scale;
                Vector2 action = cursor + new Vector2(keyWidth + 7f * scale, 2f * scale);

                Text(draw, block.Text, ref input, inputWidth, TooltipTone.Accent);
                Text(draw, block.Value, ref action, MathF.Max(1f, width - keyWidth - 7f * scale), TooltipTone.Muted);

                cursor.Y = MathF.Max(cursor.Y + keyHeight, action.Y);
            }
            else if (block.Table is { } table)
                DrawTable(draw, table, ref cursor, width, scale, iconWidth);
            else
                Cell(draw, new TooltipCell(block.Text, block.Tone, block.Icon, block.Color), ref cursor, width, iconWidth);
            ++i;
        }
        ImGui.Dummy(new Vector2(width, cursor.Y - start.Y));
    }

    private static float Measure(string text) => text.Length == 0 ? 0f : ImGui.CalcTextSize(text).X;

    private static Vector2 MeasureWrapped(string text, float width)
        => ImGui.CalcTextSize(text, false, TooltipSizing.WrapWidth(Measure(text), width));

    private static void DrawTable(ImDrawListPtr draw, TooltipTable table, ref Vector2 cursor, float width, float scale, float iconWidth)
    {
        float gap = TooltipTable.ColumnGap * scale;
        float[] columns = table.MeasureColumns(Measure, iconWidth);
        float available = MathF.Max(1f, width - gap * (columns.Length - 1));
        float factor = MathF.Min(1f, available / MathF.Max(1f, columns.Sum()));

        for (int column = 0; column < columns.Length; ++column)
            columns[column] *= factor;

        if (table.HasHeadings)
        {
            float x = cursor.X;
            float bottom = cursor.Y;

            for (int column = 0; column < columns.Length; ++column)
            {
                Vector2 cell = new(x, cursor.Y);
                Text(draw, table.Headings[column] ?? string.Empty, ref cell, columns[column], TooltipTone.Muted);
                bottom = MathF.Max(bottom, cell.Y);
                x += columns[column] + gap;
            }

            cursor.Y = bottom + 3f * scale;
        }

        foreach (TooltipCell[] row in table.Rows)
        {
            float x = cursor.X;
            float bottom = cursor.Y;

            for (int column = 0; column < columns.Length; ++column)
            {
                Vector2 cell = new(x, cursor.Y);
                Cell(draw, row[column], ref cell, columns[column], iconWidth);
                bottom = MathF.Max(bottom, cell.Y);
                x += columns[column] + gap;
            }

            cursor.Y = bottom + 3f * scale;
        }
        cursor.Y -= 3f * scale;
    }

    private static void Cell(ImDrawListPtr draw, TooltipCell cell, ref Vector2 cursor, float width, float iconWidth)
    {
        Vector2 text = cursor;

        if (cell.Icon != FontAwesomeIcon.None)
        {
            using var font = ImRaii.PushFont(UiBuilder.IconFont);
            draw.AddText(cursor, cell.Color is { } color ? ImGui.GetColorU32(color) : Color(cell.Tone), cell.Icon.ToIconString());
            text.X += iconWidth;
            width -= iconWidth;
        }

        Text(draw, cell.Text ?? string.Empty, ref text, width, cell.Tone, cell.Color);
        cursor.Y = cell.Icon == FontAwesomeIcon.None ? text.Y : MathF.Max(text.Y, cursor.Y + ImGui.GetTextLineHeight());
    }

    private static uint Color(TooltipTone tone) => ImGui.GetColorU32(tone switch
    {
        TooltipTone.Muted => Muted,
        TooltipTone.Accent => Accent,
        TooltipTone.Positive => new Vector4(0.58f, 0.78f, 0.62f, 1f),
        TooltipTone.Warning => new Vector4(0.82f, 0.74f, 0.52f, 1f),
        TooltipTone.Negative => new Vector4(0.9f, 0.45f, 0.45f, 1f),
        TooltipTone.Enabled => new Vector4(0.63f, 0.78f, 0.65f, 1f),
        TooltipTone.Disabled => new Vector4(0.91f, 0.84f, 0.40f, 1f),
        _ => TextColor,
    });

    private static void Text(ImDrawListPtr draw, string text, ref Vector2 cursor, float width, TooltipTone tone, Vector4? color = null)
    {
        if (text.Length == 0)
            return;

        width = TooltipSizing.WrapWidth(Measure(text), width);
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), cursor, color is { } value ? ImGui.GetColorU32(value) : Color(tone), text, width);
        cursor.Y += ImGui.CalcTextSize(text, false, width).Y;
    }
}
