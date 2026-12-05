using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tooltips;
using System.Numerics;

namespace LightlessSync.UI.Components;

/// <summary> draws the global mod filter pop up </summary>
internal sealed class GlobalModFilterUi
{
    private readonly record struct Option(GlobalModFilter Filter, FontAwesomeIcon Icon, string Tooltip);

    private const float ButtonSize = 44f;
    private const float ButtonRounding = 6f;
    private const string Explanation =
        "Global Mod Filter\n\n"
        + "Excludes selected mod types from every synced pair before downloading or when applying them.\n"
        + "This does not change pair permissions or affect what other users receive. Existing cached files are not deleted.\n"
        + "Changing a filter redraws and reapplies currently visible pairs.";

    private const string VanillaModeStatusLabel = "VANILLA MODE ON";

    private const string VanillaModeExplanation = "Vanilla Mode\n\n" +
                                                  "Makes everyone else appear vanilla (unmodded) to you. You stay connected and your own mods are still sent to others.\n" +
                                                  "Pulsar still works, unless SFX is filtered above or sound sync is paused for that pair.";

    private static readonly Option[] Options =
    [
        new(GlobalModFilter.Sound, FontAwesomeIcon.VolumeUp, "SFX"),
        new(GlobalModFilter.Animations, FontAwesomeIcon.Running, "Animations"),
        new(GlobalModFilter.Vfx, FontAwesomeIcon.Magic, "VFX"),
        new(GlobalModFilter.Mounts, FontAwesomeIcon.Horse, "Mount mods"),
        new(GlobalModFilter.Minions, FontAwesomeIcon.Paw, "Minion mods"),
        new(GlobalModFilter.FashionAccessories, FontAwesomeIcon.Umbrella, "Fashion accessory mods"),
        new(GlobalModFilter.Pets, FontAwesomeIcon.Dog, "Pet mods"),
    ];

    private readonly UiSharedService        _uiSharedService;
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator      _mediator;

    public GlobalModFilterUi(
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        LightlessMediator mediator)
    {
        _uiSharedService = uiSharedService;
        _configService   = configService;
        _mediator        = mediator;
    }

    /// <summary> sets vanilla mode and reapplies every active pair through the filter-changed path </summary>
    internal static void SetVanillaMode(LightlessConfigService configService, LightlessMediator mediator, bool enabled)
    {
        if (configService.Current.GlobalVanillaMode == enabled)
            return;

        configService.Current.GlobalVanillaMode = enabled;
        configService.Save();
        mediator.Publish(new GlobalModFilterChangedMessage());
    }

    public void DrawStatusRow(float width)
    {
        var vanillaMode = _configService.Current.GlobalVanillaMode;
        var filters = vanillaMode ? GlobalModFilter.None : _configService.Current.GlobalModFilter;
        var activeCount = 0;
        foreach (var option in Options)
        {
            if ((filters & option.Filter) != 0)
                activeCount++;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var inset = 6f * scale;
        var height = ImGui.GetFrameHeight();
        var iconSize = _uiSharedService.GetIconSize(FontAwesomeIcon.Filter);
        var chevronSize = _uiSharedService.GetIconSize(FontAwesomeIcon.ChevronDown);
        var slotWidth = ImGui.GetTextLineHeight() + inset;
        var label = vanillaMode ? VanillaModeStatusLabel : "Global mod filter";
        var labelWidth = ImGui.CalcTextSize(label).X;
        var textOffset = iconSize.X + inset * 2f;
        var iconsRight = width - chevronSize.X - inset * 2f;
        var showLabel = textOffset + labelWidth + inset + activeCount * slotWidth <= iconsRight;
        var min = ImGui.GetCursorScreenPos();
        bool clicked;
        using (ImRaii.PushColor(ImGuiCol.Button, Vector4.Zero)
            .Push(ImGuiCol.ButtonHovered, PopupSurfaceStyle.Header)
            .Push(ImGuiCol.ButtonActive, PopupSurfaceStyle.Rule))
            clicked = ImGui.Button("##global_mod_filter_status", new Vector2(MathF.Max(1f, width), height));
        var max = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();
        var vanillaColor = UIColors.Get("LightlessYellow");
        var accent = vanillaMode
            ? vanillaColor
            : activeCount > 0 ? PopupSurfaceStyle.Accent : PopupSurfaceStyle.Muted;
        if (vanillaMode)
            draw.AddRectFilled(min, max, ImGui.GetColorU32(vanillaColor.WithAlpha(hovered ? 0.22f : 0.14f)));
        draw.AddLine(new Vector2(min.X, max.Y), max, ImGui.GetColorU32(PopupSurfaceStyle.Rule), scale);
        if (showLabel)
            draw.AddText(min + new Vector2(textOffset, (height - ImGui.GetTextLineHeight()) * 0.5f),
                ImGui.GetColorU32(vanillaMode ? vanillaColor : PopupSurfaceStyle.Muted), label);

        string? hoveredType = null;
        using (_uiSharedService.IconFont.Push())
        {
            draw.AddText(min + new Vector2(inset, (height - iconSize.Y) * 0.5f), ImGui.GetColorU32(accent),
                _uiSharedService.GetIconText(FontAwesomeIcon.Filter));
            draw.AddText(new Vector2(max.X - inset - chevronSize.X, min.Y + (height - chevronSize.Y) * 0.5f),
                ImGui.GetColorU32(PopupSurfaceStyle.Muted), _uiSharedService.GetIconText(FontAwesomeIcon.ChevronDown));

            var x = min.X + MathF.Max(textOffset, iconsRight - activeCount * slotWidth);
            foreach (var option in Options)
            {
                if ((filters & option.Filter) == 0)
                    continue;

                var size = _uiSharedService.GetIconSize(option.Icon);
                draw.AddText(new Vector2(x + (slotWidth - size.X) * 0.5f, min.Y + (height - size.Y) * 0.5f),
                    ImGui.GetColorU32(accent), _uiSharedService.GetIconText(option.Icon));
                if (hovered && ImGui.IsMouseHoveringRect(new Vector2(x, min.Y), new Vector2(x + slotWidth, max.Y)))
                    hoveredType = option.Tooltip;
                x += slotWidth;
            }
        }

        if (_uiSharedService.LightlessTooltipReady("global_mod_filter_status", hovered))
        {
            TooltipContent tooltip = new("Global mod filter", FontAwesomeIcon.Filter);
            if (vanillaMode)
                tooltip.Text("Vanilla mode is on.")
                    .Text("Your own mods are still sent to others.");
            else if (hoveredType is not null)
                tooltip.Text(hoveredType + " excluded from all pairs.");
            else if (activeCount == 0)
                tooltip.Text("No mod types excluded.");
            else
            {
                List<string> names = new(activeCount);
                foreach (var option in Options)
                {
                    if ((filters & option.Filter) != 0)
                        names.Add(option.Tooltip);
                }

                tooltip.Text("Excluded from all pairs:")
                    .Text(string.Join(" · ", names));
            }

            tooltip.Shortcut("Left click", "Edit global filters");
            TooltipRenderer.Draw(tooltip, 300f);
        }

        const string popupId = "##global_mod_filter_popup";
        if (clicked)
            ImGui.OpenPopup(popupId);
        if (!ImGui.IsPopupOpen(popupId))
            return;

        ImGui.SetNextWindowPos(new Vector2(max.X, max.Y + 4f * scale), ImGuiCond.Appearing, new Vector2(1f, 0f));
        var padding = new Vector2(10f * scale);
        var popupWidth = GetPopupWindowWidth(padding.X);
        ImGui.SetNextWindowSizeConstraints(new Vector2(popupWidth, 0f), new Vector2(popupWidth, 900f * scale));
        using var popupPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, padding);
        using var popupRounding = ImRaii.PushStyle(ImGuiStyleVar.PopupRounding, 10f * scale);
        using var popupBorder = ImRaii.PushColor(ImGuiCol.Border, PopupSurfaceStyle.Rule);
        using var popup = ImRaii.Popup(popupId);
        if (popup)
            Draw();
    }

    public float GetPopupWindowWidth(float horizontalPadding)
        => ButtonSize * ImGuiHelpers.GlobalScale * 3f
            + ImGui.GetStyle().ItemSpacing.X * 2f
            + horizontalPadding * 2f;

    public void Draw()
    {
        var filters = _configService.Current.GlobalModFilter;
        bool changed = false;
        changed |= DrawRow(ref filters, 0);
        ImGui.Spacing();
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple").WithAlpha(0.55f));
        ImGui.Spacing();
        changed |= DrawRow(ref filters, 3);
        DrawTile(-1, FontAwesomeIcon.InfoCircle, false, Explanation, UIColors.Get("LightlessBlue"));
        ImGui.SameLine();
        changed |= DrawOption(ref filters, Options[6]);

        ImGui.Spacing();
        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple").WithAlpha(0.55f));
        ImGui.Spacing();
        DrawVanillaModeToggle();

        if (!changed)
            return;

        _configService.Current.GlobalModFilter = filters;
        _configService.Save();
        _mediator.Publish(new GlobalModFilterChangedMessage());
    }

    private void DrawVanillaModeToggle()
    {
        var isActive = _configService.Current.GlobalVanillaMode;
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(MathF.Max(1f, ImGui.GetContentRegionAvail().X), ButtonSize * scale * 0.8f);
        var rounding = ButtonRounding * scale;
        const FontAwesomeIcon icon = FontAwesomeIcon.EyeSlash;
        var iconSize = _uiSharedService.GetIconSize(icon);
        var label = isActive ? "Vanilla: ON" : "Vanilla mode";
        var labelSize = ImGui.CalcTextSize(label);
        var gap = 6f * scale;

        bool clicked = ImGui.InvisibleButton("##global_vanilla_mode", size);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var drawList = ImGui.GetWindowDrawList();
        var vanillaColor = UIColors.Get("LightlessYellow");

        var fillColor = isActive
            ? vanillaColor.WithAlpha(hovered ? 1f : 0.88f)
            : UIColors.Get("ButtonDefault").WithAlpha(hovered ? 0.42f : 0.22f);
        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);
        if (!isActive)
        {
            drawList.AddRect(rectMin, rectMax, ImGui.GetColorU32(vanillaColor.WithAlpha(hovered ? 0.9f : 0.55f)),
                rounding, ImDrawFlags.None, MathF.Max(1f, scale));
        }

        var contentColor = ImGui.GetColorU32(isActive ? new Vector4(0f, 0f, 0f, 0.92f) : vanillaColor);
        var contentX = rectMin.X + MathF.Max(0f, (size.X - iconSize.X - gap - labelSize.X) * 0.5f);
        using (_uiSharedService.IconFont.Push())
            drawList.AddText(new Vector2(contentX, rectMin.Y + (size.Y - iconSize.Y) * 0.5f), contentColor,
                _uiSharedService.GetIconText(icon));
        drawList.AddText(new Vector2(contentX + iconSize.X + gap, rectMin.Y + (size.Y - labelSize.Y) * 0.5f),
            contentColor, label);

        _uiSharedService.AttachLightlessToolTip(VanillaModeExplanation, "global_vanilla_mode_tooltip");
        if (clicked)
            SetVanillaMode(_configService, _mediator, !isActive);
    }

    private bool DrawRow(ref GlobalModFilter filters, int startIndex)
    {
        bool changed = false;
        for (var offset = 0; offset < 3; offset++)
        {
            if (offset != 0)
                ImGui.SameLine();

            changed |= DrawOption(ref filters, Options[startIndex + offset]);
        }

        return changed;
    }

    private bool DrawOption(ref GlobalModFilter filters, Option option)
    {
        bool isActive = filters.HasFlag(option.Filter);
        if (!DrawTile(
                (int)option.Filter,
                option.Icon,
                isActive,
                option.Tooltip + (isActive ? " - filtering" : " - not filtering")))
        {
            return false;
        }

        filters = isActive ? filters & ~option.Filter : filters | option.Filter;
        return true;
    }

    private bool DrawTile(
        int id,
        FontAwesomeIcon icon,
        bool isActive,
        string tooltip,
        Vector4? iconColorOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(ButtonSize * scale);
        var rounding = ButtonRounding * scale;
        var iconText = _uiSharedService.GetIconText(icon);
        var iconSize = _uiSharedService.GetIconSize(icon);

        using var pushId = ImRaii.PushId(id);
        bool clicked = ImGui.InvisibleButton("##global_mod_filter", size);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();
        var drawList = ImGui.GetWindowDrawList();

        var fillColor = isActive
            ? UIColors.Get("LightlessPurpleActive").WithAlpha(hovered ? 0.72f : 0.58f)
            : UIColors.Get("ButtonDefault").WithAlpha(hovered ? 0.42f : 0.22f);
        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);

        if (!isActive)
        {
            drawList.AddRect(
                rectMin,
                rectMax,
                ImGui.GetColorU32(ImGui.GetStyle().Colors[(int)ImGuiCol.Border] with { W = 0.45f }),
                rounding,
                ImDrawFlags.None,
                MathF.Max(1f, scale));
        }

        var iconPosition = rectMin + (size - iconSize) * 0.5f;
        var iconColor = iconColorOverride
            ?? (isActive
                ? new Vector4(1f, 1f, 1f, 1f)
                : ImGui.GetStyle().Colors[(int)ImGuiCol.Text] with { W = 0.62f });
        using (_uiSharedService.IconFont.Push())
            drawList.AddText(iconPosition, ImGui.GetColorU32(iconColor), iconText);

        if (hovered || isActive)
        {
            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
                highlightColorOverride: isActive ? UIColors.Get("LightlessPurpleActive") : UIColors.Get("LightlessPurple"));
        }

        _uiSharedService.AttachLightlessToolTip(tooltip, "global_mod_filter_tile_tooltip");
        return clicked;
    }
}
