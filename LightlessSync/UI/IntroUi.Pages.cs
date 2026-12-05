using LightlessSync.UI.Tooltips;
using LightlessSync.PlayerData.Factories;
using Dalamud.Interface;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Style;
using System.Numerics;
using static LightlessSync.UI.Style.SetupWidgets;

namespace LightlessSync.UI
{
    public partial class IntroUi
    {
        private static readonly TooltipContent CensusTooltip = new TooltipContent("Lightless census", FontAwesomeIcon.ChartBar)
            .Text("The Lightless census temporarily collects fun stats about the userbase currently connected to the service.")
            .Separator()
            .Text("It records your current world, gender, race and clan. Appearance details reflect Glamourer changes.")
            .Text("This data cannot be attributed to your character, it is completely anonymous and will be removed when you disconnect or log out.", TooltipTone.Muted)
            .Separator()
            .Text("Participation is optional. You can change this setting anytime in Lightless Settings.", TooltipTone.Muted);

        private static readonly TooltipContent AnimationTooltip = new TooltipContent("Animation handling", FontAwesomeIcon.InfoCircle)
            .Text("Invalid animations from other pairs can cause crashes.")
            .Separator()
            .Text("Validate blocks incompatible animations, Repair tries to fix them.")
            .Text("Neither mode can prevent every animation-related crash but repair would be the suggested option.", TooltipTone.Muted)
            .Separator()
            .Text("You can change this in Settings under Animation & Bones.", TooltipTone.Muted);

        private void DrawWelcome()
        {
            _widgets.Heading("Welcome to Lightless");
            UiSharedService.TextWrapped("Lightless is a plugin that replicates your mods and appearance for other players, so you can see each other’s characters as intended.");
            float scale = ImGuiHelpers.GlobalScale;
            using (ImRaii.PushColor(ImGuiCol.ChildBg, PopupSurfaceStyle.Header))
            using (ImRaii.PushColor(ImGuiCol.Border, PopupSurfaceStyle.Rule))
            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(8) * scale))
            using (ImRaii.ChildDisposable required = ImRaii.Child("required-plugins", new Vector2(0, 3 * ImGui.GetFrameHeight() + 32 * scale), true, ImGuiWindowFlags.NoScrollbar))
            {
                if (required)
                {
                    Vector2 start = ImGui.GetWindowPos() + new Vector2(2 * scale, 0);
                    ImGui.GetWindowDrawList().AddLine(start, start + new Vector2(0, ImGui.GetWindowHeight()), ImGui.GetColorU32(PopupSurfaceStyle.Accent), 2 * scale);
                    UiSharedService.ColorText("Required plugins", PopupSurfaceStyle.Accent);
                    ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize("Required to continue").X);
                    UiSharedService.ColorText("Required to continue", PopupSurfaceStyle.Muted);
                    _widgets.PluginRow("Penumbra", _ipc.Penumbra.APIAvailable, "xivdev/Penumbra", "Mod loader & manager");
                    _widgets.PluginRow("Glamourer", _ipc.Glamourer.APIAvailable, "Ottermandias/Glamourer", "Appearance");
                }
            }
            if (!_ipc.Initialized) Note("Install and enable both plugins to continue. If they are already installed, check for updates.");
            Note("Mods must be installed through Penumbra to be shared with Lightless. Mods installed through other tools will not work.");
            UiSharedService.ColoredSeparator(PopupSurfaceStyle.Accent, 1);
            _uiShared.IconText(FontAwesomeIcon.Star, PopupSurfaceStyle.Accent);
            ImGui.SameLine();
            ImGui.TextUnformatted("Sea of Stars");
            ImGui.SameLine();
            _widgets.RepositoryLink("Sea of Stars", "Ottermandias/SeaOfStars");
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize("Recommended").X);
            UiSharedService.ColorText("Recommended", PopupSurfaceStyle.Accent);
            UiSharedService.ColorText("Shared plugin repository for many of the plugins below & installation guide", PopupSurfaceStyle.Muted);
            Section("Optional plugins");
            UiSharedService.TextWrapped("Lightless also works with these plugins. You can install them now or later.");
            _widgets.PluginRow("Customize+", _ipc.CustomizePlus.APIAvailable, "Aether-Tools/CustomizePlus", "Body customization");
            _widgets.PluginRow("SimpleHeels", _ipc.Heels.APIAvailable, "Caraxi/SimpleHeels", "Footwear height");
            _widgets.PluginRow("Honorific", _ipc.Honorific.APIAvailable, "Caraxi/Honorific", "Custom nameplate titles");
            _widgets.PluginRow("Moodles", _ipc.Moodles.APIAvailable, "kawaii/Moodles", "Custom status effects");
            _widgets.PluginRow("Brio", _ipc.Brio.APIAvailable, "Etheirys/Brio", "GPose tools");
            _widgets.PluginRow("PetNicknames", _ipc.PetNames.APIAvailable, "Glyceri/FFXIVPetRenamer", "Pet names");
            _widgets.PluginRow("Pulsar", _ipc.Pulsar.APIAvailable, "Drovolon/Pulsar", "Music sharing");
            _widgets.PluginRow("Intoner", _ipc.IsIntonerInstalled, "Abelfreyja/Intoner", "Housing tools, game objects, lights & VFX");
            Section("Pairing & sharing");
            UiSharedService.ColorTextWrapped("Pair with people you trust. They receive and locally cache the mod files needed to display your character.", PopupSurfaceStyle.Muted);
        }

        private void DrawAgreement()
        {
            _widgets.Heading("Service agreement");
            Section("What gets uploaded");
            UiSharedService.TextWrapped("Lightless automatically uploads your current character state and only the currently active mod files to the service.");
            Section("Who receives your files");
            UiSharedService.TextWrapped("People you pair with receive only the mod files needed to see your current appearance.");
            Section("How long files are kept");
            UiSharedService.TextWrapped("Files are stored on the service for as long as they are needed. Unused files are removed after a period of time. You can request removal of your uploaded files through the plugin.");
            Section("Pairing");
            UiSharedService.TextWrapped("Lightless offers several ways to find people and pair with them. Anyone who receives your appearance also receives the mod files used to display it. If you care about who has access to those files, only pair with people you trust.");
            Section("Service & support");
            UiSharedService.TextWrapped("The service is provided as-is.");
            ImGui.TextUnformatted("Report abuse through the");
            ImGui.SameLine();
            _widgets.Link("Lightless Discord", "https://discord.gg/Lightless");
            _widgets.SupportLink("Guidelines", UiSharedService.SyncGuidelinesUrl, FontAwesomeIcon.Tasks);
            _widgets.SupportLink("Website", "https://lightless-sync.org/", FontAwesomeIcon.Globe);
            _widgets.SupportLink("Documentation", "https://docs.lightless-sync.org/", FontAwesomeIcon.BookOpen);
            ImGui.Separator();
            using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero))
                ImGui.Checkbox("I have read and agree to the service agreement.", ref _agreement);
        }

        private void DrawReady()
        {
            _widgets.Heading("That is all...!");
            UiSharedService.TextWrapped("Setup is complete. You’re ready to use Lightless! These optional settings can improve your experience.");
            Section("Downloads");
            bool xubc7 = _configService.Current.PreferXubc7TextureDownloads;
            if (SetupWidgets.Toggle("Prefer XUBC7 texture downloads", ref xubc7))
            {
                _configService.Current.PreferXubc7TextureDownloads = xubc7;
                _configService.Save();
            }
            Note("Download textures already optimized by the server. Downloads are smaller and your PC has less optimization work to do, at the cost of a slight loss in texture quality.", option: true);
            Section("Texture optimization");
            bool compress = _performanceConfig.Current.EnableUncompressedTextureCompression;
            if (SetupWidgets.Toggle("Compress uncompressed textures", ref compress))
            {
                _performanceConfig.Current.EnableUncompressedTextureCompression = compress;
                if (compress)
                    _performanceConfig.Current.EnableTextureDownscale = true;
                _performanceConfig.Save();
            }
            Note("Can greatly reduce VRAM use and improve performance around other pairs, with a small, temporary performance cost while downloaded textures are processed.", option: true);
            UiSharedService.ColorTextWrapped("Resolution limits and more texture controls are available in Performance settings.", PopupSurfaceStyle.Muted);
            DrawAnimationMode();
            Section("Census");
            bool census = _servers.SendCensusData;
            if (SetupWidgets.Toggle("Participate in the Lightless census", ref census,
                CensusTooltip))
            {
                _servers.SendCensusData = census;
            }
            Note("The census collects data about your world, gender, race, and clan for community statistics. This data is only kept while you’re logged in and is removed when you disconnect or log out. See the tooltip for more info.");
            using (ImRaii.PushIndent(8 * ImGuiHelpers.GlobalScale))
                _widgets.Link("View census statistics", "https://grafana.lightless-sync.org/public-dashboards/1f16117800bf45dda7a4a5706cfc32bd");
            if (!_uiShared.ApiController.IsConnected)
                SetupWarning("The connection was lost. Go back to Account to reconnect before opening Lightless.", SetupStyle.Warning);
        }

        private void DrawAnimationMode()
        {
            Section("Animation handling", AnimationTooltip);
            AnimationValidationMode mode = _configService.Current.AnimationValidationModeV2;
            using (ImRaii.PushId("animation-mode"))
            {
                DrawAnimationModeOption(AnimationValidationMode.Off, mode);
                ImGui.SameLine();
                DrawAnimationModeOption(AnimationValidationMode.Validate, mode);
                ImGui.SameLine();
                DrawAnimationModeOption(AnimationValidationMode.Repair, mode);
            }
            Note(_configService.Current.AnimationValidationModeV2 switch
            {
                AnimationValidationMode.Validate => "Block animations that do not fit the target skeleton. Minimal performance impact.",
                AnimationValidationMode.Repair => "Try to repair incompatible animations so you can still see them. Adds more processing work than validation alone.",
                _ => "Animations are not checked or repaired. Invalid animations may cause crashes.",
            });
        }

        private void DrawAnimationModeOption(AnimationValidationMode option, AnimationValidationMode selected)
        {
            bool active = option == selected;
            using IDisposable colors = ImRaii.PushColor(ImGuiCol.Button, active ? PopupSurfaceStyle.Rule : PopupSurfaceStyle.Control)
                .Push(ImGuiCol.Text, active ? PopupSurfaceStyle.Accent : PopupSurfaceStyle.TextColor)
                .Push(ImGuiCol.Border, active ? PopupSurfaceStyle.Accent : PopupSurfaceStyle.Rule);
            if (ImGui.Button(option.ToString(), new Vector2(82 * ImGuiHelpers.GlobalScale, 0)) && !active)
            {
                _configService.Current.AnimationValidationModeV2 = option;
                _configService.Save();
            }
        }
    }
}
