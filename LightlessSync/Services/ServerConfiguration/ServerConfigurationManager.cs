using Dalamud.Bindings.ImGui;
using LightlessSync.API.Routes;
using LightlessSync.API.Routing;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.OAuth;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Routing;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ServerConfig = LightlessSync.LightlessConfiguration.Configurations.ServerConfig;

namespace LightlessSync.Services.ServerConfiguration;

public class ServerConfigurationManager
{
    internal const string ServiceUriValidationMessage = "Service URI must be an absolute ws:// or wss:// root address without a path, query, or fragment.";
    private const int CurrentFolderOrderVersion = 1;
    internal const string TokenPollHttpClientKey = "OAuthTokenPoll";
    internal static readonly TimeSpan XivAuthLoginTimeout = TimeSpan.FromMinutes(2);

    private readonly ServerConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly HttpClient _httpClient;
    private readonly HttpClient _tokenPollHttpClient;
    private readonly GatewayRouteService _routes;
    private readonly ILogger<ServerConfigurationManager> _logger;
    private readonly LightlessMediator _lightlessMediator;
    private readonly NotesConfigService _notesConfig;
    private readonly PairTagConfigService _pairTagConfig;
    private readonly SyncshellTagConfigService _syncshellTagConfig;
    private readonly int _maxCharactersFolder = 20;
    private readonly Lock _serverStorageLock = new();
    private ServerConfig? _preparedConfig;
    private SnapshotList<ServerStorage>? _preparedStorage;
    private int _preparedStorageCount;

    public ServerConfigurationManager(ILogger<ServerConfigurationManager> logger, ServerConfigService configService,
        PairTagConfigService pairTagConfig, SyncshellTagConfigService syncshellTagConfig, NotesConfigService notesConfig, DalamudUtilService dalamudUtil,
        LightlessConfigService lightlessConfigService, [FromKeyedServices(GatewayDirectory.HttpClientKey)] HttpClient httpClient,
        [FromKeyedServices(TokenPollHttpClientKey)] HttpClient tokenPollHttpClient, LightlessMediator lightlessMediator, GatewayRouteService routes)
    {
        _logger = logger;
        _configService = configService;
        _pairTagConfig = pairTagConfig;
        _syncshellTagConfig = syncshellTagConfig;
        _notesConfig = notesConfig;
        _dalamudUtil = dalamudUtil;
        _lightlessConfigService = lightlessConfigService;
        _httpClient = httpClient;
        _tokenPollHttpClient = tokenPollHttpClient;
        _routes = routes;
        _lightlessMediator = lightlessMediator;
        GetCurrentConfig();
    }

    public string CurrentApiUrl => CurrentServer.ServerUri;
    public Task<ServiceRoute> GetRouteAsync(string serverUri, CancellationToken cancellationToken)
    {
        ServerStorage server = GetCurrentConfig().ServerStorage.FirstOrDefault(entry =>
            string.Equals(entry.ServerUri, serverUri, StringComparison.OrdinalIgnoreCase))
            ?? new ServerStorage { ServerUri = serverUri };
        return _routes.SelectAsync(server, cancellationToken);
    }
    public ServerStorage CurrentServer
    {
        get
        {
            lock (_serverStorageLock)
            {
                var config = GetCurrentConfig();
                var storage = config.ServerStorage.Snapshot;
                return storage[GetCurrentServerIndex(config, storage.Count)];
            }
        }
    }
    public bool SendCensusData
    {
        get
        {
            return _configService.Current.SendCensusData;
        }
        set
        {
            _configService.Current.SendCensusData = value;
            _configService.Save();
        }
    }

    public bool SetupPending => _lightlessConfigService.Current.SetupPending;

    public bool ShownCensusPopup
    {
        get
        {
            return _configService.Current.ShownCensusPopup;
        }
        set
        {
            _configService.Current.ShownCensusPopup = value;
            _configService.Save();
        }
    }

    public int CurrentServerIndex
    {
        set
        {
            lock (_serverStorageLock)
            {
                var config = GetCurrentConfig();
                config.CurrentServer = Math.Clamp(value, 0, config.ServerStorage.Count - 1);
            }
            _configService.Save();
        }
        get
        {
            lock (_serverStorageLock)
            {
                var config = GetCurrentConfig();
                return GetCurrentServerIndex(config, config.ServerStorage.Count);
            }
        }
    }

    public (string OAuthToken, string UID)? GetOAuth2(out bool hasMulti, int serverIdx = -1)
        => GetOAuth2(out hasMulti, out _, serverIdx);

    public (string OAuthToken, string UID)? GetOAuth2(out bool hasMulti, out OAuthMisconfigReason reason, int serverIdx = -1)
    {
        var server = serverIdx == -1 ? CurrentServer : GetServerByIndex(serverIdx);
        if (server == null)
        {
            server = new();
            Save();
        }

        return GetOAuth2(server, out hasMulti, out reason);
    }

    internal (string OAuthToken, string UID)? GetOAuth2(
        ServerStorage server,
        out bool hasMulti,
        out OAuthMisconfigReason reason)
    {
        hasMulti = false;
        reason = OAuthMisconfigReason.None;

        var charaName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        var cid = _dalamudUtil.GetCID();

        var auth = server.Authentications.Snapshot.FindAll(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);
        if (auth.Count >= 2)
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because multiple ({count}) identical characters.", auth.Count);
            hasMulti = true;
            return null;
        }

        var oauthToken = server.OAuthToken;
        if (string.IsNullOrEmpty(oauthToken))
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because no OAuth token is set on {server}", server.ServerName);
            reason = OAuthMisconfigReason.NotSignedIn;
            return null;
        }

        if (auth.Count == 0)
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because no set up characters for {chara} on {world}", charaName, worldId);
            reason = OAuthMisconfigReason.CharacterNotRegistered;
            return null;
        }

        if (auth.Single().LastSeenCID != cid)
        {
            auth.Single().LastSeenCID = cid;
            _logger.LogTrace("GetOAuth2 accessed, updating CID for {chara} on {world} to {cid}", charaName, worldId, cid);
            Save();
        }

        if (string.IsNullOrEmpty(auth.Single().UID))
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because no UID is assigned for {chara} on {world}", charaName, worldId);
            reason = OAuthMisconfigReason.UidNotAssigned;
            return null;
        }

        _logger.LogTrace("GetOAuth2 accessed for UID {uid}, character {chara} on {world}", auth.Single().UID, charaName, worldId);
        return (oauthToken, auth.Single().UID!);
    }

    public string? GetSecretKey(out bool hasMulti, int serverIdx = -1)
    {
        var server = serverIdx == -1 ? CurrentServer : GetServerByIndex(serverIdx);
        if (server == null)
        {
            server = new();
            Save();
        }

        return GetSecretKey(server, out hasMulti);
    }

    internal string? GetSecretKey(ServerStorage server, out bool hasMulti)
    {
        hasMulti = false;

        var charaName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        var cid = _dalamudUtil.GetCID();
        var secretKeys = server.SecretKeys.ToArray();
        if (server.Authentications.Count == 0 && secretKeys.Length != 0)
        {
            var authentication = new Authentication()
            {
                CharacterName = charaName,
                WorldId = worldId,
                LastSeenCID = cid,
                SecretKeyIdx = secretKeys.Max(static entry => entry.Key),
            };

            if (server.Authentications.Update(authentications => authentications.IsEmpty ? authentications.Add(authentication) : authentications))
                Save();
        }

        var auth = server.Authentications.Snapshot.FindAll(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);
        if (auth.Count >= 2)
        {
            _logger.LogTrace("GetSecretKey accessed, returning null because multiple ({count}) identical characters.", auth.Count);
            hasMulti = true;
            return null;
        }

        if (auth.Count == 0)
        {
            _logger.LogTrace("GetSecretKey accessed, returning null because no set up characters for {chara} on {world}", charaName, worldId);
            return null;
        }

        if (auth.Single().LastSeenCID != cid)
        {
            auth.Single().LastSeenCID = cid;
            _logger.LogTrace("GetSecretKey accessed, updating CID for {chara} on {world} to {cid}", charaName, worldId, cid);
            Save();
        }

        if (server.SecretKeys.TryGetValue(auth.Single().SecretKeyIdx, out var secretKey))
        {
            _logger.LogTrace("GetSecretKey accessed, returning configured key for {chara} on {world}", charaName, worldId);
            return secretKey.Key;
        }

        _logger.LogTrace("GetSecretKey accessed, returning null because no fitting key found for {chara} on {world} for idx {idx}.", charaName, worldId, auth.Single().SecretKeyIdx);

        return null;
    }

    public string[] GetServerApiUrls()
    {
        return GetCurrentConfig().ServerStorage.Select(v => v.ServerUri).ToArray();
    }

    public string[] GetServerDisplayEntries()
    {
        ImmutableList<ServerStorage> storage;
        int currentIndex;
        lock (_serverStorageLock)
        {
            var config = GetCurrentConfig();
            storage = config.ServerStorage.Snapshot;
            currentIndex = GetCurrentServerIndex(config, storage.Count);
        }
        var displayNames = storage.Select(GetServerDisplayName).ToArray();
        var duplicateNames = displayNames
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var displayEntries = new string[storage.Count];
        for (var i = 0; i < storage.Count; i++)
        {
            var displayName = displayNames[i];
            if (duplicateNames.Contains(displayName))
            {
                displayName += $" ({storage[i].ServerUri})";
            }

            displayEntries[i] = i == currentIndex
                ? displayName + " [Current]"
                : displayName;
        }

        return displayEntries;
    }

    internal bool TryAddCustomServer(string serverUri, string serverName, out int serverIndex, out string message)
    {
        serverIndex = -1;
        if (!TryPrepareCustomServer(serverUri, serverName, out var normalizedUri, out message))
            return false;

        AddServer(new ServerStorage
        {
            ServerName = serverName.Trim(),
            ServerUri = normalizedUri,
            UseOAuth2 = true,
            AuthProvider = AuthProvider.Discord,
        });

        serverIndex = _configService.Current.ServerStorage.Count - 1;
        message = string.Empty;
        return true;
    }

    internal bool TryPrepareCustomServer(string serverUri, string serverName, out string normalizedUri, out string message)
        => TryPrepareServiceIdentityCore(
            serverUri,
            serverName,
            except: null,
            duplicateMessage: "A service entry with this URI already exists.",
            out normalizedUri,
            out message);

    internal bool TryPrepareServiceIdentity(ServerStorage server, string serverUri, string serverName, out string normalizedUri, out string message)
        => TryPrepareServiceIdentityCore(
            serverUri,
            serverName,
            server,
            duplicateMessage: "A different service entry already uses this URI.",
            out normalizedUri,
            out message);

    private bool TryPrepareServiceIdentityCore(
        string serverUri,
        string serverName,
        ServerStorage? except,
        string duplicateMessage,
        out string normalizedUri,
        out string message)
    {
        normalizedUri = string.Empty;
        if (!ServerConfigurationMaintenance.TryNormalizeServiceUri(serverUri, out normalizedUri))
        {
            message = ServiceUriValidationMessage;
            return false;
        }

        if (HasServerUri(normalizedUri, except))
        {
            message = duplicateMessage;
            return false;
        }

        if (string.IsNullOrWhiteSpace(serverName))
        {
            message = "Service Name cannot be empty.";
            return false;
        }

        message = string.Empty;
        return true;
    }

    public ServerStorage GetServerByIndex(int idx)
    {
        lock (_serverStorageLock)
        {
            var config = GetCurrentConfig();
            var storage = config.ServerStorage.Snapshot;
            if ((uint)idx < storage.Count)
                return storage[idx];

            config.CurrentServer = 0;
            _configService.Save();
            return storage[0];
        }
    }

    public string GetDiscordUserFromToken(ServerStorage server)
        => GetOAuthTokenClaimValue(server, "discord_user");

    public string[] GetServerNames()
    {
        return GetCurrentConfig().ServerStorage.Select(v => v.ServerName).ToArray();
    }

    public bool HasValidConfig()
    {
        return CurrentServer != null && CurrentServer.Authentications.Count > 0;
    }

    public void Save()
    {
        lock (_serverStorageLock)
        {
            PrepareServerConfig(_configService.Current);
        }
        SaveCurrentConfig();
    }

    private void SaveCurrentConfig()
    {
        var caller = new StackTrace().GetFrame(2)?.GetMethod()?.ReflectedType?.Name ?? "Unknown";
        _logger.LogDebug("{caller} Calling config save", caller);
        _configService.Save();
        _lightlessMediator.Publish(new LightlessConfigurationSavedMessage());
    }

    public void SelectServer(int idx)
    {
        ServerStorage server;
        bool changed;
        lock (_serverStorageLock)
        {
            var config = GetCurrentConfig();
            var previousIndex = config.CurrentServer;
            var storage = config.ServerStorage.Snapshot;
            config.CurrentServer = Math.Clamp(idx, 0, storage.Count - 1);
            server = storage[config.CurrentServer];
            server.FullPause = false;
            changed = previousIndex != config.CurrentServer;
        }
        Save();

        if (changed)
        {
            _lightlessMediator.Publish(new ActiveServerChangedMessage(server.ServerUri));
        }
    }

    internal void AddCurrentCharacterToServer(int serverSelectionIndex = -1)
    {
        if (serverSelectionIndex == -1) serverSelectionIndex = CurrentServerIndex;
        var server = GetServerByIndex(serverSelectionIndex);
        var secretKeys = server.SecretKeys.ToArray();
        var authentication = new Authentication()
        {
            CharacterName = _dalamudUtil.GetPlayerName(),
            WorldId = _dalamudUtil.GetHomeWorldId(),
            SecretKeyIdx = !server.UseOAuth2 && secretKeys.Length != 0 ? secretKeys.Max(static entry => entry.Key) : -1,
            LastSeenCID = _dalamudUtil.GetCID()
        };
        if (!server.Authentications.Update(authentications => authentications.Exists(c =>
                string.Equals(c.CharacterName, authentication.CharacterName, StringComparison.Ordinal)
                && c.WorldId == authentication.WorldId) ? authentications : authentications.Add(authentication)))
            return;
        Save();
    }

    internal void AddEmptyCharacterToServer(int serverSelectionIndex)
    {
        var server = GetServerByIndex(serverSelectionIndex);
        var secretKeys = server.SecretKeys.ToArray();
        server.Authentications.Add(new Authentication()
        {
            SecretKeyIdx = !server.UseOAuth2 && secretKeys.Length != 0 ? secretKeys.Min(static entry => entry.Key) : -1,
        });
        Save();
    }

    internal void AddOpenPairTag(string tag)
    {
        CurrentPairTagStorage().OpenPairTags.Add(tag);
        _pairTagConfig.Save();
    }

    internal void AddServer(ServerStorage serverStorage)
    {
        lock (_serverStorageLock)
        {
            GetCurrentConfig().ServerStorage.Add(serverStorage);
        }
        Save();
    }

    internal void AddPairTag(string tag)
    {
        if (tag.Length <= _maxCharactersFolder)
        {
            CurrentPairTagStorage().ServerAvailablePairTags.Add(tag);
            _pairTagConfig.Save();
            _lightlessMediator.Publish(new RefreshUiMessage());
        }
        else
        {
            _logger.LogInformation("Couldn't save/add {tag}. Name too long to be saved", tag);
        }
    }

    internal void AddSyncshellTag(string tag)
    {
        if (tag.Length <= _maxCharactersFolder)
        {
            CurrentSyncshellTagStorage().ServerAvailableSyncshellTags.Add(tag);
            _syncshellTagConfig.Save();
            _lightlessMediator.Publish(new RefreshUiMessage());
        }
        else
        {
            _logger.LogInformation("Couldn't save/add {tag}. Name too long to be saved", tag);
        }
    }

    internal void AddTagForUid(string uid, string tagName)
    {
        var tags = CurrentPairTagStorage().UidServerPairedUserTags.GetOrAdd(uid, static _ => new());
        if (tags.AddIfAbsent(tagName))
            _lightlessMediator.Publish(new RefreshUiMessage());

        _pairTagConfig.Save();
    }

    internal void AddTagForSyncshell(string syncshellName, string tagName)
    {
        var tags = CurrentSyncshellTagStorage().SyncshellPairedTags.GetOrAdd(syncshellName, static _ => new());
        if (tags.AddIfAbsent(tagName))
            _lightlessMediator.Publish(new RefreshUiMessage());

        _syncshellTagConfig.Save();
    }

    internal bool ContainsOpenPairTag(string tag) => CurrentPairTagStorage().OpenPairTags.Contains(tag);

    internal bool ContainsPairTag(string uid, string tag)
    {
        if (CurrentPairTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            return tags.Contains(tag, StringComparer.Ordinal);
        }

        return false;
    }

    internal bool ContainsSyncshellTag(string name, string tag)
    {
        if (CurrentSyncshellTagStorage().SyncshellPairedTags.TryGetValue(name, out var tags))
        {
            return tags.Contains(tag, StringComparer.Ordinal);
        }

        return false;
    }

    internal void DeleteServer(ServerStorage selectedServer)
    {
        if (ServerConfigurationMaintenance.IsCanonicalMainService(selectedServer))
            return;

        lock (_serverStorageLock)
        {
            var config = GetCurrentConfig();
            var storage = config.ServerStorage.Snapshot;
            var index = storage.IndexOf(selectedServer);
            if (index < 0)
                return;

            if (index <= config.CurrentServer)
                config.CurrentServer--;

            config.ServerStorage.Remove(selectedServer);
        }
        Save();
    }

    internal string? GetNoteForGid(string gID)
    {
        if (CurrentNotesStorage().GidServerComments.TryGetValue(gID, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }

        return null;
    }

    internal string? GetNoteForUid(string uid)
    {
        if (CurrentNotesStorage().UidServerComments.TryGetValue(uid, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }
        return null;
    }

    internal IReadOnlyDictionary<string, string> GetCurrentUidNotes()
        => CurrentNotesStorage().UidServerComments;

    internal IReadOnlySet<string> GetServerAvailablePairTags() => CurrentPairTagStorage().ServerAvailablePairTags.Snapshot;

    internal uint? GetPairTagColor(string tag)
        => CurrentPairTagStorage().PairTagColors.TryGetValue(tag, out var color) ? color : null;

    internal void SetPairTagColor(string tag, uint? color, bool save = true)
    {
        SetFolderStyle(CurrentPairTagStorage().PairTagColors, tag, color);
        
        if (save)
        {
            _pairTagConfig.Save();
        }
    }

    internal int? GetPairTagIcon(string tag)
        => CurrentPairTagStorage().PairTagIcons.TryGetValue(tag, out var icon) ? icon : null;

    internal void SetPairTagIcon(string tag, int? icon, bool save = true)
    {
        SetFolderStyle(CurrentPairTagStorage().PairTagIcons, tag, icon);

        if (save)
        {
            _pairTagConfig.Save();
        }
    }

    internal uint? GetSyncshellColor(string gid)
        => CurrentSyncshellTagStorage().SyncshellColors.TryGetValue(gid, out var color) ? color : null;

    internal void SetSyncshellColor(string gid, uint? color, bool save = true)
    {
        SetFolderStyle(CurrentSyncshellTagStorage().SyncshellColors, gid, color);

        if (save)
        {
            _syncshellTagConfig.Save();
        }
    }
    
    internal uint? GetSyncshellTagColor(string tag)
        => CurrentSyncshellTagStorage().SyncshellTagColors.TryGetValue(tag, out var color) ? color : null;

    internal void SetSyncshellTagColor(string tag, uint? color, bool save = true)
    {
        SetFolderStyle(CurrentSyncshellTagStorage().SyncshellTagColors, tag, color);

        if (save)
        {
            _syncshellTagConfig.Save();
        }
    }

    internal int? GetSyncshellIcon(string gid)
        => CurrentSyncshellTagStorage().SyncshellIcons.TryGetValue(gid, out var icon) ? icon : null;

    internal void SetSyncshellIcon(string gid, int? icon, bool save = true)
    {
        SetFolderStyle(CurrentSyncshellTagStorage().SyncshellIcons, gid, icon);

        if (save)
        {
            _syncshellTagConfig.Save();
        }
    }

    internal int? GetSyncshellTagIcon(string tag)
        => CurrentSyncshellTagStorage().SyncshellTagIcons.TryGetValue(tag, out var icon) ? icon : null;

    internal void SetSyncshellTagIcon(string tag, int? icon, bool save = true)
    {
        SetFolderStyle(CurrentSyncshellTagStorage().SyncshellTagIcons, tag, icon);

        if (save)
        {
            _syncshellTagConfig.Save();
        }
    }

    internal IReadOnlyList<string> ResolveFolderOrder(IReadOnlyList<string> keysInDefaultOrder, IReadOnlyList<string> defaultTopKeys)
    {
        var storage = CurrentPairTagStorage();
        var currentKeys = keysInDefaultOrder.Distinct(StringComparer.Ordinal).ToList();

        var newOrder = new List<string>(storage.FolderOrder.Count + currentKeys.Count);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in storage.FolderOrder)
        {
            if (known.Add(key))
            {
                newOrder.Add(key);
            }
        }

        foreach (var key in currentKeys)
        {
            if (known.Add(key))
            {
                newOrder.Add(key);
            }
        }

        var versionChanged = storage.FolderOrderVersion < CurrentFolderOrderVersion;
        if (versionChanged)
        {
            var migratedOrder = new List<string>(newOrder.Count + defaultTopKeys.Count);
            var migratedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in defaultTopKeys)
            {
                if (migratedKeys.Add(key))
                {
                    migratedOrder.Add(key);
                }
            }

            foreach (var key in newOrder)
            {
                if (migratedKeys.Add(key))
                {
                    migratedOrder.Add(key);
                }
            }

            newOrder = migratedOrder;
            storage.FolderOrderVersion = CurrentFolderOrderVersion;
        }

        if (versionChanged || !storage.FolderOrder.SequenceEqual(newOrder, StringComparer.Ordinal))
        {
            storage.FolderOrder = newOrder;
            _pairTagConfig.Save();
        }

        var currentKeySet = new HashSet<string>(currentKeys, StringComparer.Ordinal);
        return newOrder.Where(currentKeySet.Contains).ToList();
    }

    internal bool CanMoveFolder(string key, bool up, IReadOnlyList<string> visibleOrderKeys)
    {
        var idx = IndexOfFolderKey(visibleOrderKeys, key);
        if (idx < 0)
        {
            return false;
        }

        return up ? idx > 0 : idx < visibleOrderKeys.Count - 1;
    }

    internal void MoveFolder(string key, bool up, IReadOnlyList<string> visibleOrderKeys)
    {
        var storage = CurrentPairTagStorage();
        var list = new List<string>(storage.FolderOrder);
        var visibleIndex = IndexOfFolderKey(visibleOrderKeys, key);
        if (visibleIndex < 0)
        {
            return;
        }

        var swapIndex = up ? visibleIndex - 1 : visibleIndex + 1;
        if (swapIndex < 0 || swapIndex >= visibleOrderKeys.Count)
        {
            return;
        }

        var swapKey = visibleOrderKeys[swapIndex];
        var idx = list.IndexOf(key);
        var swap = list.IndexOf(swapKey);
        if (idx < 0 || swap < 0)
        {
            return;
        }

        (list[idx], list[swap]) = (list[swap], list[idx]);
        storage.FolderOrder = list;
        _pairTagConfig.Save();
        _lightlessMediator.Publish(new RefreshUiMessage());
    }

    internal void MoveFolderToEdge(string key, bool top, IReadOnlyList<string> visibleOrderKeys)
    {
        var storage = CurrentPairTagStorage();
        var list = new List<string>(storage.FolderOrder);
        var visibleIndex = IndexOfFolderKey(visibleOrderKeys, key);
        if (visibleIndex < 0 || (top && visibleIndex == 0) || (!top && visibleIndex == visibleOrderKeys.Count - 1))
        {
            return;
        }

        var idx = list.IndexOf(key);
        if (idx < 0)
        {
            return;
        }

        list.RemoveAt(idx);
        if (top)
        {
            list.Insert(0, key);
        }
        else
        {
            var visibleKeySet = new HashSet<string>(visibleOrderKeys, StringComparer.Ordinal);
            var insertIndex = list.Count;
            for (var index = list.Count - 1; index >= 0; --index)
            {
                if (visibleKeySet.Contains(list[index]))
                {
                    insertIndex = index + 1;
                    break;
                }
            }

            list.Insert(insertIndex, key);
        }

        storage.FolderOrder = list;
        _pairTagConfig.Save();
        _lightlessMediator.Publish(new RefreshUiMessage());
    }

    private static int IndexOfFolderKey(IReadOnlyList<string> keys, string key)
    {
        for (var index = 0; index < keys.Count; ++index)
        {
            if (string.Equals(keys[index], key, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    internal IReadOnlySet<string> GetServerAvailableSyncshellTags() => CurrentSyncshellTagStorage().ServerAvailableSyncshellTags.Snapshot;

    internal IReadOnlyDictionary<string, SnapshotList<string>> GetUidServerPairedUserTags() => CurrentPairTagStorage().UidServerPairedUserTags;

    internal HashSet<string> GetUidsForPairTag(string tag) => CurrentPairTagStorage().UidServerPairedUserTags.Where(p => p.Value.Contains(tag, StringComparer.Ordinal)).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    internal HashSet<string> GetNamesForSyncshellTag(string tag) => CurrentSyncshellTagStorage().SyncshellPairedTags.Where(p => p.Value.Contains(tag, StringComparer.Ordinal)).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    internal bool HasSyncshellTags(string name) => CurrentSyncshellTagStorage().SyncshellPairedTags.TryGetValue(name, out var tags) && tags.Count != 0;

    internal void RemoveCharacterFromServer(int serverSelectionIndex, Authentication item)
    {
        var server = GetServerByIndex(serverSelectionIndex);
        server.Authentications.Remove(item);
        Save();
    }

    internal void RemoveOpenPairTag(string tag)
    {
        CurrentPairTagStorage().OpenPairTags.Remove(tag);
        _pairTagConfig.Save();
    }

    internal void RemovePairTag(string tag)
    {
        RemoveTag(CurrentPairTagStorage().ServerAvailablePairTags, tag);
        RemoveFolderOrderKey(PairListFolderOrderKey.PairTag(tag));
        CurrentPairTagStorage().PairTagColors.TryRemove(tag, out _);
        CurrentPairTagStorage().PairTagIcons.TryRemove(tag, out _);
        _pairTagConfig.Save();
        _lightlessMediator.Publish(new RefreshUiMessage());
    }

    internal void RemoveSyncshellTag(string tag)
    {
        RemoveTag(CurrentSyncshellTagStorage().ServerAvailableSyncshellTags, tag, true);
        var orderChanged = RemoveFolderOrderKey(PairListFolderOrderKey.SyncshellTag(tag));
        CurrentSyncshellTagStorage().SyncshellTagColors.TryRemove(tag, out _);
        CurrentSyncshellTagStorage().SyncshellTagIcons.TryRemove(tag, out _);
        _syncshellTagConfig.Save();
        if (orderChanged)
        {
            _pairTagConfig.Save();
        }

        _lightlessMediator.Publish(new RefreshUiMessage());
    }

    internal void RemoveTag(SnapshotSet<string> storage, string tag, bool syncshell = false)
    {
        storage.Remove(tag);
        if (syncshell)
        {
            foreach (var uid in GetNamesForSyncshellTag(tag))
            {
                RemoveTagForSyncshell(uid, tag, save: false);
            }
        }
        else
        {
            foreach (var uid in GetUidsForPairTag(tag))
            {
                RemoveTagForUid(uid, tag, save: false);
            }
        }
    }

    internal void RemoveTagForUid(string uid, string tagName, bool save = true)
    {
        if (CurrentPairTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            tags.Remove(tagName);

            if (save)
            {
                _pairTagConfig.Save();
                _lightlessMediator.Publish(new RefreshUiMessage());
            }
        }
    }

    internal void RemoveTagForSyncshell(string name, string tagName, bool save = true)
    {
        if (CurrentSyncshellTagStorage().SyncshellPairedTags.TryGetValue(name, out var tags))
        {
            tags.Remove(tagName);

            if (save)
            {
                _syncshellTagConfig.Save();
                _lightlessMediator.Publish(new RefreshUiMessage());
            }
        }
    }

    internal void RenamePairTag(string oldName, string newName)
    {
        MoveFolderStyle(CurrentPairTagStorage().PairTagColors, oldName, newName);
        MoveFolderStyle(CurrentPairTagStorage().PairTagIcons, oldName, newName);
        if (newName.Length <= _maxCharactersFolder)
        {
            RenameFolderOrderKey(PairListFolderOrderKey.PairTag(oldName), PairListFolderOrderKey.PairTag(newName));
        }

        RenameTag(CurrentPairTagStorage().UidServerPairedUserTags, CurrentPairTagStorage().ServerAvailablePairTags, oldName, newName, () => _pairTagConfig.Save());
    }

    internal void RenameSyncshellTag(string oldName, string newName)
    {
        MoveFolderStyle(CurrentSyncshellTagStorage().SyncshellTagColors, oldName, newName);
        MoveFolderStyle(CurrentSyncshellTagStorage().SyncshellTagIcons, oldName, newName);
        var orderChanged = newName.Length <= _maxCharactersFolder
            && RenameFolderOrderKey(PairListFolderOrderKey.SyncshellTag(oldName), PairListFolderOrderKey.SyncshellTag(newName));

        RenameTag(CurrentSyncshellTagStorage().SyncshellPairedTags, CurrentSyncshellTagStorage().ServerAvailableSyncshellTags, oldName, newName, () => _syncshellTagConfig.Save());
        if (orderChanged)
        {
            _pairTagConfig.Save();
        }
    }

    private bool RemoveFolderOrderKey(string key)
    {
        var storage = CurrentPairTagStorage();
        var order = new List<string>(storage.FolderOrder);
        if (!order.Remove(key))
            return false;

        storage.FolderOrder = order;
        return true;
    }

    private bool RenameFolderOrderKey(string oldKey, string newKey)
    {
        if (string.Equals(oldKey, newKey, StringComparison.Ordinal))
        {
            return false;
        }

        var storage = CurrentPairTagStorage();
        var order = new List<string>(storage.FolderOrder);
        var oldIndex = order.IndexOf(oldKey);
        if (oldIndex < 0)
        {
            return false;
        }

        if (order.Contains(newKey, StringComparer.Ordinal))
        {
            order.RemoveAt(oldIndex);
        }
        else
        {
            order[oldIndex] = newKey;
        }

        storage.FolderOrder = order;
        return true;
    }

    private static void SetFolderStyle<T>(ConcurrentDictionary<string, T> styles, string key, T? value) where T : struct
    {
        if (value is { } style)
            styles[key] = style;
        else
            styles.TryRemove(key, out _);
    }

    private void MoveFolderStyle<T>(ConcurrentDictionary<string, T> styles, string oldName, string newName)
    {
        if (newName.Length <= _maxCharactersFolder && styles.TryRemove(oldName, out var style))
        {
            styles.TryAdd(newName, style);
        }
    }

    internal void RenameTag(ConcurrentDictionary<string, SnapshotList<string>> tags, SnapshotSet<string> storage, string oldName, string newName, System.Action saveAction)
    {
        if (newName.Length <= _maxCharactersFolder)
        {
            storage.Update(items => items.Remove(oldName).Add(newName));
            foreach (var existingTags in tags.Select(k => k.Value))
            {
                existingTags.Update(items =>
                {
                    if (!items.Contains(oldName))
                        return items;

                    var updated = items.Remove(oldName);
                    return updated.Contains(newName) ? updated : updated.Add(newName);
                });
            }
            saveAction();
            _lightlessMediator.Publish(new RefreshUiMessage());
        }
        else
        {
            _logger.LogInformation("Couldn't save/add {tag}. Name too long to be saved", newName);
        }
    }

    internal void SaveNotes() => _notesConfig.Save();

    internal void SetNoteForGid(string gid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(gid)) return;

        CurrentNotesStorage().GidServerComments[gid] = note;
        if (save)
            _notesConfig.Save();
    }

    internal void SetNoteForUid(string uid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(uid)) return;

        CurrentNotesStorage().UidServerComments[uid] = note;
        if (save)
            _notesConfig.Save();
        _lightlessMediator.Publish(new RefreshUiMessage(uid));
    }

    internal void AutoPopulateNoteForUid(string uid, string note)
    {
        if (_lightlessConfigService.Current.AutoPopulateEmptyNotesFromCharaName)
            SetNoteForUidIfEmpty(uid, note);
    }

    /// <summary>Writes the note only when the user has none yet, so a hand-written note is never replaced.</summary>
    internal void SetNoteForUidIfEmpty(string uid, string note)
    {
        if (string.IsNullOrEmpty(uid))
            return;

        var notes = CurrentNotesStorage().UidServerComments;
        if (!notes.TryAdd(uid, note)
            && (!notes.TryGetValue(uid, out var current) || !string.IsNullOrEmpty(current)
                || !notes.TryUpdate(uid, note, current)))
            return;

        _notesConfig.Save();
        _lightlessMediator.Publish(new RefreshUiMessage(uid));
    }

    private ServerNotesStorage CurrentNotesStorage()
    {
        var notes = _notesConfig.Current.ServerNotes;
        var serverUri = CurrentApiUrl;
        return notes.GetOrAdd(serverUri, static _ => new ServerNotesStorage());
    }

    private PairTagStorage CurrentPairTagStorage()
    {
        var tags = _pairTagConfig.Current.ServerTagStorage;
        var serverUri = CurrentApiUrl;
        return tags.GetOrAdd(serverUri, static _ => new());
    }

    private SyncshellTagStorage CurrentSyncshellTagStorage()
    {
        var tags = _syncshellTagConfig.Current.ServerTagStorage;
        var serverUri = CurrentApiUrl;
        return tags.GetOrAdd(serverUri, static _ => new());
    }

    private ServerConfig GetCurrentConfig()
    {
        var config = _configService.Current;
        bool changed;
        lock (_serverStorageLock)
        {
            if (ReferenceEquals(config, _preparedConfig)
                && ReferenceEquals(config.ServerStorage, _preparedStorage)
                && config.ServerStorage.Count == _preparedStorageCount)
                return config;

            changed = PrepareServerConfig(config);
        }

        if (changed)
            SaveCurrentConfig();
        return config;
    }

    private bool PrepareServerConfig(ServerConfig config)
    {
        var changed = ServerConfigurationMaintenance.RepairMainServiceEntries(config, _logger);
        _preparedConfig = config;
        _preparedStorage = config.ServerStorage;
        _preparedStorageCount = config.ServerStorage.Count;
        return changed;
    }

    private int GetCurrentServerIndex(ServerConfig config, int storageCount)
    {
        var index = Math.Clamp(config.CurrentServer, 0, storageCount - 1);
        if (index != config.CurrentServer)
        {
            config.CurrentServer = index;
            _configService.Save();
        }
        return index;
    }

    private static string GetServerDisplayName(ServerStorage server)
    {
        if (!string.IsNullOrWhiteSpace(server.ServerName))
            return server.ServerName;

        return string.IsNullOrWhiteSpace(server.ServerUri)
            ? "Unnamed Service"
            : server.ServerUri;
    }

    private bool HasServerUri(string normalizedUri, ServerStorage? except)
    {
        return GetCurrentConfig().ServerStorage.Any(server =>
            !ReferenceEquals(server, except)
            && ServerConfigurationMaintenance.TryNormalizeServiceUri(server.ServerUri, out var existingUri)
            && string.Equals(existingUri, normalizedUri, StringComparison.OrdinalIgnoreCase));
    }

    internal async Task<Dictionary<string, string>?> GetOAuthUidsForTokenAsync(
        ServerStorage server,
        string? oauthToken,
        CancellationToken cancellationToken = default)
    {
        var result = await GetOAuthUidLookupForTokenAsync(server, oauthToken, cancellationToken).ConfigureAwait(false);
        return result.Outcome == OAuthUidLookupOutcome.Available ? result.Uids : null;
    }

    internal async Task<OAuthUidLookupResult> GetOAuthUidLookupForTokenAsync(
        ServerStorage server,
        string? oauthToken,
        CancellationToken cancellationToken = default,
        ServiceRoute? route = null)
    {
        OAuthUidLookupResult Superseded()
            => OAuthUidLookupResult.TemporarilyUnavailable(new AuthFailure(
                AuthFailureKind.Transient,
                null,
                "OAuth token changed during UID lookup"));

        try
        {
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(oauthToken, out _)
                || !ServerConfigurationMaintenance.TryGetHttpBaseUri(server.ServerUri, out _))
            {
                return OAuthUidLookupResult.TemporarilyUnavailable(new AuthFailure(AuthFailureKind.Transient, null,
                    "OAuth UID lookup is not configured"));
            }

            route ??= await _routes.SelectAsync(server, cancellationToken).ConfigureAwait(false);
            var oauthCheckUri = LightlessAuth.GetUIDsFullPath(route.BaseUri);
            using var request = new HttpRequestMessage(HttpMethod.Get, oauthCheckUri);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", oauthToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!server.IsCurrentOAuthToken(oauthToken))
                return Superseded();

            var failure = AuthFailureClassifier.FromResponse(response.StatusCode, body);
            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                failure = failure with { RetryAfter = ServiceRateLimitException.ReadRetryAfter(response.Headers.RetryAfter) };
            if (failure.Kind != AuthFailureKind.None)
            {
                var failureResult = OAuthUidLookupResult.FromFailure(failure);
                if (failureResult.Outcome == OAuthUidLookupOutcome.InvalidSession)
                {
                    _logger.LogWarning("Failure getting UIDs, server returned Unauthorized");
                    if (!TryInvalidateOAuthSession(server, oauthToken))
                        return Superseded();
                    return failureResult;
                }

                if (failureResult.Outcome == OAuthUidLookupOutcome.Rejected)
                {
                    _logger.LogWarning("Failure getting UIDs, server rejected the account with {status}",
                        response.StatusCode);
                    return failureResult;
                }

                _logger.LogWarning("Failure getting UIDs, server returned {status}", response.StatusCode);
                return failureResult;
            }

            var uids = JsonSerializer.Deserialize<Dictionary<string, string>>(body) ?? [];
            return server.IsCurrentOAuthToken(oauthToken)
                ? OAuthUidLookupResult.Available(uids)
                : Superseded();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure getting UIDs");
            return OAuthUidLookupResult.TemporarilyUnavailable(AuthFailureClassifier.FromException(ex));
        }
    }

    public void InvalidateOAuthSession(ServerStorage server)
    {
        if (string.IsNullOrEmpty(server.ClearOAuthToken()))
            return;

        Save();
    }

    internal bool TryInvalidateOAuthSession(ServerStorage server, string? expectedToken)
    {
        if (expectedToken is null
            || !server.TryReplaceOAuthToken(expectedToken, replacementToken: null))
            return false;

        Save();
        return true;
    }

    public Task<ProviderCapability> CheckDiscordOAuth(string serverUri)
        => CheckOAuthEndpointAsync(serverUri, LightlessAuth.GetDiscordOAuthEndpointFullPath, "Discord Auth");

    public Task<ProviderCapability> CheckXIVAuthOAuth(string serverUri)
        => CheckOAuthEndpointAsync(serverUri, LightlessAuth.GetXIVAuthEndpointFullPath, "XIVAuth");

    private async Task<ProviderCapability> CheckOAuthEndpointAsync(string serverUri, Func<Uri, Uri> endpointFactory, string providerName)
    {
        var now = DateTime.UtcNow;
        try
        {
            if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(serverUri, out _))
                return ProviderCapability.OfUnknown(now); // treating as transient

            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            ServiceRoute route = await GetRouteAsync(serverUri, deadline.Token).ConfigureAwait(false);
            var uri = await _httpClient.GetFromJsonAsync<Uri?>(endpointFactory(route.BaseUri), deadline.Token).ConfigureAwait(false);
            return uri is null
                ? ProviderCapability.OfUnsupported(now)
                : ProviderCapability.OfSupported(uri, now);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return ProviderCapability.OfUnsupported(now);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure checking for {provider}", providerName);
            return ProviderCapability.OfUnknown(now);
        }
    }

    private async Task<(Uri? LoginUri, string? Verifier)> InitializeXivAuthSessionAsync(Uri baseUri, string sessionId, CancellationToken cancellationToken)
    {
        using HttpResponseMessage capability = await _httpClient.GetAsync(LightlessAuth.GetXIVAuthEndpointFullPath(baseUri), cancellationToken).ConfigureAwait(false);
        if (capability.StatusCode == HttpStatusCode.NotFound)
            return default;
        capability.EnsureSuccessStatusCode();
        Uri? advertisedLogin = await capability.Content.ReadFromJsonAsync<Uri?>(cancellationToken).ConfigureAwait(false);
        if (advertisedLogin is null)
            return default;
        string? verifier = SupportsProtectedXivAuth(capability) ? Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)) : null;
        if (verifier is not null && !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) && !baseUri.IsLoopback)
            throw new InvalidDataException("Protected XIVAuth login requires HTTPS");
        var endpoint = BuildOAuthSessionUri(LightlessAuth.GetXIVAuthEndpointFullPath(baseUri), sessionId);
        if (verifier is not null)
            endpoint += "&codeChallenge=" + Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using HttpResponseMessage response = await _httpClient.GetAsync(endpoint, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        Uri? loginUri = await response.Content.ReadFromJsonAsync<Uri?>(cancellationToken).ConfigureAwait(false);
        if (verifier is not null && (!SupportsProtectedXivAuth(response) || loginUri is null || !loginUri.IsAbsoluteUri
            || loginUri.UserInfo.Length != 0 || !advertisedLogin.IsAbsoluteUri || advertisedLogin.UserInfo.Length != 0
            || !GatewayUri.SameOrigin(loginUri, advertisedLogin)
            || (!string.Equals(loginUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) && !GatewayUri.SameOrigin(loginUri, baseUri))
            || !string.Equals(loginUri.AbsolutePath, LightlessAuth.XIVAuth + "/" + LightlessAuth.XIVAuth_ProtectedPluginLogin, StringComparison.Ordinal)
            || loginUri.Query.Length != 0 || loginUri.Fragment.Length != 0))
            throw new InvalidDataException("XIVAuth server did not initialize the protected login protocol");
        return (loginUri, verifier);
    }

    private static bool SupportsProtectedXivAuth(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(LightlessAuth.XIVAuth_ProtocolHeader, out IEnumerable<string>? versions))
            return false;
        if (!versions.SequenceEqual([LightlessAuth.XIVAuth_ProtectedProtocol], StringComparer.Ordinal))
            throw new InvalidDataException("XIVAuth server advertised an unsupported login protocol");
        return true;
    }

    internal sealed record OAuthLoginSession(ServiceRoute Route, string BrowserUri, Uri TokenUri, string? Verifier = null);

    internal async Task<OAuthLoginSession?> InitializeOAuthLoginAsync(string serverUri, OAuth2Provider provider,
        CancellationToken cancellationToken)
    {
        ServiceRoute route = await GetRouteAsync(serverUri, cancellationToken).ConfigureAwait(false);
        string sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(64)).ToLowerInvariant();
        Uri? authUri;
        string? verifier = null;
        if (provider == OAuth2Provider.XIVAuth)
            (authUri, verifier) = await InitializeXivAuthSessionAsync(route.BaseUri, sessionId, cancellationToken).ConfigureAwait(false);
        else
            authUri = await _httpClient.GetFromJsonAsync<Uri?>(LightlessAuth.GetDiscordOAuthEndpointFullPath(route.BaseUri), cancellationToken).ConfigureAwait(false);
        if (authUri is null)
            return null;
        if (!authUri.IsAbsoluteUri
            || (!string.Equals(authUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !string.Equals(authUri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal))
            || (!route.IsDirect && !GatewayUri.SameOrigin(authUri, route.BaseUri)))
            throw new InvalidDataException("OAuth login endpoint does not use the selected service origin");
        Uri tokenUri = provider == OAuth2Provider.XIVAuth
            ? verifier is null ? LightlessAuth.GetXIVAuthTokenFullPath(route.BaseUri, sessionId)
                : LightlessAuth.GetXIVAuthProtectedTokenFullPath(route.BaseUri, sessionId)
            : LightlessAuth.GetDiscordOAuthTokenFullPath(route.BaseUri, sessionId);
        return new OAuthLoginSession(route, BuildOAuthSessionUri(authUri, sessionId), tokenUri, verifier);
    }

    internal async Task<string?> CompleteOAuthLoginAsync(OAuthLoginSession login, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, login.TokenUri);
        if (login.Verifier is not null)
            request.Headers.Add(LightlessAuth.XIVAuth_VerifierHeader, login.Verifier);
        try
        {
            using HttpResponseMessage response = await _tokenPollHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string token = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ServerConfigurationMaintenance.TryReadOAuthToken(token, out _) ? token : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _routes.ReportFailure(login.Route, ex is OperationCanceledException ? new TimeoutException() : ex);
            throw;
        }
    }

    public async Task<string?> GetOAuthTokenAsync(
        string serverUri,
        OAuth2Provider provider,
        CancellationToken token,
        OAuth2UrlHandling urlHandling = OAuth2UrlHandling.OpenBrowser,
        Action<OAuth2SignInLink>? onUrlReady = null)
    {
        TimeSpan timeout = provider switch
        {
            OAuth2Provider.Discord => TimeSpan.FromSeconds(60),
            OAuth2Provider.XIVAuth => XivAuthLoginTimeout,
            _ => throw new ArgumentOutOfRangeException(nameof(provider)),
        };
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        linkedCts.CancelAfter(timeout);
        try
        {
            OAuthLoginSession? login = await InitializeOAuthLoginAsync(serverUri, provider, linkedCts.Token).ConfigureAwait(false);
            if (login is null)
                return null;
            linkedCts.Token.ThrowIfCancellationRequested();
            OAuth2SignInLink link = new(login.BrowserUri, PresentOAuthLinkAsync, _logger, linkedCts.Token);
            onUrlReady?.Invoke(link);
            _ = link.PresentAsync(urlHandling);
            return await CompleteOAuthLoginAsync(login, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure getting {provider} token", provider.DisplayName());
            return null;
        }
        finally
        {
            await linkedCts.CancelAsync().ConfigureAwait(false);
        }
    }

    private Task PresentOAuthLinkAsync(string url, OAuth2UrlHandling handling, CancellationToken cancellationToken)
        => handling == OAuth2UrlHandling.CopyToClipboard
            ? _dalamudUtil.RunOnFrameworkThread(() => ImGui.SetClipboardText(url), cancellationToken)
            : BrowserLauncher.OpenAsync(new Uri(url), cancellationToken);

    private static string BuildOAuthSessionUri(Uri authUri, string sessionId)
    {
        var builder = new UriBuilder(authUri);
        var query = builder.Query.TrimStart('?');
        var sessionQuery = "sessionId=" + Uri.EscapeDataString(sessionId);
        builder.Query = string.IsNullOrEmpty(query)
            ? sessionQuery
            : query + "&" + sessionQuery;
        return builder.Uri.AbsoluteUri;
    }

    public string GetUserFromOAuthToken(ServerStorage server)
        => GetOAuthTokenClaimValue(server, "name", "discord_user");

    private string GetOAuthTokenClaimValue(ServerStorage server, params string[] claimTypes)
    {
        var oauthToken = server.OAuthToken;
        if (string.IsNullOrEmpty(oauthToken)) return string.Empty;
        try
        {
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(oauthToken, out var token))
                throw new InvalidOperationException("OAuth token is unreadable");

            foreach (var claimType in claimTypes)
            {
                var value = token.Claims.FirstOrDefault(f => string.Equals(f.Type, claimType, StringComparison.Ordinal))?.Value;
                if (!string.IsNullOrEmpty(value))
                    return value;
            }

            return string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read jwt, resetting it");
            TryInvalidateOAuthSession(server, oauthToken);
            return string.Empty;
        }
    }

    public HttpTransportType GetTransport()
    {
        return CurrentServer.HttpTransportType;
    }

    public void SetTransportType(HttpTransportType httpTransportType)
    {
        CurrentServer.HttpTransportType = httpTransportType;
        Save();
    }
}
