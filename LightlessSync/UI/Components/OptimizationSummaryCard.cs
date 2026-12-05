using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tooltips;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI.Files;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace LightlessSync.UI.Components;

public sealed class OptimizationSummaryCard
{
    private readonly UiSharedService _uiSharedService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfig;
    private readonly FileUploadManager _fileTransferManager;
    private readonly LightlessMediator _lightlessMediator;
    private readonly TextureProcessingQueue _textureProcessingQueue;
    private readonly ModelProcessingQueue _modelProcessingQueue;
    private readonly OptimizationSettingsPanel _optimizationSettingsPanel;
    private readonly SeluneBrush _optimizationBrush = new();
    private const string OptimizationPopupId = "Optimization Settings##LightlessOptimization";
    private bool _optimizationPopupOpen;
    private bool _optimizationPopupRequest;
    private OptimizationPanelSection _optimizationPopupSection = OptimizationPanelSection.Texture;
    private readonly PairUiService _pairUiService;
    private SeluneGradientSettings? _footerSeluneSettings;

    public OptimizationSummaryCard(
        UiSharedService uiSharedService,
        PairUiService pairUiService,
        PlayerPerformanceConfigService playerPerformanceConfig,
        FileUploadManager fileTransferManager,
        LightlessMediator lightlessMediator,
        TextureProcessingQueue textureProcessingQueue,
        ModelProcessingQueue modelProcessingQueue)
    {
        _uiSharedService = uiSharedService;
        _pairUiService = pairUiService;
        _playerPerformanceConfig = playerPerformanceConfig;
        _fileTransferManager = fileTransferManager;
        _lightlessMediator = lightlessMediator;
        _textureProcessingQueue = textureProcessingQueue;
        _modelProcessingQueue = modelProcessingQueue;
        _optimizationSettingsPanel = new OptimizationSettingsPanel(uiSharedService, playerPerformanceConfig, pairUiService);
    }


    public bool Draw(DownloadSummary downloadSummary = default)
    {
        var totals = _pairUiService.GetPerformanceTotals();
        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.04f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.16f);
        var summaryPadding = new Vector2(12f * scale, 6f * scale);
        var summaryItemSpacing = new Vector2(12f * scale, 4f * scale);
        var cellPadding = new Vector2(6f * scale, 2f * scale);
        var lineHeight = ImGui.GetFrameHeight();
        var lineSpacing = summaryItemSpacing.Y;
        var secondLineRowDownShift = 1.5f * scale;
        var coreStatsContentHeight = (lineHeight * 2f) + lineSpacing;
        var transferContentHeight = (lineHeight * 2f) + lineSpacing;
        var uploadSummary = _fileTransferManager.GetCurrentUploadMetrics();
        var uploadValue = BuildUploadValue(uploadSummary);
        var downloadValue = BuildDownloadValue(downloadSummary);
        var uploadLabel = uploadValue;
        var downloadLabel = downloadValue;

        var textureButtonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Images);
        var modelButtonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ProjectDiagram);
        var buttonWidth = MathF.Max(textureButtonSize.X, modelButtonSize.X);
        var performanceConfig = _playerPerformanceConfig.Current;
        var textureStatus = GetTextureOptimizationStatus(performanceConfig);
        var modelStatus = GetModelOptimizationStatus(performanceConfig);
        var textureStatusVisual = GetOptimizationStatusVisual(textureStatus);
        var modelStatusVisual = GetOptimizationStatusVisual(modelStatus);
        var statusIconSpacing = 6f * scale;
        var statusIconWidth = MathF.Max(GetIconWidth(textureStatusVisual.Icon), GetIconWidth(modelStatusVisual.Icon));
        var buttonRowWidth = buttonWidth + statusIconWidth + statusIconSpacing;
        var vramValue = totals.Vram.DisplayBytes is { } displayedVram
            ? UiSharedService.ByteToString(displayedVram, addSuffix: true)
            : "n/a";
        var triangleValue = totals.Triangles.Metrics is { } triangles
            ? UiPerformanceText.FormatTriangleCount(triangles.Active)
            : "n/a";
        var textureQueueMetrics = _textureProcessingQueue.GetMetrics();
        var modelQueueMetrics = _modelProcessingQueue.GetMetrics();
        var textureQueueIcon = FontAwesomeIcon.LayerGroup;
        var modelQueueIcon = FontAwesomeIcon.Cube;
        var queueContentHeight = (lineHeight * 2f) + lineSpacing;
        var statsContentHeight = MathF.Max(coreStatsContentHeight, MathF.Max(transferContentHeight, queueContentHeight));
        var summaryHeight = MathF.Max(56f * scale, statsContentHeight + (summaryPadding.Y * 2f) + (cellPadding.Y * 2f));
        var textureQueueValue = FormatQueueInlineStatus(textureQueueMetrics);
        var modelQueueValue = FormatQueueInlineStatus(modelQueueMetrics);

        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var footerTop = ImGui.GetCursorScreenPos().Y;
        var gradientTop = MathF.Max(windowPos.Y, footerTop - (12f * scale));
        var gradientBottom = windowPos.Y + windowSize.Y;
        _footerSeluneSettings ??= new SeluneGradientSettings
        {
            GradientColor = UIColors.Get("LightlessPurple"),
            GradientPeakOpacity = 0.08f,
            GradientPeakPosition = 0.18f,
            BackgroundMode = SeluneGradientMode.Vertical,
        };
        using var footerSelune = Selune.Begin(_optimizationBrush, ImGui.GetWindowDrawList(), windowPos, windowSize, _footerSeluneSettings);
        footerSelune.DrawBackground(gradientTop, gradientBottom, ImGui.GetIO().DeltaTime);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, MathF.Max(1f, ImGui.GetStyle().ChildBorderSize)))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, summaryPadding))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, summaryItemSpacing))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, UiSharedService.Color(accentBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, UiSharedService.Color(accentBorder)))
        using (var child = ImRaii.Child("optimizationSummary", new Vector2(-1f, summaryHeight), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (child)
            {
                using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, cellPadding))
                {
                    if (ImGui.BeginTable("optimizationSummaryTable", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoBordersInBody))
                    {
                        ImGui.TableSetupColumn("Stats", ImGuiTableColumnFlags.WidthStretch, 1f);
                        ImGui.TableSetupColumn("Button", ImGuiTableColumnFlags.WidthFixed, buttonRowWidth + 12f * scale);

                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        var availableHeight = summaryHeight - (summaryPadding.Y * 2f) - (cellPadding.Y * 2f);
                        var coreVerticalPad = MathF.Max(0f, (availableHeight - coreStatsContentHeight) * 0.5f);
                        var transferVerticalPad = MathF.Max(0f, (availableHeight - transferContentHeight) * 0.5f);
                        var separatorTop = ImGui.GetWindowPos().Y + summaryPadding.Y;
                        var separatorBottom = ImGui.GetWindowPos().Y + summaryHeight - summaryPadding.Y;
                        var uploadTextWidth = string.IsNullOrEmpty(uploadLabel) ? 0f : ImGui.CalcTextSize(uploadLabel).X;
                        var downloadTextWidth = string.IsNullOrEmpty(downloadLabel) ? 0f : ImGui.CalcTextSize(downloadLabel).X;
                        var transferTextWidth = MathF.Max(uploadTextWidth, downloadTextWidth);
                        var transferTextSpacing = transferTextWidth > 0f ? 6f * scale : 0f;
                        var transferIconWidth = GetIconWidth(FontAwesomeIcon.ArrowUp);
                        var transferRightPadding = summaryItemSpacing.X * 0.25f;
                        var transferWidth = transferTextWidth + transferTextSpacing + transferIconWidth + transferRightPadding;
                        var queueTextWidth = MathF.Max(
                            string.IsNullOrEmpty(textureQueueValue) ? 0f : ImGui.CalcTextSize(textureQueueValue).X,
                            string.IsNullOrEmpty(modelQueueValue) ? 0f : ImGui.CalcTextSize(modelQueueValue).X);
                        var queueIconWidth = MathF.Max(GetIconWidth(textureQueueIcon), GetIconWidth(modelQueueIcon));
                        var queueHasInlineText = !string.IsNullOrEmpty(textureQueueValue) || !string.IsNullOrEmpty(modelQueueValue);
                        var queueTextSpacing = queueHasInlineText ? 6f * scale : 0f;
                        var queueRightPadding = summaryItemSpacing.X * 0.25f;
                        var queueWidth = queueTextWidth + queueIconWidth + queueTextSpacing + queueRightPadding;
                        if (ImGui.BeginTable("optimizationSummaryStats", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoSavedSettings))
                        {
                            ImGui.TableSetupColumn("CoreStats", ImGuiTableColumnFlags.WidthStretch, 1f);
                            ImGui.TableSetupColumn("Queues", ImGuiTableColumnFlags.WidthFixed, queueWidth);
                            ImGui.TableSetupColumn("Transfers", ImGuiTableColumnFlags.WidthFixed, transferWidth);
                            ImGui.TableNextRow();

                            ImGui.TableNextColumn();
                            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(summaryItemSpacing.X, 0f)))
                            {
                                if (coreVerticalPad > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, coreVerticalPad));
                                }
                                if (DrawOptimizationStatLine(FontAwesomeIcon.Memory, UIColors.Get("LightlessBlue"), "VRAM", vramValue, scale)
                                    && BuildVramTooltipData(totals.Vram) is { } vramTooltip)
                                {
                                    TooltipRenderer.Draw(vramTooltip);
                                }

                                if (lineSpacing > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, lineSpacing));
                                }

                                if (DrawOptimizationStatLine(FontAwesomeIcon.ProjectDiagram, UIColors.Get("LightlessPurple"), "Triangles", triangleValue, scale)
                                    && BuildTriangleTooltipData(totals) is { } triangleTooltip)
                                {
                                    TooltipRenderer.Draw(triangleTooltip);
                                }

                                if (coreVerticalPad > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, coreVerticalPad));
                                }
                            }

                            ImGui.TableNextColumn();
                            var queueVerticalPad = MathF.Max(0f, (availableHeight - queueContentHeight) * 0.5f);
                            var queueSeparatorX = ImGui.GetCursorScreenPos().X - (summaryItemSpacing.X * 0.5f);
                            ImGui.GetWindowDrawList().AddLine(
                                new Vector2(queueSeparatorX, separatorTop),
                                new Vector2(queueSeparatorX, separatorBottom),
                                ImGui.ColorConvertFloat4ToU32(accentBorder),
                                MathF.Max(1f, 1f * scale));

                            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(summaryItemSpacing.X, 0f)))
                            {
                                var queueLineWidth = queueTextWidth + queueTextSpacing + queueIconWidth;
                                var queueHorizontalPad = MathF.Max(0f, (ImGui.GetContentRegionAvail().X - queueLineWidth) * 0.5f);
                                if (queueVerticalPad > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, queueVerticalPad));
                                }
                                if (DrawOptimizationQueueLine(textureQueueIcon, UIColors.Get("LightlessBlue"), textureQueueValue, queueTextWidth, queueTextSpacing, queueHorizontalPad))
                                {
                                    TooltipRenderer.Draw(BuildQueueTooltipData("Texture Queue", textureQueueMetrics));
                                }

                                if (lineSpacing > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, lineSpacing));
                                }

                                if (DrawOptimizationQueueLine(modelQueueIcon, UIColors.Get("LightlessPurple"), modelQueueValue, queueTextWidth, queueTextSpacing, queueHorizontalPad, secondLineRowDownShift))
                                {
                                    TooltipRenderer.Draw(BuildQueueTooltipData("Model Queue", modelQueueMetrics));
                                }

                                if (queueVerticalPad > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, queueVerticalPad));
                                }
                            }

                            ImGui.TableNextColumn();
                            var transferSeparatorX = ImGui.GetCursorScreenPos().X - (summaryItemSpacing.X * 0.5f);
                            ImGui.GetWindowDrawList().AddLine(
                                new Vector2(transferSeparatorX, separatorTop),
                                new Vector2(transferSeparatorX, separatorBottom),
                                ImGui.ColorConvertFloat4ToU32(accentBorder),
                                MathF.Max(1f, 1f * scale));

                            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(summaryItemSpacing.X, 0f)))
                            {
                                if (transferVerticalPad > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, transferVerticalPad));
                                }
                                if (DrawOptimizationTransferLine(FontAwesomeIcon.ArrowUp, UIColors.Get("LightlessGreen"), uploadValue, transferTextWidth, transferTextSpacing))
                                {
                                    UiSharedService.DrawLightlessTooltipText(BuildUploadTooltip(uploadSummary));
                                }

                                if (lineSpacing > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, lineSpacing));
                                }

                                if (DrawOptimizationTransferLine(FontAwesomeIcon.ArrowDown, UIColors.Get("LightlessYellow"), downloadValue, transferTextWidth, transferTextSpacing, secondLineRowDownShift))
                                {
                                    UiSharedService.DrawLightlessTooltipText(BuildDownloadTooltip(downloadSummary));
                                }

                                if (transferVerticalPad > 0f)
                                {
                                    ImGui.Dummy(new Vector2(0f, transferVerticalPad));
                                }
                            }

                            ImGui.EndTable();
                        }

                        ImGui.TableNextColumn();
                        var separatorX = ImGui.GetCursorScreenPos().X - cellPadding.X;
                        ImGui.GetWindowDrawList().AddLine(
                            new Vector2(separatorX, separatorTop),
                            new Vector2(separatorX, separatorBottom),
                            ImGui.ColorConvertFloat4ToU32(accentBorder),
                            MathF.Max(1f, 1f * scale));
                        float cellWidth = ImGui.GetContentRegionAvail().X;
                        float offsetX = MathF.Max(0f, cellWidth - buttonRowWidth);
                        float alignedX = ImGui.GetCursorPosX() + offsetX;

                        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 6f * scale))
                        using (ImRaii.PushColor(ImGuiCol.Button, ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0f))))
                        {
                            var buttonBorderThickness = 10f * scale;
                            var buttonRounding = ImGui.GetStyle().FrameRounding;

                            DrawOptimizationStatusButtonRow(
                                "Texture Optimization",
                                textureStatusVisual.Icon,
                                textureStatusVisual.Color,
                                textureStatusVisual.Label,
                                performanceConfig,
                                OptimizationPanelSection.Texture,
                                FontAwesomeIcon.Images,
                                textureButtonSize,
                                "Texture Optimization",
                                alignedX,
                                statusIconSpacing,
                                buttonBorderThickness,
                                buttonRounding);

                            DrawOptimizationStatusButtonRow(
                                "Model Optimization",
                                modelStatusVisual.Icon,
                                modelStatusVisual.Color,
                                modelStatusVisual.Label,
                                performanceConfig,
                                OptimizationPanelSection.Model,
                                FontAwesomeIcon.ProjectDiagram,
                                modelButtonSize,
                                "Model Optimization",
                                alignedX,
                                statusIconSpacing,
                                buttonBorderThickness,
                                buttonRounding);
                        }

                        ImGui.EndTable();
                    }
                }
            }
        }

        footerSelune.DrawHighlightOnly(gradientTop, gradientBottom, ImGui.GetIO().DeltaTime);
        DrawOptimizationPopup();
        return true;
    }


    private bool DrawOptimizationStatLine(FontAwesomeIcon icon, Vector4 iconColor, string label, string value, float scale)
    {
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(icon, iconColor);
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        string lineText;
        if (string.IsNullOrEmpty(label))
        {
            lineText = value;
        }
        else if (string.IsNullOrEmpty(value))
        {
            lineText = label;
        }
        else
        {
            lineText = $"{label} {value}";
        }

        if (!string.IsNullOrEmpty(lineText))
        {
            ImGui.SameLine(0f, 6f * scale);
            ImGui.TextUnformatted(lineText);
            hovered |= ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        }

        return hovered;
    }

    private static TooltipContent? BuildVramTooltipData(PairVramTotals vram)
    {
        if (!vram.DisplayBytes.HasValue)
            return null;

        TooltipContent content = new("Total VRAM usage", FontAwesomeIcon.Memory);
        content.Text("Approximate texture memory across visible users.", TooltipTone.Muted);
        if (vram.OriginalBytes is { } original)
            content.Row("Original", UiPerformanceText.FormatVramBytes(original, vram.IsOriginalPartial), tone: TooltipTone.Warning);
        if (vram.EffectiveBytes is { } effective)
            content.Row("Effective", UiPerformanceText.FormatVramBytes(effective, vram.IsEffectivePartial), tone: TooltipTone.Positive);
        if (vram.SavedBytes is > 0 and var saved)
            content.Row("Saved", UiSharedService.ByteToString(saved), tone: TooltipTone.Accent);
        return content;
    }

    private static TooltipContent? BuildTriangleTooltipData(PairPerformanceTotals totals)
    {
        PairTriangleTotals triangles = totals.Triangles;
        if (triangles.Metrics is null && triangles.PendingPairs == 0)
            return null;

        TooltipContent content = new("Total active triangles", FontAwesomeIcon.ProjectDiagram);
        content.Text("Active triangle count across visible users.", TooltipTone.Muted);
        if (triangles.Metrics is { } counts)
        {
            content.Row("Active", UiPerformanceText.FormatTriangleCount(counts.Active, includeSuffix: true), tone: TooltipTone.Positive);
            content.Row("Decimation saved", counts.Saved is { } saved
                ? UiPerformanceText.FormatTriangleCount(saved, includeSuffix: true) : "n/a", tone: TooltipTone.Accent);
        }
        if (triangles.PendingPairs > 0)
            content.Row("Pending pairs", triangles.PendingPairs.ToString(CultureInfo.InvariantCulture), tone: TooltipTone.Accent);
        return content;
    }

    private static bool IsQueueBusy(AssetProcessingQueueMetrics metrics)
        => metrics.PendingCount > 0 || metrics.ActiveCount > 0;

    private static string FormatQueueInlineStatus(AssetProcessingQueueMetrics metrics)
    {
        if (!IsQueueBusy(metrics))
        {
            return string.Empty;
        }

        return FormattableString.Invariant($"{metrics.ActiveCount:N0}/{metrics.PendingCount:N0}");
    }

    private static TooltipContent BuildQueueTooltipData(string title, AssetProcessingQueueMetrics metrics)
        => new TooltipContent(title, FontAwesomeIcon.Tasks)
            .Text("Current optimization queue state.", TooltipTone.Muted)
            .Row("Pending", metrics.PendingCount.ToString(CultureInfo.InvariantCulture), tone: TooltipTone.Warning)
            .Row("Running", metrics.ActiveCount.ToString(CultureInfo.InvariantCulture), tone: TooltipTone.Positive)
            .Row("Workers", metrics.WorkerCount.ToString(CultureInfo.InvariantCulture), tone: TooltipTone.Accent);

    private enum OptimizationStatus
    {
        Off,
        Partial,
        On,
    }

    private static OptimizationStatus GetTextureOptimizationStatus(PlayerPerformanceConfig config)
        => PairOptimizationService.IsTextureOptimizationEnabled(config)
            ? OptimizationStatus.On
            : OptimizationStatus.Off;

    private static OptimizationStatus GetModelOptimizationStatus(PlayerPerformanceConfig config)
    {
        if (!config.EnableModelDecimation)
        {
            return OptimizationStatus.Off;
        }

        bool hasTargets = config.ModelDecimationAllowBody
            || config.ModelDecimationAllowFaceHead
            || config.ModelDecimationAllowTail
            || config.ModelDecimationAllowClothing
            || config.ModelDecimationAllowAccessories;

        return hasTargets
            ? OptimizationStatus.On
            : OptimizationStatus.Partial;
    }

    private static (FontAwesomeIcon Icon, Vector4 Color, string Label) GetOptimizationStatusVisual(OptimizationStatus status)
    {
        return status switch
        {
            OptimizationStatus.On => (FontAwesomeIcon.Check, UIColors.Get("LightlessGreen"), "Enabled"),
            OptimizationStatus.Partial => (FontAwesomeIcon.ExclamationTriangle, UIColors.Get("LightlessYellow"), "Partial"),
            _ => (FontAwesomeIcon.Times, UIColors.Get("DimRed"), "Disabled"),
        };
    }

    private static void AddTextureOptimizationStatusRows(TooltipContent content, PlayerPerformanceConfig config)
    {
        content
            .Row("Downscale oversized textures", FormatOnOff(config.EnableTextureDownscale), tone: OnOffTone(config.EnableTextureDownscale))
            .Row("Compress uncompressed textures", FormatOnOff(config.EnableUncompressedTextureCompression), tone: OnOffTone(config.EnableUncompressedTextureCompression))
            .Row("Max dimension", config.TextureDownscaleMaxDimension.ToString(CultureInfo.InvariantCulture))
            .Row("Only downscale uncompressed", FormatOnOff(config.OnlyDownscaleUncompressedTextures), tone: OnOffTone(config.OnlyDownscaleUncompressedTextures))
            .Row("Skip auto-compress mipmaps", FormatOnOff(config.SkipUncompressedTextureCompressionMipMaps), tone: OnOffTone(config.SkipUncompressedTextureCompressionMipMaps))
            .Row("Keep original textures", FormatOnOff(config.KeepOriginalTextureFiles), tone: OnOffTone(config.KeepOriginalTextureFiles))
            .Row("Skip preferred pairs", FormatOnOff(config.SkipTextureDownscaleForPreferredPairs), tone: OnOffTone(config.SkipTextureDownscaleForPreferredPairs));
    }

    private static void AddModelOptimizationStatusRows(TooltipContent content, PlayerPerformanceConfig config)
    {
        var targets = new List<string>();
        if (config.ModelDecimationAllowBody)
        {
            targets.Add("Body");
        }

        if (config.ModelDecimationAllowFaceHead)
        {
            targets.Add("Face/head");
        }

        if (config.ModelDecimationAllowTail)
        {
            targets.Add("Tails/Ears");
        }

        if (config.ModelDecimationAllowClothing)
        {
            targets.Add("Clothing");
        }

        if (config.ModelDecimationAllowAccessories)
        {
            targets.Add("Accessories");
        }

        var targetLabel = targets.Count > 0 ? string.Join(", ", targets) : "None";
        var targetTone = targets.Count > 0 ? TooltipTone.Positive : TooltipTone.Negative;
        var threshold = config.ModelDecimationTriangleThreshold.ToString("N0", CultureInfo.InvariantCulture);
        var targetRatio = FormatPercent(config.ModelDecimationTargetRatio);

        content
            .Row("Decimation enabled", FormatOnOff(config.EnableModelDecimation), tone: OnOffTone(config.EnableModelDecimation))
            .Row("Triangle threshold", threshold)
            .Row("Target ratio", targetRatio)
            .Row("Avoid body intersection", FormatOnOff(config.ModelDecimationAvoidBodyIntersection), tone: OnOffTone(config.ModelDecimationAvoidBodyIntersection))
            .Row("Keep original models", FormatOnOff(config.KeepOriginalModelFiles), tone: OnOffTone(config.KeepOriginalModelFiles))
            .Row("Skip preferred pairs", FormatOnOff(config.SkipModelDecimationForPreferredPairs), tone: OnOffTone(config.SkipModelDecimationForPreferredPairs))
            .Row("Targets", targetLabel, tone: targetTone);
    }

    private static string FormatOnOff(bool value)
        => value ? "On" : "Off";

    private static string FormatPercent(double value)
        => FormattableString.Invariant($"{value * 100d:0.#}%");

    private static TooltipTone OnOffTone(bool value)
        => value ? TooltipTone.Positive : TooltipTone.Negative;

    private float GetIconWidth(FontAwesomeIcon icon)
        => _uiSharedService.GetIconSize(icon).X;

    private static string BuildUploadValue(FileUploadManager.UploadMetrics summary)
    {
        if (!summary.HasUploads)
        {
            return string.Empty;
        }

        return summary.TotalUploads > 0
            ? $"{summary.DoneUploads}/{summary.TotalUploads}"
            : $"{UiSharedService.ByteToString(summary.TransferredBytes)}/{UiSharedService.ByteToString(summary.TotalBytes)}";
    }

    private static string BuildDownloadValue(DownloadSummary summary)
    {
        if (!summary.HasDownloads)
        {
            return string.Empty;
        }

        return summary.TotalFiles > 0
            ? $"{summary.TransferredFiles}/{summary.TotalFiles}"
            : $"{UiSharedService.ByteToString(summary.TransferredBytes)}/{UiSharedService.ByteToString(summary.TotalBytes)}";
    }

    private static string BuildUploadTooltip(FileUploadManager.UploadMetrics summary)
    {
        if (!summary.HasUploads)
        {
            return "No uploads in progress";
        }

        var countText = summary.TotalUploads > 0
            ? $"{summary.DoneUploads}/{summary.TotalUploads}"
            : "n/a";

        if (summary.TotalBytes > 0)
        {
            var bytesText =
                $"{UiSharedService.ByteToString(summary.TransferredBytes)}/{UiSharedService.ByteToString(summary.TotalBytes)}";
            return $"Uploads in progress\n{countText} ({bytesText})";
        }

        return $"Uploads in progress\n{countText}";
    }

    private static string BuildDownloadTooltip(DownloadSummary summary)
    {
        if (!summary.HasDownloads)
        {
            return "No downloads in progress";
        }

        var countText = summary.TotalFiles > 0
            ? $"{summary.TransferredFiles}/{summary.TotalFiles}"
            : "n/a";

        if (summary.TotalBytes > 0)
        {
            var bytesText =
                $"{UiSharedService.ByteToString(summary.TransferredBytes)}/{UiSharedService.ByteToString(summary.TotalBytes)}";
            return $"Downloads in progress\n{countText} ({bytesText})";
        }

        return $"Downloads in progress\n{countText}";
    }

    private bool DrawOptimizationTransferLine(
        FontAwesomeIcon icon,
        Vector4 iconColor,
        string value,
        float reservedTextWidth,
        float textSpacing,
        float rowYOffset = 0f)
    {
        ImGui.AlignTextToFramePadding();
        float startX = ImGui.GetCursorPosX();
        float startY = ImGui.GetCursorPosY() + rowYOffset;
        bool hovered = false;
        Vector2 afterTextPos;
        ImGui.SetCursorPos(new Vector2(startX, startY));
        if (!string.IsNullOrEmpty(value))
        {
            ImGui.TextUnformatted(value);
            hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            afterTextPos = ImGui.GetCursorPos();
        }
        else
        {
            ImGui.Dummy(new Vector2(reservedTextWidth, ImGui.GetTextLineHeight()));
            afterTextPos = ImGui.GetCursorPos();
        }

        ImGui.SetCursorPos(new Vector2(startX + reservedTextWidth + textSpacing, startY));
        _uiSharedService.IconText(icon, iconColor);
        hovered |= ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        ImGui.SetCursorPos(afterTextPos);
        return hovered;
    }

    private bool DrawOptimizationQueueLine(
        FontAwesomeIcon icon,
        Vector4 iconColor,
        string value,
        float reservedTextWidth,
        float textSpacing,
        float horizontalPad,
        float rowYOffset = 0f)
    {
        ImGui.AlignTextToFramePadding();
        float startX = ImGui.GetCursorPosX() + horizontalPad;
        float startY = ImGui.GetCursorPosY() + rowYOffset;
        bool hovered = false;
        Vector2 afterTextPos;
        ImGui.SetCursorPos(new Vector2(startX, startY));
        if (!string.IsNullOrEmpty(value))
        {
            ImGui.TextUnformatted(value);
            hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            afterTextPos = ImGui.GetCursorPos();
        }
        else
        {
            ImGui.Dummy(new Vector2(reservedTextWidth, ImGui.GetTextLineHeight()));
            afterTextPos = ImGui.GetCursorPos();
        }

        ImGui.SetCursorPos(new Vector2(startX + reservedTextWidth + textSpacing, startY));
        _uiSharedService.IconText(icon, iconColor);
        hovered |= ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        ImGui.SetCursorPos(afterTextPos);
        return hovered;
    }

    private static void DrawOptimizationButtonTooltip(string title)
        => TooltipRenderer.Draw(new TooltipContent(title).Text("Open optimization settings.", TooltipTone.Muted));

    private void DrawOptimizationStatusButtonRow(
        string statusTitle,
        FontAwesomeIcon statusIcon,
        Vector4 statusColor,
        string statusLabel,
        PlayerPerformanceConfig performanceConfig,
        OptimizationPanelSection section,
        FontAwesomeIcon buttonIcon,
        Vector2 buttonSize,
        string tooltipTitle,
        float alignedX,
        float iconSpacing,
        float buttonBorderThickness,
        float buttonRounding)
    {
        ImGui.SetCursorPosX(alignedX);
        ImGui.AlignTextToFramePadding();
        _uiSharedService.IconText(statusIcon, statusColor);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
        {
            OptimizationStatus status = section == OptimizationPanelSection.Texture
                ? GetTextureOptimizationStatus(performanceConfig) : GetModelOptimizationStatus(performanceConfig);
            TooltipContent content = new(statusTitle, statusIcon)
            {
                Status = statusLabel,
                StatusTone = status switch
                {
                    OptimizationStatus.On => TooltipTone.Positive,
                    OptimizationStatus.Off => TooltipTone.Negative,
                    _ => TooltipTone.Warning,
                },
            };
            if (section == OptimizationPanelSection.Texture)
                AddTextureOptimizationStatusRows(content, performanceConfig);
            else
                AddModelOptimizationStatusRows(content, performanceConfig);
            TooltipRenderer.Draw(content);
        }

        ImGui.SameLine(0f, iconSpacing);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(_uiSharedService.GetIconText(buttonIcon), buttonSize))
            {
                OpenOptimizationPopup(section);
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
        {
            Selune.RegisterHighlight(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), SeluneHighlightMode.Both, true, buttonBorderThickness, exactSize: true, clipToElement: true, roundingOverride: buttonRounding);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
        {
            DrawOptimizationButtonTooltip(tooltipTitle);
        }
    }

    private void OpenOptimizationPopup(OptimizationPanelSection section)
    {
        _optimizationPopupSection = section;
        _optimizationPopupOpen = true;
        _optimizationPopupRequest = true;
    }

    private void DrawOptimizationPopup()
    {
        if (!_optimizationPopupOpen)
        {
            return;
        }

        if (_optimizationPopupRequest)
        {
            ImGui.OpenPopup(OptimizationPopupId);
            _optimizationPopupRequest = false;
        }

        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextWindowSize(new Vector2(620f * scale, 700f * scale), ImGuiCond.FirstUseEver);

        ImGui.SetNextWindowSizeConstraints(new Vector2(440, 360) * scale, new Vector2(1200, 1200) * scale);
        using ImRaii.PopupDisposable popup = ImRaii.PopupModal(OptimizationPopupId, ref _optimizationPopupOpen, UiSharedService.PopupWindowFlags & ~ImGuiWindowFlags.NoResize);
        if (popup)
        {
            DrawOptimizationPopupHeader();
            ImGui.Separator();
            ImGui.Dummy(new Vector2(0f, 4f * scale));
            using (var child = ImRaii.Child("optimization-popup-body", new Vector2(0f, 0f), false))
            {
                if (child)
                {
                    _optimizationSettingsPanel.DrawPopup(_optimizationPopupSection);
                }
            }
        }
    }

    private void DrawOptimizationPopupHeader()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var (title, icon, color, section) = GetPopupHeaderData(_optimizationPopupSection);
        var settingsButtonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Cog);
        using (var table = ImRaii.Table("optimization-popup-header", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoBordersInBody))
        {
            if (!table)
            {
                return;
            }

            ImGui.TableSetupColumn("Title", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Settings", ImGuiTableColumnFlags.WidthFixed, settingsButtonSize.X);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (_uiSharedService.MediumFont.Push())
            {
                _uiSharedService.IconText(icon, color);
                ImGui.SameLine(0f, 6f * scale);
                ImGui.TextColored(color, title);
            }

            ImGui.TableNextColumn();
            using (ImRaii.PushFont(UiBuilder.IconFont))
            {
                if (ImGui.Button(FontAwesomeIcon.Cog.ToIconString(), settingsButtonSize))
                {
                    OpenOptimizationSettings(section);
                }
            }

            UiSharedService.AttachToolTip("Open this section in Settings.");
        }
    }

    private void OpenOptimizationSettings(OptimizationPanelSection section)
    {
        var target = section == OptimizationPanelSection.Texture
            ? PerformanceSettingsSection.TextureOptimization
            : PerformanceSettingsSection.ModelOptimization;
        _lightlessMediator.Publish(new OpenPerformanceSettingsMessage(target));
        _optimizationPopupOpen = false;
        ImGui.CloseCurrentPopup();
    }

    private static (string Title, FontAwesomeIcon Icon, Vector4 Color, OptimizationPanelSection Section) GetPopupHeaderData(OptimizationPanelSection section)
    {
        return section == OptimizationPanelSection.Texture
            ? ("Texture Optimization", FontAwesomeIcon.Images, UIColors.Get("LightlessYellow"), OptimizationPanelSection.Texture)
            : ("Model Optimization", FontAwesomeIcon.ProjectDiagram, UIColors.Get("LightlessOrange"), OptimizationPanelSection.Model);
    }

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct DownloadSummary(int TotalFiles, int TransferredFiles, long TransferredBytes, long TotalBytes)
    {
        public bool HasDownloads => TotalFiles > 0 || TotalBytes > 0;
    }

}
