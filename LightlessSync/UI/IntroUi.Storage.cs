using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.UI.Style;
using System.Numerics;
using static LightlessSync.UI.Style.SetupWidgets;

namespace LightlessSync.UI
{
    public partial class IntroUi
    {
        private bool _folderDialogOpen;
        private int _folderSelectionId;
        private bool _scanRequested;
        private bool _penumbraReady;
        private long _nextPenumbraCheck;
        private bool SelectingCacheFolder => _folderDialogOpen || _cacheFolderSelection.IsChecking;

        private bool VerifyStorage()
        {
            var config = _configService.Current;
            string folder = config.CacheFolder;
            bool exists = Directory.Exists(folder);
            _configService.CacheDirectory.Record(folder, exists);
            return exists && config.HasConfiguredStorage();
        }

        private void DrawStorage(bool folderExists)
        {
            long now = Environment.TickCount64;
            if (now >= _nextPenumbraCheck)
            {
                _nextPenumbraCheck = now + 1000;
                _penumbraReady = _uiShared.HasValidPenumbraModPath;
            }
            _widgets.Heading("File storage");
            UiSharedService.TextWrapped("Choose a dedicated cache folder for files downloaded through Lightless.");
            Section("Cache folder");
            SetupWarning("Keep cache and Penumbra mod folders separate; never put either inside the other.", SetupStyle.Negative);
            SetupWarning("Keep the cache near the drive root.", SetupStyle.Warning);
            SetupWarning("Use an internal SSD. HDDs and external drives are strongly discouraged: they can cause slow loading and stuttering.", SetupStyle.Warning);
            string folder = _configService.Current.CacheFolder;
            float browseWidth = ImGuiHelpers.GetButtonSize("Browse...").X;
            ImGui.SetNextItemWidth(MathF.Max(1, ImGui.GetContentRegionAvail().X - browseWidth - ImGui.GetStyle().ItemSpacing.X));
            ImGui.InputTextWithHint("##cache-folder", "Choose an empty folder", ref folder, 1024, ImGuiInputTextFlags.ReadOnly);
            ImGui.SameLine();
            using (ImRaii.Disabled(SelectingCacheFolder || (_cacheMonitor.LightlessWatcher is not null && folderExists) || _cacheMonitor.HasPendingScan))
            {
                if (ImGui.Button("Browse..."))
                {
                    _folderDialogOpen = true;
                    int selectionId = ++_folderSelectionId;
                    _uiShared.FileDialogManager.OpenFolderDialog("Choose a cache folder", (success, path) =>
                    {
                        if (selectionId != _folderSelectionId || !IsOpen) return;
                        _folderDialogOpen = false;
                        if (!success) return;
                        string penumbra = _ipc.Penumbra.ModDirectory ?? string.Empty;
                        _cacheFolderSelection.Check(path, penumbra, requireEmpty: true);
                    }, _dalamudUtil.IsWine ? @"Z:\" : @"C:\");
                }
            }
            if (_cacheMonitor.LightlessWatcher is not null)
                UiSharedService.AttachToolTip("The cache is being monitored. You can change its location later in Storage settings.");
            if (_cacheFolderSelection.IsChecking) Note("Checking the folder...");
            else if (_cacheFolderSelection.Error is { } folderError) UiSharedService.ColorTextWrapped(folderError, ImGuiColors.DalamudRed);
            else UiSharedService.TextWrapped(folderExists || string.IsNullOrEmpty(folder)
                ? "Use a new, empty folder. Keep it outside the game folder and OneDrive."
                : "The cache folder is no longer available. Choose another folder to continue.");

            Section("Disk space");
            float limit = (float)_configService.Current.MaxLocalCacheInGiB;
            long used = _cacheMonitor.FileCacheSize;
            string usage = $"{used / (1024d * 1024 * 1024):0.##} GiB used / {limit:0.##} GiB";
            Vector2 meter = ImGui.GetCursorScreenPos();
            Vector2 meterSize = new(ImGui.GetContentRegionAvail().X, 20 * ImGuiHelpers.GlobalScale);
            ImGui.ProgressBar((float)Math.Clamp(used / (Math.Max(1, limit) * 1024d * 1024 * 1024), 0, 1), meterSize, "");
            ImGui.GetWindowDrawList().AddText(meter + (meterSize - ImGui.CalcTextSize(usage)) / 2, ImGui.GetColorU32(PopupSurfaceStyle.Muted), usage);
            using (ImRaii.TableDisposable table = ImRaii.Table("cache-budget", 3, ImGuiTableFlags.SizingStretchProp))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Cache limit").X + 6 * ImGuiHelpers.GlobalScale);
                    ImGui.TableSetupColumn("Slider", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthFixed, 85 * ImGuiHelpers.GlobalScale);
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted("Cache limit");
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1);
                    bool changed = ImGui.SliderFloat("##limit", ref limit, 1, 200, "");
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(56 * ImGuiHelpers.GlobalScale);
                    changed |= ImGui.InputFloat("##limit-value", ref limit, 0, 0, "%.1f", ImGuiInputTextFlags.EnterReturnsTrue);
                    ImGui.SameLine();
                    ImGui.TextUnformatted("GiB");
                    if (changed && float.IsFinite(limit))
                    {
                        _configService.Current.MaxLocalCacheInGiB = Math.Clamp(limit, 1, 200);
                        _configService.Save();
                    }
                }
            }
            Note("Lightless removes the oldest unused files when the cache fills up. No manual cleanup needed.");
            if (_btrfsCompressionManager.IsAvailable && _btrfsCompressionManager.IsCliAvailable)
            {
                bool compressed = _btrfsCompressionManager.IsCompressionEnabled;
                if (SetupWidgets.Toggle("Use btrfs compression", ref compressed, recommended: true)) _btrfsCompressionManager.SetEnabled(compressed);
                Note("Save disk space by compressing downloads. You can turn this off in Storage settings.");
            }
            else if (!_dalamudUtil.IsWine)
            {
                bool compressed = _configService.Current.UseCompactor;
                if (SetupWidgets.Toggle("Use File Compactor", ref compressed, recommended: true))
                {
                    _configService.Current.UseCompactor = compressed;
                    _configService.Save();
                }
                Note("Save disk space by compressing downloads. You can turn this off in Storage settings.");
            }
            else Note("Automatic compression is unavailable for this filesystem. You can continue without it.");

            Section("Penumbra mods");
            UiSharedService.TextWrapped("Lightless checks your installed mods and reuses matching files to save downloads.");
            CacheScanState scanState = _cacheMonitor.ScanState;
            bool running = scanState != CacheScanState.Idle;
            bool paused = scanState == CacheScanState.Paused;
            bool complete = _configService.Current.InitialScanComplete;
            bool failed = _scanRequested && !running && !complete;
            Vector4 statusColor = paused ? SetupStyle.Warning : complete && !running ? SetupStyle.Positive : failed ? SetupStyle.Negative : PopupSurfaceStyle.Accent;
            if (complete && !running || failed)
                _uiShared.IconText(complete && !running ? FontAwesomeIcon.Check : FontAwesomeIcon.Times, statusColor);
            else
            {
                float size = ImGui.GetTextLineHeight();
                Vector2 center = ImGui.GetCursorScreenPos() + new Vector2(size / 2);
                ImGui.GetWindowDrawList().AddCircle(center, 5 * ImGuiHelpers.GlobalScale, ImGui.GetColorU32(statusColor), 0, ImGuiHelpers.GlobalScale);
                ImGui.Dummy(new Vector2(size));
            }
            ImGui.SameLine();
            string status = scanState switch
            {
                CacheScanState.WaitingForInitialization => "Preparing file cache...",
                CacheScanState.Paused => "Scan paused",
                CacheScanState.Running => "Scanning mods...",
                _ => complete ? "Scan complete" : failed ? "Scan could not finish" : "Ready to scan",
            };
            UiSharedService.ColorText(status, paused || complete || failed ? statusColor : PopupSurfaceStyle.Muted);
            string scanAction = failed ? "Retry scan" : complete ? "Scan again" : "Scan mods";
            ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - ImGuiHelpers.GetButtonSize(scanAction).X));
            using (ImRaii.Disabled(running || SelectingCacheFolder || !folderExists || !_penumbraReady))
            {
                if (ImGui.Button(scanAction))
                {
                    _scanRequested = true;
                    _cacheMonitor.StartLightlessWatcher(folder);
                    _cacheMonitor.InvokeScan();
                }
            }
            if (scanState is CacheScanState.Running or CacheScanState.Paused)
            {
                long total = _cacheMonitor.TotalFiles;
                long progress = _cacheMonitor.CurrentFileProgress;
                ImGui.ProgressBar(total > 0 ? Math.Clamp((float)progress / total, 0, 1) : 0, new Vector2(-1, 0),
                    total > 0 ? $"{progress:N0} / {total:N0} files" : paused ? "Waiting to resume..." : "Preparing scan...");
            }
            if (paused) Note("The scan will resume automatically when the current game activity or file operation finishes.");
            else if (scanState == CacheScanState.WaitingForInitialization) Note("The scan will start automatically once the file cache is ready.");
            else if (running) Note("Wait for the scan to finish. Large mod collections may take a while.");
            else if (SelectingCacheFolder) Note("Finish choosing the cache folder before scanning.");
            else if (!_penumbraReady) Note("Set a valid mod folder in Penumbra before scanning.");
            else if (failed) Note("Check that your Penumbra mod folder is available, then try again. See /xllog for details.");
            else if (!complete) Note("Run the initial scan to continue. Large mod collections may take a while.");
            else Note("Your existing files are indexed. You can continue.");
        }

        private void SetupWarning(string text, Vector4 color)
        {
            Vector2 start = ImGui.GetCursorScreenPos();
            _uiShared.IconText(FontAwesomeIcon.ExclamationTriangle, color);
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(start.X + 20 * ImGuiHelpers.GlobalScale, start.Y));
            using (ImRaii.PushIndent(20 * ImGuiHelpers.GlobalScale))
                UiSharedService.ColorTextWrapped(text, color);
        }
    }
}
