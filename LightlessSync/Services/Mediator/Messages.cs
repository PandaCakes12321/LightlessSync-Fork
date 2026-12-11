using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.API.Dto.Group;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Chat;
using LightlessSync.Services.Events;
using LightlessSync.Services.Images;
using LightlessSync.UI.Models;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI.Files.Models;
using Penumbra.Api.Enums;
using Pulsar.Api;
using System.Numerics;

namespace LightlessSync.Services.Mediator;

#pragma warning disable MA0048 // File name must match type name
#pragma warning disable S2094
public record SwitchToIntroUiMessage : MessageBase;
public record SwitchToMainUiMessage : MessageBase;
public record OpenMainUiMessage : MessageBase;
public record OpenSettingsUiMessage : MessageBase;
public record OpenLightfinderSettingsMessage : MessageBase;
public record LightfinderBroadcastCacheChangedMessage : MessageBase;
public record LightfinderNearbyPlayersChangedMessage : MessageBase;
public record LightfinderNearbySyncshellsChangedMessage : MessageBase;
public record OpenPerformanceSettingsMessage(PerformanceSettingsSection Section) : MessageBase;
public record OpenDiagnosticSettingsMessage() : MessageBase;
public record DalamudLoginMessage : MessageBase;
public record DalamudLogoutMessage : MessageBase;
internal record ActorTrackingResetMessage : SameThreadMessage;
public record ActorAddressTrackedMessage(
    nint Address,
    ushort ObjectIndex,
    Dalamud.Game.ClientState.Objects.Enums.ObjectKind ObjectKind,
    bool IsInGpose,
    string Name,
    string HashedContentId) : SameThreadMessage;
public record ActorAddressUntrackedMessage(
    nint Address,
    ushort ObjectIndex,
    Dalamud.Game.ClientState.Objects.Enums.ObjectKind ObjectKind,
    bool IsInGpose,
    string Name,
    string HashedContentId) : SameThreadMessage;
public record ActorAddressReplacedMessage(
    nint OldAddress,
    nint NewAddress,
    ushort ObjectIndex,
    Dalamud.Game.ClientState.Objects.Enums.ObjectKind ObjectKind,
    bool IsInGpose,
    string Name,
    string HashedContentId) : SameThreadMessage;
public record OwnedObjectTrackedMessage(nint Address, ObjectKind OwnedKind, uint OwnerEntityId) : SameThreadMessage;
public record OwnedObjectUntrackedMessage(nint Address, ObjectKind OwnedKind, uint OwnerEntityId) : SameThreadMessage;
public record OwnedObjectSlotChangedMessage(
    ObjectKind OwnedKind,
    nint PreviousAddress,
    nint CurrentAddress,
    ushort PreviousObjectIndex,
    ushort CurrentObjectIndex,
    uint PreviousOwnerEntityId,
    uint CurrentOwnerEntityId,
    string? PreviousOwnerIdent,
    string? CurrentOwnerIdent,
    ActorLifetimeHandle? PreviousLifetime = null,
    ActorLifetimeHandle? CurrentLifetime = null) : SameThreadMessage;
public record DrawObjectLinkedMessage(nint GameObject, nint DrawObject, ushort ObjectIndex) : SameThreadMessage;
public record DrawObjectUnlinkedMessage(nint GameObject, nint DrawObject) : SameThreadMessage;
public record FrameworkTickMessage : SameThreadMessage;
public record PriorityFrameworkUpdateMessage : SameThreadMessage;
public record FrameworkUpdateMessage : SameThreadMessage;
public record ClassJobChangedMessage(GameObjectHandler GameObjectHandler) : MessageBase;
public record DelayedFrameworkUpdateMessage : SameThreadMessage;
public record ZoneSwitchStartMessage : MessageBase;
public record ZoneSwitchEndMessage : MessageBase;
internal sealed record PairApplyCooldownEndedMessage : MessageBase;
public record WorldChangedMessage(ushort PreviousWorldId, ushort CurrentWorldId) : MessageBase;
public record CutsceneStartMessage : SameThreadMessage;
public record GposeStartMessage : SameThreadMessage;
public record GposeEndMessage : SameThreadMessage;

public record GposeTrackingReconciledMessage : SameThreadMessage;
public record CutsceneEndMessage : SameThreadMessage;
public record CutsceneFrameworkUpdateMessage : SameThreadMessage;
public record GlobalModFilterChangedMessage : MessageBase;
public record ConnectedMessage(ConnectionDto Connection) : SameThreadMessage;
public record DisconnectedMessage(ConnectionDisconnectReason Reason = ConnectionDisconnectReason.SessionEnded) : SameThreadMessage;
public record PenumbraModAddedMessage(string ModDirectory) : MessageBase;
public record PenumbraModDeletedMessage(string ModDirectory) : MessageBase;
public record PenumbraModMovedMessage(string PreviousModDirectory, string CurrentModDirectory) : MessageBase;
public record PenumbraModSettingChangedMessage(ModSettingChange Change) : MessageBase;

internal record PenumbraInitializedMessage(PenumbraRuntimeSession Session) : MessageBase;
internal record PenumbraCollectionsChangedMessage(PenumbraRuntimeSession Session) : SameThreadMessage;

internal record PenumbraDisposedMessage(PenumbraRuntimeSession Session) : MessageBase;

public record CriticalPluginsReadyMessage : MessageBase;
public record PenumbraRedrawMessage(IntPtr Address, int ObjTblIdx) : SameThreadMessage;
public record GlamourerChangedMessage(IntPtr Address) : MessageBase;
public record HeelsOffsetMessage : MessageBase;

public record CharacterIntegrationReadyMessage(PairChangeType Type) : MessageBase;

/// <summary>Published when an integration is disabled or unloaded so its outbound fields can be cleared.</summary>
public record CharacterIntegrationDisabledMessage(PairChangeType Type) : MessageBase;
public record PenumbraResourceLoadMessage(IntPtr GameObject, string GamePath, string FilePath) : SameThreadMessage;
public record CustomizePlusMessage(nint? Address) : MessageBase;
public record HonorificMessage(string NewHonorificTitle) : MessageBase;
public record MoodlesMessage(IntPtr Address) : MessageBase;
public record PetNamesMessage(string PetNicknamesData) : MessageBase;

public record PulsarChangedMessage(PulsarPlayerData? PlayerData) : MessageBase;
internal readonly record struct TrackedModResourceObservation(
    TransientResourceManager.ResourceObservationStamp Stamp, string GamePath, string FilePath, bool IsTransientManaged)
{
    public ObjectKind ObjectKind => Stamp.Source.ObjectKind;
}
internal sealed record TrackedModResourceObservedMessage(
    TransientResourceManager.ResourceObservationSource Source, string GamePath, long Ticket) : MessageBase;
public enum TrackedModStateChangeReason
{
    MissingBaseline,
    MissingHash,
    MappingChanged,
}
internal sealed record TrackedModStateChangedMessage(
    TransientResourceManager.ResourceObservationStamp Stamp, TrackedModStateChangeReason Reason, string GamePath, string FilePath) : SameThreadMessage
{
    public ObjectKind ObjectKind => Stamp.Source.ObjectKind;
}
public record TransientResourceChangedMessage(ObjectKind ObjectKind) : MessageBase;
public record HaltScanMessage(string Source) : SameThreadMessage;
public enum NotificationDelivery
{
    Configured,
    RequireChat,
}
public record NotificationMessage
    (string Title, string Message, NotificationType Type, TimeSpan? TimeShownOnScreen = null,
     List<LightlessNotificationAction>? Actions = null, UserData? ProfileUser = null,
     NotificationDelivery Delivery = NotificationDelivery.Configured, string? AlertKey = null) : MessageBase;
public enum PerformanceThresholdKind
{
    Performance,
    Height,
}
public record PerformanceNotificationMessage
    (string Title, string Message, UserData UserData, bool IsPaused, string PlayerName,
     PerformanceThresholdKind ThresholdKind = PerformanceThresholdKind.Performance) : MessageBase;
public record CreateCacheForObjectMessage(GameObjectHandler ObjectToCreateFor) : SameThreadMessage;
public record ClearCacheForObjectMessage(GameObjectHandler ObjectToCreateFor) : SameThreadMessage;

public record LocalOutboundStateCommittedMessage(
    IReadOnlyCollection<ObjectKind> ChangedObjectKinds,
    bool FileReplacementsInvalidated) : SameThreadMessage;

public record PairOutboundStateSeedRequestedMessage(TimeSpan Delay, string Reason, bool ForceRefresh = false) : MessageBase;
public record LocalModdedPathRefreshRequestedMessage : MessageBase;
public record LightlessNotificationMessage(LightlessNotification Notification) : MessageBase;
public record LightlessNotificationDismissMessage(string NotificationId) : MessageBase;
internal record NotificationAlertResolvedMessage(string AlertKey) : MessageBase;
public record ClearAllNotificationsMessage : MessageBase;
public record CharacterDataAnalyzedMessage : MessageBase;
public record PenumbraStartRedrawMessage(Guid OperationId, IntPtr Address) : MessageBase;
public record PenumbraEndRedrawMessage(Guid OperationId) : MessageBase;

public record HubReconnectingMessage(long Generation, Exception? Exception) : SameThreadMessage;

public record HubReconnectedMessage(long Generation, string? Arg) : SameThreadMessage;

public record HubClosedMessage(long Generation, Exception? Exception) : SameThreadMessage;
public record ResumeScanMessage(string Source) : SameThreadMessage;
public record FileCacheInitializedMessage : MessageBase;
internal record StoragePressureDetectedMessage(long RequiredFreeBytes) : MessageBase;
internal record StorageCapacityRecoveredMessage : MessageBase;
public record DownloadReadyMessage(Guid RequestId) : SameThreadMessage;
public record DownloadStartedMessage(
    string DownloadKey,
    GameObjectHandler? Handler,
    string DisplayName,
    IReadOnlyDictionary<string, FileDownloadStatus> DownloadStatus,
    DownloadProgressTotals Progress,
    string? OwnerKey = null) : MessageBase;
public record DownloadFinishedMessage(
    string DownloadKey,
    GameObjectHandler? Handler,
    long EventId,
    string? OwnerKey = null) : MessageBase;
public record DownloadClearedMessage : MessageBase;
public record UiToggleMessage(Type UiType) : MessageBase;
public record ResetUiLayoutMessage : MessageBase;
public record OpenCompactChatPanelMessage : MessageBase;
public record OpenCompactLightfinderPanelMessage : MessageBase;
public record PlayerUploadingMessage(string UploadKey, GameObjectHandler? Handler, bool IsUploading, string? OwnerKey = null) : MessageBase;
public record ClearProfileUserDataMessage(UserData? UserData = null) : MessageBase;
public record ClearProfileGroupDataMessage(GroupData? GroupData = null) : MessageBase;
public record UserDecorationUpdatedMessage(UserData UserData) : MessageBase;
public record CyclePauseMessage(UserData UserData) : MessageBase;
public record PauseMessage(UserData UserData) : MessageBase;
public record UnpauseMessage(UserData UserData) : MessageBase;
public record PairManuallyUnpausedMessage(UserData UserData) : SameThreadMessage;
public record SnoozeAutoPauseMessage(UserData UserData, int? Minutes = null) : MessageBase;
public record AddPerformanceWhitelistMessage(UserData UserData, PerformanceThresholdKind ThresholdKind) : MessageBase;
public record ShowQuickProfileOnHoverMessage(Pair Pair) : SameThreadMessage;
public record HideQuickProfileOnHoverMessage(string Uid) : SameThreadMessage;
public record CompactUiBoundsChangedMessage(Vector2 Size, Vector2 Position) : SameThreadMessage;
public record QuickProfilePlacementChangedMessage : SameThreadMessage;

public enum ProfileOpenIntent
{
    Preferred,
    QuickProfile,
    FullProfile
}

public record ProfileOpenRequestedMessage(
    UserData User,
    Pair? Pair = null,
    string? LightfinderCid = null,
    ProfileOpenIntent Intent = ProfileOpenIntent.Preferred) : MessageBase
{
    public ProfileOpenRequestedMessage(Pair pair, ProfileOpenIntent intent = ProfileOpenIntent.Preferred)
        : this(pair.UserData, pair, Intent: intent)
    {
    }
}
public record QuickProfileOpenMessage(UserData User, Pair? Pair = null, string? LightfinderCid = null) : SameThreadMessage;
public record GroupProfileOpenStandaloneMessage(GroupData Group) : MessageBase;
public record OpenGroupProfilePreviewMessage(GroupData Group) : MessageBase;
public record OpenGroupProfileEditorMessage(GroupFullInfoDto Group) : MessageBase;
public record CloseGroupProfilePreviewMessage(GroupFullInfoDto Group) : MessageBase;
public record ActiveServerChangedMessage(string ServerUrl) : SameThreadMessage;
public record LightlessConfigurationSavedMessage : MessageBase;
public record OpenSelfProfilePreviewMessage(UserData User) : MessageBase;
public record CloseSelfProfilePreviewMessage(UserData User) : MessageBase;
public record ProfileEditorToolbarStateMessage(
    UserData? User,
    bool HasChanges,
    bool IsSaving,
    string? SaveUnavailableReason,
    Vector2 EditorPosition,
    Vector2 EditorSize) : SameThreadMessage;
public record ProfileEditorQuickPreviewRequestedMessage(UserData User) : SameThreadMessage;
public record ProfileEditorSaveRequestedMessage : SameThreadMessage;
public record ProfileEditorRevertRequestedMessage : SameThreadMessage;
public record ProfileEditorToolbarClosedMessage : SameThreadMessage;
public record RemoveWindowMessage(WindowMediatorSubscriberBase Window) : MessageBase;
public record RefreshUiMessage(string? PairUid = null) : MessageBase;
public record PairListFolderStyleChangedMessage : MessageBase;
public record OpenBanUserPopupMessage(Pair PairToBan, GroupFullInfoDto GroupFullInfoDto) : MessageBase;
public record OpenBanGroupUserPopupMessage(UserData User, GroupFullInfoDto GroupFullInfo) : MessageBase;
public record OpenCensusPopupMessage() : MessageBase;
public record OpenSyncshellAdminPanel(GroupFullInfoDto GroupInfo) : MessageBase;
public record OpenPermissionWindow(Pair Pair) : MessageBase;
public record DownloadLimitChangedMessage() : SameThreadMessage;
public record PairProcessingLimitChangedMessage : SameThreadMessage;
public record PairDataChangedMessage : MessageBase;
public record PairRemovedMessage(UserData UserData) : SameThreadMessage;
public record HeightThresholdPolicyChangedMessage : MessageBase;
public record PairPerformanceMetricsChangedMessage : SameThreadMessage;
public record SoundActivityChangedMessage : MessageBase;
public record CensusUpdateMessage(byte Gender, byte RaceId, byte TribeId) : MessageBase;
public record TargetPairMessage(Pair Pair) : MessageBase;
public record PairFocusCharacterMessage(Pair Pair) : SameThreadMessage;
public record ModelDecimationCompletedMessage(string Hash, string SourcePath) : MessageBase;
public record PairOnlineMessage(PairUniqueIdentifier PairIdent) : MessageBase;
public record PairOutboundFullResendRequestedMessage(PairUniqueIdentifier PairIdent, string Reason) : MessageBase;
public record CombatStartMessage : MessageBase;
public record CombatEndMessage : MessageBase;
public record PerformanceStartMessage : MessageBase;
public record PerformanceEndMessage : MessageBase;
public record InstanceOrDutyStartMessage : MessageBase;
public record InstanceOrDutyEndMessage : MessageBase;
public record EventMessage(Event Event) : MessageBase;
public record PenumbraDirectoryChangedMessage(string? ModDirectory) : MessageBase;
public record PenumbraRedrawCharacterMessage(ICharacter Character) : SameThreadMessage;
public record GameObjectHandlerCreatedMessage(GameObjectHandler GameObjectHandler, bool IsPlayerRelated) : SameThreadMessage;
public record GameObjectHandlerDestroyedMessage(GameObjectHandler GameObjectHandler, bool IsPlayerRelated) : SameThreadMessage;
public record HaltCharaDataCreation(bool Resume = false) : SameThreadMessage;
public record GposeLobbyUserJoin(UserData UserData) : MessageBase;
public record GPoseLobbyUserLeave(UserData UserData) : MessageBase;
public record GPoseLobbyReceiveCharaData(CharaDataDownloadDto CharaDataDownloadDto) : MessageBase;
public record GPoseLobbyReceivePoseData(UserData UserData, PoseData PoseData) : MessageBase;
public record GPoseLobbyReceiveWorldData(UserData UserData, WorldData WorldData) : MessageBase;
public record OpenCharaDataHubWithFilterMessage(UserData UserData) : MessageBase;
public record BroadcastStatusChangedMessage(bool Enabled, TimeSpan? Ttl, string? Gid = null) : MessageBase;
public record UserLeftSyncshell(string gid) : MessageBase;
public record UserJoinedSyncshell(string gid) : MessageBase;
public record SyncshellBroadcastsUpdatedMessage : MessageBase;
public record PairRequestReceivedMessage(string HashedCid, string Message) : MessageBase;
public record PairRequestsUpdatedMessage : MessageBase;
public record PairDownloadStatusMessage(List<(string PlayerName, float Progress, string Status)> DownloadStatus, int QueueWaiting) : MessageBase;
public record VisibilityChange : MessageBase;
public record IntonerLayoutStateChangedMessage : MessageBase;
public record ChatChannelsUpdated : MessageBase;
public record ChatChannelMessageAdded(string ChannelKey, ChatMessageEntry Message) : MessageBase;
public record GroupCollectionChangedMessage : MessageBase;
public record LocationSharingMessage(UserData User, LocationInfo LocationInfo, DateTimeOffset ExpireAt) : MessageBase;
public record LocationShareStateChangedMessage : MessageBase;
public record MapChangedMessage(uint MapId) : MessageBase;
public record BlacklistChangedMessage : MessageBase;
public record ApplyMoodlesMessage(UserData source, string data) : MessageBase;
public record RequestApplyMoodlesMessage(nint target, string data) : MessageBase;
public record OpenCommunityBoardMessage : MessageBase;
public record OpenCreatePostingMessage : MessageBase;
public record OpenEditPostingMessage(PostingDto Posting) : MessageBase;
public record OpenPostingDetailMessage(
    PostingDto Posting,
    bool Preview = false,
    ImageAsset? Image = null,
    ImageAsset? Banner = null) : MessageBase;
public record ClosePostingDetailMessage(Guid PostingGuid, bool Preview = false) : MessageBase;
public record CommunityBoardUpdatedMessage : MessageBase;
#pragma warning restore S2094
#pragma warning restore MA0048 // File name must match type name