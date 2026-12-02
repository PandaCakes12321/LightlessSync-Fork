using Dalamud.Interface;
using LightlessSync.Services.ServerConfiguration;

namespace LightlessSync.UI.Handlers;

public class TagHandler
{
    public const string CustomAllTag = "Lightless_All";
    public const string CustomAllSyncshellsTag = "Lightless_AllSyncshells";
    public const string CustomOfflineTag = "Lightless_Offline";
    public const string CustomOfflineSyncshellTag = "Lightless_OfflineSyncshell";
    public const string CustomOnlineTag = "Lightless_Online";
    public const string CustomTemporaryTag = "Lightless_Temporary";
    public const string CustomUnpairedTag = "Lightless_Unpaired";
    public const string CustomVisibleTag = "Lightless_Visible";
    private readonly ServerConfigurationManager _serverConfigurationManager;

    public TagHandler(ServerConfigurationManager serverConfigurationManager)
    {
        _serverConfigurationManager = serverConfigurationManager;
    }

    /// <summary>
    /// Creation of an pair tag
    /// </summary>
    /// <param name="tag">Name of the tag</param>
    public void AddPairTag(string tag) => _serverConfigurationManager.AddPairTag(tag);

    /// <summary>
    /// Creation of an syncshell tag
    /// </summary>
    /// <param name="tag">Name of the tag</param>
    public void AddSyncshellTag(string tag) => _serverConfigurationManager.AddSyncshellTag(tag);

    /// <summary>
    /// Add pair to tag
    /// </summary>
    /// <param name="uid">UID that will be added to tag/param>
    /// <param name="tagName">Name of the tag</param>
    public void AddPairTagToPairedUid(string uid, string tagName) => _serverConfigurationManager.AddTagForUid(uid, tagName);

    /// <summary>
    /// Add syncshell to tag
    /// </summary>
    /// <param name="name">Syncshell that will be added to tag/param>
    /// <param name="tagName">Name of the tag</param>
    public void AddTagToSyncshell(string name, string tagName) => _serverConfigurationManager.AddTagForSyncshell(name, tagName);

    /// <summary>
    /// Get all pair tags
    /// </summary>
    public List<string> GetAllPairTagsSorted() => [
            .. _serverConfigurationManager.GetServerAvailablePairTags()
                        .Order(StringComparer.OrdinalIgnoreCase)
,
        ];

    /// <summary>
    /// Get all syncshell tags
    /// </summary>
    public List<string> GetAllSyncshellTagsSorted() => [
            .. _serverConfigurationManager.GetServerAvailableSyncshellTags()
                        .Order(StringComparer.OrdinalIgnoreCase)
,
        ];

    /// <summary>
    /// Get all UIDs bound to an given tag
    /// </summary>
    /// <param name="name">Name of the tag</param>
    public HashSet<string> GetOtherUidsForTag(string tag) => _serverConfigurationManager.GetUidsForPairTag(tag);

    /// <summary>
    /// Gets the custom display color for a pair folder, or null if unset.
    /// </summary>
    /// <param name="tag">Name of the tag/folder</param>
    public uint? GetPairTagColor(string tag) => _serverConfigurationManager.GetPairTagColor(tag);

    /// <summary>
    /// Sets the custom display color for a pair folder.
    /// </summary>
    /// <param name="tag">Name of the tag/ folder</param>
    /// <param name="color">Packed RGBA U32 color, or null to reset to default</param>
    /// <param name="save">Whether to persist to disk now (false for live drag updates)</param>
    public void SetPairTagColor(string tag, uint? color, bool save = true) => _serverConfigurationManager.SetPairTagColor(tag, color, save);

    /// <summary> Gets the custom display color (packed RGBA U32) for a syncshell folder, or null if unset. </summary>
    public uint? GetSyncshellColor(string gid) => _serverConfigurationManager.GetSyncshellColor(gid);

    /// <summary> Sets (or clears, when null) the custom display color for a syncshell folder. </summary>
    public void SetSyncshellColor(string gid, uint? color, bool save = true) => _serverConfigurationManager.SetSyncshellColor(gid, color, save);

    /// <summary> Gets the custom display color (packed RGBA U32) for a syncshell group folder, or null if unset. </summary>
    public uint? GetSyncshellTagColor(string tag) => _serverConfigurationManager.GetSyncshellTagColor(tag);

    /// <summary> Sets (or clears, when null) the custom display color for a syncshell group folder. </summary>
    public void SetSyncshellTagColor(string tag, uint? color, bool save = true) => _serverConfigurationManager.SetSyncshellTagColor(tag, color, save);

    /// <summary> Gets the custom icon for a pair folder, or null when the default icon should be used. </summary>
    public FontAwesomeIcon? GetPairTagIcon(string tag) => ToIcon(_serverConfigurationManager.GetPairTagIcon(tag));

    /// <summary> Sets (or clears, when null) the custom icon for a pair folder. </summary>
    public void SetPairTagIcon(string tag, FontAwesomeIcon? icon, bool save = true) => _serverConfigurationManager.SetPairTagIcon(tag, (int?)icon, save);

    /// <summary> Gets the custom icon for a syncshell folder, or null when the default icon should be used. </summary>
    public FontAwesomeIcon? GetSyncshellIcon(string gid) => ToIcon(_serverConfigurationManager.GetSyncshellIcon(gid));

    /// <summary> Sets (or clears, when null) the custom icon for a syncshell folder. </summary>
    public void SetSyncshellIcon(string gid, FontAwesomeIcon? icon, bool save = true) => _serverConfigurationManager.SetSyncshellIcon(gid, (int?)icon, save);

    /// <summary> Gets the custom icon for a syncshell group folder, or null when the default icon should be used. </summary>
    public FontAwesomeIcon? GetSyncshellTagIcon(string tag) => ToIcon(_serverConfigurationManager.GetSyncshellTagIcon(tag));

    /// <summary> Sets (or clears, when null) the custom icon for a syncshell group folder. </summary>
    public void SetSyncshellTagIcon(string tag, FontAwesomeIcon? icon, bool save = true) => _serverConfigurationManager.SetSyncshellTagIcon(tag, (int?)icon, save);

    private static FontAwesomeIcon? ToIcon(int? stored)
        => stored is { } value && Enum.IsDefined(typeof(FontAwesomeIcon), value) ? (FontAwesomeIcon)value : null;

    /// <summary> Resolves the current top-level folders through the saved order and applies the default prefix once. </summary>
    public IReadOnlyList<string> ResolveFolderOrder(IReadOnlyList<string> keysInDefaultOrder, IReadOnlyList<string> defaultTopKeys) => _serverConfigurationManager.ResolveFolderOrder(keysInDefaultOrder, defaultTopKeys);

    /// <summary> Whether the folder can move one step up/down (false at the list boundary). </summary>
    public bool CanMoveFolder(string key, bool up, IReadOnlyList<string> visibleOrderKeys) => _serverConfigurationManager.CanMoveFolder(key, up, visibleOrderKeys);

    /// <summary> Moves a top-level folder one position up or down in the unified display order. </summary>
    public void MoveFolder(string key, bool up, IReadOnlyList<string> visibleOrderKeys) => _serverConfigurationManager.MoveFolder(key, up, visibleOrderKeys);

    /// <summary> Moves a top-level folder to the very top or bottom of the unified display order.</summary>
    public void MoveFolderToEdge(string key, bool top, IReadOnlyList<string> visibleOrderKeys) => _serverConfigurationManager.MoveFolderToEdge(key, top, visibleOrderKeys);

    /// <summary>
    /// Get all syncshells bound to an given tag
    /// </summary>
    /// <param name="name">Name of the tag</param>
    public HashSet<string> GetOtherSyncshellsForTag(string tag) => _serverConfigurationManager.GetNamesForSyncshellTag(tag);

    /// <summary>
    /// Checking if the syncshell is connected to the tag
    /// </summary>
    /// <param name="name">Syncshell that needs to be checked</param>
    public bool HasAnySyncshellTag(string name) => _serverConfigurationManager.HasSyncshellTags(name);

    /// <summary>
    /// Checking if the UID is connected to the tag
    /// </summary>
    /// <param name="uid">UID that needs to be checked</param>
    /// <param name="tagName">Name of the tag</param>
    public bool HasPairTag(string uid, string tagName) => _serverConfigurationManager.ContainsPairTag(uid, tagName);

    /// <summary>
    /// Checking if the syncshell is connected to the tag
    /// </summary>
    /// <param name="name">Syncshell that needs to be checked</param>
    /// <param name="tagName">Name of the tag</param>
    public bool HasSyncshellTag(string name, string tagName) => _serverConfigurationManager.ContainsSyncshellTag(name, tagName);

    /// <summary>
    /// Is this tag opened in the paired clients UI?
    /// </summary>
    /// <param name="tag">the tag</param>
    /// <returns>open true/false</returns>
    public bool IsTagOpen(string tag) => _serverConfigurationManager.ContainsOpenPairTag(tag);

    /// <summary>
    /// Removal of Pair Tags from Storage
    /// </summary>
    /// <param name="tag">Name of the tag</param>
    public void RemovePairTag(string tag) => _serverConfigurationManager.RemovePairTag(tag);

    /// <summary>
    /// Removal of Syncshell Tags from Storage
    /// </summary>
    /// <param name="tag">Name of the tag</param>
    public void RemoveSyncshellTag(string tag) => _serverConfigurationManager.RemoveSyncshellTag(tag);

    /// <summary>
    /// Removal of UID in a Tag
    /// </summary>
    /// <param name="uid">UID of user thats bound to the tag</param>
    /// <param name="tagName">Name of the tag</param>
    public void RemoveTagFromPairedUid(string uid, string tagName) => _serverConfigurationManager.RemoveTagForUid(uid, tagName);

    /// <summary>
    /// Removal of Syncshell in a Tag
    /// </summary>
    /// <param name="name">Syncshell thats bound to the tag</param>
    /// <param name="tagName">Name of the tag</param>
    public void RemoveTagFromSyncshell(string name, string tagName) => _serverConfigurationManager.RemoveTagForSyncshell(name, tagName);

    /// <summary>
    /// Rename of a pair tag
    /// </summary>
    /// <param name="oldName">Old pair tag name</param>
    /// <param name="newName">New pair tag name</param>
    public void RenamePairTag(string oldName, string newName)
    {
        _serverConfigurationManager.RenamePairTag(oldName, newName);
    }

    /// <summary>
    /// Rename of a syncshell tag
    /// </summary>
    /// <param name="oldName">Old syncshell tag name</param>
    /// <param name="newName">New syncshell tag name</param>
    public void RenameSyncshellTag(string oldName, string newName)
    {
        _serverConfigurationManager.RenameSyncshellTag(oldName, newName);
    }

    /// <summary>
    /// Changes the tag to open/close
    /// </summary>
    /// <param name="tag">The Tag that will be modified</param>
    /// <param name="open">True/False</param>
    public void SetTagOpen(string tag, bool open)
    {
        if (open)
        {
            _serverConfigurationManager.AddOpenPairTag(tag);
        }
        else
        {
            _serverConfigurationManager.RemoveOpenPairTag(tag);
        }
    }
}