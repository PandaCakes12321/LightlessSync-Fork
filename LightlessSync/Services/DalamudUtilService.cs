using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Lumina.Excel.Sheets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using BattleNpcSubKind = FFXIVClientStructs.FFXIV.Client.Game.Object.BattleNpcSubKind;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;
using LightlessWorld = LightlessSync.API.Data.Enum.World;
using Map = Lumina.Excel.Sheets.Map;

namespace LightlessSync.Services;

public class DalamudUtilService : IHostedService, IMediatorSubscriber
{
    private const int PairApplyPostZoneDelayMs = 2500;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IDataManager _gameData;
    private readonly IGameConfig _gameConfig;
    private readonly IPlayerState _playerState;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ILogger<DalamudUtilService> _logger;
    private readonly IObjectTable _objectTable;
    private readonly ActorObjectService _actorObjectService;
    private readonly ITargetManager _targetManager;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly LightlessConfigService _configService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private PairUniqueIdentifier? _FocusPairIdent;
    private IGameObject? _FocusOriginalTarget;
    private uint? _classJobId = 0;
    private DateTime _delayedFrameworkUpdateCheck = DateTime.UtcNow;
    private static readonly TimeSpan DelayedFrameworkUpdateInterval = TimeSpan.FromMilliseconds(150);
    private uint _lastZone = 0;
    private ushort _lastWorldId = 0;
    private uint _lastMapId = 0;
    private bool _zoneTransitionActive;
    private long _pairApplyBlockedUntilTick = 0;
    private string _hashedCid = string.Empty;
    private bool _isZoning;
    private LocalPlayerState _localPlayerState = LocalPlayerState.Empty;

    private sealed record LocalPlayerState(string Name, ulong ContentId, uint HomeWorldId, uint CurrentWorldId)
    {
        internal static readonly LocalPlayerState Empty = new(string.Empty, 0, 0, 0);
    }

    public DalamudUtilService(ILogger<DalamudUtilService> logger, IClientState clientState, IObjectTable objectTable, IFramework framework,
        IGameGui gameGui, ICondition condition, IDataManager gameData, ITargetManager targetManager, IGameConfig gameConfig, IPlayerState playerState,
        ActorObjectService actorObjectService, LightlessMediator mediator, PerformanceCollectorService performanceCollector,
        LightlessConfigService configService, PlayerPerformanceConfigService playerPerformanceConfigService)
    {
        _logger = logger;
        _clientState = clientState;
        _objectTable = objectTable;
        _framework = framework;
        _gameGui = gameGui;
        _condition = condition;
        _gameData = gameData;
        _gameConfig = gameConfig;
        _playerState = playerState;
        _actorObjectService = actorObjectService;
        _targetManager = targetManager;
        Mediator = mediator;
        _performanceCollector = performanceCollector;
        _configService = configService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        var clientLanguage = _clientState.ClientLanguage;
        WorldData = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.World>(clientLanguage)!
                .Where(w => !w.Name.IsEmpty && w.DataCenter.RowId != 0 && (w.IsPublic || char.IsUpper(w.Name.ToString()[0])
                    || w is { RowId: > 1000, UserType: 101 or 201 }))
                .ToDictionary(w => (ushort)w.RowId, w => w.Name.ToString());
        });
        DataCenterData = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.WorldDCGroupType>(clientLanguage)!
                .Where(dc => !dc.Name.IsEmpty)
                .ToDictionary(dc => dc.RowId, dc => dc.Name.ToString());
        });
        WorldDataCenters = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.World>(clientLanguage)!
                .Where(w => !w.Name.IsEmpty && w.DataCenter.RowId != 0 && (w.IsPublic || char.IsUpper(w.Name.ToString()[0])
                    || w is { RowId: > 1000, UserType: 101 or 201 }))
                .ToDictionary(w => (ushort)w.RowId, w => w.DataCenter.RowId);
        });
        JobData = new(() =>
        {
            return gameData.GetExcelSheet<ClassJob>(clientLanguage)!
                .ToDictionary(k => k.RowId, k => k.Name.ToString());
        });
        TerritoryData = new(() => BuildTerritoryData(clientLanguage));
        TerritoryDataEnglish = new(() => BuildTerritoryData(Dalamud.Game.ClientLanguage.English));
        MapData = new(() => BuildMapData(clientLanguage));
        ContentFinderData = new Lazy<Dictionary<uint, string>>(() =>
        {
            return _gameData.GetExcelSheet<TerritoryType>()!
                .Where(w => w.RowId != 0 && !string.IsNullOrEmpty(w.ContentFinderCondition.ValueNullable?.Name.ToString()))
                .ToDictionary(w => w.RowId, w => w.ContentFinderCondition.Value.Name.ToString());
        });
        mediator.Subscribe<TargetPairMessage>(this, (msg) =>
        {
            if (clientState.IsPvP) return;
            if (!ResolvePairAddress(msg.Pair, out var pair, out var addr)) return;
            var useFocusTarget = _configService.Current.UseFocusTarget;
            _ = RunOnFrameworkThread(() =>
            {
                if (string.IsNullOrEmpty(pair.Ident) || !IsPairAddressMatch(addr, pair.Ident))
                {
                    return;
                }

                var gameObject = CreateGameObject(addr);
                if (gameObject is null) return;
                if (useFocusTarget)
                {
                    _targetManager.FocusTarget = gameObject;
                    if (_FocusPairIdent.HasValue && _FocusPairIdent.Value.Equals(pair.UniqueIdent))
                    {
                        _FocusOriginalTarget = _targetManager.FocusTarget;
                    }
                }
                else
                {
                    _targetManager.Target = gameObject;
                }
            }).ConfigureAwait(false);
        });
        IsWine = Util.IsWine();
    }

    private void RefreshCachedCid()
    {
        var cid = GetCID();
        Volatile.Write(ref _hashedCid, cid == 0 ? string.Empty : cid.ToString().GetHash256());
    }

    public bool IsWine { get; init; }
    private Dictionary<uint, string> BuildTerritoryData(Dalamud.Game.ClientLanguage language)
    {
        var placeNames = _gameData.GetExcelSheet<PlaceName>(language)!;
        return _gameData.GetExcelSheet<TerritoryType>(language)!
            .Where(w => w.RowId != 0)
            .ToDictionary(w => w.RowId, w =>
            {
                var regionName = GetPlaceName(placeNames, w.PlaceNameRegion.RowId);
                var placeName = GetPlaceName(placeNames, w.PlaceName.RowId);
                return BuildPlaceName(regionName, placeName, string.Empty);
            });
    }

    private Dictionary<uint, (Map Map, string MapName)> BuildMapData(Dalamud.Game.ClientLanguage language)
    {
        var placeNames = _gameData.GetExcelSheet<PlaceName>(language)!;
        return _gameData.GetExcelSheet<Map>(language)!
            .Where(w => w.RowId != 0)
            .ToDictionary(w => w.RowId, w =>
            {
                var regionName = GetPlaceName(placeNames, w.PlaceNameRegion.RowId);
                var placeName = GetPlaceName(placeNames, w.PlaceName.RowId);
                var subPlaceName = GetPlaceName(placeNames, w.PlaceNameSub.RowId);
                var displayName = BuildPlaceName(regionName, placeName, subPlaceName);
                return (w, displayName);
            });
    }
    private static string GetPlaceName(Lumina.Excel.ExcelSheet<PlaceName> placeNames, uint rowId)
    {
        if (rowId == 0)
        {
            return string.Empty;
        }

        return placeNames.GetRow(rowId).Name.ToString();
    }

    private static string BuildPlaceName(string regionName, string placeName, string subPlaceName)
    {
        StringBuilder sb = new();
        if (!string.IsNullOrWhiteSpace(regionName))
        {
            sb.Append(regionName);
        }

        if (!string.IsNullOrWhiteSpace(placeName))
        {
            if (sb.Length > 0)
            {
                sb.Append(" - ");
            }
            sb.Append(placeName);
        }

        if (!string.IsNullOrWhiteSpace(subPlaceName))
        {
            if (sb.Length > 0)
            {
                sb.Append(" - ");
            }
            sb.Append(subPlaceName);
        }

        return sb.ToString();
    }
    private bool ResolvePairAddress(Pair pair, out Pair resolvedPair, out nint address)
    {
        resolvedPair = pair;
        address = nint.Zero;
        var ident = resolvedPair.Ident;
        if (resolvedPair.PlayerCharacter != nint.Zero
            && !string.IsNullOrEmpty(ident)
            && IsPairAddressMatch(resolvedPair.PlayerCharacter, ident))
        {
            address = resolvedPair.PlayerCharacter;
            return true;
        }
        if (!string.IsNullOrEmpty(ident)
            && _actorObjectService.TryGetTrackedActorByHash(ident, out var hashDescriptor)
            && hashDescriptor.Address != nint.Zero)
        {
            address = hashDescriptor.Address;
            return true;
        }
        if (!string.IsNullOrEmpty(ident))
        {
            var resolved = FindPlayerByNameHash(ident);
            if (resolved.Address != nint.Zero)
            {
                address = resolved.Address;
                return true;
            }
        }
        return false;
    }

    private bool IsPairAddressMatch(nint address, string ident)
    {
        if (address == nint.Zero || string.IsNullOrEmpty(ident))
            return false;

        // require live hash match for targeting to avoid stale cache mapping to wrong actor
        return TryGetHashedCIDFromAddress(address, out var liveHash)
            && string.Equals(liveHash, ident, StringComparison.Ordinal);
    }

    public void FocusVisiblePair(Pair pair)
    {
        if (_clientState.IsPvP) return;
        if (!ResolvePairAddress(pair, out var resolvedPair, out var address)) return;
        if (string.IsNullOrEmpty(resolvedPair.Ident)) return;
        _ = RunOnFrameworkThread(() => FocusPairUnsafe(address, resolvedPair.UniqueIdent, resolvedPair.Ident));
    }

    public void ReleaseVisiblePairFocus()
    {
        _ = RunOnFrameworkThread(ReleaseFocusUnsafe);
    }

    /// <summary>Targets the nearby player with this hashed content id (a pair request's sender). False: not near you.</summary>
    public bool TryTargetTrackedActorByHash(string hashedCid)
    {
        if (!_actorObjectService.TryGetTrackedActorByHash(hashedCid, out var actor))
            return false;

        _ = TargetPlayerAsync(actor);
        return true;
    }

    public unsafe Task TargetPlayerAsync(ActorObjectService.ActorDescriptor actor)
    {
        return RunOnFrameworkThread(() =>
        {
            if (_clientState.IsPvP || !_actorObjectService.TryGetLiveActor(actor, out _))
                return;

            var gameObject = CreateGameObject(actor.Address);
            if (gameObject is null) return;

            var useFocusTarget = _configService.Current.UseFocusTarget;
            if (useFocusTarget)
            {
                _targetManager.FocusTarget = gameObject;
            }
            else
            {
                _targetManager.Target = gameObject;
            }
        });
    }

    private void FocusPairUnsafe(nint address, PairUniqueIdentifier pairIdent, string ident)
    {
        if (!IsPairAddressMatch(address, ident))
        {
            return;
        }

        var target = CreateGameObject(address);
        if (target is null) return;

        if (!_FocusPairIdent.HasValue)
        {
            _FocusOriginalTarget = _targetManager.FocusTarget;
        }

        _targetManager.FocusTarget = target;
        _FocusPairIdent = pairIdent;
    }

    private void ReleaseFocusUnsafe()
    {
        if (!_FocusPairIdent.HasValue)
        {
            return;
        }

        var previous = _FocusOriginalTarget;
        if (previous != null && !IsObjectPresent(previous))
        {
            previous = null;
        }

        _targetManager.FocusTarget = previous;
        _FocusPairIdent = null;
        _FocusOriginalTarget = null;
    }

    public static unsafe GameObject* GposeTarget
    {
        get => TargetSystem.Instance()->GPoseTarget;
        set => TargetSystem.Instance()->GPoseTarget = value;
    }

    public bool IsInCutscene { get; private set; } = false;
    public bool IsInGpose { get; private set; } = false;
    public bool IsGameUiHidden => _gameGui.GameUiHidden;
    public bool IsLoggedIn { get; private set; }
    public bool IsOnFrameworkThread => _framework.IsInFrameworkUpdateThread;
    public bool IsZoning => Volatile.Read(ref _zoneTransitionActive)
        || (IsOnFrameworkThread ? ReadIsZoning() : Volatile.Read(ref _isZoning));

    private bool ReadIsZoning()
        => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];

    /// <summary>Null while zoning, zero when open, or the remaining post-zone cooldown.</summary>
    internal TimeSpan? PairApplyBlockRemaining
    {
        get
        {
            if (IsZoning)
            {
                return null;
            }

            var remainingMilliseconds = Volatile.Read(ref _pairApplyBlockedUntilTick) - Environment.TickCount64;
            return remainingMilliseconds > 0 ? TimeSpan.FromMilliseconds(remainingMilliseconds) : TimeSpan.Zero;
        }
    }

    public bool ShouldBlockPairApplyDuringLoadScreen =>
        PairApplyBlockRemaining is not { } remaining || remaining > TimeSpan.Zero;
    public bool IsInCombat { get; private set; } = false;
    public bool IsPerforming { get; private set; } = false;
    public bool IsInInstance { get; private set; } = false;
    public bool IsInDuty => _condition[ConditionFlag.BoundByDuty];
    public bool HasModifiedGameFiles => _gameData.HasModifiedGameDataFiles;
    public uint ClassJobId => _classJobId!.Value;
    public Lazy<Dictionary<uint, string>> JobData { get; private set; }
    public Lazy<Dictionary<ushort, string>> WorldData { get; private set; }
    public Lazy<Dictionary<uint, string>> DataCenterData { get; private set; }
    public Lazy<Dictionary<ushort, uint>> WorldDataCenters { get; private set; }
    public Lazy<Dictionary<uint, string>> TerritoryData { get; private set; }
    public Lazy<Dictionary<uint, string>> TerritoryDataEnglish { get; private set; }
    public Lazy<Dictionary<uint, (Map Map, string MapName)>> MapData { get; private set; }
    public Lazy<Dictionary<uint, string>> ContentFinderData { get; private set; }
    public bool IsLodEnabled { get; private set; }
    public LightlessMediator Mediator { get; }

    public bool IsInFieldOperation
    {
        get
        {
            if (!IsInDuty)
            {
                return false;
            }

            var territoryId = _clientState.TerritoryType;
            if (territoryId == 0)
            {
                return false;
            }

            if (!TerritoryDataEnglish.Value.TryGetValue(territoryId, out var name) || string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            return name.Contains("Eureka", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Bozja", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Zadnor", StringComparison.OrdinalIgnoreCase);
        }
    }

    public unsafe IGameObject? CreateGameObject(IntPtr reference)
    {
        EnsureIsOnFramework();
        return _actorObjectService.TryGetLiveActor(reference, out var gameObject)
            ? _objectTable.CreateObjectReference((nint)gameObject)
            : null;
    }

    public async Task<IGameObject?> CreateGameObjectAsync(IntPtr reference)
    {
        return await RunOnFrameworkThread(() => CreateGameObject(reference)).ConfigureAwait(false);
    }

    public unsafe IGameObject? CreateGposeGameObject(IntPtr reference)
    {
        EnsureIsOnFramework();
        if (!IsInGpose || reference == IntPtr.Zero)
            return null;

        return _actorObjectService.TryGetLiveActor(reference, out var gameObject)
            ? CreateGposeGameObject(gameObject) : null;
    }

    internal unsafe IGameObject? CreateGposeGameObject(ActorObjectService.ActorDescriptor descriptor)
    {
        EnsureIsOnFramework();
        return IsInGpose && _actorObjectService.TryGetLiveActor(descriptor, out var gameObject)
            ? CreateGposeGameObject(gameObject) : null;
    }

    private unsafe IGameObject? CreateGposeGameObject(GameObject* gameObject)
    {
        return GposeIndexUtils.IsGposePlayerIndex(gameObject->ObjectIndex)
            && (DalamudObjectKind)gameObject->ObjectKind == DalamudObjectKind.Pc
                ? _objectTable.CreateObjectReference((nint)gameObject)
                : null;
    }

    public void EnsureIsOnFramework()
    {
        if (!_framework.IsInFrameworkUpdateThread) throw new InvalidOperationException("Can only be run on Framework");
    }

    public unsafe ICharacter? GetCharacterFromObjectTableByIndex(int index)
    {
        EnsureIsOnFramework();
        return TryGetCharacterAddressByObjectIndex(index, out var address)
            ? _objectTable.CreateObjectReference(address) as ICharacter
            : null;
    }

    public unsafe bool TryGetCharacterAddressByObjectIndex(int index, out nint address)
    {
        EnsureIsOnFramework();
        address = nint.Zero;
        if (index < 0 || index > ushort.MaxValue)
            return false;

        if (!_actorObjectService.TryGetLiveActor((ushort)index, nint.Zero, out var gameObject)
            || (DalamudObjectKind)gameObject->ObjectKind != DalamudObjectKind.Pc)
        {
            return false;
        }

        address = (nint)gameObject;
        return true;
    }

    public unsafe IntPtr GetCompanionPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero) return IntPtr.Zero;

        var ownerAddress = playerPointer.Value;
        if (!TryResolveOwnerEntityId(ownerAddress, out var ownerEntityId, out var ownerObject)) return IntPtr.Zero;
        if (TryGetTrackedOwnedObject(ownerEntityId, LightlessObjectKind.Companion, out var trackedCompanion))
        {
            return trackedCompanion;
        }

        var mgr = CharacterManager.Instance();
        if ((IntPtr)mgr == IntPtr.Zero) return IntPtr.Zero;

        var candidate = (IntPtr)mgr->LookupBuddyByOwnerObject((BattleChara*)ownerObject);
        if (candidate == IntPtr.Zero) return IntPtr.Zero;

        return IsCompanionMatch((GameObject*)candidate, ownerEntityId) ? candidate : IntPtr.Zero;
    }

    public async Task<IntPtr> GetCompanionAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetCompanionPtr(playerPointer)).ConfigureAwait(false);
    }

    public unsafe bool GetIsPlayerPresent()
    {
        EnsureIsOnFramework();
        return _playerState.IsLoaded && _actorObjectService.TryGetLiveLocalPlayer(out _);
    }

    public async Task<bool> GetIsPlayerPresentAsync(CancellationToken cancellationToken = default)
    {
        return await RunOnFrameworkThread(GetIsPlayerPresent, cancellationToken).ConfigureAwait(false);
    }

    public unsafe IntPtr GetMinionOrMountPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero) return IntPtr.Zero;

        var playerAddress = playerPointer.Value;
        if (!TryResolveOwnerEntityId(playerAddress, out var ownerEntityId, out var playerObject)) return IntPtr.Zero;
        if (TryGetTrackedOwnedObject(ownerEntityId, LightlessObjectKind.MinionOrMount, out var trackedMinionOrMount))
        {
            return trackedMinionOrMount;
        }

        var expectedIndex = playerObject->ObjectIndex + 1;
        if (expectedIndex > ushort.MaxValue
            || !_actorObjectService.TryGetLiveActor((ushort)expectedIndex, nint.Zero, out var candidateObj))
        {
            return IntPtr.Zero;
        }

        var candidate = (IntPtr)candidateObj;
        return IsMinionOrMountMatch(candidateObj, ownerEntityId) ? candidate : IntPtr.Zero;
    }

    public async Task<IntPtr> GetMinionOrMountAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetMinionOrMountPtr(playerPointer)).ConfigureAwait(false);
    }

    public unsafe IntPtr GetFashionAccessoryPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero) return IntPtr.Zero;

        var playerAddress = playerPointer.Value;
        if (!TryResolveOwnerEntityId(playerAddress, out var ownerEntityId, out var playerObject)) return IntPtr.Zero;
        if (TryGetTrackedOwnedObject(ownerEntityId, LightlessObjectKind.FashionAccessory, out var trackedFashionAccessory))
        {
            return trackedFashionAccessory;
        }

        var expectedIndex = playerObject->ObjectIndex + 1;
        if (expectedIndex > ushort.MaxValue
            || !_actorObjectService.TryGetLiveActor((ushort)expectedIndex, nint.Zero, out var candidateObj))
        {
            return IntPtr.Zero;
        }

        var candidate = (IntPtr)candidateObj;
        return IsFashionAccessoryMatch(candidateObj, ownerEntityId) ? candidate : IntPtr.Zero;
    }

    public async Task<IntPtr> GetFashionAccessoryAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetFashionAccessoryPtr(playerPointer)).ConfigureAwait(false);
    }

    public unsafe IntPtr GetPetPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero) return IntPtr.Zero;

        var ownerAddress = playerPointer.Value;
        if (!TryResolveOwnerEntityId(ownerAddress, out var ownerEntityId, out var ownerObject)) return IntPtr.Zero;
        if (!PairOwnedObjectTrackingRules.IsPetOwnerSupported(((Character*)ownerObject)->CharacterData.ClassJob)) return IntPtr.Zero;
        if (TryGetTrackedOwnedObject(ownerEntityId, LightlessObjectKind.Pet, out var trackedPet))
        {
            return trackedPet;
        }

        var mgr = CharacterManager.Instance();
        if ((IntPtr)mgr == IntPtr.Zero) return IntPtr.Zero;

        var candidate = (IntPtr)mgr->LookupPetByOwnerObject((BattleChara*)ownerObject);
        if (candidate != IntPtr.Zero)
        {
            var candidateObj = (GameObject*)candidate;
            if (IsPetMatch(candidateObj, ownerEntityId))
            {
                return candidate;
            }
        }

        return IntPtr.Zero;
    }

    public async Task<IntPtr> GetPetAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetPetPtr(playerPointer)).ConfigureAwait(false);
    }

    internal unsafe bool IsPetOwnerSupported(nint ownerAddress)
    {
        EnsureIsOnFramework();
        return TryResolveOwnerEntityId(ownerAddress, out _, out var ownerObject)
            && PairOwnedObjectTrackingRules.IsPetOwnerSupported(((Character*)ownerObject)->CharacterData.ClassJob);
    }

    private static unsafe bool IsPetMatch(GameObject* candidate, uint ownerEntityId)
        => IsBattleNpcOwnedObjectMatch(candidate, ownerEntityId, BattleNpcSubKind.Pet);

    private static unsafe bool IsCompanionMatch(GameObject* candidate, uint ownerEntityId)
        => IsBattleNpcOwnedObjectMatch(candidate, ownerEntityId, BattleNpcSubKind.Buddy);

    private static unsafe bool IsBattleNpcOwnedObjectMatch(GameObject* candidate, uint ownerEntityId, BattleNpcSubKind subKind)
    {
        if (candidate == null)
        {
            return false;
        }

        if ((DalamudObjectKind)candidate->ObjectKind != DalamudObjectKind.BattleNpc)
        {
            return false;
        }

        if (candidate->BattleNpcSubKind != subKind)
        {
            return false;
        }

        return ActorEntityIdUtils.ResolveOwnerId(candidate) == ownerEntityId;
    }

    private static unsafe bool IsMinionOrMountMatch(GameObject* candidate, uint ownerEntityId)
    {
        if (candidate == null)
        {
            return false;
        }

        if ((DalamudObjectKind)candidate->ObjectKind is not (DalamudObjectKind.Mount or DalamudObjectKind.Companion))
        {
            return false;
        }

        return ActorEntityIdUtils.ResolveMinionOrMountOwnerId((Character*)candidate) == ownerEntityId;
    }

    private static unsafe bool IsFashionAccessoryMatch(GameObject* candidate, uint ownerEntityId)
    {
        if (candidate == null)
        {
            return false;
        }

        if ((DalamudObjectKind)candidate->ObjectKind != DalamudObjectKind.Ornament)
        {
            return false;
        }

        return ActorEntityIdUtils.ResolveMinionOrMountOwnerId((Character*)candidate) == ownerEntityId;
    }

    private unsafe bool TryResolveOwnerEntityId(nint ownerAddress, out uint ownerEntityId, out GameObject* ownerObject)
    {
        ownerEntityId = 0;
        ownerObject = null;
        if (!_actorObjectService.TryGetLiveActor(ownerAddress, out ownerObject)
            || (DalamudObjectKind)ownerObject->ObjectKind != DalamudObjectKind.Pc)
        {
            return false;
        }

        ownerEntityId = ActorEntityIdUtils.Normalize(ownerObject->EntityId);
        return ActorEntityIdUtils.IsValid(ownerEntityId);
    }

    private unsafe bool TryGetTrackedOwnedObject(uint ownerEntityId, LightlessObjectKind objectKind, out IntPtr address)
    {
        address = IntPtr.Zero;
        if (!_actorObjectService.TryGetOwnedObject(ownerEntityId, objectKind, out var trackedAddress, out var objectIndex)
            || !_actorObjectService.TryGetLiveActor(objectIndex, trackedAddress, out var candidate))
        {
            return false;
        }

        var matches = objectKind switch
        {
            LightlessObjectKind.Pet => IsPetMatch(candidate, ownerEntityId),
            LightlessObjectKind.Companion => IsCompanionMatch(candidate, ownerEntityId),
            LightlessObjectKind.MinionOrMount => IsMinionOrMountMatch(candidate, ownerEntityId),
            LightlessObjectKind.FashionAccessory => IsFashionAccessoryMatch(candidate, ownerEntityId),
            _ => false,
        };

        if (!matches)
        {
            return false;
        }

        address = (IntPtr)candidate;
        return true;
    }

    public async Task<IPlayerCharacter?> GetPlayerCharacterAsync()
    {
        return await RunOnFrameworkThread(GetPlayerCharacter).ConfigureAwait(false);
    }

    public IPlayerCharacter? GetPlayerCharacter()
    {
        EnsureIsOnFramework();
        var playerAddress = GetPlayerPtr();
        return playerAddress != IntPtr.Zero
            ? _objectTable.CreateObjectReference(playerAddress) as IPlayerCharacter
            : null;
    }

    public IntPtr GetPlayerCharacterFromCachedTableByIdent(string characterName)
    {
        if (_actorObjectService.TryGetTrackedActorByHash(characterName, out var actor))
            return actor.Address;
        return IntPtr.Zero;
    }

    public string GetPlayerName()
    {
        return IsOnFrameworkThread ? _playerState.CharacterName : Volatile.Read(ref _localPlayerState).Name;
    }

    public ulong GetCID()
    {
        return IsOnFrameworkThread ? _playerState.ContentId : Volatile.Read(ref _localPlayerState).ContentId;
    }

    public string GetPlayerNameHashed()
    {
        return TryGetLocalHashedCid(out var hashedCid)
            ? hashedCid
            : GetCID().ToString().GetHash256();
    }

    public bool TryGetLocalHashedCid(out string hashedCid)
    {
        hashedCid = Volatile.Read(ref _hashedCid);
        return !string.IsNullOrEmpty(hashedCid);
    }
    public bool TryGetHashedCIDFromAddress(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        if (_framework.IsInFrameworkUpdateThread)
        {
            return _actorObjectService.TryGetHashedCidFromAddressOnFrameworkThread(address, out hashedCid);
        }

        return false;
    }

    public async Task<(bool Success, string HashedCid)> TryGetHashedCIDFromAddressAsync(nint address)
    {
        if (address == nint.Zero)
            return (false, string.Empty);

        return await _framework.RunOnTick(() =>
        {
            var success = _actorObjectService.TryGetHashedCidFromAddressOnFrameworkThread(address, out var resolved);
            return (success, resolved);
        }).ConfigureAwait(false);
    }

    public unsafe IntPtr GetPlayerPtr()
    {
        EnsureIsOnFramework();
        return _actorObjectService.TryGetLiveLocalPlayer(out var localPlayer)
            ? (IntPtr)localPlayer
            : IntPtr.Zero;
    }

    public async Task<IntPtr> GetPlayerPointerAsync()
    {
        return await RunOnFrameworkThread(GetPlayerPtr).ConfigureAwait(false);
    }

    public uint GetHomeWorldId()
    {
        return IsOnFrameworkThread ? _playerState.HomeWorld.RowId : Volatile.Read(ref _localPlayerState).HomeWorldId;
    }

    public uint GetWorldId()
    {
        return IsOnFrameworkThread ? _playerState.CurrentWorld.RowId : Volatile.Read(ref _localPlayerState).CurrentWorldId;
    }

    private void RefreshLocalPlayerState()
    {
        EnsureIsOnFramework();
        if (!_playerState.IsLoaded)
        {
            Volatile.Write(ref _localPlayerState, LocalPlayerState.Empty);
            return;
        }

        var current = Volatile.Read(ref _localPlayerState);
        ulong cid = _playerState.ContentId;
        if (cid == 0)
        {
            Volatile.Write(ref _localPlayerState, LocalPlayerState.Empty);
            return;
        }
        uint homeWorld = _playerState.HomeWorld.RowId;
        uint currentWorld = _playerState.CurrentWorld.RowId;
        if (current.ContentId == cid && current.HomeWorldId == homeWorld && current.CurrentWorldId == currentWorld
            && current.Name.Length != 0)
            return;

        string name = current.ContentId == cid && current.Name.Length != 0 ? current.Name : _playerState.CharacterName;
        Volatile.Write(ref _localPlayerState, name.Length == 0
            ? LocalPlayerState.Empty : new LocalPlayerState(name, cid, homeWorld, currentWorld));
    }

    public bool TryGetCurrentWorld(out LightlessWorld world)
    {
        try
        {
            uint worldId = GetWorldId();
            world = (LightlessWorld)(int)worldId;
            return worldId != 0;
        }
        catch
        {
            world = default;
            return false;
        }
    }

    public unsafe LocationInfo GetMapData()
    {
        EnsureIsOnFramework();
        if (!IsLoggedIn || IsZoning)
            return default;

        var houseMan = HousingManager.Instance();

        var location = new LocationInfo();
        location.ServerId = _playerState.CurrentWorld.RowId;
        location.InstanceId = GetCurrentInstanceId();
        location.TerritoryId = _clientState.TerritoryType;
        location.MapId = _clientState.MapId;
        if (houseMan != null)
        {
            if (houseMan->IsInside())
            {
                location.TerritoryId = HousingManager.GetOriginalHouseTerritoryTypeId();
                var house = houseMan->GetCurrentIndoorHouseId();
                location.WardId = house.WardIndex + 1u;
                location.HouseId = house.IsApartment ? 100 : house.PlotIndex + 1u;
                location.RoomId = (uint)house.RoomNumber;
                location.DivisionId = house.IsApartment ? house.ApartmentDivision + 1u : houseMan->GetCurrentDivision();
            }
            else if (houseMan->IsInWorkshop())
            {
                var workShop = houseMan->WorkshopTerritory;
                var house = workShop->HouseId;
                location.WardId = house.WardIndex + 1u;
                location.HouseId = house.PlotIndex + 1u;
                location.DivisionId = houseMan->GetCurrentDivision(); // explosion imminent ngl
            }
            else if (houseMan->IsOutside())
            {
                var outside = houseMan->OutdoorTerritory;
                var house = outside->HouseId;
                location.WardId = house.WardIndex + 1u;
                //location.HouseId = (uint)houseMan->GetCurrentPlot() + 1;
                location.DivisionId = houseMan->GetCurrentDivision();
            }
            //_logger.LogWarning(LocationToString(location));
        }
        return location;
    }

    public unsafe HouseId GetOwnedHouse(EstateType type, int sharedEstateIndex = -1)
    {
        EnsureIsOnFramework();
        return HousingManager.GetOwnedHouseId(type, sharedEstateIndex);
    }

    public unsafe uint GetCurrentInstanceId()
    {
        EnsureIsOnFramework();
        var uiState = UIState.Instance();
        return uiState == null ? 0u : uiState->PublicInstance.InstanceId;
    }

    public string LocationToString(LocationInfo location)
    {
        if (location.ServerId is 0 || location.TerritoryId is 0) return String.Empty;
        var str = WorldData.Value[(ushort)location.ServerId];

        if (ContentFinderData.Value.TryGetValue(location.TerritoryId, out var dutyName))
        {
            str += $" - [In Duty]{dutyName}";
        }
        else
        {
            if (location.HouseId is not 0 || location.MapId is 0) // Dont show mapName when in house/no map available
            {
                str += $" - {TerritoryData.Value[(ushort)location.TerritoryId]}";
            }
            else
            {
                str += $" - {MapData.Value[(ushort)location.MapId].MapName}";
            }

            if (location.InstanceId is not 0)
            {
                str += ((SeIconChar)(57520 + location.InstanceId)).ToIconString();
            }

            if (location.WardId is not 0)
            {
                str += $" Ward #{location.WardId}";
            }

            if (location.HouseId is not 0 and not 100)
            {
                str += $" House #{location.HouseId}";
            }
            else if (location.HouseId is 100)
            {
                str += $" {(location.DivisionId == 2 ? "[Subdivision]" : "")} Apartment";
            }

            if (location.RoomId is not 0)
            {
                str += $" Room #{location.RoomId}";
            }
        }
        return str;
    }

    public string LocationToLifestream(LocationInfo location)
    {
        if (location.ServerId is 0 || location.TerritoryId is 0 || ContentFinderData.Value.ContainsKey(location.TerritoryId)) return String.Empty;
        var str = WorldData.Value[(ushort)location.ServerId];
        if (location.HouseId is 0 && location.MapId is not 0)
        {
            var mapName = MapData.Value[(ushort)location.MapId].MapName;
            var parts = mapName.Split(" - ", StringSplitOptions.RemoveEmptyEntries);
            var locationName = parts.Length > 0 ? parts[^1] : mapName;
            str += $", tp {locationName}";
            string message = $"LocationToLifestream: {str}";
            _logger.LogInformation(message);

        }
        return str;
    }

    public unsafe void SetMarkerAndOpenMap(Vector3 position, Map map)
    {
        EnsureIsOnFramework();
        var agentMap = AgentMap.Instance();
        if (agentMap == null) return;
        agentMap->OpenMapByMapId(map.RowId);
        agentMap->SetFlagMapMarker(map.TerritoryType.RowId, map.RowId, position);
    }

    public unsafe bool IsGameObjectPresent(IntPtr key)
    {
        return _actorObjectService.TryGetLiveActor(key, out _);
    }

    public unsafe bool IsObjectPresent(IGameObject? obj)
    {
        EnsureIsOnFramework();
        return obj != null && _actorObjectService.TryGetLiveActor(obj.Address, out _);
    }

    public async Task<bool> IsObjectPresentAsync(IGameObject? obj)
    {
        return await RunOnFrameworkThread(() => IsObjectPresent(obj)).ConfigureAwait(false);
    }

    public IPlayerCharacter? GetPlayerByNameAndWorld(string name, ushort homeWorldId)
    {
        EnsureIsOnFramework();
        return _actorObjectService.TryGetPlayerByNameAndWorld(name, homeWorldId, out var actor)
            ? CreateGameObject(actor.Address) as IPlayerCharacter
            : null;
    }

    public Task RunOnFrameworkThread(System.Action act, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
        => RunOnFrameworkThread(act, CancellationToken.None, callerMember, callerFilePath, callerLineNumber);

    public Task RunOnFrameworkThread(System.Action act, CancellationToken cancellationToken, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
        => RunOnFrameworkThreadCore(() =>
        {
            act();
            return true;
        }, cancellationToken, $"Act/{Path.GetFileNameWithoutExtension(callerFilePath)}>{callerMember}:{callerLineNumber}");

    public Task<T> RunOnFrameworkThread<T>(Func<T> func, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
        => RunOnFrameworkThread(func, CancellationToken.None, callerMember, callerFilePath, callerLineNumber);

    public Task<T> RunOnFrameworkThread<T>(Func<T> func, CancellationToken cancellationToken, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
        => RunOnFrameworkThreadCore(func, cancellationToken,
            $"Func<{typeof(T)}>/{Path.GetFileNameWithoutExtension(callerFilePath)}>{callerMember}:{callerLineNumber}");

    private async Task<T> RunOnFrameworkThreadCore<T>(Func<T> func, CancellationToken cancellationToken, string counterName,
        int delayTicks = 0)
    {
        bool queued = delayTicks != 0 || !_framework.IsInFrameworkUpdateThread;
        long queuedAt = queued && delayTicks == 0 ? OperationTimingProfile.GetTimestamp() : 0;
        T RunWork()
        {
            using (MeasureFrameworkWork(queuedAt))
                return _performanceCollector.LogPerformance(this, $"FrameworkWork:{counterName}", func);
        }

        return queued
            ? await _performanceCollector.LogPerformanceAsync(this, $"RunOnFramework:{counterName}",
                () => FrameworkThreadUtility.RunAsync(_framework, RunWork, cancellationToken, delayTicks)).ConfigureAwait(false)
            : await FrameworkThreadUtility.RunAsync(_framework, RunWork, cancellationToken).ConfigureAwait(false);
    }

    private static OperationTimingProfile.TimingScope MeasureFrameworkWork(long queuedAt)
    {
        if (queuedAt != 0)
            OperationTimingProfile.Current?.RecordElapsed("framework.queue", queuedAt);
        return OperationTimingProfile.MeasureCurrent("framework.work");
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the framework thread without selecting the framework
    /// scheduler for continuations.
    /// </summary>
    /// <remarks>
    /// Forces the internal await to yield even when the callback has already completed,
    /// avoiding a synchronous continuation inside this helper. This does not guarantee that
    /// the caller's continuation runs off the framework thread; its await can still resume inline.
    /// </remarks>
    public Task RunOnFrameworkAsync(System.Action action, CancellationToken cancellationToken = default,
        [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        return RunOnFrameworkAsync<object?>(() =>
        {
            action();
            return null;
        }, cancellationToken, callerMember, callerFilePath, callerLineNumber);
    }

    /// <summary>
    /// Runs <paramref name="func"/> on the framework thread without selecting the framework
    /// scheduler for continuations.
    /// </summary>
    /// <remarks>
    /// Forces the internal await to yield even when the callback has already completed,
    /// avoiding a synchronous continuation inside this helper. This does not guarantee that
    /// the caller's continuation runs off the framework thread; its await can still resume inline.
    /// </remarks>
    public Task<T> RunOnFrameworkAsync<T>(Func<T> func, CancellationToken cancellationToken = default,
        [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
        => RunOnFrameworkAsync(func, 0, cancellationToken, callerMember, callerFilePath, callerLineNumber);

    internal async Task<T> RunOnFrameworkAsync<T>(Func<T> func, int delayTicks, CancellationToken cancellationToken,
        [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        return await RunOnFrameworkThreadCore(func, cancellationToken,
                $"Func<{typeof(T)}>/{Path.GetFileNameWithoutExtension(callerFilePath)}>{callerMember}:{callerLineNumber}", delayTicks)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting DalamudUtilService");
        await RunOnFrameworkThread(() =>
        {
            Volatile.Write(ref _isZoning, ReadIsZoning());
            RefreshLocalPlayerState();
            _framework.Update += FrameworkOnUpdate;
            _clientState.Login += OnClientLogin;
            _clientState.Logout += OnClientLogout;
        }, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Started DalamudUtilService");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogTrace("Stopping {type}", GetType());

        Mediator.UnsubscribeAll(this);
        _framework.Update -= FrameworkOnUpdate;
        _clientState.Login -= OnClientLogin;
        _clientState.Logout -= OnClientLogout;
        return _FocusPairIdent.HasValue
            ? FrameworkThreadUtility.TryRunAsync(_framework, ReleaseFocusUnsafe, CancellationToken.None)
            : Task.CompletedTask;
    }

    private unsafe void OnClientLogin()
    {
        if (IsLoggedIn)
            return;

        _ = RunOnFrameworkThread(InitializeClientLoginFromCurrentPlayer);
    }

    private unsafe void InitializeClientLoginFromCurrentPlayer()
    {
        if (!_actorObjectService.TryGetLiveLocalPlayer(out var localPlayer))
            return;

        InitializeClientLogin(localPlayer);
    }

    private unsafe void InitializeClientLogin(Character* localPlayer)
    {
        if (IsLoggedIn
            || !_clientState.IsLoggedIn
            || localPlayer == null
            || !_playerState.IsLoaded
            || _playerState.ContentId == 0)
        {
            return;
        }

        _lastZone = _clientState.TerritoryType;
        _lastWorldId = localPlayer->CurrentWorld;
        _classJobId = localPlayer->CharacterData.ClassJob;
        Utils.PtrGuard.CalibrateFromPlayerAddress((nint)localPlayer, IsWine);

        RefreshLocalPlayerState();
        RefreshCachedCid();
        IsLoggedIn = true;
        Mediator.Publish(new DalamudLoginMessage());
    }

    private void OnClientLogout(int type, int code)
    {
        if (!IsLoggedIn)
            return;
        _ = RunOnFrameworkThread(() =>
        {
            if (!IsLoggedIn)
                return;

            IsLoggedIn = false;
            _lastWorldId = 0;
            Volatile.Write(ref _localPlayerState, LocalPlayerState.Empty);
            Volatile.Write(ref _hashedCid, string.Empty);
            Mediator.Publish(new DalamudLogoutMessage());
        });
    }

    public Vector2 WorldToScreen(IGameObject? obj)
    {
        EnsureIsOnFramework();
        if (obj == null) return Vector2.Zero;
        return _gameGui.WorldToScreen(obj.Position, out var screenPos) ? screenPos : Vector2.Zero;
    }

    internal (string Name, nint Address) FindPlayerByNameHash(string ident)
    {
        if (_actorObjectService.TryGetTrackedActorByHash(ident, out var descriptor))
        {
            return (descriptor.Name, descriptor.Address);
        }

        return default;
    }

    internal string? GetTrackedPlayerDisplayName(string ident)
    {
        if (!_actorObjectService.TryGetTrackedActorByHash(ident, out var actor) || string.IsNullOrWhiteSpace(actor.Name))
            return null;

        return actor.HomeWorldId != 0 && WorldData.Value.TryGetValue(actor.HomeWorldId, out var world) && !string.IsNullOrEmpty(world)
            ? $"{actor.Name} @ {world}" : actor.Name;
    }

    public string? GetWorldNameFromPlayerAddress(nint address)
    {
        if (address == nint.Zero) return null;

        EnsureIsOnFramework();
        if (!_actorObjectService.TryGetTrackedDescriptor(address, out var actor)
            || actor.ObjectKind != DalamudObjectKind.Pc)
        {
            return null;
        }

        var worldId = actor.HomeWorldId;
        return WorldData.Value.TryGetValue(worldId, out var worldName) ? worldName : null;
    }

    private void FrameworkOnUpdate(IFramework framework)
    {
        LightlessProfiler.BeginFrame();
        using var profile = LightlessProfiler.Measure(ProfileZone.FrameworkUpdate);
        try
        {
            Volatile.Write(ref _isZoning, ReadIsZoning());
            RefreshLocalPlayerState();
            if (!_performanceCollector.IsLoggingEnabled)
            {
                FrameworkOnUpdateInternal();
            }
            else
            {
                _performanceCollector.LogPerformance(this, $"FrameworkOnUpdate", FrameworkOnUpdateInternal);
            }

            Mediator.Publish(new FrameworkTickMessage());
        }
        finally
        {
            LightlessProfiler.EndFrame();
        }
    }

    private unsafe void FrameworkOnUpdateInternal()
    {
        var localPlayer = _actorObjectService.TryGetLiveLocalPlayer(out var localPlayerCandidate)
            ? localPlayerCandidate
            : null;
        var clientLoggedIn = _clientState.IsLoggedIn;
        if (clientLoggedIn
            && !IsLoggedIn
            && localPlayer != null
            && _playerState.IsLoaded
            && _playerState.ContentId != 0)
        {
            InitializeClientLogin(localPlayer);
        }

        UpdateZoneTransition(_isZoning);

        if (localPlayer != null && ((GameObject*)localPlayer)->IsDead() && _condition[ConditionFlag.BoundByDuty])
        {
            return;
        }

        bool isNormalFrameworkUpdate = DateTime.UtcNow < _delayedFrameworkUpdateCheck.Add(DelayedFrameworkUpdateInterval);
        using var profile = LightlessProfiler.Measure(isNormalFrameworkUpdate
            ? ProfileZone.FrameworkUpdateRegular
            : ProfileZone.FrameworkUpdateDelayed);

        if (!_performanceCollector.IsLoggingEnabled)
        {
            FrameworkOnUpdateCore(localPlayer, isNormalFrameworkUpdate, clientLoggedIn);
            return;
        }

        _performanceCollector.LogPerformance(this, $"FrameworkOnUpdateInternal+{(isNormalFrameworkUpdate ? "Regular" : "Delayed")}",
            () => FrameworkOnUpdateCore(localPlayer, isNormalFrameworkUpdate, clientLoggedIn));
    }

    private void UpdateZoneTransition(bool betweenAreas)
    {
        bool needsTransition = betweenAreas;
        if (IsLoggedIn)
        {
            uint territory = _clientState.TerritoryType;
            needsTransition |= territory != _lastZone;
            _lastZone = territory;
        }
        else if (!_zoneTransitionActive)
        {
            return;
        }

        if (needsTransition == _zoneTransitionActive)
        {
            if (!needsTransition && _pairApplyBlockedUntilTick != 0 && Environment.TickCount64 >= _pairApplyBlockedUntilTick)
            {
                Volatile.Write(ref _pairApplyBlockedUntilTick, 0);
                Mediator.Publish(new PairApplyCooldownEndedMessage());
            }
            return;
        }

        if (needsTransition)
        {
            _logger.LogDebug("Zone switch start");
            Volatile.Write(ref _zoneTransitionActive, true);
            _actorObjectService.BeginZoneTransition();
            Mediator.Publish(new ZoneSwitchStartMessage());
            Mediator.Publish(new HaltScanMessage(nameof(ConditionFlag.BetweenAreas)));
            return;
        }

        _logger.LogDebug("Zone switch end");
        Volatile.Write(ref _pairApplyBlockedUntilTick, Environment.TickCount64 + PairApplyPostZoneDelayMs);
        Volatile.Write(ref _zoneTransitionActive, false);
        _actorObjectService.EndZoneTransition();
        Mediator.Publish(new ZoneSwitchEndMessage());
        Mediator.Publish(new ResumeScanMessage(nameof(ConditionFlag.BetweenAreas)));
    }

    private unsafe void FrameworkOnUpdateCore(Character* localPlayer, bool isNormalFrameworkUpdate, bool clientLoggedIn)
    {
        if (!isNormalFrameworkUpdate)
        {
            if (_gameConfig != null
                && _gameConfig.TryGet(Dalamud.Game.Config.SystemConfigOption.LodType_DX11, out bool lodEnabled))
            {
                IsLodEnabled = lodEnabled;
            }

            _performanceCollector.LogPerformance(this, $"Delayed>DelayedFrameworkUpdatePublish",
                () => Mediator.Publish(new DelayedFrameworkUpdateMessage()));

            _delayedFrameworkUpdateCheck = DateTime.UtcNow;
        }

        if (!clientLoggedIn)
        {
            return;
        }

        // Checks on conditions
        var performanceConfig = _playerPerformanceConfigService.Current;
        var shouldBeInGpose = _clientState.IsGPosing;
        var shouldBeInCombat = _condition[ConditionFlag.InCombat] && performanceConfig.PauseInCombat;
        var shouldBePerforming = _condition[ConditionFlag.Performing] && performanceConfig.PauseWhilePerforming;
        var shouldBeInInstance = _condition[ConditionFlag.BoundByDuty] && performanceConfig.PauseInInstanceDuty;
        var shouldBeInCutscene = _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.WatchingCutscene];

        // Gpose
        if (HasStateChanged(IsInGpose, shouldBeInGpose, "Gpose"))
        {
            IsInGpose = shouldBeInGpose;
            if (shouldBeInGpose)
            {
                Mediator.Publish(new GposeStartMessage());
            }
            else
            {
                _actorObjectService.EndGposeTracking();
                Mediator.Publish(new GposeEndMessage());
            }
        }

        // Combat
        if (HasStateChanged(IsInCombat, shouldBeInCombat, "Combat"))
        {
            IsInCombat = shouldBeInCombat;
            if (shouldBeInCombat)
            {
                Mediator.Publish(new CombatStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInCombat)));
            }
            else
            {
                Mediator.Publish(new CombatEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInCombat)));
            }
        }

        // Performance
        if (HasStateChanged(IsPerforming, shouldBePerforming, "Performance"))
        {
            IsPerforming = shouldBePerforming;
            if (shouldBePerforming)
            {
                Mediator.Publish(new PerformanceStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsPerforming)));
            }
            else
            {
                Mediator.Publish(new PerformanceEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsPerforming)));
            }
        }

        // Instance / Duty
        if (HasStateChanged(IsInInstance, shouldBeInInstance, "Instance"))
        {
            IsInInstance = shouldBeInInstance;
            if (shouldBeInInstance)
            {
                Mediator.Publish(new InstanceOrDutyStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInInstance)));
            }
            else
            {
                Mediator.Publish(new InstanceOrDutyEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInInstance)));
            }
        }

        // Cutscene
        if (HasStateChanged(IsInCutscene, shouldBeInCutscene, "Cutscene"))
        {
            IsInCutscene = shouldBeInCutscene;
            if (shouldBeInCutscene)
            {
                Mediator.Publish(new CutsceneStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInCutscene)));
            }
            else
            {
                Mediator.Publish(new CutsceneEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInCutscene)));
            }
        }

        if (IsInCutscene)
        {
            Mediator.Publish(new CutsceneFrameworkUpdateMessage());
            return;
        }

        if (_zoneTransitionActive)
            return;

        //Map
        var mapid = _clientState.MapId;
        if (mapid != _lastMapId)
        {
            _lastMapId = mapid;
            Mediator.Publish(new MapChangedMessage(mapid));
        }


        if (localPlayer != null)
        {
            _classJobId = localPlayer->CharacterData.ClassJob;

            var currentWorldId = localPlayer->CurrentWorld;
            if (currentWorldId != _lastWorldId)
            {
                var previousWorldId = _lastWorldId;
                _lastWorldId = currentWorldId;
                Mediator.Publish(new WorldChangedMessage(previousWorldId, currentWorldId));
            }
        }
        else if (_lastWorldId != 0)
        {
            _lastWorldId = 0;
        }

        if (!isNormalFrameworkUpdate || (!IsInCombat && !IsPerforming && !IsInInstance))
            Mediator.Publish(new FrameworkUpdateMessage());

        Mediator.Publish(new PriorityFrameworkUpdateMessage());
    }

    private bool HasStateChanged(bool isActive, bool shouldBeActive, string stateName)
    {
        if (isActive == shouldBeActive)
        {
            return false;
        }

        _logger.LogDebug("{stateName} {state}", stateName, shouldBeActive ? "start" : "end");
        return true;
    }
}
