using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Style;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

public readonly record struct BannerButton(
    string Id,
    FontAwesomeIcon Icon,
    Vector4 IconColor,
    Action OnClick)
{
    public string? TooltipText { get; init; }
    public string? Text { get; init; }
    public float HighlightThickness { get; init; } = 14f;
}

public readonly record struct BannerContent(
    string Id,
    string Title,
    string Message,
    Vector4 AccentColor)
{
    public FontAwesomeIcon TitleIcon { get; init; } = FontAwesomeIcon.ExclamationTriangle;
    public BannerButton? Button { get; init; }
    public Action? CustomActionRenderer { get; init; }
}

public sealed class Banner
{
    private const float FullWidthButtonSize = 44f;
    private const float FullWidthButtonIconScale = 0.6f;
    private const float FullWidthTitleIconScale = 0.8f;
    private const float DisconnectedContentMaxWidth = 520f;
    private const float DisconnectedContentMinWidth = 280f;
    private const float DisconnectedActionHeight = 34f;
    private const float DisconnectedActionHorizontalPadding = 16f;
    private const float DisconnectedActionIconGap = 8f;
    private const float DisconnectedActionMinWidth = 150f;
    private const float DisconnectedActionRounding = 9f;
    private const float DisconnectedOuterPadding = 28f;
    private const float DisconnectedTitleBodyGap = 8f;
    private const float DisconnectedBodyButtonGap = 18f;
    private static readonly DotBackdropStyle CenteredStateDotBackdropStyle = new(new Vector4(0.24f, 0.24f, 0.26f, 1f))
    {
        BackgroundColor = new Vector4(0.055f, 0.055f, 0.06f, 1f),
        PulseDotColor = new Vector4(0.65f, 0.66f, 0.7f, 1f),
        Spacing = 52f,
        Radius = 1.35f,
        CountPadding = 1,
        Shape = DotBackdropShape.RoundedSquare,
    };
    private static readonly RippleFieldLayer[] CenteredStateRippleLayers =
    [
        new RippleFieldLayer(0.5f, 0.5f, 6.6f, 1.9f, 0.6f, 1.7f, 0f, 0.82f),
        new RippleFieldLayer(0.68f, 0.34f, 9.4f, 1.5f, 0.432f, 1.35f, 2.8f, 0.56f),
    ];
    private static readonly RippleFieldLayout CenteredStateRippleLayout = new(
        BaseIntensity: 0.08f,
        ClickWeight: 0.96f,
        Layers: CenteredStateRippleLayers);

    private readonly UiSharedService _uiSharedService;
    private readonly DotBackdropRenderer _dotBackdropRenderer = new();
    private readonly RippleFieldAnimator _rippleFieldAnimator = new();

    public Banner(UiSharedService uiSharedService)
    {
        _uiSharedService = uiSharedService;
    }

    public void DrawFullWidthChild(in BannerContent content)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var bannerPadding = new Vector2(16f * scale, 12f * scale);
        var textColor = new Vector4(0f, 0f, 0f, 0.92f);
        var bodyColor = new Vector4(0f, 0f, 0f, 0.82f);
        var currentCursor = ImGui.GetCursorPos();
        var fullWidth = ImGui.GetWindowSize().X;
        var buttonSide = FullWidthButtonSize * scale;
        Vector2 titleIconSize;
        float iconFontSize;
        float titleLineHeight;

        using (_uiSharedService.IconFont.Push())
        {
            titleIconSize = ImGui.CalcTextSize(content.TitleIcon.ToIconString());
            iconFontSize = ImGui.GetFontSize();
        }

        using (_uiSharedService.UidFont.Push())
        {
            titleLineHeight = ImGui.GetTextLineHeight();
        }

        var titleIconFontSize = titleLineHeight * FullWidthTitleIconScale;
        titleIconSize *= titleIconFontSize / MathF.Max(1f, iconFontSize);

        var hasTitleIcon = content.TitleIcon != FontAwesomeIcon.None;
        if (!hasTitleIcon)
        {
            titleIconSize = Vector2.Zero;
        }

        var titleIconSpacing = hasTitleIcon ? 8f * scale : 0f;
        var reserveButtonWidth = content.Button.HasValue
            ? buttonSide + style.ItemSpacing.X + (8f * scale)
            : 0f;
        var textStartOffset = titleIconSize.X + titleIconSpacing;
        var textWrapWidth = MathF.Max(1f, fullWidth - (bannerPadding.X * 2f) - reserveButtonWidth - textStartOffset);
        Vector2 titleSize;
        Vector2 bodySize = Vector2.Zero;

        using (_uiSharedService.UidFont.Push())
        {
            titleSize = ImGui.CalcTextSize(content.Title, wrapWidth: textWrapWidth);
        }

        if (!string.IsNullOrEmpty(content.Message))
        {
            bodySize = ImGui.CalcTextSize(content.Message, wrapWidth: textWrapWidth);
        }

        var titleRowHeight = MathF.Max(titleLineHeight, titleIconSize.Y);
        var titleBlockHeight = MathF.Max(titleSize.Y, titleRowHeight);
        var contentHeight = titleBlockHeight;
        if (bodySize.Y > 0f)
        {
            contentHeight += style.ItemInnerSpacing.Y + bodySize.Y;
        }

        var bannerHeight = MathF.Max(52f * scale, contentHeight + (bannerPadding.Y * 2f));

        ImGui.SetCursorPos(new Vector2(0f, MathF.Max(0f, currentCursor.Y - style.WindowPadding.Y)));
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 0f);
        using var borderSize = ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 0f);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        using var childBg = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero);

        using (var child = ImRaii.Child(content.Id, new Vector2(fullWidth, bannerHeight), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (child)
            {
                var drawList = ImGui.GetWindowDrawList();
                var bannerPos = ImGui.GetWindowPos();
                var bannerSize = ImGui.GetWindowSize();
                drawList.AddRectFilled(bannerPos, bannerPos + bannerSize, ImGui.GetColorU32(content.AccentColor), 0f);

                ImGui.SetCursorPos(bannerPadding);
                var contentStart = ImGui.GetCursorPos();
                var textStartX = contentStart.X + textStartOffset;
                var iconPos = ImGui.GetCursorScreenPos() + new Vector2(0f, (titleRowHeight - titleIconSize.Y) * 0.5f);

                if (hasTitleIcon)
                {
                    using (_uiSharedService.IconFont.Push())
                    {
                        drawList.AddText(ImGui.GetFont(), titleIconFontSize, iconPos, ImGui.GetColorU32(textColor),
                            content.TitleIcon.ToIconString());
                    }
                }

                ImGui.SetCursorPosX(textStartX);
                using (_uiSharedService.UidFont.Push())
                using (ImRaii.PushColor(ImGuiCol.Text, textColor))
                {
                    ImGui.PushTextWrapPos(textStartX + textWrapWidth);
                    ImGui.TextUnformatted(content.Title);
                    ImGui.PopTextWrapPos();
                }

                if (!string.IsNullOrEmpty(content.Message))
                {
                    ImGui.SetCursorPosX(textStartX);
                    using var bodyText = ImRaii.PushColor(ImGuiCol.Text, bodyColor);
                    ImGui.PushTextWrapPos(textStartX + textWrapWidth);
                    ImGui.TextUnformatted(content.Message);
                    ImGui.PopTextWrapPos();
                }

                if (content.Button is { } button)
                {
                    var side = MathF.Min(buttonSide, bannerSize.Y - (12f * scale));
                    var buttonMin = new Vector2(
                        bannerPos.X + bannerSize.X - bannerPadding.X - side,
                        bannerPos.Y + ((bannerSize.Y - side) * 0.5f));
                    DrawInlineButton(button, drawList, buttonMin, side);
                }
            }
        }

        ImGui.SetCursorPosX(style.WindowPadding.X);
    }

    public void DrawCenteredStateScreen(in BannerContent content)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var windowPos = ImGui.GetWindowPos();
        var contentMinLocal = ImGui.GetWindowContentRegionMin();
        var contentMaxLocal = ImGui.GetWindowContentRegionMax();
        var contentMin = windowPos + contentMinLocal;
        var contentSize = contentMaxLocal - contentMinLocal;
        if (contentSize.X <= 0f || contentSize.Y <= 0f)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();

        var textInset = DisconnectedOuterPadding * scale;
        var maxTextWidth = MathF.Max(1f, contentSize.X - (textInset * 2f));
        var bodyWrapWidth = MathF.Min(DisconnectedContentMaxWidth * scale, maxTextWidth);
        var preferredMin = DisconnectedContentMinWidth * scale;
        if (maxTextWidth > preferredMin)
        {
            bodyWrapWidth = MathF.Max(bodyWrapWidth, preferredMin);
        }

        float titleLineHeight;
        using (_uiSharedService.UidFont.Push())
        {
            titleLineHeight = ImGui.GetTextLineHeight();
        }

        var titleWrapWidth = MathF.Max(1f, bodyWrapWidth);
        Vector2 titleSize;
        Vector2 bodySize = Vector2.Zero;

        using (_uiSharedService.UidFont.Push())
        {
            titleSize = ImGui.CalcTextSize(content.Title, wrapWidth: titleWrapWidth);
        }

        if (!string.IsNullOrEmpty(content.Message))
        {
            bodySize = ImGui.CalcTextSize(content.Message, wrapWidth: titleWrapWidth);
        }

        var titleRowHeight = titleLineHeight;
        var blockWidth = MathF.Max(titleSize.X, bodySize.X);
        var hasCustomAction = content.CustomActionRenderer is not null;
        var buttonSize = !hasCustomAction && content.Button is { } button
            ? GetCenteredButtonSize(button, scale)
            : Vector2.Zero;
        if (buttonSize.X > 0f)
        {
            blockWidth = MathF.Max(blockWidth, buttonSize.X);
        }

        var customActionReservedHeight = hasCustomAction ? DisconnectedActionHeight * 2.5f * scale : 0f;

        var contentHeight = titleRowHeight;
        if (bodySize.Y > 0f)
        {
            contentHeight += (DisconnectedTitleBodyGap * scale) + bodySize.Y;
        }

        if (buttonSize.Y > 0f)
        {
            contentHeight += (DisconnectedBodyButtonGap * scale) + buttonSize.Y;
        }
        else if (customActionReservedHeight > 0f)
        {
            contentHeight += (DisconnectedBodyButtonGap * scale) + customActionReservedHeight;
        }

        var blockStart = contentMin + ((contentSize - new Vector2(blockWidth, contentHeight)) * 0.5f);
        Vector2? buttonMin = null;
        Vector2? buttonMax = null;
        if (buttonSize.Y > 0f)
        {
            buttonMin = new Vector2(
                blockStart.X + ((blockWidth - buttonSize.X) * 0.5f),
                blockStart.Y + contentHeight - buttonSize.Y);
            buttonMax = buttonMin.Value + buttonSize;
        }

        RegisterBackgroundRipple(contentMin, contentSize, buttonMin, buttonMax);
        _dotBackdropRenderer.Draw(drawList, contentMin, contentSize, CenteredStateDotBackdropStyle, _rippleFieldAnimator, CenteredStateRippleLayout);

        var wrapRightWindowLocal = (blockStart.X - windowPos.X) + bodyWrapWidth;
        var titleTextX = blockStart.X + ((blockWidth - titleSize.X) * 0.5f);
        var titleBaseY = blockStart.Y;
        var titleTextY = titleBaseY + ((titleRowHeight - titleSize.Y) * 0.5f);
        var titleColor = content.AccentColor with { W = 0.98f };
        var bodyColor = new Vector4(0.84f, 0.84f, 0.86f, 0.92f);

            ImGui.SetCursorPos(new Vector2(titleTextX - windowPos.X, titleTextY - windowPos.Y));
            using (_uiSharedService.UidFont.Push())
            using (ImRaii.PushColor(ImGuiCol.Text, titleColor))
            {
                ImGui.PushTextWrapPos(wrapRightWindowLocal);
                ImGui.TextUnformatted(content.Title);
                ImGui.PopTextWrapPos();
            }

        var currentY = blockStart.Y + titleRowHeight;
        if (bodySize.Y > 0f)
        {
            currentY += DisconnectedTitleBodyGap * scale;
            var bodyTextX = blockStart.X + ((blockWidth - bodySize.X) * 0.5f);
            ImGui.SetCursorPos(new Vector2(bodyTextX - windowPos.X, currentY - windowPos.Y));
            using var bodyText = ImRaii.PushColor(ImGuiCol.Text, bodyColor);
            ImGui.PushTextWrapPos(wrapRightWindowLocal);
            ImGui.TextUnformatted(content.Message);
            ImGui.PopTextWrapPos();
            currentY += bodySize.Y;
        }

        if (content.CustomActionRenderer is { } customRenderer)
        {
            currentY += DisconnectedBodyButtonGap * scale;
            ImGui.SetCursorPos(new Vector2(blockStart.X - windowPos.X, currentY - windowPos.Y));
            customRenderer();
        }
        else if (content.Button is { } centeredButton)
        {
            currentY += DisconnectedBodyButtonGap * scale;
            var centeredButtonMin = buttonMin ?? new Vector2(
                blockStart.X + ((blockWidth - buttonSize.X) * 0.5f),
                currentY);
            DrawCenteredButton(centeredButton, drawList, centeredButtonMin, buttonSize);
        }

        ImGui.SetCursorPos(contentMinLocal);
        ImGui.Dummy(contentSize);
    }

    private void DrawInlineButton(BannerButton button, ImDrawListPtr drawList, Vector2 buttonMin, float side)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var buttonMax = buttonMin + new Vector2(side);
        var rounding = 8f * scale;
        ImGui.SetCursorScreenPos(buttonMin);
        var clicked = ImGui.InvisibleButton(button.Id, new Vector2(side));
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive();

        drawList.AddRectFilled(buttonMin, buttonMax,
            ImGui.GetColorU32(new Vector4(0f, 0f, 0f, hovered ? 0.24f : 0.10f)), rounding);
        drawList.AddRect(buttonMin, buttonMax,
            ImGui.GetColorU32(new Vector4(0f, 0f, 0f, hovered ? 0.75f : 0.45f)), rounding, ImDrawFlags.None,
            MathF.Max(1f, 1.5f * scale));

        var iconText = button.Icon.ToIconString();
        using (_uiSharedService.IconFont.Push())
        {
            var iconFontSize = side * FullWidthButtonIconScale;
            var iconSize = ImGui.CalcTextSize(iconText) * (iconFontSize / MathF.Max(1f, ImGui.GetFontSize()));
            drawList.AddText(ImGui.GetFont(), iconFontSize, buttonMin + ((new Vector2(side) - iconSize) * 0.5f),
                ImGui.GetColorU32(button.IconColor), iconText);
        }

        if (hovered)
        {
            Selune.RegisterHighlight(
                buttonMin,
                buttonMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: button.HighlightThickness * scale,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding);
        }

        if (!string.IsNullOrEmpty(button.TooltipText))
        {
            _uiSharedService.AttachLightlessTextTooltip($"{button.Id}_tooltip", ImGui.IsItemHovered(), button.TooltipText, delaySeconds: 0.05f);
        }

        if (clicked)
        {
            button.OnClick();
        }
    }

    private void DrawCenteredButton(BannerButton button, ImDrawListPtr drawList, Vector2 buttonMin, Vector2 buttonSize)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var buttonMax = buttonMin + buttonSize;
        var fillColor = new Vector4(0.12f, 0.12f, 0.13f, 0.96f);
        var borderColor = new Vector4(0.26f, 0.27f, 0.3f, 0.96f);
        var textColor = new Vector4(0.94f, 0.94f, 0.96f, 0.96f);
        var iconSize = _uiSharedService.GetIconSize(button.Icon);
        var buttonText = string.IsNullOrWhiteSpace(button.Text)
            ? "Connect"
            : button.Text;
        var textSize = ImGui.CalcTextSize(buttonText);
        var contentWidth = iconSize.X + (DisconnectedActionIconGap * scale) + textSize.X;
        var lineHeight = MathF.Max(iconSize.Y, textSize.Y);

        ImGui.SetCursorScreenPos(buttonMin);
        if (ImGui.InvisibleButton(button.Id, buttonSize))
        {
            button.OnClick();
        }

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var active = ImGui.IsItemActive();
        var rounding = DisconnectedActionRounding * scale;
        var buttonFill = hovered || active
            ? new Vector4(0.15f, 0.15f, 0.17f, 0.98f)
            : fillColor;
        drawList.AddRectFilled(buttonMin, buttonMax, ImGui.GetColorU32(buttonFill), rounding);
        drawList.AddRect(buttonMin, buttonMax, ImGui.GetColorU32(borderColor), rounding, ImDrawFlags.None, 1f * scale);

        Selune.RegisterHighlight(
                buttonMin,
                buttonMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: button.HighlightThickness * 0.78f * scale,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
            highlightAlphaOverride: 0.34f);

        if (hovered || active)
        {
            Selune.RegisterHighlight(
                buttonMin,
                buttonMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: button.HighlightThickness * scale,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
                highlightAlphaOverride: active ? 0.9f : 0.65f);
        }

        var contentStartX = buttonMin.X + ((buttonSize.X - contentWidth) * 0.5f);
        var lineStartY = buttonMin.Y + ((buttonSize.Y - lineHeight) * 0.5f);
        var iconPos = new Vector2(contentStartX, lineStartY + ((lineHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(
            contentStartX + iconSize.X + (DisconnectedActionIconGap * scale),
            lineStartY + ((lineHeight - textSize.Y) * 0.5f));

        using (_uiSharedService.IconFont.Push())
        {
            drawList.AddText(iconPos, ImGui.GetColorU32(button.IconColor), button.Icon.ToIconString());
        }

        drawList.AddText(textPos, ImGui.GetColorU32(textColor), buttonText);

        if (!string.IsNullOrEmpty(button.TooltipText))
        {
            _uiSharedService.AttachLightlessTextTooltip($"{button.Id}_tooltip", hovered, button.TooltipText, delaySeconds: 0.05f);
        }
    }

    private Vector2 GetCenteredButtonSize(BannerButton button, float scale)
    {
        var iconSize = _uiSharedService.GetIconSize(button.Icon);
        var buttonText = string.IsNullOrWhiteSpace(button.Text)
            ? "Connect"
            : button.Text;
        var textSize = ImGui.CalcTextSize(buttonText);
        var width = iconSize.X
            + (DisconnectedActionIconGap * scale)
            + textSize.X
            + (DisconnectedActionHorizontalPadding * 2f * scale);
        return new Vector2(MathF.Max(width, DisconnectedActionMinWidth * scale), DisconnectedActionHeight * scale);
    }

    private void RegisterBackgroundRipple(Vector2 min, Vector2 size, Vector2? blockedMin, Vector2? blockedMax)
    {
        if (!ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || !ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            return;
        }

        var mousePos = ImGui.GetMousePos();
        var max = min + size;
        if (!ContainsPoint(mousePos, min, max))
        {
            return;
        }

        if (blockedMin.HasValue && blockedMax.HasValue && ContainsPoint(mousePos, blockedMin.Value, blockedMax.Value))
        {
            return;
        }

        _rippleFieldAnimator.AddClickRipple(mousePos - min);
    }

    private static bool ContainsPoint(Vector2 point, Vector2 min, Vector2 max)
        => point.X >= min.X && point.X <= max.X && point.Y >= min.Y && point.Y <= max.Y;
}
