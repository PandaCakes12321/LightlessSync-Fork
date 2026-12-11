using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using Penumbra.Api.Wrappers;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerPenumbra : IpcServiceBase
{
    private static readonly IpcServiceDescriptor PenumbraDescriptor = new("Penumbra", "Penumbra", new Version(1, 7, 2, 0));

    private readonly PenumbraCollections _collections;
    private readonly PenumbraResource _resources;
    private readonly PenumbraRedraw _redraw;
    private readonly PenumbraRuntimeLifetime _runtimeLifetime;
    private readonly Stack<IDisposable> _eventSubscriptions = [];

    private readonly DalamudUtilService _dalamudUtil;
    private readonly IDalamudPluginInterface _pluginInterface;
    private CollectionManagerWrapper? _collectionManager;
    private PenumbraRuntimeSession? _collectionEventSession;
    private int _collectionReconnectRequested;
    private readonly GetEnabledState _penumbraEnabled;
    private readonly GetModDirectory _penumbraGetModDirectory;
    private readonly GetModList _penumbraGetModList;
    private readonly OpenMainWindow _penumbraOpenMainWindow;

    private volatile bool _runtimeDisposed;
    private readonly Lock _directoryChanges = new();
    private long _directoryRevision;
    private string? _invalidModDirectory;

    internal IpcCallerPenumbra(
        ILogger<IpcCallerPenumbra> logger,
        IDalamudPluginInterface pluginInterface,
        DalamudUtilService dalamudUtil, LightlessMediator mediator, RedrawManager redrawManager) : base(logger, mediator,
        pluginInterface, PenumbraDescriptor)
    {
        _dalamudUtil = dalamudUtil;
        _pluginInterface = pluginInterface;
        _runtimeLifetime = new PenumbraRuntimeLifetime(() => State == IpcConnectionState.Available);
        _penumbraEnabled = new GetEnabledState(pluginInterface);
        _penumbraGetModDirectory = new GetModDirectory(pluginInterface);
        _penumbraGetModList = new GetModList(pluginInterface);
        _penumbraOpenMainWindow = new OpenMainWindow(pluginInterface);

        try
        {
            _eventSubscriptions.Push(Initialized.Subscriber(pluginInterface, HandlePenumbraInitialized));
            _eventSubscriptions.Push(Disposed.Subscriber(pluginInterface, HandlePenumbraDisposed));
            _eventSubscriptions.Push(EnabledChange.Subscriber(pluginInterface, HandlePenumbraEnabledChanged));
            _eventSubscriptions.Push(ModDirectoryChanged.Subscriber(pluginInterface, HandlePenumbraModDirectoryChanged));
            _eventSubscriptions.Push(ModSettingChanged.Subscriber(pluginInterface, HandlePenumbraModSettingChanged));
            _collections = RegisterInterop(new PenumbraCollections(this, pluginInterface, dalamudUtil));
            _resources = RegisterInterop(new PenumbraResource(this, pluginInterface, dalamudUtil, mediator));
            _redraw = RegisterInterop(new PenumbraRedraw(this, pluginInterface, dalamudUtil, mediator, redrawManager));
            RegisterInterop(new PenumbraTexture(logger, this, pluginInterface, dalamudUtil, mediator, _redraw));

            SubscribeMediatorEvents();
            CheckAPI();
        }
        catch (Exception constructionFailure)
        {
            try
            {
                Dispose();
            }
            catch (Exception disposalFailure)
            {
                throw new AggregateException(constructionFailure, disposalFailure);
            }

            throw;
        }
    }

    public string? ModDirectory
    {
        get;
        private set
        {
            if (string.Equals(field, value, StringComparison.Ordinal))
            {
                return;
            }

            field = value;
            Mediator.Publish(new PenumbraDirectoryChangedMessage(field));
        }
    }

    internal bool IsTemporaryCollectionCurrent(PenumbraTemporaryCollectionHandle handle)
    {
        return handle.IsCurrent(_runtimeLifetime);
    }

    public Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        return _collections.CreateTemporaryCollectionAsync(logger, uid);
    }

    internal Task<PenumbraRuntimeResult<PenumbraTemporaryCollectionHandle>> CreateTemporaryCollectionForCurrentRuntimeAsync(
        ILogger logger, string uid)
    {
        return _dalamudUtil.RunOnFrameworkThread(() => _runtimeLifetime.Execute(session =>
            new PenumbraTemporaryCollectionHandle(_collections.CreateTemporaryCollectionOnFrameworkThread(logger, uid),
                session)));
    }

    public Task<PenumbraApiEc?> RemoveTemporaryCollectionAsync(
        ILogger logger,
        Guid applicationId, Guid collectionId, CancellationToken cancellationToken = default)
    {
        return _collections.RemoveTemporaryCollectionAsync(logger, applicationId, collectionId, cancellationToken);
    }

    internal Task<PenumbraRuntimeResult<PenumbraApiEc?>> RemoveTemporaryCollectionForHandleAsync(ILogger logger,
        PenumbraTemporaryCollectionHandle handle, Guid applicationId)
    {
        return _dalamudUtil.RunOnFrameworkThread(() => handle.Execute(_runtimeLifetime,
            () => _collections.RemoveTemporaryCollectionOnFrameworkThread(logger, applicationId, handle.CollectionId)));
    }

    public async Task<bool> ApplyTemporaryCollectionStateAsync(
        ILogger logger,
        Guid applicationId, PenumbraTemporaryCollectionState state, CancellationToken cancellationToken,
        Func<bool>? isTargetCurrent = null)
    {
        if (_runtimeLifetime.Current is not { } session)
            return false;
        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isTargetCurrent != null && !isTargetCurrent())
                return false;
            var result = _runtimeLifetime.Execute(session,
                _ => _collections.ReconcileTemporaryCollectionStateOnFrameworkThread(logger, applicationId, state).Succeeded);
            return result.Completed && result.Value;
        }, cancellationToken).ConfigureAwait(false);
    }

    internal PenumbraRuntimeResult<PenumbraTemporaryCollectionApplyResult>
        ReconcileTemporaryCollectionStateForHandleOnFrameworkThread(ILogger logger, PenumbraTemporaryCollectionHandle handle,
            Guid applicationId, PenumbraTemporaryCollectionState state)
    {
        if (state.CollectionId != handle.CollectionId)
        {
            throw new InvalidOperationException("The temporary collection state does not belong to its Penumbra handle.");
        }

        return handle.Execute(_runtimeLifetime,
            () => _collections.ReconcileTemporaryCollectionStateOnFrameworkThread(logger, applicationId, state));
    }

    public Task<( bool ObjectValid, bool IndividualSet, Guid CollectionId, string CollectionName )?>
        GetCollectionForObjectAsync(int objectIndex)
    {
        return _collections.GetCollectionForObjectAsync(objectIndex);
    }

    internal bool? IsCollectionAssignedOnFrameworkThread(PenumbraTemporaryCollectionHandle handle, int objectIndex)
    {
        _dalamudUtil.EnsureIsOnFramework();
        var result = handle.Execute(_runtimeLifetime,
            () => _collections.IsAssignedOnFrameworkThread(handle.CollectionId, objectIndex));
        return result.Completed ? result.Value : null;
    }

    public Task<Dictionary<string, HashSet<string>>?> GetCharacterData(GameObjectHandler handler)
    {
        return _resources.GetCharacterDataAsync(handler);
    }

    public Task<Dictionary<string, HashSet<string>>?> GetGameObjectResourcePathsAsync(ushort objectIndex)
    {
        return _resources.GetGameObjectResourcePathsAsync(objectIndex);
    }

    internal string GetPlayerMetaManipulationsForCapture()
    {
        return _resources.GetPlayerMetaManipulationsForCapture();
    }

    internal Task<PenumbraCharacterSnapshot> GetCharacterSnapshotAsync(GameObjectHandler handler,
        GameObjectHandler.ObjectIdentity identity, CancellationToken token)
    {
        return _resources.GetCharacterSnapshotAsync(handler, identity, token);
    }

    public Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forward, string[] reverse)
    {
        return _resources.ResolvePathsAsync(forward, reverse);
    }

    public Task RedrawAsync(ILogger logger, GameObjectHandler handler, CancellationToken token)
    {
        return _redraw.RedrawAsync(logger, handler, token);
    }

    internal Task<bool> RunApplicationBoundRedrawOperationAsync(
        ILogger logger,
        GameObjectHandler handler, Func<ICharacter, bool> operation, CancellationToken token)
    {
        return _redraw.RunApplicationBoundRedrawOperationAsync(logger, handler, operation, token);
    }

    /// <summary>
    /// Calls Penumbra's index-based redraw IPC on the framework thread.
    /// True means the IPC call returned; the redraw itself may still be queued.
    /// The caller must validate the object before calling.
    /// </summary>
    public bool TryRequestImmediateRedraw(int objectIndex, RedrawType redrawType)
    {
        return _redraw.TryRequestImmediateRedraw(objectIndex, redrawType);
    }

    public Task<bool> TryRequestImmediateRedrawAsync(int objectIndex, RedrawType redrawType, CancellationToken token)
    {
        return _redraw.TryRequestImmediateRedrawAsync(objectIndex, redrawType, token);
    }

    public async Task<string?> GetModDisplayNameAsync(string modFolderName)
    {
        if (!APIAvailable || string.IsNullOrEmpty(modFolderName))
        {
            return null;
        }

        try
        {
            var modList = await _dalamudUtil.RunOnFrameworkThread(() => _penumbraGetModList.Invoke()).ConfigureAwait(false);
            foreach (var (directory, name) in modList)
            {
                if (string.Equals(directory, modFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resolve Penumbra mod name for folder {folder}", modFolderName);
            return null;
        }
    }

    public void OpenModPage(string modFolderName, string modName = "")
    {
        if (!APIAvailable || string.IsNullOrEmpty(modFolderName))
        {
            return;
        }

        try
        {
            var result = _penumbraOpenMainWindow.Invoke(TabType.Mods, modFolderName, modName);
            if (result != PenumbraApiEc.Success)
            {
                Logger.LogDebug("OpenMainWindow Penumbra for mod {folder} returned {result}", modFolderName, result);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to open Penumbra mod page for {folder}", modFolderName);
        }
    }

    public void CheckModDirectory()
    {
        if (!APIAvailable)
            return;

        var revision = Interlocked.Increment(ref _directoryRevision);
        string? path = null;
        try
        {
            path = NormalizeModDirectory(_penumbraGetModDirectory.Invoke());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resolve Penumbra mod directory");
        }

        lock (_directoryChanges)
        {
            if (revision != Volatile.Read(ref _directoryRevision) || !APIAvailable)
                return;

            if (path is not null && !string.Equals(path, _invalidModDirectory, StringComparison.Ordinal))
                _invalidModDirectory = path.Length == 0 ? string.Empty : null;
            ModDirectory = path is not null && _invalidModDirectory is not null ? string.Empty : path;
            ReconcileAvailabilityAlert();
        }
    }

    public override void CheckPluginState()
    {
        var wasAvailable = APIAvailable;
        base.CheckPluginState();
        if (wasAvailable && ModDirectory is null && APIAvailable)
            CheckModDirectory();
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
        {
            if (_runtimeDisposed)
            {
                return IpcConnectionState.NotReady;
            }

            return _penumbraEnabled.Invoke() ? IpcConnectionState.Available : IpcConnectionState.ModsDisabled;
        });
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);

        if (current == IpcConnectionState.Available)
        {
            _runtimeLifetime.ObserveAvailable();
            if (ConnectCollectionEvents())
                CheckModDirectory();
            else
                SetConnectionState(IpcConnectionState.Error);
            return;
        }

        DisconnectCollectionEvents();
        ClearModDirectory();
        _redraw.CancelPendingRedraws();
        ReconcileAvailabilityAlert();
    }

    private void SubscribeMediatorEvents()
    {
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ =>
        {
            if (Interlocked.Exchange(ref _collectionReconnectRequested, 0) != 0 &&
                State == IpcConnectionState.Available && !ConnectCollectionEvents())
                SetConnectionState(IpcConnectionState.Error);
            if (_collections.Changes.TakePending() is { } session)
                Mediator.Publish(new PenumbraCollectionsChangedMessage(session));
        });
        Mediator.Subscribe<PenumbraRedrawCharacterMessage>(this, msg =>
        {
            _redraw.TryRequestImmediateRedraw(msg.Character.ObjectIndex, RedrawType.AfterGPose);
        });

        Mediator.Subscribe<DalamudLoginMessage>(this, _ => ReconcileAvailabilityAlert());
    }

    private void HandlePenumbraInitialized()
    {
        _runtimeLifetime.Initialize(session =>
        {
            InvalidateConnection();
            _runtimeDisposed = false;
            CheckAPI();
            _redraw.TryRequestImmediateRedraw(0, RedrawType.Redraw);
            Mediator.Publish(new PenumbraInitializedMessage(session));
        });
    }

    private void HandlePenumbraDisposed()
    {
        _runtimeLifetime.Invalidate(session =>
        {
            _runtimeDisposed = true;
            _redraw.CancelPendingRedraws();
            ClearModDirectory();
            SetConnectionState(IpcConnectionState.NotReady);
            if (session is not null)
            {
                Mediator.Publish(new PenumbraDisposedMessage(session));
            }
        });
    }

    private void HandlePenumbraEnabledChanged(bool enabled)
    {
        if (enabled)
        {
            CheckAPI();
            return;
        }

        SetConnectionState(IpcConnectionState.ModsDisabled);
    }

    private void HandlePenumbraModDirectoryChanged(string path, bool valid)
    {
        var directory = NormalizeModDirectory(path);
        lock (_directoryChanges)
        {
            Interlocked.Increment(ref _directoryRevision);
            _invalidModDirectory = valid ? null : directory;
            ModDirectory = valid ? directory : string.Empty;
            ReconcileAvailabilityAlert();
        }
    }

    private void ClearModDirectory()
    {
        lock (_directoryChanges)
        {
            Interlocked.Increment(ref _directoryRevision);
            if (_runtimeDisposed)
                _invalidModDirectory = null;
            ModDirectory = null;
        }
    }

    private void ReconcileAvailabilityAlert()
    {
        const string key = NotificationAlertIds.PenumbraUnavailable;
        switch (State)
        {
            case IpcConnectionState.VersionMismatch:
                Mediator.Publish(NotificationAlerts.Active(key, "Incompatible Penumbra version",
                    $"Lightless requires Penumbra {Descriptor.MinimumVersion} or later and a version compatible with Dalamud. Check /xlplugins for updates.", NotificationType.Error));
                break;
            case IpcConnectionState.ModsDisabled:
                Mediator.Publish(NotificationAlerts.Active(key, "Penumbra mods disabled",
                    "Enable mods in Penumbra to use Lightless.", NotificationType.Error));
                break;
            case IpcConnectionState.Available when _invalidModDirectory is not null:
                Mediator.Publish(NotificationAlerts.Active(key, "Penumbra not configured",
                    "Lightless cannot find Penumbra's mod directory. Configure a valid mod directory in Penumbra to continue using Lightless.",
                    NotificationType.Error));
                break;
            default:
                Mediator.Publish(NotificationAlerts.Resolved(key));
                break;
        }
    }

    private void HandlePenumbraModSettingChanged(ModSettingChange change, Guid collectionId, string _, bool inherited)
    {
        if (change != ModSettingChange.TemporaryMod || collectionId == Guid.Empty || inherited ||
            !_dalamudUtil.IsOnFrameworkThread || RequiresLocalCaptureForModSettingChange(change, collectionId,
                inherited, true, _runtimeLifetime, TemporaryModAffectsLocalCaptureOnFrameworkThread))
        {
            Mediator.Publish(new PenumbraModSettingChangedMessage(change));
        }

        if (change == ModSettingChange.EnableState)
        {
            CheckAPI();
        }
    }

    private bool TemporaryModAffectsLocalCaptureOnFrameworkThread(Guid collectionId)
    {
        return _collections.TemporaryModAffectsLocalCaptureOnFrameworkThread(collectionId,
            index => GetObjectCollectionForLocalCapture(index, _collectionManager, _collectionEventSession, _runtimeLifetime));
    }

    internal static Guid? GetObjectCollectionForLocalCapture(int objectIndex, CollectionManagerWrapper? manager,
        PenumbraRuntimeSession? managerSession, PenumbraRuntimeLifetime lifetime)
    {
        if (manager is not { HasAdapter: true } || managerSession is null || !lifetime.IsCurrent(managerSession))
            return null;

        var collection = manager.ObjectCollectionId(objectIndex);
        return manager.HasAdapter && lifetime.IsCurrent(managerSession) ? collection.Identifier : null;
    }

    internal static bool RequiresLocalCaptureForModSettingChange(ModSettingChange change, Guid collectionId,
        bool inherited, bool isFrameworkThread, PenumbraRuntimeLifetime lifetime, Func<Guid, bool> affectsLocalCapture)
    {
        if (change != ModSettingChange.TemporaryMod || collectionId == Guid.Empty || inherited || !isFrameworkThread ||
            lifetime.Current is not { } session)
        {
            return true;
        }

        try
        {
            var result = lifetime.Execute(session, _ => affectsLocalCapture(collectionId));
            return !result.Completed || result.Value || !lifetime.Execute(session, _ => true).Completed;
        }
        catch (Exception)
        {
            return true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisconnectCollectionEvents();
            _runtimeLifetime.Dispose();
            while (_eventSubscriptions.TryPop(out var subscription))
            {
                subscription.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private bool ConnectCollectionEvents()
    {
        if (_runtimeLifetime.Current is not { } session)
            return false;
        if (ReferenceEquals(_collectionEventSession, session) && _collectionManager is { HasAdapter: true })
            return true;

        DisconnectCollectionEvents();
        var manager = new CollectionManagerWrapper();
        try
        {
            if (!manager.Reconnect(_pluginInterface, requiredMajorVersion: 1))
            {
                manager.Dispose();
                Logger.LogWarning("Penumbra collection notifications are unavailable");
                return false;
            }

            manager.CollectionChanged += (in CollectionChangedArguments change) => _collections.Changes.Observe(session, change);
            manager.Disposed += () =>
            {
                if (ReferenceEquals(_collectionManager, manager))
                    Interlocked.Exchange(ref _collectionReconnectRequested, 1);
            };
            _collections.Changes.Reset(session);
            _collections.Changes.RequestCheck(session);
            _collectionEventSession = session;
            _collectionManager = manager;
            return true;
        }
        catch (Exception exception)
        {
            manager.Dispose();
            Logger.LogWarning(exception, "Failed to subscribe to Penumbra collection notifications");
            return false;
        }
    }

    private void DisconnectCollectionEvents()
    {
        _collections?.Changes.Reset(null);
        Interlocked.Exchange(ref _collectionReconnectRequested, 0);
        _collectionEventSession = null;
        var manager = _collectionManager;
        _collectionManager = null;
        manager?.Dispose();
    }

    private static string NormalizeModDirectory(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? string.Empty : path.ToLowerInvariant();
    }
}
