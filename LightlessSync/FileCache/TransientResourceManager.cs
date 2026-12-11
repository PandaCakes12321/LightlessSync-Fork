using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Runtime.ExceptionServices;

namespace LightlessSync.FileCache;

public sealed partial class TransientResourceManager : DisposableMediatorSubscriberBase
{
    private readonly record struct TrackedResourceOwner(ResourceObservationSource Source, GameObjectHandler? Handler);

    internal readonly record struct MinionOrMountCaptureStamp(
        nint Address,
        ActorObjectService.MinionOrMountIdentity Identity,
        long Generation);

    private readonly TransientConfigService _configurationService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly Lock _ownedHandlerLock = new();
    private readonly Dictionary<GameObjectHandler, nint> _playerRelatedAddresses = [];
    private readonly Dictionary<nint, ObjectKind> _ownedAddresses = [];
    private readonly Lock _trackedAddressLock = new();
    private readonly Lock _semiTransientResourcesLock = new();
    private readonly Lock _transientResourcesLock = new();
    private readonly TransientRecording _recording = new();
    private readonly Lock _recordingStateLock = new();
    private readonly RuntimeScopeWorkTracker _workTracker = new();
    private readonly Dictionary<nint, GameObjectHandler> _ownedHandlers = new();
    private IReadOnlyDictionary<nint, TrackedResourceOwner> _trackedResourceOwnersSnapshot = new Dictionary<nint, TrackedResourceOwner>();
    private IReadOnlyDictionary<ObjectKind, IReadOnlySet<string>> _semiTransientResourcesSnapshot = new Dictionary<ObjectKind, IReadOnlySet<string>>();
    private Dictionary<ObjectKind, HashSet<string>>? _semiTransientResources = null;
    private ActorObjectService.MinionOrMountIdentity? _activeMinionOrMountIdentity;
    private nint _activeMinionOrMountAddress;
    private long _minionOrMountGeneration;
    private uint _lastClassJobId = uint.MaxValue;
    private object? _recordingSession;

    public bool IsTransientRecording => Volatile.Read(ref _recordingSession) is not null;

    public TransientResourceManager(ILogger<TransientResourceManager> logger, TransientConfigService configurationService,
            DalamudUtilService dalamudUtil, LightlessMediator mediator, ActorObjectService actorObjectService, GameObjectHandlerFactory gameObjectHandlerFactory) : base(logger, mediator)
    {
        _configurationService = configurationService;
        _dalamudUtil = dalamudUtil;
        _actorObjectService = actorObjectService;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        Mediator.Subscribe<PenumbraResourceLoadMessage>(this, Manager_PenumbraResourceLoadEvent);
        Mediator.Subscribe<OwnedObjectTrackedMessage>(this, msg => HandleOwnedObjectTracked(msg));
        Mediator.Subscribe<OwnedObjectUntrackedMessage>(this, msg => HandleOwnedObjectUntracked(msg));
        Mediator.Subscribe<GameObjectHandlerCreatedMessage>(this, msg => RefreshPlayerRelatedAddress(msg.GameObjectHandler));
        Mediator.Subscribe<GameObjectHandlerDestroyedMessage>(this, msg => RemovePlayerRelatedAddress(msg.GameObjectHandler));
        Mediator.Subscribe<CreateCacheForObjectMessage>(this, msg => RefreshPlayerRelatedAddress(msg.ObjectToCreateFor));
        Mediator.Subscribe<ClearCacheForObjectMessage>(this, msg => RefreshPlayerRelatedAddress(msg.ObjectToCreateFor));
        Mediator.Subscribe<ClassJobChangedMessage>(this, msg =>
        {
            if (msg.GameObjectHandler.IsPlayerRelated && msg.GameObjectHandler.ObjectKind == ObjectKind.Player)
                RefreshClassJobCache();
        });
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ClearRuntimeTransientState());

        foreach (var descriptor in _actorObjectService.OwnedDescriptors)
        {
            if (descriptor.OwnedKind is ObjectKind ownedKind)
            {
                _workTracker.TryRun(
                    _ => _dalamudUtil.RunOnFrameworkThread(() =>
                        HandleOwnedObjectTracked(new OwnedObjectTrackedMessage(descriptor.Address, ownedKind,
                            descriptor.OwnerEntityId))), out _);
            }
        }

        lock (_semiTransientResourcesLock)
        {
            PublishSemiTransientSnapshotUnsafe();
        }
    }

    private TransientConfig.TransientPlayerConfig PlayerConfig => TryGetPlayerConfig()
        ?? throw new InvalidOperationException("The local player is unavailable for transient configuration");

    private TransientConfig.TransientPlayerConfig? TryGetPlayerConfig()
    {
        if (!_actorObjectService.TryGetOwnedActor(ObjectKind.Player, out var player) || string.IsNullOrEmpty(player.Name))
        {
            return null;
        }

        // ActorObjectService publishes the identity from the framework. Resource callbacks must
        // not read IPlayerState's storage, including when initializing a minion or mount...
        var key = player.Name + "_" + player.HomeWorldId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return _configurationService.Current.TransientConfigs.GetOrAdd(key, static _ => new());
    }

    private Dictionary<ObjectKind, HashSet<string>> TransientResources { get; } = [];

    internal void CleanUpSemiTransientResources(ObjectKind objectKind, IEnumerable<FileReplacement> fileReplacements,
        MinionOrMountCaptureStamp? captureStamp)
    {
        List<string> removedGamePaths = [];
        var playerConfig = PlayerConfig;
        var removedPaths = 0;
        lock (_semiTransientResourcesLock)
        {
            EnsureCaptureCurrent(objectKind, captureStamp);
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe(playerConfig);
            if (!semiTransientResources.TryGetValue(objectKind, out var value))
            {
                return;
            }

            foreach (var replacement in fileReplacements.Where(static replacement => !replacement.HasFileReplacement)
                         .SelectMany(static replacement => replacement.GamePaths))
            {
                if (value.Remove(replacement))
                {
                    removedGamePaths.Add(replacement);
                }
            }

            if (removedGamePaths.Count > 0)
            {
                if (objectKind == ObjectKind.MinionOrMount && _activeMinionOrMountIdentity is { } activeIdentity)
                {
                    removedPaths = playerConfig.RemoveMinionOrMountPaths(
                        ToPersistentIdentity(activeIdentity), removedGamePaths);
                }

                PublishSemiTransientSnapshotUnsafe();
            }

            EnsureCaptureCurrent(objectKind, captureStamp);
        }

        if (objectKind != ObjectKind.MinionOrMount)
        {
            foreach (var replacement in removedGamePaths)
            {
                removedPaths += playerConfig.RemovePath(replacement, objectKind);
            }
        }

        if (removedPaths > 0)
        {
            Logger.LogTrace("Removed {amount} of SemiTransient paths during CleanUp, Saving from {name}", removedPaths,
                nameof(CleanUpSemiTransientResources));
            // force reload semi transient resources
            _configurationService.Save();
        }

        EnsureCaptureCurrent(objectKind, captureStamp);
    }

    internal HashSet<string> GetSemiTransientResources(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        EnsureCaptureCurrent(objectKind, captureStamp);
        var snapshot = Volatile.Read(ref _semiTransientResourcesSnapshot);
        var resources = snapshot.TryGetValue(objectKind, out var result)
            ? new HashSet<string>(result, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        EnsureCaptureCurrent(objectKind, captureStamp);
        return resources;
    }

    public HashSet<string> GetActiveTransientResources(ObjectKind objectKind)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        lock (_transientResourcesLock)
        {
            if (TransientResources.TryGetValue(objectKind, out var transientResources))
            {
                result.UnionWith(transientResources);
            }
        }

        var semiTransientSnapshot = Volatile.Read(ref _semiTransientResourcesSnapshot);
        if (semiTransientSnapshot.TryGetValue(objectKind, out var semiTransientResources))
        {
            result.UnionWith(semiTransientResources);
        }
        return result;
    }

    internal HashSet<string> GetActiveTransientResources(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        EnsureCaptureCurrent(objectKind, captureStamp);
        var resources = GetActiveTransientResources(objectKind);
        EnsureCaptureCurrent(objectKind, captureStamp);
        return resources;
    }

    internal void PersistTransientResources(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        List<string> transientResources;
        List<string> playerEmoteResources = [];
        List<string> newlyAddedGamePaths;
        List<string> newlyAddedPlayerEmotePaths;
        var playerConfig = PlayerConfig;
        var saveConfig = false;
        lock (_transientResourcesLock)
        {
            EnsureCaptureCurrent(objectKind, captureStamp);
            if (!TransientResources.TryGetValue(objectKind, out var resources)
                || resources.Count == 0)
            {
                return;
            }

            transientResources = resources.ToList();
            if (objectKind == ObjectKind.Pet)
            {
                var remainingPetResources = new List<string>(transientResources.Count);
                var movedPlayerEmoteResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var gamePath in transientResources)
                {
                    if (TransientConfig.TransientPlayerConfig.IsPetSnapshotResourcePath(gamePath))
                    {
                        continue;
                    }

                    if (TransientConfig.TransientPlayerConfig.IsHumanCommonEmotePapPath(gamePath))
                    {
                        if (movedPlayerEmoteResources.Add(gamePath))
                        {
                            playerEmoteResources.Add(gamePath);
                        }

                        continue;
                    }

                    remainingPetResources.Add(gamePath);
                }

                transientResources = remainingPetResources;
            }

            Logger.LogDebug("Persisting {count} transient resources", transientResources.Count + playerEmoteResources.Count);
            lock (_semiTransientResourcesLock)
            {
                EnsureCaptureCurrent(objectKind, captureStamp);
                var semiTransientResourcesByKind = EnsureSemiTransientResourcesUnsafe(playerConfig);
                newlyAddedGamePaths =
                    AddSemiTransientResourcesUnsafe(semiTransientResourcesByKind, objectKind, transientResources);
                newlyAddedPlayerEmotePaths = AddSemiTransientResourcesUnsafe(semiTransientResourcesByKind, ObjectKind.Player,
                    playerEmoteResources);
                if (objectKind == ObjectKind.MinionOrMount && _activeMinionOrMountIdentity is { } activeIdentity)
                {
                    saveConfig = playerConfig.AddMinionOrMountPaths(ToPersistentIdentity(activeIdentity),
                                     newlyAddedGamePaths) !=
                                 0;
                }

                if (newlyAddedGamePaths.Count != 0 || newlyAddedPlayerEmotePaths.Count != 0)
                {
                    PublishSemiTransientSnapshotUnsafe();
                }

                EnsureCaptureCurrent(objectKind, captureStamp);
            }

            TransientResources[objectKind] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        if (objectKind == ObjectKind.Player && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;
            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                playerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
            }
        }
        else if (objectKind == ObjectKind.Pet && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;

            playerConfig.AddPetPaths(_dalamudUtil.ClassJobId, newlyAddedGamePaths);
        }
        if (newlyAddedPlayerEmotePaths.Count != 0)
        {
            saveConfig = true;
            foreach (var item in newlyAddedPlayerEmotePaths)
            {
                playerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
            }
        }

        if (saveConfig)
        {
            Logger.LogTrace("Saving transient.json from {method}", nameof(PersistTransientResources));
            _configurationService.Save();
        }

        if (newlyAddedPlayerEmotePaths.Count != 0)
        {
            Logger.LogDebug("Moved {count} human common emote transient paths from Pet to Player", newlyAddedPlayerEmotePaths.Count);
            Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.Player));
        }

        EnsureCaptureCurrent(objectKind, captureStamp);
    }

    public void RemoveTransientResource(ObjectKind objectKind, string path)
    {
        var normalizedPath = NormalizeGamePath(path);
        var removed = false;
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (semiTransientResources.TryGetValue(objectKind, out var resources))
            {
                removed = resources.Remove(normalizedPath);
                if (removed)
                {
                    PublishSemiTransientSnapshotUnsafe();
                }
            }
        }

        if (!removed || objectKind is not (ObjectKind.Player or ObjectKind.Pet))
        {
            return;
        }

        if (PlayerConfig.RemovePath(normalizedPath, objectKind) == 0)
        {
            return;
        }

        Logger.LogTrace("Saving transient.json from {method}", nameof(RemoveTransientResource));
        _configurationService.Save();
    }

    internal bool AddTransientResource(ObjectKind objectKind, string item)
    {
        var normalizedItem = NormalizeGamePath(item);
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (semiTransientResources.TryGetValue(objectKind, out var semiTransient)
                && semiTransient.Contains(normalizedItem))
            {
                return false;
            }
        }

        lock (_transientResourcesLock)
        {
            var transientResource = GetOrCreateTransientResourceSetUnsafe(objectKind);
            return transientResource.Add(normalizedItem);
        }
    }

    internal void ClearTransientPaths(ObjectKind objectKind, IEnumerable<string> paths,
        MinionOrMountCaptureStamp? captureStamp)
    {
        var staticPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recordingOnlyRemoved = 0;
        foreach (var path in paths)
        {
            if (FileReplacementFormatPolicy.GetTransientTracking(path)
                == FileReplacementFormatPolicy.TransientTracking.RecordingOnly)
            {
                recordingOnlyRemoved++;
                continue;
            }

            staticPaths.Add(path);
        }

        if (recordingOnlyRemoved > 0)
        {
            Logger.LogTrace("Ignored {0} game paths when clearing transients", recordingOnlyRemoved);
        }

        var reloadSemiTransient = false;
        List<string> removedSemiTransientPaths = [];
        var playerConfig = PlayerConfig;
        lock (_transientResourcesLock)
        {
            EnsureCaptureCurrent(objectKind, captureStamp);
            if (TransientResources.TryGetValue(objectKind, out var set))
            {
                List<string>? removedPaths = Logger.IsEnabled(LogLevel.Debug) ? [] : null;
                var removed = set.RemoveWhere(path =>
                {
                    if (!staticPaths.Contains(path))
                    {
                        return false;
                    }

                    removedPaths?.Add(path);
                    return true;
                });
                if (removed > 0)
                {
                    LogRemovedTransientPaths(objectKind, "transient", removedPaths);
                }
            }

            lock (_semiTransientResourcesLock)
            {
                EnsureCaptureCurrent(objectKind, captureStamp);
                var semiTransientResources = EnsureSemiTransientResourcesUnsafe(playerConfig);
                if (objectKind is ObjectKind.Player or ObjectKind.MinionOrMount &&
                    semiTransientResources.TryGetValue(objectKind, out var semiset))
                {
                    foreach (var file in semiset.Where(staticPaths.Contains))
                    {
                        removedSemiTransientPaths.Add(file);
                    }

                    var removed = semiset.RemoveWhere(staticPaths.Contains);
                    reloadSemiTransient = removed > 0;
                    if (reloadSemiTransient)
                    {
                        LogRemovedTransientPaths(objectKind, "semi transient", removedSemiTransientPaths);
                        if (objectKind == ObjectKind.MinionOrMount && _activeMinionOrMountIdentity is { } activeIdentity)
                        {
                            playerConfig.RemoveMinionOrMountPaths(ToPersistentIdentity(activeIdentity),
                                removedSemiTransientPaths);
                        }

                        PublishSemiTransientSnapshotUnsafe();
                    }
                }

                EnsureCaptureCurrent(objectKind, captureStamp);
            }
        }

        if (objectKind != ObjectKind.MinionOrMount)
        {
            foreach (var file in removedSemiTransientPaths)
            {
                playerConfig.RemovePath(file, objectKind);
            }
        }

        if (reloadSemiTransient)
        {
            Logger.LogTrace("Saving transient.json from {method}", nameof(ClearTransientPaths));
            _configurationService.Save();
        }

        EnsureCaptureCurrent(objectKind, captureStamp);
    }

    private void LogRemovedTransientPaths(ObjectKind objectKind, string source, List<string>? paths)
    {
        if (paths is null || !Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        foreach (var batch in paths.Chunk(32))
        {
            Logger.LogDebug("Removed {count} {source} paths for {objectKind}: {paths}",
                batch.Length, source, objectKind, string.Join(", ", batch));
        }
    }

    protected override void Dispose(bool disposing)
    {
        List<Exception> failures = [];

        void Run(Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        Run(() => base.Dispose(disposing));
        Run(_workTracker.Dispose);

        lock (_transientResourcesLock)
        {
            TransientResources.Clear();
        }

        lock (_semiTransientResourcesLock)
        {
            _semiTransientResources = null;
            Volatile.Write(ref _semiTransientResourcesSnapshot, new Dictionary<ObjectKind, IReadOnlySet<string>>());
        }

        _recording.Clear();

        GameObjectHandler[] ownedHandlers;
        lock (_ownedHandlerLock)
        {
            ownedHandlers = [.. _ownedHandlers.Values];
            _ownedHandlers.Clear();
        }

        foreach (var handler in ownedHandlers)
        {
            Run(handler.Dispose);
        }

        lock (_trackedAddressLock)
        {
            _playerRelatedAddresses.Clear();
            _ownedAddresses.Clear();
            PublishTrackedAddressSnapshotsUnsafe();
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 1)
        {
            throw new AggregateException(failures);
        }
    }

    public Task ShutdownAsync()
    {
        return _workTracker.ShutdownAsync();
    }

    private void RefreshPlayerRelatedAddress(GameObjectHandler handler)
    {
        if (!handler.IsPlayerRelated)
            return;

        var previousAddress = nint.Zero;
        var currentAddress = handler.Address;
        lock (_trackedAddressLock)
        {
            _playerRelatedAddresses.TryGetValue(handler, out previousAddress);
            if (currentAddress == nint.Zero)
            {
                _playerRelatedAddresses.Remove(handler);
            }
            else
            {
                _playerRelatedAddresses[handler] = currentAddress;
            }

            PublishTrackedAddressSnapshotsUnsafe();
        }

        if (previousAddress != nint.Zero && previousAddress != currentAddress)
        {
            CleanupAbsentObject(handler.ObjectKind);
        }
    }

    private void RemovePlayerRelatedAddress(GameObjectHandler handler)
    {
        if (!handler.IsPlayerRelated)
            return;

        var previousAddress = nint.Zero;
        lock (_trackedAddressLock)
        {
            if (_playerRelatedAddresses.Remove(handler, out previousAddress))
            {
                PublishTrackedAddressSnapshotsUnsafe();
            }
        }

        if (previousAddress != nint.Zero)
        {
            CleanupAbsentObject(handler.ObjectKind);
        }
    }

    private void PublishTrackedAddressSnapshotsUnsafe()
    {
        var previous = Volatile.Read(ref _trackedResourceOwnersSnapshot);
        var owners = new Dictionary<nint, TrackedResourceOwner>(_playerRelatedAddresses.Count + _ownedAddresses.Count);

        foreach (var (handler, address) in _playerRelatedAddresses)
        {
            AddOwner(address, handler.ObjectKind, handler);
        }

        foreach (var (address, objectKind) in _ownedAddresses)
        {
            AddOwner(address, objectKind, owners.GetValueOrDefault(address).Handler);
        }

        // Retire the old source while holding the same lock used to accept transient paths.
        // An inflight callback can then neither update a new actor nor add its old paths afterwards.
        lock (_transientResourcesLock)
        {
            HashSet<ObjectKind>? retiredKinds = null;
            foreach (var (address, owner) in previous)
            {
                if (!owners.TryGetValue(address, out var replacement) || !ReferenceEquals(owner.Source, replacement.Source))
                {
                    owner.Source.Retire();
                    (retiredKinds ??= []).Add(owner.Source.ObjectKind);
                }
            }

            if (retiredKinds is not null)
            {
                foreach (var kind in retiredKinds)
                {
                    // Transient paths are shared by kind. Preserve them while an existing owner
                    // of that kind is still current, just as CleanupAbsentObject does.
                    if (!previous.Values.Any(owner => owner.Source.IsCurrent && owner.Source.ObjectKind == kind))
                    {
                        TransientResources.Remove(kind);
                    }
                }
            }

            Volatile.Write(ref _trackedResourceOwnersSnapshot, owners);
        }

        void AddOwner(nint address, ObjectKind objectKind, GameObjectHandler? handler)
        {
            if (address == nint.Zero || !_actorObjectService.TryGetTrackedDescriptor(address, out var actor)
                || actor.Lifetime is null)
            {
                return;
            }

            var source = (owners.TryGetValue(address, out var existing) || previous.TryGetValue(address, out existing))
                && existing.Source.Matches(objectKind, actor)
                ? existing.Source
                : new ResourceObservationSource(objectKind, actor);
            owners[address] = new TrackedResourceOwner(source, handler);
        }
    }

    private void RefreshClassJobCache()
    {
        if (Volatile.Read(ref _lastClassJobId) == _dalamudUtil.ClassJobId)
            return;

        lock (_semiTransientResourcesLock)
        {
            var classJobId = _dalamudUtil.ClassJobId;
            if (_lastClassJobId == classJobId || TryGetPlayerConfig() is not { } playerConfig)
                return;

            if (_semiTransientResources is { } resources)
                LoadClassJobPaths(resources, playerConfig, classJobId);
            else
                InitializeSemiTransientResourcesUnsafe(playerConfig, classJobId);

            PublishSemiTransientSnapshotUnsafe();
            Volatile.Write(ref _lastClassJobId, classJobId);
        }
    }

    private void CleanupAbsentObject(ObjectKind objectKind)
    {
        lock (_transientResourcesLock)
        {
            if (Volatile.Read(ref _trackedResourceOwnersSnapshot).Any(kvp => kvp.Value.Source.ObjectKind == objectKind)
                || !TransientResources.Remove(objectKind, out _))
            {
                return;
            }

            Logger.LogDebug("Object not present anymore: {kind}", objectKind);
        }
    }

    internal MinionOrMountCaptureStamp? BeginCapture(ObjectKind objectKind, nint address)
    {
        if (objectKind != ObjectKind.MinionOrMount)
        {
            return null;
        }

        return TryActivateMinionOrMountIdentity(address) ??
               throw new InvalidOperationException("The local minion or mount changed before Penumbra capture began");
    }

    internal ResourceObservationStamp BeginResourceCapture(ObjectKind objectKind, nint address)
    {
        if (!TryGetCurrentResourceOwner(Volatile.Read(ref _trackedResourceOwnersSnapshot), address, out var owner)
            || owner.Source.ObjectKind != objectKind)
        {
            throw new InvalidOperationException($"The local {objectKind} changed before resource capture began");
        }

        RefreshClassJobCache();
        return ResourceObservationStamp.Capture(owner.Source);
    }

    private bool TryGetCurrentResourceOwner(IReadOnlyDictionary<nint, TrackedResourceOwner> owners,
        nint address, out TrackedResourceOwner owner)
    {
        return owners.TryGetValue(address, out owner)
            && _actorObjectService.TryGetTrackedDescriptor(address, out var actor)
            && owner.Source.Matches(owner.Source.ObjectKind, actor);
    }

    internal void EnsureCaptureCurrent(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        if (!IsCaptureCurrent(objectKind, captureStamp))
        {
            throw new InvalidOperationException("The local minion or mount changed during Penumbra capture");
        }
    }

    private bool IsCaptureCurrent(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        if (objectKind != ObjectKind.MinionOrMount)
        {
            return true;
        }

        if (captureStamp is not { } stamp ||
            Volatile.Read(ref _minionOrMountGeneration) != stamp.Generation ||
            !_actorObjectService.TryGetLocalMinionOrMount(out var liveAddress, out var liveIdentity) ||
            liveAddress != stamp.Address ||
            liveIdentity != stamp.Identity)
        {
            return false;
        }

        return Volatile.Read(ref _minionOrMountGeneration) == stamp.Generation;
    }

    private MinionOrMountCaptureStamp? TryActivateMinionOrMountIdentity(nint address)
    {
        var configChanged = false;
        var notifyCapture = false;
        var captureGeneration = 0L;
        ActorObjectService.MinionOrMountIdentity identity;
        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                if (!_actorObjectService.TryGetLocalMinionOrMount(out var liveAddress, out identity) ||
                    liveAddress != address)
                {
                    return null;
                }

                var identityChanged = _activeMinionOrMountIdentity != identity;
                var addressChanged = _activeMinionOrMountAddress != address;
                if (!identityChanged && !addressChanged && _semiTransientResources is not null)
                {
                    return new MinionOrMountCaptureStamp(address, identity, Volatile.Read(ref _minionOrMountGeneration));
                }

                var persistentIdentity = ToPersistentIdentity(identity);
                var playerConfig = TryGetPlayerConfig();
                if (playerConfig is null)
                {
                    return null;
                }
                configChanged = playerConfig.ReplaceMinionOrMountIdentity(persistentIdentity);
                playerConfig.TryGetMinionOrMountPaths(persistentIdentity, out var persistedPaths);

                if (identityChanged)
                {
                    TransientResources.Remove(ObjectKind.MinionOrMount);
                }

                _activeMinionOrMountIdentity = identity;
                _activeMinionOrMountAddress = address;

                var semiTransientResources = EnsureSemiTransientResourcesUnsafe(playerConfig);
                var nextPaths = persistedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pathsChanged = !semiTransientResources.TryGetValue(ObjectKind.MinionOrMount, out var currentPaths) ||
                                   !currentPaths.SetEquals(nextPaths);
                if (pathsChanged)
                {
                    semiTransientResources[ObjectKind.MinionOrMount] = nextPaths;
                    PublishSemiTransientSnapshotUnsafe();
                    notifyCapture = true;
                }

                if (identityChanged || addressChanged || configChanged || pathsChanged)
                {
                    Interlocked.Increment(ref _minionOrMountGeneration);
                }

                captureGeneration = Volatile.Read(ref _minionOrMountGeneration);
                notifyCapture |= identityChanged || addressChanged || configChanged;
            }
        }

        if (configChanged)
        {
            Logger.LogDebug(
                "Changed MinionOrMount transient identity to {kind}:{dataId}; resetting persisted paths for its native kind",
                identity.ObjectKind, identity.DataId);
            _configurationService.Save();
        }

        if (notifyCapture)
        {
            Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.MinionOrMount));
        }

        return new MinionOrMountCaptureStamp(address, identity, captureGeneration);
    }

    private void DeactivateMinionOrMountIdentity(nint address)
    {
        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                if (_activeMinionOrMountAddress == nint.Zero ||
                    (address != nint.Zero && _activeMinionOrMountAddress != address))
                {
                    return;
                }

                _activeMinionOrMountIdentity = null;
                _activeMinionOrMountAddress = nint.Zero;
                Interlocked.Increment(ref _minionOrMountGeneration);
                TransientResources.Remove(ObjectKind.MinionOrMount);

                var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
                if (semiTransientResources.Remove(ObjectKind.MinionOrMount, out _))
                {
                    PublishSemiTransientSnapshotUnsafe();
                }
            }
        }

        Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.MinionOrMount));
    }

    private void ClearRuntimeTransientState()
    {
        lock (_recordingStateLock)
        {
            Volatile.Write(ref _recordingSession, null);
            RecordTimeRemaining.Value = TimeSpan.Zero;
            _recording.Clear();
        }
        lock (_trackedAddressLock)
        {
            _playerRelatedAddresses.Clear();
            _ownedAddresses.Clear();
            PublishTrackedAddressSnapshotsUnsafe();
        }

        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                TransientResources.Clear();
                _activeMinionOrMountIdentity = null;
                _activeMinionOrMountAddress = nint.Zero;
                Interlocked.Increment(ref _minionOrMountGeneration);
                _semiTransientResources = null;
                Volatile.Write(ref _semiTransientResourcesSnapshot, new Dictionary<ObjectKind, IReadOnlySet<string>>());
                Volatile.Write(ref _lastClassJobId, uint.MaxValue);
            }
        }
    }

    public void RebuildSemiTransientResources()
    {
        lock (_semiTransientResourcesLock)
        {
            _semiTransientResources = null;
            Volatile.Write(ref _lastClassJobId, uint.MaxValue);
            if (_activeMinionOrMountIdentity is not null)
            {
                Interlocked.Increment(ref _minionOrMountGeneration);
            }
            PublishSemiTransientSnapshotUnsafe();
        }
    }

    public bool ClearAllTransientData(string characterKey)
    {
        if (!_configurationService.Current.TransientConfigs.TryGetValue(characterKey, out var targetConfig)
            || targetConfig is null)
        {
            return false;
        }

        var isCurrentCharacter = ReferenceEquals(TryGetPlayerConfig(), targetConfig);
        int removedEntries;
        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                removedEntries = targetConfig.ClearAllPaths();
                if (isCurrentCharacter)
                {
                    TransientResources.Clear();
                    RebuildSemiTransientResources();
                }
            }
        }

        Logger.LogInformation("Cleared {count} stored transient paths for {character} (current character: {current})",
            removedEntries, characterKey, isCurrentCharacter);
        _configurationService.Save();

        if (isCurrentCharacter)
        {
            foreach (var objectKind in Enum.GetValues<ObjectKind>())
            {
                Mediator.Publish(new TransientResourceChangedMessage(objectKind));
            }
        }

        return true;
    }

    private static List<string> AddSemiTransientResourcesUnsafe(
        Dictionary<ObjectKind, HashSet<string>> resourcesByKind,
        ObjectKind objectKind,
        IReadOnlyList<string> gamePaths)
    {
        if (gamePaths.Count == 0)
        {
            return [];
        }

        if (!resourcesByKind.TryGetValue(objectKind, out var resources))
        {
            resourcesByKind[objectKind] = resources = new(StringComparer.OrdinalIgnoreCase);
        }

        List<string> newlyAdded = [];
        foreach (var gamePath in gamePaths)
        {
            if (resources.Add(gamePath))
            {
                newlyAdded.Add(gamePath);
            }
        }

        return newlyAdded;
    }

    private bool TryGetCachedObjectAddress(ObjectKind objectKind, out nint address)
    {
        foreach (var kvp in Volatile.Read(ref _trackedResourceOwnersSnapshot))
        {
            if (kvp.Value.Source.ObjectKind != objectKind)
            {
                continue;
            }

            address = kvp.Key;
            return true;
        }

        address = nint.Zero;
        return false;
    }

    private void HandleOwnedObjectTracked(OwnedObjectTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
            return;

        if (!_actorObjectService.IsLocalOwnerEntity(msg.OwnerEntityId))
            return;

        if (!_actorObjectService.TryGetTrackedDescriptor(msg.Address, out var descriptor))
            return;

        if (descriptor.IsInGpose)
            return;

        var ownedKind = msg.OwnedKind;

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("ActorObject tracked: {kind} addr={address:X} name={name}", ownedKind, descriptor.Address, descriptor.Name);
        }

        lock (_trackedAddressLock)
        {
            _ownedAddresses[descriptor.Address] = ownedKind;
            PublishTrackedAddressSnapshotsUnsafe();
        }

        if (ownedKind == ObjectKind.MinionOrMount)
        {
            _ = TryActivateMinionOrMountIdentity(descriptor.Address);
        }

        if (ownedKind == ObjectKind.Player)
            return;

        lock (_ownedHandlerLock)
        {
            if (_ownedHandlers.ContainsKey(descriptor.Address))
                return;
        }

        _workTracker.TryRun(token => CreateOwnedHandlerAsync(descriptor, ownedKind, token), out _);
    }

    private void HandleOwnedObjectUntracked(OwnedObjectUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
            return;

        var removedKind = (ObjectKind?)null;
        lock (_trackedAddressLock)
        {
            if (_ownedAddresses.TryGetValue(msg.Address, out var objectKind) && objectKind == msg.OwnedKind)
            {
                removedKind = objectKind;
                _ownedAddresses.Remove(msg.Address);
                PublishTrackedAddressSnapshotsUnsafe();
            }
        }

        if (removedKind is { } kind)
        {
            CleanupAbsentObject(kind);
            if (kind == ObjectKind.MinionOrMount)
            {
                DeactivateMinionOrMountIdentity(msg.Address);
            }
        }

        GameObjectHandler? handler;
        lock (_ownedHandlerLock)
        {
            _ownedHandlers.Remove(msg.Address, out handler);
        }

        handler?.Dispose();
    }

    private async Task CreateOwnedHandlerAsync(ActorObjectService.ActorDescriptor descriptor, ObjectKind kind,
        CancellationToken cancellationToken)
    {
        GameObjectHandler? handler = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            handler = await _gameObjectHandlerFactory.CreateAsync(kind, () => descriptor.Address, true, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (handler.Address == IntPtr.Zero)
            {
                return;
            }

            lock (_ownedHandlerLock)
            {
                if (!IsCurrentOwnedDescriptor(descriptor, kind))
                {
                    Logger.LogDebug("ActorObject handler discarded (stale): addr={address:X}", descriptor.Address);
                    return;
                }

                if (!_ownedHandlers.TryAdd(descriptor.Address, handler))
                {
                    return;
                }

                handler = null;
            }

            Logger.LogDebug("ActorObject handler created: {kind} addr={address:X}", kind, descriptor.Address);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "Failed to create owned handler for {kind} at {address:X}", kind, descriptor.Address);
        }
        finally
        {
            handler?.Dispose();
        }
    }

    private bool IsCurrentOwnedDescriptor(ActorObjectService.ActorDescriptor expected, ObjectKind kind)
    {
        if (!_actorObjectService.TryGetTrackedDescriptor(expected.Address, out var current))
            return false;

        return current.ObjectIndex == expected.ObjectIndex
            && current.ObjectKind == expected.ObjectKind
            && current.OwnedKind == kind
            && current.OwnerEntityId == expected.OwnerEntityId;
    }

    private static string NormalizeGamePath(string path)
    {
        return string.IsNullOrEmpty(path) ? string.Empty : FileReplacement.NormalizeGamePath(path);
    }

    private static TransientConfig.MinionOrMountIdentity ToPersistentIdentity(
        ActorObjectService.MinionOrMountIdentity identity)
    {
        return new TransientConfig.MinionOrMountIdentity((byte)identity.ObjectKind, identity.DataId);
    }

    private void Manager_PenumbraResourceLoadEvent(PenumbraResourceLoadMessage msg)
    {
        // ignore files not belonging to anything player related
        var gameObjectAddress = msg.GameObject;
        var owners = Volatile.Read(ref _trackedResourceOwnersSnapshot);
        if (!TryGetCurrentResourceOwner(owners, gameObjectAddress, out var trackedOwner))
        {
            return;
        }
        var objectKind = trackedOwner.Source.ObjectKind;

        var gamePath = NormalizeGamePath(msg.GamePath);
        var filePath = msg.FilePath;

        // replace individual mtrl stuff
        if (filePath.StartsWith("|", StringComparison.OrdinalIgnoreCase))
        {
            filePath = filePath.Split("|")[2];
        }
        filePath = FileReplacement.NormalizeResolvedPath(filePath);

        // ignore files that are the same
        var replacedGamePath = gamePath;
        if (string.Equals(filePath, replacedGamePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        MinionOrMountCaptureStamp? captureStamp = null;
        if (objectKind == ObjectKind.MinionOrMount)
        {
            captureStamp = TryActivateMinionOrMountIdentity(gameObjectAddress);
            if (captureStamp is null)
            {
                return;
            }
        }

        if (objectKind == ObjectKind.Pet
            && TransientConfig.TransientPlayerConfig.IsHumanCommonEmotePapPath(replacedGamePath)
            && TryGetCachedObjectAddress(ObjectKind.Player, out var playerAddress))
        {
            Logger.LogDebug("Moved human common emote transient {path} from Pet to Player", replacedGamePath);
            objectKind = ObjectKind.Player;
            gameObjectAddress = playerAddress;
            if (!TryGetCurrentResourceOwner(owners, playerAddress, out trackedOwner))
            {
                return;
            }
        }

        // ^ all of the code above is just to sanitize the data

        var transientTracking = FileReplacementFormatPolicy.GetTransientTracking(objectKind, gamePath);
        if (transientTracking == FileReplacementFormatPolicy.TransientTracking.Unsupported)
        {
            return;
        }
        if (objectKind == ObjectKind.Pet
            && transientTracking == FileReplacementFormatPolicy.TransientTracking.StaticCaptureOnly
            && TransientConfig.TransientPlayerConfig.IsPetSnapshotResourcePath(replacedGamePath))
        {
            if (!IsCurrentPetSnapshotObservation(objectKind, replacedGamePath, gameObjectAddress,
                    _actorObjectService.LocalPetAddress))
            {
                return;
            }

            Mediator.Publish(new TransientResourceChangedMessage(ObjectKind.Pet));
            return;
        }

        var isManagedTransientType = transientTracking == FileReplacementFormatPolicy.TransientTracking.Managed;
        var isRecordingObservedType = IsTransientRecording
            && transientTracking == FileReplacementFormatPolicy.TransientTracking.RecordingOnly;

        if (!isManagedTransientType && !isRecordingObservedType)
        {
            PublishObservation();
            return;
        }

        var owner = trackedOwner.Handler;
        bool semiTransientContains;
        bool transientContains;
        bool isAdded = false;
        lock (_transientResourcesLock)
        {
            if (!trackedOwner.Source.IsCurrent || !IsCaptureCurrent(objectKind, captureStamp))
            {
                return;
            }

            semiTransientContains = HasSemiTransientResource(objectKind, replacedGamePath);
            var transientResources = GetOrCreateTransientResourceSetUnsafe(objectKind);
            transientContains = transientResources.Contains(replacedGamePath);
            if (!transientContains && !semiTransientContains && !IsTransientRecording)
            {
                isAdded = transientResources.Add(replacedGamePath);
            }
        }

        PublishObservation();

        var alreadyTransient = transientContains || semiTransientContains;
        if (!alreadyTransient && !IsTransientRecording && isAdded)
        {
            Logger.LogDebug("Adding {replacedGamePath} for {gameObject} ({filePath})", replacedGamePath, owner?.ToString() ?? gameObjectAddress.ToString("X"), filePath);
            Mediator.Publish(new TransientResourceChangedMessage(objectKind));
        }

        if (owner != null && IsTransientRecording)
        {
            _recording.Add(new TransientRecord(owner, replacedGamePath, filePath, alreadyTransient, captureStamp, trackedOwner.Source)
            {
                AddTransient = !alreadyTransient
            });
        }

        void PublishObservation()
        {
            if (trackedOwner.Source.IsCurrent)
            {
                trackedOwner.Source.PublishObservation(Mediator, new TrackedModResourceObservation(
                    ResourceObservationStamp.Observe(trackedOwner.Source), replacedGamePath, filePath, isManagedTransientType));
            }
        }
    }

    public void StartRecording(CancellationToken token)
    {
        lock (_recordingStateLock)
        {
            if (_workTracker.IsClosed || _recordingSession is not null)
                return;

            _recording.Clear();
            RecordTimeRemaining.Value = TimeSpan.FromSeconds(150);
            object session = new();
            Volatile.Write(ref _recordingSession, session);
            if (!_workTracker.TryRun(cancellation => RunRecordingAsync(session, cancellation), token, out _))
            {
                Volatile.Write(ref _recordingSession, null);
                RecordTimeRemaining.Value = TimeSpan.Zero;
            }
        }
    }

    private async Task RunRecordingAsync(object session, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                lock (_recordingStateLock)
                {
                    if (!ReferenceEquals(_recordingSession, session))
                        return;

                    RecordTimeRemaining.Value = RecordTimeRemaining.Value.Subtract(TimeSpan.FromSeconds(1));
                    if (RecordTimeRemaining.Value <= TimeSpan.Zero)
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            lock (_recordingStateLock)
            {
                if (ReferenceEquals(_recordingSession, session))
                {
                    Volatile.Write(ref _recordingSession, null);
                    RecordTimeRemaining.Value = TimeSpan.Zero;
                }
            }
        }
    }

    public async Task WaitForRecording(CancellationToken token)
    {
        while (IsTransientRecording)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        }
    }

    internal void SaveRecording()
    {
        var recordedTransients = _recording.TakeSnapshot();

        HashSet<ObjectKind> changedObjectKinds = [];
        lock (_transientResourcesLock)
        {
            foreach (var item in recordedTransients)
            {
                if (!item.AddTransient || item.AlreadyTransient) continue;
                if (!item.Source.IsCurrent || !IsCaptureCurrent(item.Owner.ObjectKind, item.CaptureStamp))
                {
                    Logger.LogDebug("Ignoring recorded transient for a {kind} that is no longer active: {gamePath}",
                        item.Owner.ObjectKind, item.GamePath);
                    continue;
                }

                var transient = GetOrCreateTransientResourceSetUnsafe(item.Owner.ObjectKind);

                Logger.LogTrace("Adding recorded: {gamePath} => {filePath}", item.GamePath, item.FilePath);

                if (transient.Add(item.GamePath))
                {
                    changedObjectKinds.Add(item.Owner.ObjectKind);
                }
            }
        }

        foreach (var objectKind in changedObjectKinds)
        {
            Mediator.Publish(new TransientResourceChangedMessage(objectKind));
        }
    }

    internal void SetRecordedTransientSelection(TransientRecord record, bool addTransient)
    {
        _recording.SetSelection(record, addTransient);
    }

    internal IReadOnlyList<TransientRecord> RecordedTransients => _recording.Snapshot;

    internal static bool IsCurrentPetSnapshotObservation(ObjectKind objectKind, string gamePath,
        nint observedAddress, nint currentPetAddress)
    {
        return objectKind == ObjectKind.Pet
               && observedAddress != nint.Zero
               && observedAddress == currentPetAddress
               && TransientConfig.TransientPlayerConfig.IsPetSnapshotResourcePath(gamePath);
    }

    public ValueProgress<TimeSpan> RecordTimeRemaining { get; } = new();

    internal sealed record TransientRecord(
        GameObjectHandler Owner,
        string GamePath,
        string FilePath,
        bool AlreadyTransient,
        MinionOrMountCaptureStamp? CaptureStamp,
        ResourceObservationSource Source)
    {
        public bool AddTransient { get; init; }

        public bool Equals(TransientRecord? other)
            => other is not null && Owner == other.Owner && string.Equals(GamePath, other.GamePath, StringComparison.Ordinal)
             && string.Equals(FilePath, other.FilePath, StringComparison.Ordinal) && AlreadyTransient == other.AlreadyTransient
             && CaptureStamp == other.CaptureStamp && ReferenceEquals(Source, other.Source);

        public override int GetHashCode()
            => HashCode.Combine(Owner, GamePath, FilePath, AlreadyTransient, CaptureStamp, Source);
    }

    private void PublishSemiTransientSnapshotUnsafe()
    {
        var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
        Volatile.Write(
            ref _semiTransientResourcesSnapshot,
            semiTransientResources.ToDictionary(
                static kvp => kvp.Key,
                static kvp => (IReadOnlySet<string>)new HashSet<string>(kvp.Value, StringComparer.OrdinalIgnoreCase)));
    }

    private Dictionary<ObjectKind, HashSet<string>> EnsureSemiTransientResourcesUnsafe(
        TransientConfig.TransientPlayerConfig? playerConfig = null)
    {
        if (_semiTransientResources != null)
        {
            return _semiTransientResources;
        }

        playerConfig ??= TryGetPlayerConfig();
        if (playerConfig is null)
        {
            return [];
        }

        return InitializeSemiTransientResourcesUnsafe(playerConfig, _dalamudUtil.ClassJobId);
    }

    private Dictionary<ObjectKind, HashSet<string>> InitializeSemiTransientResourcesUnsafe(
        TransientConfig.TransientPlayerConfig playerConfig, uint classJobId)
    {
        Dictionary<ObjectKind, HashSet<string>> resources = new();
        LoadClassJobPaths(resources, playerConfig, classJobId);
        if (_activeMinionOrMountIdentity is { } activeIdentity &&
            playerConfig.TryGetMinionOrMountPaths(ToPersistentIdentity(activeIdentity), out var minionOrMountPaths))
        {
            resources[ObjectKind.MinionOrMount] = new HashSet<string>(
                minionOrMountPaths, StringComparer.OrdinalIgnoreCase);
        }

        _semiTransientResources = resources;
        return resources;
    }

    private static void LoadClassJobPaths(Dictionary<ObjectKind, HashSet<string>> resources,
        TransientConfig.TransientPlayerConfig playerConfig, uint classJobId)
    {
        resources[ObjectKind.Player] = playerConfig.CapturePlayerPaths(classJobId);
        playerConfig.JobSpecificPetCache.TryGetValue(classJobId, out var petSpecificData);
        resources[ObjectKind.Pet] = new HashSet<string>(petSpecificData?.Snapshot ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private HashSet<string> GetOrCreateTransientResourceSetUnsafe(ObjectKind objectKind)
    {
        if (!TransientResources.TryGetValue(objectKind, out var transientResources))
        {
            transientResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            TransientResources[objectKind] = transientResources;
        }

        return transientResources;
    }

    private bool HasSemiTransientResource(ObjectKind objectKind, string path)
        => Volatile.Read(ref _semiTransientResourcesSnapshot).TryGetValue(objectKind, out var resources)
           && resources.Contains(path);

}
