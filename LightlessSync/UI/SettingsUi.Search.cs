using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Settings;
using LightlessSync.UI.Settings.Tabs;
using LightlessSync.UI.Style;
using System.Numerics;
using System.Text;

namespace LightlessSync.UI;

internal partial class SettingsUi
{
    private const int SettingsSearchMaxLength = 128;
    private const int SettingsSearchTargetScore = 0;
    private const int SettingsSearchSectionScore = 1;
    private const int SettingsSearchTabScore = 2;
    private const int SettingsSearchKeywordScore = 3;

    private readonly SeluneBrush _settingsSearchHighlightBrush = new();

    private string _settingsSearchText = string.Empty;
    private string _lastSettingsSearchQuery = string.Empty;
    private SettingsSearchMatch[] _settingsSearchMatches = [];
    private int _settingsSearchMatchIndex = -1;
    private bool _settingsSearchWasFocused = false;
    private bool _focusSettingsSearchOnNextDraw = false;

    private readonly record struct SettingsSearchMatch(
        MainSettingsTab Tab,
        string TabLabel,
        string SectionKey,
        string SectionLabel,
        string TargetKey,
        string TargetLabel,
        int Score,
        int Order);

    private readonly record struct SettingsSearchInteraction(
        bool QueryChanged,
        bool PreviousRequested,
        bool NextRequested);

    private readonly record struct SettingsSearchIconInteraction(
        bool ClearRequested,
        bool PreviousRequested,
        bool NextRequested);

    private SettingsSearchInteraction DrawSettingsSearchField(
        ImDrawListPtr drawList,
        Vector2 barMin,
        Vector2 barSize,
        float sidebarWidth,
        float mainWidth,
        float spacing)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var searchHeight = MathF.Min(36f * scale, MathF.Max(1f, barSize.Y - (10f * scale)));
        var searchMin = new Vector2(
            barMin.X + sidebarWidth + spacing,
            barMin.Y + ((barSize.Y - searchHeight) * 0.5f));
        var searchSize = new Vector2(mainWidth, searchHeight);
        var searchMax = searchMin + searchSize;
        var rounding = 8f * scale;
        var searchFill = new Vector4(0.135f, 0.135f, 0.15f, 0.96f);

        drawList.AddRectFilled(searchMin, searchMax, ImGui.GetColorU32(searchFill), rounding);

        var showCounterBeforeInput = !string.IsNullOrEmpty(_settingsSearchText);
        var iconAreaWidth = (showCounterBeforeInput ? 190f : 108f) * scale;
        var textInsetX = 22f * scale;
        var inputWidth = MathF.Max(1f, searchSize.X - iconAreaWidth - textInsetX);
        var inputPaddingY = MathF.Max(0f, (searchHeight - ImGui.GetTextLineHeight()) * 0.5f);
        var searchBefore = _settingsSearchText;
        var inputFocused = false;
        var inputActive = false;

        ImGui.SetCursorScreenPos(new Vector2(searchMin.X + textInsetX, searchMin.Y));
        if (_focusSettingsSearchOnNextDraw)
        {
            ImGui.SetKeyboardFocusHere();
            _focusSettingsSearchOnNextDraw = false;
        }

        using (ImRaii.ItemWidth(inputWidth))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 0f))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 0f))
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(0f, inputPaddingY)))
        using (ImRaii.PushColor(ImGuiCol.FrameBg, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.FrameBgHovered, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.FrameBgActive, Vector4.Zero))
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite with { W = 0.96f }))
        using (ImRaii.PushColor(ImGuiCol.TextDisabled, new Vector4(0.70f, 0.70f, 0.74f, 0.86f)))
        {
            ImGui.InputTextWithHint(
                "##settings-search",
                "Search",
                ref _settingsSearchText,
                SettingsSearchMaxLength);
            inputFocused = ImGui.IsItemFocused();
            inputActive = ImGui.IsItemActive();
        }

        var searchHasTextBeforeEscape = !string.IsNullOrEmpty(searchBefore);
        var escapePressed = (_settingsSearchWasFocused || inputFocused || inputActive) && ImGui.IsKeyPressed(ImGuiKey.Escape);
        var unfocusRequested = escapePressed && !searchHasTextBeforeEscape;
        if (escapePressed && searchHasTextBeforeEscape)
        {
            _settingsSearchText = string.Empty;
            _focusSettingsSearchOnNextDraw = true;
            inputFocused = true;
        }

        var nextRequested = inputFocused && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter) || ImGui.IsKeyPressed(ImGuiKey.DownArrow));
        var previousRequested = inputFocused && ImGui.IsKeyPressed(ImGuiKey.UpArrow);
        var searchBorder = inputActive
            ? UIColors.Get("LightlessBlue").WithAlpha(0.40f)
            : new Vector4(0.23f, 0.23f, 0.25f, 0.44f);
        var showCounter = !string.IsNullOrEmpty(_settingsSearchText);
        var hasResults = showCounter && _settingsSearchMatches.Length > 0;
        var currentMatchNumber = hasResults
            ? Math.Clamp(_settingsSearchMatchIndex + 1, 1, _settingsSearchMatches.Length)
            : 0;
        var currentMatchLabel = hasResults
            ? BuildSettingsSearchMatchLabel(_settingsSearchMatches[currentMatchNumber - 1])
            : "No matches";

        drawList.AddRect(searchMin, searchMax, ImGui.GetColorU32(searchBorder), rounding, ImDrawFlags.None, 1f * scale);
        var iconInteraction = DrawSettingsSearchIcons(
            drawList,
            searchMin,
            searchSize,
            hasResults,
            showCounter,
            currentMatchNumber,
            _settingsSearchMatches.Length,
            currentMatchLabel);
        if (iconInteraction.ClearRequested)
        {
            _settingsSearchText = string.Empty;
            _focusSettingsSearchOnNextDraw = true;
        }

        DrawSettingsSearchFocusSink(searchMax, unfocusRequested);
        _settingsSearchWasFocused = inputFocused && !unfocusRequested;
        var queryChanged = !string.Equals(searchBefore, _settingsSearchText, StringComparison.Ordinal);
        return new SettingsSearchInteraction(
            queryChanged,
            previousRequested || iconInteraction.PreviousRequested,
            nextRequested || iconInteraction.NextRequested);
    }

    private static SettingsSearchIconInteraction DrawSettingsSearchIcons(
        ImDrawListPtr drawList,
        Vector2 searchMin,
        Vector2 searchSize,
        bool hasResults,
        bool showCounter,
        int currentMatchNumber,
        int matchCount,
        string currentMatchLabel)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var iconColor = new Vector4(0.84f, 0.84f, 0.88f, 0.90f);
        var clearColor = new Vector4(0.62f, 0.62f, 0.68f, 0.78f);
        var arrowColor = hasResults
            ? new Vector4(0.55f, 0.55f, 0.60f, 0.72f)
            : new Vector4(0.42f, 0.42f, 0.46f, 0.46f);
        var counterText = showCounter
            ? $"{currentMatchNumber}/{matchCount}"
            : string.Empty;
        var counterTextSize = ImGui.CalcTextSize(counterText);
        var counterSlotWidth = showCounter
            ? ImGui.CalcTextSize("00/00").X
            : 0f;
        var counterColor = hasResults
            ? new Vector4(0.68f, 0.70f, 0.78f, 0.88f)
            : new Vector4(0.48f, 0.48f, 0.53f, 0.72f);

        var iconGap = 26f * scale;
        var counterGap = showCounter ? 12f * scale : 0f;
        var rightInset = 18f * scale;
        var counterSlotMinX = searchMin.X + searchSize.X - rightInset - counterSlotWidth;
        var arrowRightX = showCounter
            ? counterSlotMinX - counterGap
            : searchMin.X + searchSize.X - rightInset;
        var counterPos = new Vector2(
            counterSlotMinX + MathF.Max(0f, counterSlotWidth - counterTextSize.X),
            searchMin.Y + ((searchSize.Y - counterTextSize.Y) * 0.5f));
        var clearClicked = false;
        var previousClicked = false;
        var nextClicked = false;
        var clearHovered = false;
        var resultHovered = false;

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var clearIcon = FontAwesomeIcon.Times.ToIconString();
            var searchIcon = FontAwesomeIcon.Search.ToIconString();
            var upIcon = FontAwesomeIcon.ArrowUp.ToIconString();
            var downIcon = FontAwesomeIcon.ArrowDown.ToIconString();
            var clearIconSize = ImGui.CalcTextSize(clearIcon);
            var searchIconSize = ImGui.CalcTextSize(searchIcon);
            var upIconSize = ImGui.CalcTextSize(upIcon);
            var downIconSize = ImGui.CalcTextSize(downIcon);
            var downPos = new Vector2(
                arrowRightX - downIconSize.X,
                searchMin.Y + ((searchSize.Y - downIconSize.Y) * 0.5f));
            var upPos = new Vector2(
                downPos.X - iconGap,
                searchMin.Y + ((searchSize.Y - upIconSize.Y) * 0.5f));
            var searchPos = new Vector2(
                upPos.X - iconGap,
                searchMin.Y + ((searchSize.Y - searchIconSize.Y) * 0.5f));
            var clearPos = new Vector2(
                searchPos.X - iconGap,
                searchMin.Y + ((searchSize.Y - clearIconSize.Y) * 0.5f));
            var buttonPadding = 6f * scale;

            if (showCounter)
            {
                ImGui.SetCursorScreenPos(new Vector2(clearPos.X - buttonPadding, searchMin.Y));
                clearClicked = ImGui.InvisibleButton("##settings-search-clear", new Vector2(clearIconSize.X + (buttonPadding * 2f), searchSize.Y));
            }

            clearHovered = showCounter && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

            ImGui.SetCursorScreenPos(new Vector2(upPos.X - buttonPadding, searchMin.Y));
            previousClicked = ImGui.InvisibleButton("##settings-search-previous", new Vector2(upIconSize.X + (buttonPadding * 2f), searchSize.Y)) && hasResults;
            var previousHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && hasResults;
            resultHovered |= previousHovered;

            ImGui.SetCursorScreenPos(new Vector2(downPos.X - buttonPadding, searchMin.Y));
            nextClicked = ImGui.InvisibleButton("##settings-search-next", new Vector2(downIconSize.X + (buttonPadding * 2f), searchSize.Y)) && hasResults;
            var nextHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && hasResults;
            resultHovered |= nextHovered;

            if (showCounter)
            {
                drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), clearPos, ImGui.GetColorU32(clearHovered ? iconColor : clearColor), clearIcon);
            }

            drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), searchPos, ImGui.GetColorU32(iconColor), searchIcon);
            drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), upPos, ImGui.GetColorU32(previousHovered ? iconColor : arrowColor), upIcon);
            drawList.AddText(UiBuilder.IconFont, ImGui.GetFontSize(), downPos, ImGui.GetColorU32(nextHovered ? iconColor : arrowColor), downIcon);
        }

        if (showCounter)
        {
            ImGui.SetCursorScreenPos(new Vector2(counterSlotMinX, searchMin.Y));
            ImGui.InvisibleButton("##settings-search-counter", new Vector2(counterSlotWidth, searchSize.Y));
            resultHovered |= ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            drawList.AddText(counterPos, ImGui.GetColorU32(counterColor), counterText);
        }

        if (clearHovered)
        {
            UiSharedService.DrawLightlessTooltipText("Clear search filter");
        }
        else if (showCounter && resultHovered)
        {
            UiSharedService.DrawLightlessTooltipText(currentMatchLabel);
        }

        return new SettingsSearchIconInteraction(clearClicked, previousClicked, nextClicked);
    }

    private static string BuildSettingsSearchMatchLabel(SettingsSearchMatch match)
        => string.Equals(match.TargetKey, match.SectionKey, StringComparison.Ordinal)
            && string.Equals(match.TargetLabel, match.SectionLabel, StringComparison.Ordinal)
            ? $"{match.TabLabel} / {match.SectionLabel}"
            : $"{match.TabLabel} / {match.SectionLabel} / {match.TargetLabel}";

    private static void DrawSettingsSearchFocusSink(Vector2 searchMax, bool shouldFocus)
    {
        if (!shouldFocus)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var previousCursor = ImGui.GetCursorScreenPos();
        ImGui.SetKeyboardFocusHere();
        ImGui.SetCursorScreenPos(searchMax - new Vector2(1f * scale));
        ImGui.InvisibleButton("##settings-search-focus-sink", new Vector2(1f * scale));
        ImGui.SetCursorScreenPos(previousCursor);
    }

    private void HandleSettingsSearchInteraction(SettingsSearchInteraction interaction)
    {
        var query = _settingsSearchText.Trim();
        var queryChanged = interaction.QueryChanged || !string.Equals(query, _lastSettingsSearchQuery, StringComparison.Ordinal);

        if (queryChanged)
        {
            _lastSettingsSearchQuery = query;
            _settingsSearchMatches = BuildSettingsSearchMatches(query);
            _settingsSearchMatchIndex = _settingsSearchMatches.Length > 0 ? 0 : -1;

            if (_settingsSearchMatchIndex >= 0)
            {
                ApplySettingsSearchMatch(_settingsSearchMatches[_settingsSearchMatchIndex]);
            }
            else
            {
                _settingsContext.ClearSearchHighlight();
            }

            return;
        }

        if (_settingsSearchMatches.Length == 0)
        {
            _settingsSearchMatchIndex = -1;
            return;
        }

        if (interaction.PreviousRequested)
        {
            MoveSettingsSearchMatch(-1);
        }
        else if (interaction.NextRequested)
        {
            MoveSettingsSearchMatch(1);
        }
    }

    private void MoveSettingsSearchMatch(int direction)
    {
        if (_settingsSearchMatches.Length == 0)
        {
            _settingsSearchMatchIndex = -1;
            return;
        }

        _settingsSearchMatchIndex = ((_settingsSearchMatchIndex + direction) % _settingsSearchMatches.Length + _settingsSearchMatches.Length) % _settingsSearchMatches.Length;
        ApplySettingsSearchMatch(_settingsSearchMatches[_settingsSearchMatchIndex]);
    }

    private void ApplySettingsSearchMatch(SettingsSearchMatch match)
    {
        _selectGeneralTabOnNextDraw = false;
        _selectedMainTab = match.Tab;
        _selectedNavigationSection = match.SectionKey;
        NavigateToSettingsSection(match.Tab, match.SectionKey);
        _settingsContext.RequestSearchHighlight(match.TargetKey);
    }

    private static SettingsSearchMatch[] BuildSettingsSearchMatches(string query)
    {
        var tokens = BuildSettingsSearchTokens(query);
        if (tokens.Length == 0)
        {
            return [];
        }

        var matches = new List<SettingsSearchMatch>();
        var order = 0;

        foreach (var tab in SettingsNavigationTabs)
        {
            foreach (var section in tab.Sections)
            {
                foreach (var target in BuildSettingsSearchTargets(tab.Tab, section))
                {
                    if (TryGetSettingsSearchScore(tokens, tab.Label, section.Label, section.Key, target.TargetLabel, target.TargetKey, target.Keywords, out var score))
                    {
                        matches.Add(new SettingsSearchMatch(
                            tab.Tab,
                            tab.Label,
                            section.Key,
                            section.Label,
                            target.TargetKey,
                            target.TargetLabel,
                            score,
                            order));
                    }

                    order++;
                }
            }
        }

        matches.Sort(static (left, right) =>
        {
            var scoreComparison = left.Score.CompareTo(right.Score);
            return scoreComparison != 0
                ? scoreComparison
                : left.Order.CompareTo(right.Order);
        });

        return matches.ToArray();
    }

    private static IEnumerable<SettingsSearchTarget> BuildSettingsSearchTargets(MainSettingsTab tab, SettingsNavigationSection section)
    {
        yield return new SettingsSearchTarget(section.Key, section.Label, GetSettingsSearchKeywords(tab, section.Key));

        foreach (var target in GetAdditionalSettingsSearchTargets(tab, section.Key))
        {
            yield return target;
        }
    }

    private static bool TryGetSettingsSearchScore(
        IReadOnlyList<string> tokens,
        string tabLabel,
        string sectionLabel,
        string sectionKey,
        string targetLabel,
        string targetKey,
        string keywords,
        out int score)
    {
        var targetBlob = BuildSettingsSearchBlob($"{targetLabel} {targetKey}");
        if (SettingsSearchTokensMatch(tokens, targetBlob))
        {
            score = SettingsSearchTargetScore;
            return true;
        }

        var sectionBlob = BuildSettingsSearchBlob($"{sectionLabel} {sectionKey} {targetLabel} {targetKey}");
        if (SettingsSearchTokensMatch(tokens, sectionBlob))
        {
            score = SettingsSearchSectionScore;
            return true;
        }

        var tabBlob = BuildSettingsSearchBlob($"{tabLabel} {sectionLabel} {sectionKey} {targetLabel} {targetKey}");
        if (SettingsSearchTokensMatch(tokens, tabBlob))
        {
            score = SettingsSearchTabScore;
            return true;
        }

        var fullBlob = BuildSettingsSearchBlob($"{tabLabel} {sectionLabel} {sectionKey} {targetLabel} {targetKey} {keywords}");
        if (SettingsSearchTokensMatch(tokens, fullBlob))
        {
            score = SettingsSearchKeywordScore;
            return true;
        }

        score = int.MaxValue;
        return false;
    }

    private static string[] BuildSettingsSearchTokens(string query)
    {
        var rawTokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tokens = new List<string>(rawTokens.Length);

        foreach (var rawToken in rawTokens)
        {
            var token = BuildSettingsSearchCompactToken(rawToken);
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }

        return tokens.ToArray();
    }

    private static bool SettingsSearchTokensMatch(IReadOnlyList<string> tokens, string blob)
    {
        foreach (var token in tokens)
        {
            if (!blob.Contains(token, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildSettingsSearchBlob(string text)
    {
        var separated = new StringBuilder(text.Length);
        var compact = new StringBuilder(text.Length);

        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character))
            {
                var normalized = char.ToLowerInvariant(character);
                separated.Append(normalized);
                compact.Append(normalized);
            }
            else
            {
                separated.Append(' ');
            }
        }

        return $"{separated} {compact}";
    }

    private static string BuildSettingsSearchCompactToken(string text)
    {
        var token = new StringBuilder(text.Length);

        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character))
            {
                token.Append(char.ToLowerInvariant(character));
            }
        }

        return token.ToString();
    }

    private static SettingsSearchTarget[] GetAdditionalSettingsSearchTargets(MainSettingsTab tab, string sectionKey)
        => tab switch
        {
            MainSettingsTab.General => GeneralSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.Performance => PerformanceSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.Storage => StorageSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.Transfers => TransfersSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.ServiceSettings => ServiceSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.Notifications => NotificationsSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.Diagnostics => DiagnosticsSettingsTab.GetSearchTargets(sectionKey),
            MainSettingsTab.Debug => DebugSettingsTab.GetSearchTargets(sectionKey),
            _ => [],
        };

    private static string GetSettingsSearchKeywords(MainSettingsTab tab, string sectionKey)
        => tab switch
        {
            MainSettingsTab.General => GeneralSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.Performance => PerformanceSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.Storage => StorageSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.Transfers => TransfersSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.ServiceSettings => ServiceSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.Notifications => NotificationsSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.Diagnostics => DiagnosticsSettingsTab.GetSearchSectionKeywords(sectionKey),
            MainSettingsTab.Debug => DebugSettingsTab.GetSearchSectionKeywords(sectionKey),
            _ => string.Empty,
        };
}
