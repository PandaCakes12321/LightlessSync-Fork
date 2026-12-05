using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Optimization;
using LightlessSync.UI.Services;
using LightlessSync.UI.Settings;
using System.Numerics;

namespace LightlessSync.UI.Components
{
    public enum OptimizationPanelSection { Texture, Model }

    public sealed class OptimizationSettingsPanel
    {
        private readonly UiSharedService _uiShared;
        private readonly PlayerPerformanceConfigService _config;
        private readonly PairUiService _pairs;
        private SettingsContext? _context;
        private bool _textureAdvanced;
        private bool _modelAdvanced;
        private static readonly int[] Dimensions = [512, 1024, 2048, 4096, 8192];

        public OptimizationSettingsPanel(UiSharedService uiShared, PlayerPerformanceConfigService config, PairUiService pairs)
        {
            _uiShared = uiShared;
            _config = config;
            _pairs = pairs;
        }

        internal static string GetSearchSectionKeywords(OptimizationPanelSection section)
            => section switch
            {
                OptimizationPanelSection.Texture => "texture optimization downscale compress cpu bc7f vram format mip",
                OptimizationPanelSection.Model => "model optimization decimation triangles tris mesh gpu",
                _ => string.Empty,
            };

        private static readonly SettingsSearchTarget[] TextureSearchTargets =
        [
            SettingsSearchTarget.Create("Downscale oversized textures", "texture mip trim index downscale high resolution"),
            SettingsSearchTarget.Create("Max texture dimension", "maximum dimension limit size texture downscale"),
            SettingsSearchTarget.Create("Behavior & Exceptions", "texture behavior exceptions preferred direct pairs keep original"),
            SettingsSearchTarget.Create("Only downscale uncompressed", "uncompressed block compressed downscale texture"),
            SettingsSearchTarget.Create("Compress uncompressed textures", "auto compress uncompressed textures bc formats map type"),
            SettingsSearchTarget.Create("Skip mipmaps for auto-compress", "skip mipmaps mipmap generation auto compress shimmering"),
            SettingsSearchTarget.Create("Keep original texture files", "keep original textures downscale copy"),
            SettingsSearchTarget.Create("Skip preferred/direct pairs", "preferred direct pair skip texture downscale"),
            SettingsSearchTarget.Create("Optimize before apply", "synchronous texture optimization compress before apply redraw"),
            SettingsSearchTarget.Create("Usage Summary", "vram original effective saved downscale usage counters"),
        ];

        private static readonly SettingsSearchTarget[] ModelSearchTargets =
        [
            SettingsSearchTarget.Create("Model decimation", "enable model decimation triangle threshold ratio"),
            SettingsSearchTarget.Create("Enable model decimation", "generate decimated model copy download"),
            SettingsSearchTarget.Create("Decimate above (triangles)", "triangle threshold model decimation"),
            SettingsSearchTarget.Create("Target triangle ratio", "ratio original triangle count percent"),
            SettingsSearchTarget.Create("Behavior & Exceptions", "model behavior exceptions keep original preferred direct pairs"),
            SettingsSearchTarget.Create("Avoid body intersection", "body materials collision guard clothing clipping"),
            SettingsSearchTarget.Create("Keep original model files", "keep original model decimated copy"),
            SettingsSearchTarget.Create("Skip preferred/direct pairs", "preferred direct pair skip model decimation"),
            SettingsSearchTarget.Create("Decimation Targets", "body face head tails ears clothing accessories hair target"),
            SettingsSearchTarget.Create("Body", "body meshes torso limbs decimation target"),
            SettingsSearchTarget.Create("Face/head", "face head meshes decimation target"),
            SettingsSearchTarget.Create("Tails/Ears", "tail ear appendages decimation target"),
            SettingsSearchTarget.Create("Clothing", "outfits shoes gloves hats decimation target"),
            SettingsSearchTarget.Create("Accessories", "jewelry small add-ons decimation target"),
            SettingsSearchTarget.Create("Usage Summary", "triangles original effective saved decimation usage counters"),
        ];

        internal static SettingsSearchTarget[] GetSearchTargets(OptimizationPanelSection section)
            => section == OptimizationPanelSection.Texture ? TextureSearchTargets : ModelSearchTargets;

        public void SetSettingsContext(SettingsContext context) => _context = context;
        public void DrawSettingsSection(OptimizationPanelSection section) => Draw(section, _context);
        public void DrawPopup(OptimizationPanelSection section) => Draw(section, null);

        private void Draw(OptimizationPanelSection section, SettingsContext? context)
        {
            using IDisposable scope = SettingsCardScope.Push(_uiShared.SettingsRowTitleFont);
            using IDisposable id = ImRaii.PushId(section.ToString());
            Vector4 accent = UIColors.Get(section == OptimizationPanelSection.Texture ? "LightlessYellow" : "LightlessOrange");
            bool changed = false;
            if (section == OptimizationPanelSection.Texture) DrawTextures(accent, context, ref changed);
            else DrawModels(accent, context, ref changed);
            if (changed) _config.Save();
            ImGui.Spacing();
            Help("Changes apply to future downloads. For existing files, open a pair’s menu and choose Reprocess Downloaded Assets under Assets.");
            DrawUsage(section, accent, context);
        }

        private void DrawTextures(Vector4 accent, SettingsContext? context, ref bool changed)
        {
            PlayerPerformanceConfig config = _config.Current;
            Help("Reduce texture memory use. Lower resolutions and compression can slightly reduce image quality.", reserveInfo: true);
            UiSharedService.DrawTooltipHelpMarker("Downscaling trims existing mip levels in non-index textures and resizes index textures. Unsupported files are left unchanged.\n\nOptimization adds work during downloads and may affect appearance. Use the 'Use Original Assets' in a pair’s menu to restore their original appearance. Appearance issues caused by optimization are not covered by support.");
            using (OptimizationSettingsCard card = new("Texture resolution", "Downscale oversized textures", accent, context))
            {
                config.EnableTextureDownscale = card.HeaderToggle("Downscale oversized textures", config.EnableTextureDownscale,
                    TextureOptimizationDefaults.EnableTextureDownscale, ref changed);
                card.Help("Downscale oversized textures to use less VRAM. Lower limits can reduce detail.");
                using (ImRaii.Disabled(!config.EnableTextureDownscale))
                {
                    ImGui.TextUnformatted("Max texture dimension");
                    int dimension = TextureOptimizationDefaults.ResolveMaxDimension(config.TextureDownscaleMaxDimension);
                    ImGui.SetNextItemWidth(card.ContentWidth);
                    using (UiSharedService.ComboScope combo = UiSharedService.BeginCombo("##dimension", $"{dimension:N0} px"))
                    {
                        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                        {
                            changed |= config.TextureDownscaleMaxDimension != TextureOptimizationDefaults.TextureDownscaleMaxDimension;
                            config.TextureDownscaleMaxDimension = TextureOptimizationDefaults.TextureDownscaleMaxDimension;
                        }
                        UiSharedService.AttachToolTip("Maximum width or height. Right-click to reset to 2048 px.");
                        card.Highlight("Max texture dimension", ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
                        if (combo)
                        {
                            foreach (int option in Dimensions)
                            {
                                if (ImGui.Selectable($"{option:N0} px", option == dimension))
                                {
                                    changed |= config.TextureDownscaleMaxDimension != option;
                                    config.TextureDownscaleMaxDimension = option;
                                }
                            }
                        }
                    }
                }
            }
            using (OptimizationSettingsCard card = new("Texture compression", "Compress uncompressed textures", accent, context))
            {
                config.EnableUncompressedTextureCompression = card.HeaderToggle("Compress uncompressed textures", config.EnableUncompressedTextureCompression,
                    TextureOptimizationDefaults.EnableUncompressedTextureCompression, ref changed);
                card.Help("Compress uncompressed textures for large VRAM savings and better performance around other pairs. Processing adds a temporary load during downloads.");
            }
            RevealAdvanced(OptimizationPanelSection.Texture, context);
            using (OptimizationSettingsCard card = new("Advanced", "Behavior & Exceptions", accent, context))
            {
                if (card.Disclosure(ref _textureAdvanced))
                {
                    card.AdvancedGroup("Processing");
                    using (ImRaii.Disabled(!config.EnableTextureDownscale))
                        config.OnlyDownscaleUncompressedTextures = card.ToggleRow("Only downscale uncompressed", config.OnlyDownscaleUncompressedTextures,
                            TextureOptimizationDefaults.OnlyDownscaleUncompressedTextures, "Leave textures that are already compressed at their original resolution.", ref changed);
                    using (ImRaii.Disabled(!config.EnableUncompressedTextureCompression))
                        config.SkipUncompressedTextureCompressionMipMaps = card.ToggleRow("Skip mipmaps for auto-compress", config.SkipUncompressedTextureCompressionMipMaps,
                            TextureOptimizationDefaults.SkipUncompressedTextureCompressionMipMaps, "Speeds up compression, but may cause distant textures to shimmer.", ref changed);
                    config.OptimizeTexturesBeforeApply = card.ToggleRow("Optimize before apply", config.OptimizeTexturesBeforeApply,
                        TextureOptimizationDefaults.OptimizeTexturesBeforeApply, "Finish processing before the character appears. Avoids a second redraw, but makes the initial appearance take longer.", ref changed);
                    card.AdvancedGroup("Files & pairs");
                    config.KeepOriginalTextureFiles = card.ToggleRow("Keep original texture files", config.KeepOriginalTextureFiles,
                        TextureOptimizationDefaults.KeepOriginalTextureFiles, "Keep originals alongside optimized copies. Uses more disk space.", ref changed);
                    config.SkipTextureDownscaleForPreferredPairs = card.ToggleRow("Skip preferred/direct pairs", config.SkipTextureDownscaleForPreferredPairs,
                        TextureOptimizationDefaults.SkipPreferredPairs, "Leave these pairs’ textures untouched.", ref changed);
                }
            }
        }

        private void DrawModels(Vector4 accent, SettingsContext? context, ref bool changed)
        {
            PlayerPerformanceConfig config = _config.Current;
            Help("Reduce model complexity by removing triangles. This can improve performance, but may alter shape of the model or cause clipping.", reserveInfo: true);
            UiSharedService.DrawTooltipHelpMarker("Decimation adds processing load during downloads. Models with poor topology can look worse afterward.\n\nOptimization adds work during downloads and may affect appearance. Use the 'Use Original Assets' in a pair’s menu to restore their original appearance. Appearance issues caused by optimization are not covered by support.");
            using (OptimizationSettingsCard card = new("Model decimation", "Model decimation", accent, context))
            {
                config.EnableModelDecimation = card.HeaderToggle("Enable model decimation", config.EnableModelDecimation,
                    ModelDecimationDefaults.EnableAutoDecimation, ref changed);
                card.Help("Generate simplified copies of downloaded models. Models below the triangle threshold stay unchanged.");
                using (ImRaii.Disabled(!config.EnableModelDecimation))
                {
                    ImGui.TextUnformatted("Decimate above (triangles)");
                    int threshold = config.ModelDecimationTriangleThreshold;
                    ImGui.SetNextItemWidth(card.ContentWidth);
                    bool edited = ImGui.SliderInt("##threshold", ref threshold, 1000, 100000, "%d triangles");
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) { threshold = ModelDecimationDefaults.TriangleThreshold; edited = true; }
                    UiSharedService.AttachToolTip($"Right-click to reset to {ModelDecimationDefaults.TriangleThreshold} triangles. Ctrl-click to enter a value.");
                    card.Highlight("Decimate above (triangles)", ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
                    if (edited)
                    {
                        threshold = Math.Clamp(threshold, 1000, 100000);
                        changed |= config.ModelDecimationTriangleThreshold != threshold;
                        config.ModelDecimationTriangleThreshold = threshold;
                    }
                    ImGui.TextUnformatted("Target triangle ratio");
                    float ratio = (float)config.ModelDecimationTargetRatio * 100;
                    ImGui.SetNextItemWidth(card.ContentWidth);
                    edited = ImGui.SliderFloat("##ratio", ref ratio, 60, 99, "%.0f%% retained");
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) { ratio = (float)ModelDecimationDefaults.TargetRatio * 100; edited = true; }
                    UiSharedService.AttachToolTip("80% keeps 80% of the original triangles. Right-click to reset to 80%.");
                    card.Highlight("Target triangle ratio", ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
                    if (edited && float.IsFinite(ratio))
                    {
                        double value = Math.Clamp(ratio, 60, 99) / 100d;
                        changed |= Math.Abs(config.ModelDecimationTargetRatio - value) > 0.000001;
                        config.ModelDecimationTargetRatio = value;
                    }
                }
            }
            using (OptimizationSettingsCard card = new("Decimation targets", "Decimation Targets", accent, context))
            {
                card.Help("Clothing and accessories are mostly fine, body and face changes might be more noticeable. Hair is always excluded currently.");
                using (ImRaii.Disabled(!config.EnableModelDecimation))
                {
                    config.ModelDecimationAllowClothing = card.ToggleRow("Clothing", config.ModelDecimationAllowClothing, ModelDecimationDefaults.AllowClothing, null, ref changed);
                    config.ModelDecimationAllowAccessories = card.ToggleRow("Accessories", config.ModelDecimationAllowAccessories, ModelDecimationDefaults.AllowAccessories, null, ref changed);
                    config.ModelDecimationAllowBody = card.ToggleRow("Body", config.ModelDecimationAllowBody, ModelDecimationDefaults.AllowBody, null, ref changed);
                    config.ModelDecimationAllowFaceHead = card.ToggleRow("Face/head", config.ModelDecimationAllowFaceHead, ModelDecimationDefaults.AllowFaceHead, null, ref changed);
                    config.ModelDecimationAllowTail = card.ToggleRow("Tails/Ears", config.ModelDecimationAllowTail, ModelDecimationDefaults.AllowTail, null, ref changed);
                }
            }
            RevealAdvanced(OptimizationPanelSection.Model, context);
            using (OptimizationSettingsCard card = new("Advanced", "Behavior & Exceptions", accent, context))
            {
                if (card.Disclosure(ref _modelAdvanced))
                {
                    card.AdvancedGroup("Processing");
                    using (ImRaii.Disabled(!config.EnableModelDecimation))
                        config.ModelDecimationAvoidBodyIntersection = card.ToggleRow("Avoid body intersection", config.ModelDecimationAvoidBodyIntersection,
                            ModelDecimationDefaults.AvoidBodyIntersection, "Protect against body clipping when simplifying clothing.", ref changed);
                    card.AdvancedGroup("Files & pairs");
                    config.KeepOriginalModelFiles = card.ToggleRow("Keep original model files", config.KeepOriginalModelFiles,
                        ModelDecimationDefaults.KeepOriginalModelFiles, "Keep originals alongside simplified copies. Uses more disk space.", ref changed);
                    config.SkipModelDecimationForPreferredPairs = card.ToggleRow("Skip preferred/direct pairs", config.SkipModelDecimationForPreferredPairs,
                        ModelDecimationDefaults.SkipPreferredPairs, "Leave these pairs’ models untouched.", ref changed);
                }
            }
        }

        private static readonly string[] TextureAdvancedTargets =
        ["Behavior & Exceptions", "Only downscale uncompressed", "Skip mipmaps for auto-compress", "Keep original texture files", "Skip preferred/direct pairs", "Optimize before apply"];
        private static readonly string[] ModelAdvancedTargets =
        ["Behavior & Exceptions", "Avoid body intersection", "Keep original model files", "Skip preferred/direct pairs"];

        private void RevealAdvanced(OptimizationPanelSection section, SettingsContext? context)
        {
            ref bool expanded = ref (section == OptimizationPanelSection.Texture ? ref _textureAdvanced : ref _modelAdvanced);
            if (context is not null)
            {
                foreach (string target in section == OptimizationPanelSection.Texture ? TextureAdvancedTargets : ModelAdvancedTargets)
                {
                    if (context.IsSearchHighlightTarget(target))
                    {
                        expanded = true;
                        break;
                    }
                }
            }
        }

        private static void Help(string text, bool reserveInfo = false)
            => OptimizationSettingsCard.DrawHelpText(text, ImGui.GetContentRegionAvail().X - (reserveInfo ? 24 * ImGuiHelpers.GlobalScale : 0));

        private void DrawUsage(OptimizationPanelSection section, Vector4 accent, SettingsContext? context)
        {
            PairPerformanceTotals totals = _pairs.GetPerformanceTotals();
            ImGui.Spacing();
            ImGui.Separator();
            Vector2 start = ImGui.GetCursorScreenPos();
            if (section == OptimizationPanelSection.Texture)
            {
                PairVramTotals vram = totals.Vram;
                if (!vram.DisplayBytes.HasValue) Help("VRAM usage will appear once character data is available.");
                else if (vram.SavedBytes is { } saved && vram.OriginalBytes is { } original && vram.EffectiveBytes is { } effective)
                {
                    UiSharedService.TextWrapped($"VRAM  {UiSharedService.ByteToString(original, true)} → {UiSharedService.ByteToString(effective, true)}");
                    if (saved > 0)
                        UiSharedService.ColorText($"Saved {UiSharedService.ByteToString(saved, true)}", UIColors.Get("LightlessGreen"));
                }
                else
                {
                    if (vram.OriginalBytes is { } knownOriginal)
                        UiSharedService.TextWrapped($"Original VRAM  {UiPerformanceText.FormatVramBytes(knownOriginal, vram.IsOriginalPartial)}");
                    if (vram.EffectiveBytes is { } knownEffective)
                        UiSharedService.TextWrapped($"Effective VRAM  {UiPerformanceText.FormatVramBytes(knownEffective, vram.IsEffectivePartial)}");
                }
            }
            else if (totals.Triangles.Metrics is { } triangles)
            {
                UiSharedService.TextWrapped($"Active mod triangles: {UiPerformanceText.FormatTriangleCount(triangles.Active, includeSuffix: true)}");
                if (triangles.Saved is { } saved)
                    UiSharedService.ColorText($"Saved {UiPerformanceText.FormatTriangleCount(saved, includeSuffix: true)}", UIColors.Get("LightlessGreen"));
                if (totals.Triangles.PendingPairs > 0) Help($"Waiting for {totals.Triangles.PendingPairs} pairs.");
            }
            else Help("Triangle usage will appear once character data is available.");
            context?.RegisterSearchHighlight("Usage Summary", accent, start, new Vector2(start.X + ImGui.GetContentRegionAvail().X, ImGui.GetCursorScreenPos().Y));
        }
    }
}
