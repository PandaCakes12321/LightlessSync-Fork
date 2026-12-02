using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

internal partial class DownloadUi
{
    protected override void DrawInternal()
    {
        var frame = CreateFrameContext();
        var snapshot = frame.DrawTransferWindow || frame.DrawTransferBars
            ? _transferUiSnapshotBuilder.Build(frame.Now)
            : DownloadUiTransferSnapshot.Empty;

        if (frame.DrawTransferWindow)
        {
            RenderTransferWindow(frame, snapshot);
        }

        if (frame.DrawTransferBars)
        {
            DrawTransferBar(frame, snapshot);
        }

        if (frame.DrawUploading)
        {
            DrawUploadingLabels(frame);
        }
    }

    private DownloadUiFrameContext CreateFrameContext()
    {
        var drawTransferWindow = _configService.Current.ShowTransferWindow;
        var drawTransferBars = _configService.Current.ShowTransferBars;
        var drawUploading = _configService.Current.ShowUploading && (drawTransferWindow || drawTransferBars);
        var useNotifications =
            drawTransferWindow &&
            _configService.Current.UseLightlessNotifications &&
            _configService.Current.LightlessDownloadNotification == NotificationLocation.LightlessUi;

        return new DownloadUiFrameContext(
            ImGui.GetTime(),
            ImGui.GetBackgroundDrawList(),
            ImGui.GetWindowPos(),
            ImGui.GetTextLineHeight(),
            drawTransferWindow,
            drawTransferBars,
            _configService.Current.TransferBarsShowText,
            _configService.Current.TransferBarsHeight,
            _configService.Current.TransferBarsWidth,
            drawUploading,
            useNotifications,
            _configService.Current.ShowPlayerLinesTransferWindow,
            _configService.Current.ShowPlayerSpeedBarsTransferWindow
        );
    }

    private void RenderTransferWindow(DownloadUiFrameContext frame, DownloadUiTransferSnapshot snapshot)
    {
        if (frame.UseNotifications)
        {
            if (snapshot.HasEntries)
            {
                _notificationController.UpdateIfChanged(snapshot, _pairProcessingLimiter.GetSnapshot());
            }
            else
            {
                _notificationController.DismissIfNeeded();
            }
        }

        DrawDownloadSummaryBox(frame, snapshot);
    }

    private void DrawTransferBar(DownloadUiFrameContext frame, DownloadUiTransferSnapshot snapshot)
    {
        if (!snapshot.HasEntries)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var framePadding = 2f * scale;
        var rounding = 5f * scale;
        var shadowOffset = new Vector2(scale, 2f * scale);

        foreach (var transfer in snapshot.Entries)
        {
            var source = transfer.Transfer;
            var gameObject = _downloadUiState.ResolveCurrentHandler(source.OwnerKey, source.Handler)?.GetGameObject();
            var screenPos = source.UpdateScreenPosition(gameObject is null ? Vector2.Zero : _dalamudUtilService.WorldToScreen(gameObject));
            if (screenPos == Vector2.Zero)
                continue;

            var downloadText = FormatCompactTransferText(transfer);
            var textSize = frame.TransferBarsShowText
                ? ImGui.CalcTextSize(downloadText)
                : new Vector2(10, 10);

            var dlBarHeight = Math.Max(frame.TransferBarsHeight, (int)textSize.Y + 5);
            var dlBarWidth = Math.Max(frame.TransferBarsWidth, (int)textSize.X + 10);

            var dlBarStart = new Vector2(screenPos.X - dlBarWidth / 2f, screenPos.Y - dlBarHeight / 2f);
            var dlBarEnd = new Vector2(screenPos.X + dlBarWidth / 2f, screenPos.Y + dlBarHeight / 2f);
            var frameStart = dlBarStart - new Vector2(framePadding);
            var frameEnd = dlBarEnd + new Vector2(framePadding);

            frame.DrawList.AddRectFilled(
                frameStart + shadowOffset,
                frameEnd + shadowOffset,
                UiSharedService.Color(0, 0, 0, 55),
                rounding + framePadding
            );
            frame.DrawList.AddRectFilled(
                frameStart,
                frameEnd,
                UiSharedService.Color(10, 8, 14, 72),
                rounding + framePadding
            );
            DrawPipelineProgressBar(
                frame.DrawList,
                dlBarStart,
                dlBarEnd,
                transfer.Metrics,
                UiSharedService.Color(12, 10, 16, 76),
                rounding);

            if (!frame.TransferBarsShowText)
            {
                continue;
            }

            var actualTextSize = ImGui.CalcTextSize(downloadText);
            UiSharedService.DrawOutlinedFont(
                frame.DrawList,
                downloadText,
                screenPos with
                {
                    X = screenPos.X - actualTextSize.X / 2f - 1,
                    Y = screenPos.Y - actualTextSize.Y / 2f - 1,
                },
                UiSharedService.Color(245, 242, 250, 235),
                UiSharedService.Color(0, 0, 0, 150),
                1
            );
        }
    }

    private void DrawDownloadSummaryBox(DownloadUiFrameContext frame, DownloadUiTransferSnapshot snapshot)
    {
        var metrics = snapshot.Metrics;
        if (!snapshot.HasEntries || metrics.TotalFiles == 0 || metrics.TotalBytes == 0)
        {
            return;
        }

        const float padding = 6f;
        const float spacingY = 2f;
        const float minBoxWidth = 320f;

        var headerText = metrics.State switch
        {
            DownloadProgressState.Downloading or DownloadProgressState.Decompressing =>
                $"Preparing {metrics.ProcessedFiles}/{metrics.ProcessingTotalFiles} files",
            DownloadProgressState.Completed => $"Completed {metrics.TotalFiles}/{metrics.TotalFiles} files",
            _ => $"Downloading {metrics.TransferredFiles}/{metrics.TotalFiles} files",
        };
        var bytesText =
            $"{UiSharedService.ByteToString(metrics.TransferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(metrics.TotalBytes)} downloaded";
        var speedText = snapshot.TotalSpeedBytesPerSecond > 0
            ? $"{UiSharedService.ByteToString((long)snapshot.TotalSpeedBytesPerSecond)}/s"
            : "Calculating in lightspeed...";

        var headerSize = ImGui.CalcTextSize(headerText);
        var bytesSize = ImGui.CalcTextSize(bytesText);
        var totalSpeedSize = ImGui.CalcTextSize(speedText);

        var contentWidth = Math.Max(headerSize.X, Math.Max(bytesSize.X, totalSpeedSize.X));
        IReadOnlyList<DownloadUiTransferEntry> orderedEntries = [];
        if (frame.ShowPlayerLinesTransferWindow)
        {
            orderedEntries = snapshot.EntriesBySize;
            foreach (var entry in orderedEntries)
            {
                var line = $"{entry.Name}   {entry.DetailText}";
                var lineSize = ImGui.CalcTextSize(line);
                if (lineSize.X > contentWidth)
                {
                    contentWidth = lineSize.X;
                }
            }
        }

        var globalBarHeight = frame.LineHeight * 0.8f;
        var perPlayerBarHeight = frame.LineHeight * 0.4f;
        var boxWidth = Math.Max(contentWidth + padding * 2, minBoxWidth);

        var boxHeight = padding + globalBarHeight + padding;
        boxHeight += frame.LineHeight + spacingY;
        boxHeight += frame.LineHeight + spacingY;
        boxHeight += frame.LineHeight * 1.4f + spacingY;

        if (frame.ShowPlayerLinesTransferWindow)
        {
            foreach (var entry in orderedEntries)
            {
                boxHeight += frame.LineHeight + spacingY;

                var showBar = frame.ShowPlayerSpeedBarsTransferWindow && entry.Metrics.TransferredBytes > 0;
                if (showBar)
                {
                    boxHeight += perPlayerBarHeight + spacingY;
                }
            }
        }

        boxHeight += padding;

        var boxMin = frame.WindowPos;
        var boxMax = new Vector2(frame.WindowPos.X + boxWidth, frame.WindowPos.Y + boxHeight);

        frame.DrawList.AddRectFilled(boxMin, boxMax, UiSharedService.Color(0, 0, 0, _transferBoxTransparency), 5f);
        frame.DrawList.AddRect(boxMin, boxMax, UiSharedService.Color(ImGuiColors.DalamudGrey), 5f);

        var cursor = boxMin + new Vector2(padding, padding);
        var barMin = cursor;
        var barMax = new Vector2(boxMin.X + boxWidth - padding, cursor.Y + globalBarHeight);

        DrawPipelineProgressBar(
            frame.DrawList,
            barMin,
            barMax,
            metrics,
            UiSharedService.Color(40, 40, 40, _transferBoxTransparency),
            3f);

        cursor.Y = barMax.Y + padding;

        UiSharedService.DrawOutlinedFont(
            frame.DrawList,
            headerText,
            cursor,
            UiSharedService.Color(ImGuiColors.DalamudWhite),
            UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
            1
        );
        cursor.Y += frame.LineHeight + spacingY;

        UiSharedService.DrawOutlinedFont(
            frame.DrawList,
            bytesText,
            cursor,
            UiSharedService.Color(ImGuiColors.DalamudWhite),
            UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
            1
        );
        cursor.Y += frame.LineHeight + spacingY;

        UiSharedService.DrawOutlinedFont(
            frame.DrawList,
            speedText,
            cursor,
            UiSharedService.Color(UIColors.Get("LightlessPurple")),
            UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
            1
        );
        cursor.Y += frame.LineHeight * 1.4f + spacingY;

        if (!frame.ShowPlayerLinesTransferWindow)
        {
            return;
        }

        foreach (var entry in orderedEntries)
        {
            var hasSpeed = entry.SpeedBytesPerSecond > 0;
            var playerSpeedText = hasSpeed
                ? $"{UiSharedService.ByteToString((long)entry.SpeedBytesPerSecond)}/s"
                : "-";
            var showBar = frame.ShowPlayerSpeedBarsTransferWindow && entry.Metrics.TransferredBytes > 0;

            UiSharedService.DrawOutlinedFont(
                frame.DrawList,
                entry.Name,
                cursor,
                UiSharedService.Color(255, 255, 255, _transferBoxTransparency),
                UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
                1
            );
            var detailSize = ImGui.CalcTextSize(entry.DetailText);
            UiSharedService.DrawOutlinedFont(
                frame.DrawList,
                entry.DetailText,
                new Vector2(boxMax.X - padding - detailSize.X, cursor.Y),
                UiSharedService.Color(ImGuiColors.DalamudGrey),
                UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
                1
            );
            cursor.Y += frame.LineHeight + spacingY;

            if (!showBar)
            {
                continue;
            }

            var barBgMin = new Vector2(boxMin.X + padding, cursor.Y);
            var barBgMax = new Vector2(boxMax.X - padding, cursor.Y + perPlayerBarHeight);
            DrawPipelineProgressBar(
                frame.DrawList,
                barBgMin,
                barBgMax,
                entry.Metrics,
                UiSharedService.Color(40, 40, 40, _transferBoxTransparency),
                3f);

            var bytesInside =
                $"{UiSharedService.ByteToString(entry.Metrics.TransferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(entry.Metrics.TotalBytes)}";
            var barText = hasSpeed
                ? $"{bytesInside} @ {playerSpeedText}"
                : bytesInside;

            if (!string.IsNullOrEmpty(barText))
            {
                var barTextSize = ImGui.CalcTextSize(barText);
                var barTextPos = new Vector2(
                    barBgMin.X + ((barBgMax.X - barBgMin.X) - barTextSize.X) / 2f - 1,
                    barBgMin.Y + ((perPlayerBarHeight - barTextSize.Y) / 2f) - 1
                );

                UiSharedService.DrawOutlinedFont(
                    frame.DrawList,
                    barText,
                    barTextPos,
                    UiSharedService.Color(255, 255, 255, _transferBoxTransparency),
                    UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
                    1
                );
            }

            cursor.Y += perPlayerBarHeight + spacingY;
        }
    }

    private static string FormatCompactTransferText(DownloadUiTransferEntry transfer)
    {
        if (transfer.Metrics.State is not (DownloadProgressState.Downloading or DownloadProgressState.Decompressing))
        {
            return transfer.StatusText;
        }

        if (!transfer.HasValidSize)
        {
            return transfer.DetailText;
        }

        return $"{UiSharedService.ByteToString(transfer.Metrics.TransferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(transfer.Metrics.TotalBytes)} | {transfer.DetailText}";
    }

    private static void DrawPipelineProgressBar(
        ImDrawListPtr drawList,
        Vector2 minimum,
        Vector2 maximum,
        in DownloadProgressMetrics metrics,
        uint backgroundColor,
        float rounding)
    {
        drawList.AddRectFilled(minimum, maximum, backgroundColor, rounding);

        var width = maximum.X - minimum.X;
        var middleY = minimum.Y + (maximum.Y - minimum.Y) * 0.5f;
        var laneGap = Math.Min(1f * ImGuiHelpers.GlobalScale, (maximum.Y - minimum.Y) * 0.1f);
        var downloadProgress = metrics.DownloadProgress;
        if (downloadProgress > 0f)
        {
            drawList.AddRectFilled(
                minimum,
                new Vector2(minimum.X + width * downloadProgress, middleY - laneGap * 0.5f),
                UiSharedService.Color(GetProgressColor(0.48f)),
                rounding,
                ImDrawFlags.RoundCornersTop);
        }

        var processingProgress = metrics.ProcessingProgress;
        if (processingProgress > 0f)
        {
            drawList.AddRectFilled(
                new Vector2(minimum.X, middleY + laneGap * 0.5f),
                new Vector2(minimum.X + width * processingProgress, maximum.Y),
                UiSharedService.Color(GetProgressColor(0.78f)),
                rounding,
                ImDrawFlags.RoundCornersBottom);
        }

        drawList.AddLine(
            new Vector2(minimum.X + rounding, middleY),
            new Vector2(maximum.X - rounding, middleY),
            UiSharedService.Color(0, 0, 0, 45));
        drawList.AddRect(
            minimum,
            maximum,
            UiSharedService.Color(GetProgressColor(0.55f)),
            rounding,
            ImDrawFlags.None,
            Math.Max(1f, ImGuiHelpers.GlobalScale));

        static Vector4 GetProgressColor(float opacity)
        {
            var color = UIColors.Get("LightlessPurple");
            color.W *= opacity;
            return color;
        }
    }

    private void DrawUploadingLabels(DownloadUiFrameContext frame)
    {
        using var _ = _uiShared.UidFont.Push();
        const string uploadText = "Uploading";
        var textSize = ImGui.CalcTextSize(uploadText);
        var textColor = UiSharedService.Color(UIColors.Get("LightlessOrange"));
        var outlineColor = UiSharedService.Color(0, 0, 0, 100);

        foreach (var upload in _downloadUiState.EnumerateUploadingPlayers())
        {
            var handler = _downloadUiState.ResolveCurrentHandler(upload.OwnerKey, upload.Handler);
            if (handler is null)
            {
                _downloadUiState.RemoveUploadingPlayer(upload.UploadKey);
                continue;
            }

            var gameObject = handler.GetGameObject();
            if (gameObject == null)
            {
                if (string.IsNullOrWhiteSpace(upload.OwnerKey))
                    _downloadUiState.RemoveUploadingPlayer(upload.UploadKey);
                continue;
            }

            var screenPos = _dalamudUtilService.WorldToScreen(gameObject);
            if (screenPos == Vector2.Zero)
            {
                continue;
            }

            try
            {
                UiSharedService.DrawOutlinedFont(
                    frame.DrawList,
                    uploadText,
                    screenPos with { X = screenPos.X - textSize.X / 2f - 1, Y = screenPos.Y - textSize.Y / 2f - 1 },
                    textColor,
                    outlineColor,
                    2
                );
            }
            catch
            {
                _logger.LogDebug("Error drawing upload progress");
            }
        }
    }

}
