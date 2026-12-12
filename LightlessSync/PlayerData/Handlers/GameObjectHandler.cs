using FFXIVClientStructs.FFXIV.Client.Game.Character;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer;
using FFXIVGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Handlers;

public sealed class GameObjectHandler : DisposableMediatorSubscriberBase, IHighPriorityMediatorSubscriber
{
    internal readonly record struct ObjectIdentity(
        nint Address,
        nint DrawObjectAddress,
        ulong GameObjectId,
        uint EntityId,
        ushort ObjectIndex,
        int Generation)
    {
        public bool IsPresent => Address != nint.Zero;

        public bool IsReadyForCapture(DrawCondition condition)
            => IsPresent && DrawObjectAddress != nint.Zero && condition == DrawCondition.None;

        public bool IsSameActor(ObjectIdentity other)
        {
            return Address == other.Address && GameObjectId == other.GameObjectId && EntityId == other.EntityId &&
                   ObjectIndex == other.ObjectIndex && Generation == other.Generation;
        }
    }

    private const int ActiveFrameworkCheckIntervalMs = 100;
    private const int ActiveFrameworkCheckDurationMs = 3000;
    private const int IdleFrameworkCheckIntervalMs = 1000;
    private const int EquipmentSlotCount = 10;
    private const int WeaponStateOffset = 0xA20;
    private const int WeaponStateSize = 6;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly Func<IntPtr> _getAddress;
    private readonly bool _isPlayerRelated;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly Lock _localStateLock = new();
    private HashSet<Guid>? _redrawOperations;
    private bool _frameworkUpdateSubscribed;
    private byte _classJob = 0;
    private int _generation;
    private uint _lastEntityId = uint.MaxValue;
    private Task? _delayedZoningTask;
    private volatile bool _haltProcessing;
    private bool _inCutscene;
    private long _activeFrameworkCheckUntilTick;
    private long _nextFrameworkCheckTick;
    private CancellationTokenSource _zoningCts = new();

    public GameObjectHandler(ILogger<GameObjectHandler> logger, PerformanceCollectorService performanceCollector,
        LightlessMediator mediator, DalamudUtilService dalamudUtil, ActorObjectService actorObjectService, ObjectKind objectKind, Func<IntPtr> getAddress, bool isPlayerRelated = false, bool initializeImmediately = true) : base(logger, mediator)
    {
        _performanceCollector = performanceCollector;
        ObjectKind = objectKind;
        _dalamudUtil = dalamudUtil;
        _actorObjectService = actorObjectService;
        _getAddress = () =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            return getAddress.Invoke();
        };
        _isPlayerRelated = isPlayerRelated;
        Name = string.Empty;

        if (_isPlayerRelated)
        {
            EnableFrameworkUpdates();
            Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => ZoneSwitchEnd());
            Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => ZoneSwitchStart());
            Mediator.Subscribe<CutsceneStartMessage>(this, _ => SetCutscene(true));
            Mediator.Subscribe<CutsceneEndMessage>(this, _ =>
            {
                SetCutscene(false);
                RequestImmediateFrameworkCheck();
                ZoneSwitchEnd();
            });
            Mediator.Subscribe<PenumbraStartRedrawMessage>(this, BeginRedraw);
            Mediator.Subscribe<PenumbraEndRedrawMessage>(this, EndRedraw);
            Mediator.Subscribe<PenumbraRedrawMessage>(this, msg =>
            {
                if (msg.Address != nint.Zero && msg.Address == Address && msg.ObjTblIdx == ObjectIndex)
                    Mediator.Publish(new CreateCacheForObjectMessage(this));
            });
            Mediator.Subscribe<OwnedObjectSlotChangedMessage>(this, msg =>
            {
                if (IsRelevantOwnedSlotChange(msg))
                    RequestImmediateFrameworkCheck();
            });
            Mediator.Subscribe<DrawObjectLinkedMessage>(this, msg =>
            {
                if (IsKnownAddress(msg.GameObject))
                    RequestImmediateFrameworkCheck();
            });
            Mediator.Subscribe<DrawObjectUnlinkedMessage>(this, msg =>
            {
                if (IsKnownAddress(msg.GameObject))
                    RequestImmediateFrameworkCheck();
            });
        }

        Mediator.Publish(new GameObjectHandlerCreatedMessage(this, _isPlayerRelated));

        if (initializeImmediately)
        {
            CheckAndUpdateObject();
        }
    }

    public enum DrawCondition
    {
        None,
        ObjectZero,
        DrawObjectZero,
        RenderFlags,
        ModelInSlotLoaded,
        ModelFilesInSlotLoaded
    }

    public IntPtr Address { get; private set; }
    public ulong GameObjectId { get; private set; } = ulong.MaxValue;
    public ushort ObjectIndex { get; private set; }
    public DrawCondition CurrentDrawCondition { get; set; } = DrawCondition.None;
    public bool IsPlayerRelated => _isPlayerRelated;
    public byte Gender { get; private set; }
    public string Name { get; private set; }
    public uint EntityId { get; private set; } = uint.MaxValue;
    public ObjectKind ObjectKind { get; }
    public byte RaceId { get; private set; }
    public byte TribeId { get; private set; }
    private byte[] CustomizeData { get; set; } = new byte[26];
    private IntPtr DrawObjectAddress { get; set; }
    private byte[] EquipSlotData { get; set; } = new byte[EquipmentSlotCount * Unsafe.SizeOf<EquipmentModelId>()];
    private ushort[] MainHandData { get; set; } = new ushort[3];
    private ushort[] OffHandData { get; set; } = new ushort[3];

    internal ObjectIdentity CaptureIdentity()
    {
        _dalamudUtil.EnsureIsOnFramework();
        return new ObjectIdentity(Address, DrawObjectAddress, GameObjectId, EntityId, ObjectIndex,
            Volatile.Read(ref _generation));
    }

    internal bool MatchesIdentity(ObjectIdentity identity)
    {
        _dalamudUtil.EnsureIsOnFramework();
        return identity == CaptureIdentity();
    }

    internal ObjectIdentity CaptureSnapshotIdentity()
    {
        Refresh();
        var identity = CaptureIdentity();
        EnsureSnapshotCurrent(identity, identity, CurrentDrawCondition);
        return identity;
    }

    internal void EnsureSnapshotCurrent(ObjectIdentity identity)
    {
        Refresh();
        EnsureSnapshotCurrent(identity, CaptureIdentity(), CurrentDrawCondition);
    }

    internal static void EnsureSnapshotCurrent(ObjectIdentity expected, ObjectIdentity current, DrawCondition drawCondition)
    {
        if (expected != current || !current.IsReadyForCapture(drawCondition))
            throw new InvalidOperationException("The character changed or is still loading. Please try again.");
    }

    public Dalamud.Game.ClientState.Objects.Types.IGameObject? GetGameObject()
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (Address == IntPtr.Zero || !TryReadLiveGameObject(Address, out _))
            return null;

        return _dalamudUtil.CreateGameObject(Address);
    }

    public void Invalidate()
    {
        Address = IntPtr.Zero;
        DrawObjectAddress = IntPtr.Zero;
        EntityId = uint.MaxValue;
        GameObjectId = ulong.MaxValue;
        ObjectIndex = 0;
        lock (_localStateLock)
        {
            _redrawOperations?.Clear();
            _inCutscene = false;
            _haltProcessing = false;
        }
    }

    private void SetCutscene(bool active)
    {
        lock (_localStateLock)
        {
            _inCutscene = active;
            _haltProcessing = active || _redrawOperations is { Count: > 0 };
        }
    }

    private void BeginRedraw(PenumbraStartRedrawMessage message)
    {
        lock (_localStateLock)
        {
            if (message.Address == nint.Zero || message.Address != Address)
                return;

            (_redrawOperations ??= []).Add(message.OperationId);
            _haltProcessing = true;
        }
    }

    private void EndRedraw(PenumbraEndRedrawMessage message)
    {
        lock (_localStateLock)
        {
            if (_redrawOperations is not { } operations || !operations.Remove(message.OperationId))
                return;

            _haltProcessing = _inCutscene || operations.Count != 0;
        }

        RequestImmediateFrameworkCheck();
    }

    public void Refresh()
    {
        _dalamudUtil.EnsureIsOnFramework();
        CheckAndUpdateObject();
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => _dalamudUtil.RunOnFrameworkThread(CheckAndUpdateObject, cancellationToken);

    public override string ToString()
    {
        var scope = _isPlayerRelated ? "Local" : "Other";
        return $"{scope}/{ObjectKind}:{Name} ({Address:X},{DrawObjectAddress:X})";
    }

    private void ApplyRuntimeState(ActorObjectService.ObjectRuntimeState runtimeState)
    {
        _dalamudUtil.EnsureIsOnFramework();
        if (runtimeState.Address == nint.Zero || runtimeState.Address != Address)
            return;

        ObjectIndex = runtimeState.ObjectIndex != 0 ? runtimeState.ObjectIndex : ObjectIndex;
        CurrentDrawCondition = MapDrawCondition(runtimeState.DrawCondition);
        if (runtimeState.DrawCondition == NativeObjectDrawCondition.DrawObjectZero)
        {
            DrawObjectAddress = IntPtr.Zero;
        }
    }

    private void CheckAndUpdateObject() => CheckAndUpdateObject(allowPublish: true);

    private unsafe void CheckAndUpdateObject(bool allowPublish)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.GameObjectUpdate);
        var prevAddr = Address;
        var prevDrawObj = DrawObjectAddress;

        var nextAddr = GetCurrentAddress();

        string? nameFromSnapshot = null;
        nint nextDrawObj = 0;
        uint nextEntityId;
        ushort nextObjectIndex = 0;

        if (TryReadLiveGameObject(nextAddr, out var goSnap))
        {
            nextDrawObj = (nint)goSnap.DrawObject;
            if (!PtrGuard.LooksLikePtr(nextDrawObj, _dalamudUtil.IsWine))
                nextDrawObj = 0;

            nextEntityId = goSnap.EntityId;
            nextObjectIndex = goSnap.ObjectIndex;

            fixed (byte* pName = goSnap.Name)
            {
                nameFromSnapshot = PtrGuard.Utf8Z(new ReadOnlySpan<byte>(pName, 64));
            }
        }
        else
        {
            nextAddr = 0;
            nextDrawObj = 0;
            nextEntityId = uint.MaxValue;
            nextObjectIndex = 0;
        }

        Address = nextAddr;
        DrawObjectAddress = nextDrawObj;
        EntityId = nextEntityId;
        ObjectIndex = nextObjectIndex;
        GameObjectId = Address != IntPtr.Zero && _actorObjectService.TryGetLiveActorId(Address, out var nextGameObjectId)
            ? nextGameObjectId
            : NativeGameObjectUtils.InvalidGameObjectId;

        bool nameChange = false;
        if (!string.IsNullOrEmpty(nameFromSnapshot) &&
            !string.Equals(nameFromSnapshot, Name, StringComparison.Ordinal))
        {
            Name = nameFromSnapshot;
            nameChange = true;
        }

        if (!_isPlayerRelated)
        {
            UpdatePassiveTrackedState();
            return;
        }

        CurrentDrawCondition = Address != 0
            ? MapDrawCondition(NativeGameObjectUtils.GetDrawCondition((FFXIVGameObject*)Address, _dalamudUtil.IsWine))
            : DrawCondition.ObjectZero;

        if (_haltProcessing || !allowPublish) return;

        bool addrDiff = Address != prevAddr;

        bool entityIdDiff = EntityId != _lastEntityId;
        if (addrDiff || entityIdDiff)
        {
            _lastEntityId = EntityId;

            Array.Clear(EquipSlotData);
            Array.Clear(CustomizeData);
            Array.Clear(MainHandData);
            Array.Clear(OffHandData);
            _classJob = 0;

            Interlocked.Increment(ref _generation);

            if (_isPlayerRelated)
                Mediator.Publish(new ClearCacheForObjectMessage(this));
        }

        bool drawObjDiff = DrawObjectAddress != prevDrawObj;
        if (ObjectKind != ObjectKind.Player)
        {
            if (Address != 0 && (addrDiff || entityIdDiff || drawObjDiff || nameChange))
            {
                Mediator.Publish(new CreateCacheForObjectMessage(this));
            }

            return;
        }

        if (Address != 0 && TryGetLiveCharacterPointer(out var chara))
        {
            bool equipDiff = false;
            bool customizeDiff = false;

            var classJob = chara->CharacterData.ClassJob;
            if (classJob != _classJob)
            {
                _classJob = classJob;
                Mediator.Publish(new ClassJobChangedMessage(this));
            }

            var equipSpan = MemoryMarshal.AsBytes(
                MemoryMarshal.CreateReadOnlySpan(
                    ref chara->DrawData.EquipmentModelIds[0], EquipmentSlotCount));

            equipDiff = CompareAndUpdateEquipByteData(equipSpan);

            ref var mh = ref chara->DrawData.Weapon(WeaponSlot.MainHand);
            ref var oh = ref chara->DrawData.Weapon(WeaponSlot.OffHand);

            equipDiff |= CompareAndUpdateWeaponData((nint)mh.DrawObject, MainHandData);
            equipDiff |= CompareAndUpdateWeaponData((nint)oh.DrawObject, OffHandData);

            Span<byte> cust = stackalloc byte[26];
            for (int i = 0; i < 26; i++)
                cust[i] = chara->DrawData.CustomizeData.Data[i];

            customizeDiff = CompareAndUpdateCustomizeData(cust);

            if (_isPlayerRelated && ObjectKind == ObjectKind.Player)
            {
                var gender = chara->DrawData.CustomizeData.Sex;
                var raceId = chara->DrawData.CustomizeData.Race;
                var tribeId = chara->DrawData.CustomizeData.Tribe;

                if (gender != Gender || raceId != RaceId || tribeId != TribeId)
                {
                    Mediator.Publish(new CensusUpdateMessage(gender, raceId, tribeId));
                    Gender = gender;
                    RaceId = raceId;
                    TribeId = tribeId;
                }
            }
            if ((addrDiff || drawObjDiff || equipDiff || customizeDiff || nameChange) && _isPlayerRelated)
            {
                Mediator.Publish(new CreateCacheForObjectMessage(this));
            }
        }
        else if (addrDiff || drawObjDiff)
        {
            CurrentDrawCondition = DrawCondition.DrawObjectZero;

            if (_isPlayerRelated && ObjectKind != ObjectKind.Player)
                Mediator.Publish(new ClearCacheForObjectMessage(this));
        }
    }

    private unsafe void UpdatePassiveTrackedState()
    {
        if (Address == IntPtr.Zero)
        {
            DrawObjectAddress = IntPtr.Zero;
            GameObjectId = NativeGameObjectUtils.InvalidGameObjectId;
            EntityId = uint.MaxValue;
            ObjectIndex = 0;
            CurrentDrawCondition = DrawCondition.ObjectZero;
            return;
        }

        if (_actorObjectService.TryGetTrackedDescriptor(Address, out var descriptor))
        {
            ObjectIndex = descriptor.ObjectIndex;
            if (!string.IsNullOrWhiteSpace(descriptor.Name))
            {
                Name = descriptor.Name;
            }
        }

        if (TryReadLiveGameObject(Address, out var goSnap))
        {
            var drawObjectAddress = (nint)goSnap.DrawObject;
            DrawObjectAddress = PtrGuard.LooksLikePtr(drawObjectAddress, _dalamudUtil.IsWine)
                ? drawObjectAddress
                : IntPtr.Zero;
            EntityId = goSnap.EntityId;
            GameObjectId = _actorObjectService.TryGetLiveActorId(Address, out var nextGameObjectId)
                ? nextGameObjectId
                : NativeGameObjectUtils.InvalidGameObjectId;
        }
        else
        {
            DrawObjectAddress = IntPtr.Zero;
            EntityId = uint.MaxValue;
            GameObjectId = NativeGameObjectUtils.InvalidGameObjectId;
        }

        if (_actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(Address, out var runtimeState))
        {
            ApplyRuntimeState(runtimeState);
        }
        else
        {
            CurrentDrawCondition = DrawCondition.ObjectZero;
            DrawObjectAddress = IntPtr.Zero;
        }

    }

    private unsafe bool TryReadLiveGameObject(nint address, out FFXIVGameObject snapshot)
        => _actorObjectService.TryReadLiveActor(address, out snapshot);

    private unsafe bool TryGetLiveCharacterPointer(out Character* character)
    {
        character = null;
        if (!_actorObjectService.TryGetLiveActor(Address, out var gameObject)
            || !gameObject->IsCharacter())
            return false;

        character = (Character*)gameObject;
        return true;
    }

    private static DrawCondition MapDrawCondition(NativeObjectDrawCondition drawCondition)
        => drawCondition switch
        {
            NativeObjectDrawCondition.None => DrawCondition.None,
            NativeObjectDrawCondition.ObjectZero => DrawCondition.ObjectZero,
            NativeObjectDrawCondition.DrawObjectZero => DrawCondition.DrawObjectZero,
            NativeObjectDrawCondition.RenderFlags => DrawCondition.RenderFlags,
            NativeObjectDrawCondition.ModelInSlotLoaded => DrawCondition.ModelInSlotLoaded,
            NativeObjectDrawCondition.ModelFilesInSlotLoaded => DrawCondition.ModelFilesInSlotLoaded,
            _ => DrawCondition.None,
        };

    private bool CompareAndUpdateCustomizeData(ReadOnlySpan<byte> customizeData)
    {
        bool hasChanges = false;
        int len = Math.Min(customizeData.Length, CustomizeData.Length);

        for (int i = 0; i < len; i++)
        {
            byte data = customizeData[i];
            if (CustomizeData[i] != data)
            {
                CustomizeData[i] = data;
                hasChanges = true;
            }
        }

        return hasChanges;
    }

    private bool CompareAndUpdateEquipByteData(ReadOnlySpan<byte> equipSlotData)
    {
        bool hasChanges = false;
        int len = Math.Min(equipSlotData.Length, EquipSlotData.Length);

        for (int i = 0; i < len; i++)
        {
            byte data = equipSlotData[i];
            if (EquipSlotData[i] != data)
            {
                EquipSlotData[i] = data;
                hasChanges = true;
            }
        }
        return hasChanges;
    }

    private bool CompareAndUpdateWeaponData(nint drawObjectAddress, ushort[] buf3)
    {
        Span<byte> weaponState = stackalloc byte[WeaponStateSize];
        if (!PtrGuard.TryReadBytes(drawObjectAddress + WeaponStateOffset, _dalamudUtil.IsWine, weaponState))
            return false;

        var modelSetId = MemoryMarshal.Read<ushort>(weaponState);
        var secondaryId = MemoryMarshal.Read<ushort>(weaponState[2..]);
        var variant = MemoryMarshal.Read<ushort>(weaponState[4..]);
        bool changed = false;

        if (buf3[0] != modelSetId) { buf3[0] = modelSetId; changed = true; }
        if (buf3[1] != variant) { buf3[1] = variant; changed = true; }
        if (buf3[2] != secondaryId) { buf3[2] = secondaryId; changed = true; }

        return changed;
    }

    private void FrameworkUpdate()
    {
        try
        {
            PublishClassJobChangedIfNeeded();

            var now = Environment.TickCount64;
            if (now < Volatile.Read(ref _nextFrameworkCheckTick))
            {
                return;
            }

            var interval = now <= Volatile.Read(ref _activeFrameworkCheckUntilTick)
                ? ActiveFrameworkCheckIntervalMs
                : IdleFrameworkCheckIntervalMs;
            Volatile.Write(ref _nextFrameworkCheckTick, now + interval);

            var zoningDelayActive = !(_delayedZoningTask?.IsCompleted ?? true);
            _performanceCollector.LogPerformance(this, $"CheckAndUpdateObject>{(_isPlayerRelated ? "Local" : "Other")}+{ObjectKind}/{(string.IsNullOrEmpty(Name) ? "Unk" : Name)}", () => CheckAndUpdateObject(allowPublish: !zoningDelayActive));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during FrameworkUpdate of {this}", this);
        }
    }

    private IntPtr GetCurrentAddress()
    {
        if (_isPlayerRelated)
        {
            var trackedAddress = GetTrackedLocalAddress();
            if (trackedAddress != nint.Zero)
                return trackedAddress;
        }

        return _getAddress();
    }

    private nint GetTrackedLocalAddress()
        => ObjectKind switch
        {
            ObjectKind.Player => _actorObjectService.LocalPlayerAddress,
            ObjectKind.Pet => _actorObjectService.LocalPetAddress,
            ObjectKind.MinionOrMount => _actorObjectService.LocalMinionOrMountAddress,
            ObjectKind.Companion => _actorObjectService.LocalCompanionAddress,
            ObjectKind.FashionAccessory => _actorObjectService.LocalFashionAccessoryAddress,
            _ => nint.Zero,
        };

    private bool IsKnownAddress(nint address)
    {
        if (address == nint.Zero)
            return false;

        return address == Address || address == GetTrackedLocalAddress();
    }

    private bool IsRelevantOwnedSlotChange(OwnedObjectSlotChangedMessage msg)
    {
        if (msg.OwnedKind != ObjectKind)
            return false;

        var trackedAddress = GetTrackedLocalAddress();
        return msg.PreviousAddress == Address
            || msg.CurrentAddress == Address
            || (trackedAddress != nint.Zero && msg.CurrentAddress == trackedAddress);
    }

    private void RequestImmediateFrameworkCheck()
    {
        var now = Environment.TickCount64;
        Volatile.Write(ref _nextFrameworkCheckTick, 0);

        var activeUntil = now + ActiveFrameworkCheckDurationMs;
        if (activeUntil > Volatile.Read(ref _activeFrameworkCheckUntilTick))
        {
            Volatile.Write(ref _activeFrameworkCheckUntilTick, activeUntil);
        }
    }

    private void PublishClassJobChangedIfNeeded()
    {
        if (!_isPlayerRelated || ObjectKind != ObjectKind.Player || Address == IntPtr.Zero || _haltProcessing)
            return;

        var classJob = (byte)Math.Min(byte.MaxValue, _dalamudUtil.ClassJobId);
        if (classJob == _classJob)
            return;

        _classJob = classJob;
        Mediator.Publish(new ClassJobChangedMessage(this));
        RequestImmediateFrameworkCheck();
    }

    private void EnableFrameworkUpdates()
    {
        lock (_localStateLock)
        {
            if (_frameworkUpdateSubscribed)
            {
                return;
            }

            Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => FrameworkUpdate());
            _frameworkUpdateSubscribed = true;
        }
    }

    private void ZoneSwitchEnd()
    {
        if (!_isPlayerRelated) return;

        try
        {
            _zoningCts?.CancelAfter(2500);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Zoning CTS cancel issue");
        }

        RequestImmediateFrameworkCheck();
    }

    private void ZoneSwitchStart()
    {
        if (!_isPlayerRelated) return;

        _zoningCts.CancelDispose();
        var zoningCancellation = new CancellationTokenSource();
        var zoningToken = zoningCancellation.Token;
        _zoningCts = zoningCancellation;
        _delayedZoningTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(120), zoningToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (zoningToken.IsCancellationRequested)
            {
            }
            finally
            {
                zoningCancellation.Dispose();
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _zoningCts.CancelDispose();
            Mediator.Publish(new GameObjectHandlerDestroyedMessage(this, _isPlayerRelated));
        }

        base.Dispose(disposing);
    }
}