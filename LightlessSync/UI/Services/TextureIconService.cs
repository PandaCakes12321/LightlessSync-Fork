using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Services;

public sealed class TextureIconService : IDisposable
{
    private readonly ILogger<TextureIconService> _logger;
    private readonly IDataManager _dataManager;
    private readonly ITextureProvider _textureProvider;
    private readonly IUiBuilder _uiBuilder;
    private readonly Lock _initializationLock = new();
    private Dictionary<string, IDalamudTextureWrap> _icons = new(StringComparer.Ordinal);
    private Task? _initialization;
    private bool _disposed;

    public TextureIconService(
        ILogger<TextureIconService> logger,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        IUiBuilder uiBuilder)
    {
        _logger = logger;
        _dataManager = dataManager;
        _textureProvider = textureProvider;
        _uiBuilder = uiBuilder;
    }

    public void Dispose()
    {
        Dictionary<string, IDalamudTextureWrap> icons;
        lock (_initializationLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            icons = _icons;
            Volatile.Write(ref _icons, new(StringComparer.Ordinal));
        }

        DisposeIcons(icons);
    }

    public void DrawCategoryIcon(string? category)
    {
        if (!TryGetCategoryIcon(category, out var texture) || texture == null)
        {
            var size = MathF.Max(ImGui.GetTextLineHeight(), 1f);
            ImGui.Dummy(new Vector2(size, size));
            return;
        }

        DrawIcon(texture);
    }

    public bool TryGetCategoryIcon(string? category, out IDalamudTextureWrap? texture)
    {
        EnsureIcons();

        var icons = Volatile.Read(ref _icons);
        var key = string.IsNullOrEmpty(category) ? "Unknown" : category;
        if (icons.TryGetValue(key, out texture))
            return true;

        return icons.TryGetValue("Unknown", out texture);
    }

    private void EnsureIcons()
    {
        if (Volatile.Read(ref _initialization) is not null || Volatile.Read(ref _disposed))
            return;

        lock (_initializationLock)
        {
            if (!_disposed)
                _initialization ??= Task.Run(LoadIcons);
        }
    }

    private void LoadIcons()
    {
        if (Volatile.Read(ref _disposed))
            return;

        var icons = new Dictionary<string, IDalamudTextureWrap>(StringComparer.Ordinal);
        try
        {
            LoadIcons(icons);
            lock (_initializationLock)
            {
                if (!_disposed)
                {
                    Volatile.Write(ref _icons, icons);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initialize category icons");
        }

        DisposeIcons(icons);
    }

    private void LoadIcons(Dictionary<string, IDalamudTextureWrap> icons)
    {
        void AddTexture(IDalamudTextureWrap? texture, params string[] categories)
        {
            if (texture == null)
                return;

            foreach (var category in categories)
            {
                icons.TryAdd(category, texture);
            }
        }

        try
        {
            using var equipTypeIcons = _uiBuilder.LoadUld("ui/uld/ArmouryBoard.uld");
            if (equipTypeIcons.Valid)
            {
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 0), "Weapon");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 1), "Head");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 2), "Body", "Gear");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 3), "Hands");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 5), "Legs");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 6), "Feet");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 8), "Ears");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 9), "Neck");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 10), "Wrists");
                AddTexture(equipTypeIcons.LoadTexturePart("ui/uld/ArmouryBoard_hr1.tex", 11), "Ring", "Accessory");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to initialize category ULD icons");
        }

        var unknownTexture = LoadUnknownTexture();
        AddTexture(LoadTexture("ui/icon/062000/062045_hr1.tex"),
            "Customization", "Skin", "Hair", "Face", "Tail", "Ear", "Eye", "Face Paint", "Legacy Mark", "Equipment Decal");
        AddTexture(LoadTexture("ui/icon/062000/062044_hr1.tex"), "Monster");
        AddTexture(unknownTexture, "Unknown");
    }

    private static void DisposeIcons(Dictionary<string, IDalamudTextureWrap> icons)
    {
        foreach (var texture in icons.Values.Distinct())
            texture.Dispose();
    }

    private IDalamudTextureWrap? LoadTexture(string path)
    {
        try
        {
            var texFile = _dataManager.GetFile<TexFile>(path);
            return texFile == null ? null : _textureProvider.CreateFromTexFile(texFile);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to initialize category icon {Path}", path);
            return null;
        }
    }

    private IDalamudTextureWrap? LoadUnknownTexture()
    {
        try
        {
            var texFile = _dataManager.GetFile<TexFile>("ui/uld/levelup2_hr1.tex");
            if (texFile == null)
                return null;

            var image = texFile.GetRgbaImageData();
            var size = texFile.Header.Height;
            var bytes = new byte[size * size * 4];
            var offset = 2 * (texFile.Header.Height - texFile.Header.Width);

            for (var y = 0; y < texFile.Header.Height; ++y)
            {
                image.AsSpan(4 * y * texFile.Header.Width, 4 * texFile.Header.Width)
                    .CopyTo(bytes.AsSpan(4 * y * size + offset));
            }

            return _textureProvider.CreateFromRaw(RawImageSpecification.Rgba32(size, size), bytes, "LightlessSync.UnknownCategoryIcon");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to initialize unknown category icon");
            return null;
        }
    }

    private static void DrawIcon(IDalamudTextureWrap texture)
    {
        var (offset, height) = GetIconVerticalLayout();
        float width = texture.Height > 0 && texture.Width > 0
            ? MathF.Max(height * texture.Width / texture.Height, 1f) : height;
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + offset);
        ImGui.Image(texture.Handle, new Vector2(width, height));
    }

    internal static float GetCategoryRowHeight()
    {
        var (offset, height) = GetIconVerticalLayout();
        return offset + height;
    }

    private static (float Offset, float Height) GetIconVerticalLayout()
    {
        float padding = 1.5f * ImGuiHelpers.GlobalScale;
        return (MathF.Max(padding, 1f), MathF.Max(ImGui.GetTextLineHeight() + padding, 1f));
    }
}
