using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;
using LSeStringBuilder = Lumina.Text.SeStringBuilder;

namespace LightlessSync.Services;

/// <summary> applies paired player nameplate colors </summary>
public sealed unsafe class NameplateService : DisposableMediatorSubscriberBase
{
    private readonly LightlessConfigService _configService;
    private readonly IClientState           _clientState;
    private readonly IGameInteropProvider   _interop;
    private readonly IFramework             _framework;
    private readonly PairUiService          _pairs;
    private readonly ActorObjectService     _actors;

    private IReadOnlySet<string> _visibleHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly NameplateColorEntry?[] _entries = new NameplateColorEntry[50];
    private Hook<AtkUnitBase.Delegates.OnRequestedUpdate>? _renderHook;
    private Settings _settings;
    private bool _rendering;
    private bool _disposing;
    private bool _hasStyledNames;
    private int _pairVersion = -1;
    private int _redrawRequested;
    private int _pairRefreshRequested;
    private uint? _textColor;
    private uint? _outlineColor;
    private byte[] _colorOpen = [];
    private byte[] _colorClose = [];

    public NameplateService(ILogger<NameplateService> logger, LightlessConfigService configService,
        IClientState clientState, IGameInteropProvider interop, IFramework framework,
        LightlessMediator mediator, PairUiService pairs, ActorObjectService actors) : base(logger, mediator)
    {
        _configService = configService;
        _clientState   = clientState;
        _interop       = interop;
        _framework     = framework;
        _pairs         = pairs;
        _actors        = actors;

        _framework.Update += OnFrameworkUpdate;
        Mediator.Subscribe<VisibilityChange>(this, _ => Interlocked.Exchange(ref _pairRefreshRequested, 1));
        RequestRedraw();
    }

    private bool TryGetLifetime(in NamePlateNumberArray.NamePlateObjectIntArrayData data,
        in RaptureAtkModule.NamePlateInfo info, out ActorLifetimeHandle? lifetime)
    {
        lifetime = null;
        if (_disposing || !_settings.Enabled || data.NamePlateKind != UIObjectKind.PlayerCharacter
            || !_actors.TryGetTrackedPlayerByOwnerEntityId(data.EntityId, out var descriptor)
            || !_actors.TryGetLiveActor(descriptor, out var actor)
            || info.ObjectId.Id != descriptor.GameObjectId
            || actor->ObjectKind != FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc
            || !_visibleHashes.Contains(descriptor.HashedContentId))
            return false;
        var character = (Character*)actor;
        if (!AllowsRelationship(character->IsFriend, character->IsPartyMember,
                _settings.OverrideFriend, _settings.OverrideParty))
            return false;
        lifetime = descriptor.Lifetime;
        return lifetime != null;
    }

    internal static byte[] WrapName(ReadOnlySpan<byte> name, ReadOnlySpan<byte> open, ReadOnlySpan<byte> close)
    {
        var result = GC.AllocateArray<byte>(open.Length + name.Length + close.Length + 1, pinned: true);
        open.CopyTo(result);
        name.CopyTo(result.AsSpan(open.Length));
        close.CopyTo(result.AsSpan(open.Length + name.Length));
        return result;
    }

    private bool RefreshVisibleHashes()
    {
        var version = _pairs.PairStateVersion;
        var visibleHashes = _pairs.GetVisiblePairHashes();
        _pairVersion = version;
        if (ReferenceEquals(_visibleHashes, visibleHashes))
            return false;
        var changed = !_visibleHashes.SetEquals(visibleHashes);
        _visibleHashes = visibleHashes;
        return changed;
    }

    internal static bool AllowsRelationship(bool isFriend, bool isParty, bool overrideFriend, bool overrideParty)
        => (!isFriend || overrideFriend) && (!isParty || overrideParty);

    internal static (SeString Open, SeString Close) CreateColorWrap(uint? text, uint? outline)
    {
        var open = new LSeStringBuilder();
        var close = new LSeStringBuilder();
        if (text is { } foreground)
            open.PushColorRgba(ToColor(foreground));
        if (outline is { } edge)
            open.PushEdgeColorRgba(ToColor(edge));
        if (outline.HasValue)
            close.PopEdgeColor();
        if (text.HasValue)
            close.PopColor();
        return (open.ToReadOnlySeString().ToDalamudString(), close.ToReadOnlySeString().ToDalamudString());
    }

    internal static Vector4 ToColor(uint packed)
        => new((packed & 0xFF) / 255f, ((packed >> 8) & 0xFF) / 255f, ((packed >> 16) & 0xFF) / 255f, 1f);

    public void RequestRedraw() => Interlocked.Exchange(ref _redrawRequested, 1);

    private void OnFrameworkUpdate(IFramework framework)
    {
        var config = _configService.Current;
        var settings = new Settings(config.IsNameplateColorsEnabled && !_clientState.IsPvPExcludingDen
                && (config.OverrideNameplateTextColor || config.OverrideNameplateOutlineColor),
            config.OverrideNameplateTextColor ? config.NameplateColors.Foreground : null,
            config.OverrideNameplateOutlineColor ? config.NameplateColors.Glow : null,
            config.overrideFriendColor, config.overridePartyColor);
        var changed = settings != _settings;
        _settings = settings;
        var redraw = Interlocked.Exchange(ref _redrawRequested, 0) != 0;
        var pairRefresh = Interlocked.Exchange(ref _pairRefreshRequested, 0) != 0;
        var pairsChanged = false;
        if (redraw || pairRefresh || _pairVersion != _pairs.PairStateVersion)
            pairsChanged = RefreshVisibleHashes();
        if (!_settings.Enabled && !_hasStyledNames)
            return;
        if (_renderHook == null)
        {
            // Direct game calls bypass the addon lifecycle vtable, which also changes when the addon is recreated.
            _renderHook = _interop.HookFromSignature<AtkUnitBase.Delegates.OnRequestedUpdate>(
                "4C 8B DC 41 56 48 81 EC 00 02 00 00", RenderNames);
            _renderHook.Enable();
            changed = true;
        }
        if (changed || redraw)
            RequestNativeUpdate();
        else if (pairsChanged)
            RequestPairUpdate();
    }

    private static void RequestNativeUpdate()
    {
        var stage = AtkStage.Instance();
        if (TryGetArrays(stage == null ? null : stage->AtkArrayDataHolder, out var numbers, out _))
            NameplateArrayUtility.RequestRedraw(numbers);
    }

    /// <summary>
    /// Lets the next nameplate pass run without flagging every plate.
    /// </summary>
    private static void RequestPairUpdate()
    {
        var stage = AtkStage.Instance();
        if (TryGetArrays(stage == null ? null : stage->AtkArrayDataHolder, out var numbers, out _))
            NameplateArrayUtility.RequestUpdate(numbers);
    }

    internal static bool TryGetArrays(AtkArrayDataHolder* holder, out NumberArrayData* numbers, out StringArrayData* names)
    {
        numbers = null;
        names = null;
        if (holder == null || holder->NumberArrays == null || holder->StringArrays == null
            || holder->NumberArrayCount <= (int)NumberArrayType.NamePlate
            || holder->StringArrayCount <= (int)StringArrayType.NamePlate)
            return false;

        numbers = holder->NumberArrays[(int)NumberArrayType.NamePlate];
        names = holder->StringArrays[(int)StringArrayType.NamePlate];
        return numbers != null && numbers->IntArray != null && numbers->Size >= sizeof(NamePlateNumberArray) / sizeof(int)
            && names != null && names->StringArray != null && names->Size >= 50;
    }

    private void RenderNames(AtkUnitBase* addon, NumberArrayData** numbers, StringArrayData** strings)
    {
        if (_rendering || (!_settings.Enabled && !_hasStyledNames))
        {
            _renderHook!.Original(addon, numbers, strings);
            return;
        }
        _rendering = true;
        Span<NameplateStringScope.Change> originals = stackalloc NameplateStringScope.Change[50];
        var scope = new NameplateStringScope(null, originals);
        var stageName = "native arrays";
        try
        {
            try
            {
                var stage = AtkStage.Instance();
                if (TryGetArrays(stage == null ? null : stage->AtkArrayDataHolder, out var numeric, out var names))
                {
                    stageName = "UI module";
                    var module = RaptureAtkModule.Instance();
                    if (module != null)
                    {
                        stageName = "paired names";
                        scope = new NameplateStringScope(names->StringArray, originals);
                        PrepareNames((NamePlateNumberArray*)numeric->IntArray, names, module, ref scope);
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Could not prepare nameplate colors at {stage}", stageName);
            }
            _renderHook!.Original(addon, numbers, strings);
        }
        finally
        {
            scope.Dispose();
            _rendering = false;
        }
    }

    private void PrepareNames(NamePlateNumberArray* numbers, StringArrayData* names, RaptureAtkModule* module,
        ref NameplateStringScope scope)
    {
        if (_textColor != _settings.Text || _outlineColor != _settings.Outline)
        {
            var wrap = CreateColorWrap(_settings.Text, _settings.Outline);
            _colorOpen = wrap.Open.Encode();
            _colorClose = wrap.Close.Encode();
            _textColor = _settings.Text;
            _outlineColor = _settings.Outline;
        }
        ulong seen = 0;
        _hasStyledNames = false;
        for (var i = 0; i < Math.Clamp(numbers->ActiveNamePlateCount, 0, 50); ++i)
        {
            ref var data = ref numbers->ObjectData[i];
            var slot = data.NamePlateObjectIndex;
            if ((uint)slot >= 50)
                continue;
            seen |= 1UL << slot;
            var entry = _entries[slot];
            if (!names->StringArray[i].HasValue
                || !TryGetLifetime(in data, in module->NamePlateInfoEntries[slot], out var lifetime))
            {
                if (entry != null)
                {
                    data.UpdateFlags |= 1;
                    _entries[slot] = null;
                }
                continue;
            }
            if (entry == null)
            {
                entry = new NameplateColorEntry();
                _entries[slot] = entry;
            }
            if (entry.Update(lifetime!, names->StringArray[i].AsSpan(), _textColor, _outlineColor, _colorOpen, _colorClose))
                data.UpdateFlags |= 1;
            fixed (byte* styled = entry.Bytes)
                scope.Replace(i, styled);
            _hasStyledNames = true;
        }
        for (var i = 0; i < 50; ++i)
        {
            if ((seen & (1UL << i)) == 0)
                _entries[i] = null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _framework.Update -= OnFrameworkUpdate;
            FrameworkThreadUtility.RunDuringShutdown(_framework, () =>
            {
                _disposing = true;
                try
                {
                    if (_renderHook != null && _hasStyledNames && !FrameworkUnloadUtility.IsGameFrameworkExiting())
                    {
                        var manager = RaptureAtkUnitManager.Instance();
                        var addon = manager == null ? null : manager->GetAddonByName("NamePlate");
                        var stage = AtkStage.Instance();
                        var holder = stage == null ? null : stage->AtkArrayDataHolder;
                        if (addon != null && TryGetArrays(holder, out _, out _))
                            RenderNames(addon, holder->NumberArrays, holder->StringArrays);
                    }
                }
                finally
                {
                    _renderHook?.Dispose();
                    Array.Clear(_entries);
                }
            });
        }
        base.Dispose(disposing);
    }

    private readonly record struct Settings(bool Enabled, uint? Text, uint? Outline, bool OverrideFriend, bool OverrideParty);
}

internal unsafe ref struct NameplateStringScope(CStringPointer* names, Span<NameplateStringScope.Change> changes)
{
    private readonly CStringPointer* _names = names;
    private readonly Span<Change> _changes = changes;
    private ulong _replaced;

    internal void Replace(int index, byte* value)
    {
        if ((_replaced & (1UL << index)) == 0)
            _changes[index] = new Change((nint)_names[index].Value, (nint)value);
        else
            _changes[index] = _changes[index] with { Replacement = (nint)value };
        _names[index] = value;
        _replaced |= 1UL << index;
    }

    public void Dispose()
    {
        for (var i = 0; i < _changes.Length; ++i)
        {
            if ((_replaced & (1UL << i)) != 0 && (nint)_names[i].Value == _changes[i].Replacement)
                _names[i] = (byte*)_changes[i].Original;
        }
        _replaced = 0;
    }

    internal readonly record struct Change(nint Original, nint Replacement);
}

internal sealed class NameplateColorEntry
{
    private ActorLifetimeHandle? _lifetime;
    private uint? _text;
    private uint? _outline;
    private int _nameOffset;
    private int _nameLength;
    internal byte[] Bytes { get; private set; } = [];

    internal bool Update(ActorLifetimeHandle lifetime, ReadOnlySpan<byte> name, uint? text, uint? outline,
        ReadOnlySpan<byte> open, ReadOnlySpan<byte> close)
    {
        if (ReferenceEquals(_lifetime, lifetime) && _text == text && _outline == outline
            && name.SequenceEqual(Bytes.AsSpan(_nameOffset, _nameLength)))
            return false;
        Bytes = NameplateService.WrapName(name, open, close);
        _lifetime = lifetime;
        _text = text;
        _outline = outline;
        _nameOffset = open.Length;
        _nameLength = name.Length;
        return true;
    }
}
