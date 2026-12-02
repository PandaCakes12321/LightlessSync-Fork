using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Events;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Optimization;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LightlessSync.UI.Settings;

public static class SettingsHelper
{
    public static Vector3 PackedColorToVector3(uint color)
        => new(
            (color & 0xFF) / 255f,
            ((color >> 8) & 0xFF) / 255f,
            ((color >> 16) & 0xFF) / 255f);

    public static uint Vector3ToPackedColor(Vector3 color)
        => PackChannel(color.X) | (PackChannel(color.Y) << 8) | (PackChannel(color.Z) << 16);

    public static Vector4 PackedThemeColorToVector4(uint packed)
        => new(PackedColorToVector3(packed), (packed >> 24) / 255f);

    public static uint ThemeVector4ToPackedColor(Vector4 color)
        => Vector3ToPackedColor(new Vector3(color.X, color.Y, color.Z)) | (PackChannel(color.W) << 24);

    private static uint PackChannel(float channel)
        => (uint)Math.Clamp((int)MathF.Round(Math.Clamp(channel, 0f, 1f) * 255f), 0, 255);

    public static bool DrawDtrColorEditors(ref DtrColors colors)
    {
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var foregroundColor = PackedColorToVector3(colors.Foreground);
        var glowColor = PackedColorToVector3(colors.Glow);

        const ImGuiColorEditFlags colorFlags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel;
        var changed = ImGui.ColorEdit3("###foreground", ref foregroundColor, colorFlags);
        if (ImGui.IsItemHovered())
            UiSharedService.DrawLightlessTooltipText("Foreground Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        changed |= ImGui.ColorEdit3("###glow", ref glowColor, colorFlags);
        if (ImGui.IsItemHovered())
            UiSharedService.DrawLightlessTooltipText("Glow Color - Set to pure black (#000000) to use the default color");

        if (changed)
            colors = new(Vector3ToPackedColor(foregroundColor), Vector3ToPackedColor(glowColor));

        return changed;
    }

    public static bool InputDtrColors(string label, ref DtrColors colors)
    {
        using var id = ImRaii.PushId(label);
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var ret = DrawDtrColorEditors(ref colors);

        ImGui.SameLine(0.0f, innerSpacing);
        ImGui.TextUnformatted(label);

        return ret;
    }

    public static bool DrawStyleResetButton(string key, bool hasOverride, string? tooltipOverride = null)
    {
        using var id = ImRaii.PushId($"reset-{key}");
        using var disabled = ImRaii.Disabled(!hasOverride);
        var availableWidth = ImGui.GetContentRegionAvail().X;
        bool pressed = false;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(FontAwesomeIcon.Undo.ToIconString(), new Vector2(availableWidth, 0)))
                pressed = true;
        }

        var tooltip = tooltipOverride ?? (hasOverride
            ? "Reset this style override to its default value."
            : "Value already matches the default.");
        UiSharedService.AttachToolTip(tooltip);
        return pressed;
    }

    public static void DrawEnabledDisabledText(bool enabled)
    {
        if (enabled)
        {
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Enabled");
        }
        else
        {
            ImGui.TextColored(UIColors.Get("DimRed"), "Disabled");
        }
    }

    public static string FormatTimestamp(DateTime? value)
    {
        return value is null ? "n/a" : value.Value.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);
    }

    public static string? FormatCountdown(double? remainingSeconds)
    {
        if (!remainingSeconds.HasValue)
            return "No";

        var secs = Math.Max(0, remainingSeconds.Value);
        var t = TimeSpan.FromSeconds(secs);

        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
    }

    public static string FormatBytes(long value) => value < 0 ? "n/a" : UiSharedService.ByteToString(value);

    internal static string FormatSpeedTestResult(FileTransferSpeedTestResult result)
        => result.Error is { } error ? $"{result.Server}: {error}" : $"{result.Server}: ~{FormatBytesPerSecond(result.BytesPerSecond)}";

    internal static async Task<IReadOnlyList<string>> RunSpeedTestAsync(
        FileTransferOrchestrator transfers, FileTransferServerList catalog, CancellationToken token)
    {
        IReadOnlyList<FileTransferSpeedTestResult> results = await transfers.RunSpeedTestAsync(catalog, token).ConfigureAwait(false);
        return results.Select(FormatSpeedTestResult).ToArray();
    }

    internal static FileTransferCatalogSnapshot DrawDownloadServerCatalog(SettingsContext context, float width)
    {
        using var group = ImRaii.Group();
        FileTransferCatalogSnapshot catalog = context.FileTransferOrchestrator.DownloadCatalog;
        if (width >= 340f * ImGuiHelpers.GlobalScale)
        {
            using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, Vector2.Zero);
            using var table = ImRaii.Table("##download-catalog", 2,
                ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings, new Vector2(width, 0));
            if (table)
            {
                float buttonWidth = ActionButton.CalcWidth(FontAwesomeIcon.Sync, "Refresh");
                ImGui.TableSetupColumn("Availability", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Refresh", ImGuiTableColumnFlags.WidthFixed, buttonWidth);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                DrawStatus(ImGui.GetContentRegionAvail().X);
                ImGui.TableNextColumn();
                DrawRefresh();
            }
        }
        else
        {
            DrawStatus(width);
            DrawRefresh();
        }
        return catalog;

        void DrawStatus(float availableWidth)
        {
            using var wrap = ImRaiiScope.TextWrapPos(ImGui.GetCursorPosX() + availableWidth);
            using var color = ImRaii.PushColor(ImGuiCol.Text, catalog.Error is null
                ? ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled] : UIColors.Get("LightlessYellow"));
            ImGui.TextUnformatted(FormatDownloadServerStatus(catalog));
        }

        void DrawRefresh()
        {
            using var disabled = ImRaii.Disabled(catalog.Connection is null || catalog.IsLoading);
            if (!context.UiShared.IconTextButton(FontAwesomeIcon.Sync, "Refresh")) return;
            context.FileTransferOrchestrator.RefreshDownloadServers();
            catalog = context.FileTransferOrchestrator.DownloadCatalog;
        }
    }

    internal static string FormatDownloadServerStatus(FileTransferCatalogSnapshot catalog)
    {
        if (catalog.Connection is null) return "Connect to load available regions and file servers.";
        if (catalog.IsLoading) return catalog.Servers is null ? "Loading regions and file servers..." : "Updating regions and file servers. Your current choices remain available.";
        if (catalog.Error is not null) return catalog.Servers is null ? "Could not load file servers. Select Refresh to retry." : "Refresh failed. Showing the last available regions and file servers.";
        if (catalog.Servers is not { } servers) return "No file servers are available yet.";
        return servers.SupportsRegionSelection
            ? $"{servers.Regions.Count} regions / {servers.Servers.Count} file servers"
            : $"{servers.Servers.Count} file servers. This service does not publish region choices.";
    }

    public static string FormatBytesPerSecond(double value)
    {
        if (value <= 0)
            return "0 B/s";

        return $"{UiSharedService.ByteToString((long)Math.Round(value))}/s";
    }

    public static string FormatCharacterId(uint id) => id == uint.MaxValue ? "n/a" : $"{id} (0x{id:X8})";

    public static string FormatAddress(nint address) => address == nint.Zero ? "0" : $"0x{address:X}";

    public static string FormatBool(bool value) => value ? "Yes" : "No";

    public static string FormatValidationResults(List<FileCacheManager.ValidationFailure> failures)
    {
        static string ReasonToString(int count, FileCacheManager.ValidationFailure.Reason reason) => reason switch
        {
            FileCacheManager.ValidationFailure.Reason.HashMismatch => count > 1 ? "hash mismatches" : "hash mismatch",
            FileCacheManager.ValidationFailure.Reason.Missing => "missing",
            FileCacheManager.ValidationFailure.Reason.Error => count > 1 ? "errors" : "error",
            _ => reason.ToString(),
        };

        return string.Join(", ", failures
            .CountBy(f => f.FailureReason)
            .Select(f => $"{f.Value} {ReasonToString(f.Value, f.Key)}")
        );
    }

    public static void DrawPairPropertyRow(string label, string value, Vector4? colorOverride = null)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        if (colorOverride is { } color)
        {
            ImGui.TextColored(color, value);
        }
        else
        {
            ImGui.TextUnformatted(value);
        }
    }

    public static void DrawThemeCategoryRow(string label)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextColored(UIColors.Get("LightlessPurple"), label);
        ImGui.TableSetColumnIndex(1);
        ImGui.TableSetColumnIndex(2);
    }

    private static readonly JsonSerializerOptions DiagnosticsJsonOptions = new() { WriteIndented = true };

    internal static async Task<string> BuildPairDiagnosticsTextAsync(SettingsContext context, Pair pair, PairCollectionView snapshot)
    {
        var debugInfo = pair.GetDebugInfo();
        var appliedDataBytes = await pair.GetLastAppliedDataBytesAsync().ConfigureAwait(false);
        var penumbraDump = await BuildPenumbraCollectionDumpAsync(pair, debugInfo, context.IpcManager, context.Logger)
            .ConfigureAwait(false);
        StringBuilder sb = new();
        sb.AppendLine("Lightless Pair Diagnostics");
        sb.AppendLine($"Generated: {DateTime.Now.ToString("G", CultureInfo.CurrentCulture)}");
        sb.AppendLine();

        sb.AppendLine("Pair");
        sb.AppendLine($"Alias/UID: {pair.UserData.AliasOrUID}");
        sb.AppendLine($"UID: {pair.UserData.UID}");
        sb.AppendLine($"Alias: {(string.IsNullOrEmpty(pair.UserData.Alias) ? "(none)" : pair.UserData.Alias)}");
        sb.AppendLine($"Player Name: {pair.PlayerName ?? "(not cached)"}");
        sb.AppendLine($"Handler Ident: {(string.IsNullOrEmpty(pair.Ident) ? "(not bound)" : pair.Ident)}");
        sb.AppendLine($"Character Id: {FormatCharacterId(pair.PlayerCharacterId)}");
        sb.AppendLine($"Direct Pair: {FormatBool(pair.IsDirectlyPaired)}");
        sb.AppendLine($"Individual Status: {pair.IndividualPairStatus}");
        sb.AppendLine($"Any Connection: {FormatBool(pair.HasAnyConnection())}");
        sb.AppendLine($"Paused: {FormatBool(pair.IsPaused)}");
        sb.AppendLine($"Visible: {FormatBool(pair.IsVisible)}");
        sb.AppendLine($"Online: {FormatBool(pair.IsOnline)}");
        sb.AppendLine($"Has Handler: {FormatBool(debugInfo.HasHandler)}");
        sb.AppendLine($"Handler Initialized: {FormatBool(debugInfo.HandlerInitialized)}");
        sb.AppendLine($"Handler Visible: {FormatBool(debugInfo.HandlerVisible)}");
        sb.AppendLine($"Handler Scheduled For Deletion: {FormatBool(debugInfo.HandlerScheduledForDeletion)}");
        sb.AppendLine($"Note: {pair.GetNote() ?? "(none)"}");

        sb.AppendLine();
        sb.AppendLine($"Client Capabilities: {pair.Capabilities?.ToString() ?? "none reported"}");

        sb.AppendLine();
        sb.AppendLine("Applied Data");
        sb.AppendLine($"Last Data Size: {FormatBytes(appliedDataBytes)}");
        var vram = pair.LastAppliedVram;
        sb.AppendLine($"Approx. VRAM: {UiPerformanceText.FormatVramBytes(vram.ApproximateVramBytes, vram.IsOriginalVramPartial)}");
        sb.AppendLine($"Effective VRAM: {FormatBytes(vram.ApproximateEffectiveVramBytes)}");
        PairTriangleMetrics? triangles = pair.Triangles;
        sb.AppendLine($"Active Triangles: {triangles?.Active.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");
        sb.AppendLine($"Before Decimation: {triangles?.BeforeDecimation?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");
        sb.AppendLine($"Decimation Saved: {triangles?.Saved?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");

        sb.AppendLine();
        sb.AppendLine("Height Threshold");
        var heightThreshold = debugInfo.HeightThreshold;
        if (!heightThreshold.HasEvaluation)
        {
            sb.AppendLine("No height threshold evaluation is available.");
        }
        else
        {
            sb.AppendLine($"Status: {heightThreshold.Status}");
            sb.AppendLine($"Disposition: {heightThreshold.Disposition}");
            sb.AppendLine($"Evaluated: {FormatTimestamp(heightThreshold.EvaluatedAtUtc)}");
            if (!string.IsNullOrEmpty(heightThreshold.UnavailableReason))
            {
                sb.AppendLine($"Unavailable Reason: {heightThreshold.UnavailableReason}");
            }

            if (!string.IsNullOrEmpty(heightThreshold.Details))
            {
                sb.AppendLine($"Details: {heightThreshold.Details}");
            }

            if (!string.IsNullOrEmpty(heightThreshold.InputFingerprint))
            {
                sb.AppendLine($"Input Fingerprint: {heightThreshold.InputFingerprint}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Last Received Character Data");
        var lastData = pair.LastReceivedCharacterData;
        if (lastData is null)
        {
            sb.AppendLine("None");
        }
        else
        {
            var fileReplacementCount = lastData.FileReplacements.Values.Sum(list => list?.Count ?? 0);
            var totalGamePaths = lastData.FileReplacements.Values.Sum(list => list?.Sum(replacement => replacement.GamePaths.Length) ?? 0);
            sb.AppendLine($"File replacements: {fileReplacementCount} entries across {totalGamePaths} game paths.");
            sb.AppendLine($"Customize+: {lastData.CustomizePlusData.Count}, Glamourer entries: {lastData.GlamourerData.Count}");
            sb.AppendLine($"Manipulation length: {lastData.ManipulationData.Length}, Heels set: {FormatBool(!string.IsNullOrEmpty(lastData.HeelsData))}");
        }

        sb.AppendLine();
        sb.AppendLine("Application Timeline");
        sb.AppendLine($"Last Data Received: {FormatTimestamp(debugInfo.LastDataReceivedAt)}");
        sb.AppendLine($"Last Apply Attempt: {FormatTimestamp(debugInfo.LastApplyAttemptAt)}");
        sb.AppendLine($"Last Successful Apply: {FormatTimestamp(debugInfo.LastSuccessfulApplyAt)}");
        sb.AppendLine($"Last Download Cancel: {FormatTimestamp(debugInfo.LastDownloadCancelAt)}");
        if (!string.IsNullOrEmpty(debugInfo.LastDownloadCancelReason))
        {
            sb.AppendLine($"Cancel Reason: {debugInfo.LastDownloadCancelReason}");
        }

        sb.AppendLine();
        sb.AppendLine("Visibility Debug");
        var visibility = debugInfo.Visibility;
        sb.AppendLine($"Hooks Active: {FormatBool(visibility.HooksActive)}");
        sb.AppendLine($"Handler Address: {FormatAddress(visibility.HandlerAddress)}");
        sb.AppendLine($"Current Tracked Address: {FormatAddress(visibility.CurrentTrackedAddress)}");
        sb.AppendLine($"Last Known Address: {FormatAddress(visibility.LastKnownAddress)}");
        sb.AppendLine($"Last Known Name: {(string.IsNullOrEmpty(visibility.LastKnownName) ? "(none)" : visibility.LastKnownName)}");
        sb.AppendLine($"Actor Tracked: {FormatBool(visibility.IsTracked)}");
        sb.AppendLine($"Tracked Address (by Hash): {FormatAddress(visibility.TrackedAddressByHash)}");
        sb.AppendLine($"Resolved Hash: {(string.IsNullOrEmpty(visibility.ResolvedHash) ? "(none)" : visibility.ResolvedHash)}");
        sb.AppendLine($"Last Visibility Loss: {FormatTimestamp(visibility.LastVisibilityLossAt)}");
        if (!string.IsNullOrEmpty(visibility.LastVisibilityLossReason))
        {
            sb.AppendLine($"Visibility Loss Reason: {visibility.LastVisibilityLossReason}");
        }

        if (!string.IsNullOrEmpty(debugInfo.LastFailureReason))
        {
            sb.AppendLine();
            sb.AppendLine($"Last failure: {debugInfo.LastFailureReason}");
            if (debugInfo.BlockingConditions.Count > 0)
            {
                sb.AppendLine("Blocking conditions:");
                foreach (var condition in debugInfo.BlockingConditions)
                {
                    sb.AppendLine($"- {condition}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("Application & Download State");
        sb.AppendLine($"Applying Data: {FormatBool(debugInfo.IsApplying)}");
        sb.AppendLine($"Downloading: {FormatBool(debugInfo.IsDownloading)}");
        sb.AppendLine($"Pending Downloads: {debugInfo.PendingDownloadCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Forbidden Downloads: {debugInfo.ForbiddenDownloadCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Critical Mods: {debugInfo.MissingCriticalMods.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Non-Critical Mods: {debugInfo.MissingNonCriticalMods.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Forbidden Mods: {debugInfo.MissingForbiddenMods.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Missing Invalid Mods: {debugInfo.MissingInvalidMods.ToString(CultureInfo.InvariantCulture)}");

        sb.AppendLine();
        sb.AppendLine("Apply Lane Metrics");
        AppendPairApplyMetricsClipboard(sb, debugInfo.ApplyMetrics);

        if (debugInfo.DownloadManagerDiagnostics is { } dlDiag)
        {
            sb.AppendLine();
            sb.AppendLine("Download Manager");
            foreach (var (key, value) in dlDiag)
            {
                sb.AppendLine($"{key}: {value}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Syncshell Memberships");
        if (snapshot.PairsWithGroups.TryGetValue(pair, out var groups) && groups.Count > 0)
        {
            foreach (var group in groups.OrderBy(g => g.Group.AliasOrGID, StringComparer.OrdinalIgnoreCase))
            {
                var flags = group.GroupPairUserInfos.TryGetValue(pair.UserData.UID, out var info) ? info : GroupPairUserInfo.None;
                var flagLabel = flags switch
                {
                    GroupPairUserInfo.None => string.Empty,
                    _ => $" ({string.Join(", ", GetGroupInfoFlags(flags))})"
                };
                sb.AppendLine($"{group.Group.AliasOrGID} [{group.Group.GID}]{flagLabel}");
            }
        }
        else
        {
            sb.AppendLine("Not a member of any syncshells.");
        }

        sb.AppendLine();
        sb.AppendLine("Pair DTO Snapshot");
        if (pair.UserPair is null)
        {
            sb.AppendLine("(unavailable)");
        }
        else
        {
            sb.AppendLine(JsonSerializer.Serialize(pair.UserPair, DiagnosticsJsonOptions));
        }

        var relevantEvents = GetRelevantPairEvents(context.EventAggregator, pair, 40);
        sb.AppendLine();
        sb.AppendLine("Recent Events");
        if (relevantEvents.Count == 0)
        {
            sb.AppendLine("No recent events were logged for this pair.");
        }
        else
        {
            foreach (var ev in relevantEvents)
            {
                var timestamp = ev.EventTime.ToString("T", CultureInfo.CurrentCulture);
                sb.AppendLine($"{timestamp} [{ev.EventSource}] {ev.EventSeverity}: {ev.Message}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Penumbra Collection");
        sb.AppendLine($"Collection ID: {(debugInfo.PenumbraCollectionId == Guid.Empty ? "(none)" : debugInfo.PenumbraCollectionId.ToString())}");
        sb.AppendLine($"Object Index: {(debugInfo.LastKnownObjectIndex == ushort.MaxValue ? "(unknown)" : debugInfo.LastKnownObjectIndex.ToString(CultureInfo.InvariantCulture))}");
        if (penumbraDump is not null)
        {
            sb.AppendLine(penumbraDump);
        }

        return sb.ToString();
    }

    public static void AppendPairApplyMetricsClipboard(StringBuilder sb, PairApplyMetricsInfo metrics)
    {
        if (!metrics.HasData)
        {
            sb.AppendLine("No apply metrics available.");
            return;
        }

        sb.AppendLine($"Dispatch Count: {metrics.DispatchCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Drop Count: {metrics.DropCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Cancel Count: {metrics.CancelCount.ToString(CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrEmpty(metrics.LastDropReason))
        {
            sb.AppendLine($"Last Drop Reason: {metrics.LastDropReason}");
        }

        if (!string.IsNullOrEmpty(metrics.LastCancelReason))
        {
            sb.AppendLine($"Last Cancel Reason: {metrics.LastCancelReason}");
        }

        if (metrics.StageDurations.Count > 0)
        {
            sb.AppendLine("Stage Totals:");
            foreach (var stage in metrics.StageDurations)
            {
                sb.AppendLine($"- {stage.Stage}: {stage.TotalDurationMs.ToString(CultureInfo.InvariantCulture)} ms");
            }
        }
    }

    public static async Task<string?> BuildPenumbraCollectionDumpAsync(Pair pair, PairDebugInfo debugInfo, IpcManager ipcManager, ILogger logger)
    {
        if (debugInfo.LastKnownObjectIndex == ushort.MaxValue)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder();
            var isVisible = pair.IsVisible;
            sb.AppendLine($"Lightless Collection ID: {debugInfo.PenumbraCollectionId}");
            sb.AppendLine($"Object Index: {debugInfo.LastKnownObjectIndex}");
            sb.AppendLine($"Pair Visible: {isVisible}");
            sb.AppendLine();

            if (isVisible)
            {
                var collectionInfo = await ipcManager.Penumbra.GetCollectionForObjectAsync(debugInfo.LastKnownObjectIndex).ConfigureAwait(false);
                if (collectionInfo.HasValue)
                {
                    var (objectValid, individualSet, collectionId, collectionName) = collectionInfo.Value;
                    sb.AppendLine("GetCollectionForObject:");
                    sb.AppendLine($"  Object Valid: {objectValid}");
                    sb.AppendLine($"  Individual Set: {individualSet}");
                    sb.AppendLine($"  Effective Collection: {collectionName} ({collectionId})");
                    sb.AppendLine($"  Matches Lightless Collection: {collectionId == debugInfo.PenumbraCollectionId}");
                }
                else
                {
                    sb.AppendLine("GetCollectionForObject: Penumbra unavailable");
                }
            }
            else
            {
                sb.AppendLine("GetCollectionForObject: skipped (pair not visible)");
            }

            sb.AppendLine();

            var appliedModPaths = pair.LastAppliedModPaths;
            if (appliedModPaths is not null)
            {
                sb.AppendLine($"Lightless Applied Mod Paths ({appliedModPaths.Count} entries):");
                foreach (var (gamePath, localPath) in appliedModPaths.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"  {gamePath} -> {localPath}");
                }
                sb.AppendLine($"  ManipulationData length: {pair.LastAppliedManipulationData?.Length ?? 0}");
            }
            else
            {
                sb.AppendLine("Lightless Applied Mod Paths: no data has been applied yet");
            }

            sb.AppendLine();

            if (isVisible)
            {
                var resourcePaths = await ipcManager.Penumbra.GetGameObjectResourcePathsAsync(debugInfo.LastKnownObjectIndex).ConfigureAwait(false);
                if (resourcePaths is not null)
                {
                    sb.AppendLine($"Penumbra Effective Paths ({resourcePaths.Count} entries):");
                    foreach (var (gamePath, resolvedPaths) in resourcePaths.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var resolved in resolvedPaths)
                        {
                            sb.AppendLine($"  {gamePath} -> {resolved}");
                        }
                    }
                }
                else
                {
                    sb.AppendLine("Penumbra Effective Paths: null (object may not be loaded)");
                }
            }
            else
            {
                sb.AppendLine("Penumbra Effective Paths: skipped (pair not visible)");
            }

            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error querying Penumbra: {ex.Message}";
        }
    }

    public static List<Event> GetRelevantPairEvents(EventAggregator eventAggregator, Pair pair, int maxEvents)
    {
        var events = eventAggregator.EventList.Value;
        var alias = pair.UserData.Alias;
        var aliasOrUid = pair.UserData.AliasOrUID;
        var rawUid = pair.UserData.UID;
        var playerName = pair.PlayerName;

        return events.Where(e =>
                EventMatchesIdentifier(e, rawUid)
                || EventMatchesIdentifier(e, aliasOrUid)
                || EventMatchesIdentifier(e, alias)
                || (!string.IsNullOrEmpty(playerName) && string.Equals(e.Character, playerName, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.EventTime)
            .Take(maxEvents)
            .ToList();
    }

    public static IEnumerable<string> GetGroupInfoFlags(GroupPairUserInfo info)
    {
        if (info.HasFlag(GroupPairUserInfo.IsModerator))
        {
            yield return "Moderator";
        }

        if (info.HasFlag(GroupPairUserInfo.IsPinned))
        {
            yield return "Pinned";
        }
    }

    public static bool EventMatchesIdentifier(Event evt, string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        return (!string.IsNullOrEmpty(evt.UserId) && string.Equals(evt.UserId, identifier, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(evt.AliasOrUid) && string.Equals(evt.AliasOrUid, identifier, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(evt.UID) && string.Equals(evt.UID, identifier, StringComparison.OrdinalIgnoreCase));
    }
}
