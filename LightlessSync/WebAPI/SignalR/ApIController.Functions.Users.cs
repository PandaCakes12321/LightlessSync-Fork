using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Chat;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Profile;
using LightlessSync.API.Dto.User;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using System.Text;

namespace LightlessSync.WebAPI;

#pragma warning disable MA0040
public partial class ApiController
{
    internal Task<bool> TryPushSelectedCharacterData(CharacterData data, List<UserData> recipients)
    {
        return PushCharacterData(data, recipients);
    }

    internal Task<bool> TryPushSelectedVisualBatch(PairOutboundDto<PairVisualDeltaDto> dto)
    {
        return TryPairPushVisualDelta(dto);
    }

    internal Task<bool> TryPushSelectedMods(UserModDataMessageDto dto)
    {
        return TryPairPushModDelta(dto);
    }

    internal Task<bool> TryPushSelectedCharacterData(ApiConnectionSession session, CharacterData data,
        List<UserData> recipients, CancellationToken cancellationToken)
    {
        return TryPushSelectedCharacterDataExactAsync(session, data, recipients, cancellationToken);
    }

    internal Task<bool> TryPushSelectedVisualBatch(ApiConnectionSession session, PairOutboundDto<PairVisualDeltaDto> dto,
        CancellationToken cancellationToken)
    {
        return TryPushPairSyncPayloadExactAsync(session, nameof(PairPushVisualDelta), dto.Recipients, dto, cancellationToken,
            "visual delta");
    }

    internal Task<bool> TryPushSelectedMods(ApiConnectionSession session, UserModDataMessageDto dto,
        CancellationToken cancellationToken)
    {
        return TryPushPairSyncPayloadExactAsync(session, nameof(PairPushModDelta), dto.Recipients, dto, cancellationToken,
            "mod delta");
    }

    public async Task<bool> PushCharacterData(
        CharacterData data,
        List<UserData> visibleCharacters)
    {
        var recipients = new List<UserData>(visibleCharacters);
        if (!IsConnected || recipients.Count == 0) return false;

        try
        {
            return await PushCharacterDataInternal(data, recipients).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("Upload operation was cancelled");
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during upload of files");
            return false;
        }
    }

    public async Task UserAddPair(UserDto user)
    {
        if (!IsConnected) return;
        await _lightlessHub!.SendAsync(nameof(UserAddPair), user).ConfigureAwait(false);
    }

    public async Task TryPairWithContentId(string otherCid)
    {
        if (!IsConnected) return;
        await _lightlessHub!.SendAsync(nameof(TryPairWithContentId), otherCid).ConfigureAwait(false);
    }

    public async Task UpdateChatPresence(ChatPresenceUpdateDto presence)
    {
        if (!IsConnected || _lightlessHub is null) return;
        await _lightlessHub.InvokeAsync(nameof(UpdateChatPresence), presence).ConfigureAwait(false);
    }

    public async Task SendChatMessage(ChatSendRequestDto request)
    {
        if (!IsConnected || _lightlessHub is null) return;
        await _lightlessHub.InvokeAsync(nameof(SendChatMessage), request).ConfigureAwait(false);
    }

    public async Task ReportChatMessage(ChatReportSubmitDto request)
    {
        if(!IsConnected || _lightlessHub is null) return;
        await _lightlessHub.InvokeAsync(nameof(ReportChatMessage), request).ConfigureAwait(false);
    }

    public async Task SetChatParticipantMute(ChatParticipantMuteRequestDto request)
    {
        if (!IsConnected || _lightlessHub is null) return;
        await _lightlessHub.InvokeAsync(nameof(SetChatParticipantMute), request).ConfigureAwait(false);
    }
    public async Task SetBroadcastStatus(bool enabled, GroupBroadcastRequestDto? groupDto = null)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(SetBroadcastStatus), enabled, groupDto).ConfigureAwait(false);
    }

    public async Task<BroadcastStatusInfoDto?> IsUserBroadcasting(string hashedCid)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<BroadcastStatusInfoDto?>(nameof(IsUserBroadcasting), hashedCid).ConfigureAwait(false);
    }

    public async Task<BroadcastStatusBatchDto?> AreUsersBroadcasting(List<string> hashedCids)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<BroadcastStatusBatchDto?>(nameof(AreUsersBroadcasting), hashedCids).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UserBlacklistDto>> UserGetBlacklistedUsers()
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<IReadOnlyList<UserBlacklistDto>>(nameof(UserGetBlacklistedUsers)).ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<UserBlacklistDto>> UserGetBlacklistedUsers(
        ApiConnectionSession session,
        CancellationToken cancellationToken)
        => session.InvokeAsync<IReadOnlyList<UserBlacklistDto>>(
            nameof(UserGetBlacklistedUsers),
            [],
            cancellationToken);

    public async Task TryUserBlacklistByHashedCid(string targetHashedCid)
    {
        if (!IsConnected || _lightlessHub is null) return;
        await _lightlessHub!.InvokeAsync(nameof(TryUserBlacklistByHashedCid), targetHashedCid).ConfigureAwait(false);
    }

    internal Task TryUserBlacklistByHashedCid(
        ApiConnectionSession session,
        string targetHashedCid,
        CancellationToken cancellationToken)
        => session.InvokeAsync(
            nameof(TryUserBlacklistByHashedCid),
            [targetHashedCid],
            cancellationToken);

    public async Task UserBlacklist(string targetUid)
    {
        if (!IsConnected || _lightlessHub is null) return;
        await _lightlessHub!.InvokeAsync(nameof(UserBlacklist), targetUid).ConfigureAwait(false);
    }

    internal Task UserBlacklist(
        ApiConnectionSession session,
        string targetUid,
        CancellationToken cancellationToken)
        => session.InvokeAsync(nameof(UserBlacklist), [targetUid], cancellationToken);

    public async Task UserUnblacklist(string targetUid)
    {
        if (!IsConnected || _lightlessHub is null) return;
        await _lightlessHub!.InvokeAsync(nameof(UserUnblacklist), targetUid).ConfigureAwait(false);
    }

    internal Task UserUnblacklist(
        ApiConnectionSession session,
        string targetUid,
        CancellationToken cancellationToken)
        => session.InvokeAsync(nameof(UserUnblacklist), [targetUid], cancellationToken);

    public async Task<TimeSpan?> GetBroadcastTtl()
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<TimeSpan?>(nameof(GetBroadcastTtl)).ConfigureAwait(false);
    }

    public async Task UserDelete()
    {
        CheckConnection();
        await _lightlessHub!.SendAsync(nameof(UserDelete)).ConfigureAwait(false);
        await CreateConnectionsAsync().ConfigureAwait(false);
    }

    public async Task<List<OnlineUserIdentDto>> UserGetOnlinePairs(CensusDataDto? censusDataDto)
    {
        return await _lightlessHub!.InvokeAsync<List<OnlineUserIdentDto>>(nameof(UserGetOnlinePairs), censusDataDto).ConfigureAwait(false);
    }

    public async Task<List<UserFullPairDto>> UserGetPairedClients()
    {
        return await _lightlessHub!.InvokeAsync<List<UserFullPairDto>>(nameof(UserGetPairedClients)).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<TemporarySyncPairDto>> TemporarySyncUpdateClaims(TemporarySyncClaimDto dto)
    {
        var session = ConnectionSession
            ?? throw new InvalidOperationException("No connected API session is available.");
        return TemporarySyncUpdateClaims(session, dto, CancellationToken.None);
    }

    internal Task<IReadOnlyList<TemporarySyncPairDto>> TemporarySyncUpdateClaims(
        ApiConnectionSession session,
        TemporarySyncClaimDto dto,
        CancellationToken cancellationToken)
        => session.InvokeAsync<IReadOnlyList<TemporarySyncPairDto>>(
            nameof(TemporarySyncUpdateClaims), [dto], cancellationToken);

    public Task<TemporarySyncClaimUpdateResultDto> TemporarySyncUpdateClaimsV2(TemporarySyncClaimDto dto)
    {
        var session = ConnectionSession
            ?? throw new InvalidOperationException("No connected API session is available.");
        return TemporarySyncUpdateClaimsV2(session, dto, CancellationToken.None);
    }

    internal Task<TemporarySyncClaimUpdateResultDto> TemporarySyncUpdateClaimsV2(
        ApiConnectionSession session,
        TemporarySyncClaimDto dto,
        CancellationToken cancellationToken)
        => session.InvokeAsync<TemporarySyncClaimUpdateResultDto>(
            nameof(TemporarySyncUpdateClaimsV2), [dto], cancellationToken);

    public Task<IReadOnlyList<TemporarySyncPairDto>> TemporarySyncClearClaims(TemporarySyncSource source)
    {
        var session = ConnectionSession
            ?? throw new InvalidOperationException("No connected API session is available.");
        return TemporarySyncClearClaims(session, source, CancellationToken.None);
    }

    internal Task<IReadOnlyList<TemporarySyncPairDto>> TemporarySyncClearClaims(
        ApiConnectionSession session,
        TemporarySyncSource source,
        CancellationToken cancellationToken)
        => session.InvokeAsync<IReadOnlyList<TemporarySyncPairDto>>(
            nameof(TemporarySyncClearClaims), [source], cancellationToken);

    internal Task<TemporarySyncClaimUpdateResultDto> SubmitTemporarySyncClaimAsync(
        ApiConnectionSession session,
        TemporarySyncClaimDto claim,
        CancellationToken cancellationToken)
        => claim.ObservedHashedCids.Count == 0
            ? ClearTemporarySyncClaimAsync(session, claim, cancellationToken)
            : TemporarySyncUpdateClaimsV2(session, claim, cancellationToken);

    private async Task<TemporarySyncClaimUpdateResultDto> ClearTemporarySyncClaimAsync(
        ApiConnectionSession session, TemporarySyncClaimDto claim, CancellationToken cancellationToken)
    {
        try
        {
            var pairs = await TemporarySyncClearClaims(session, claim.Source, cancellationToken).ConfigureAwait(false);
            return new TemporarySyncClaimUpdateResultDto
            {
                Status = TemporarySyncClaimUpdateStatus.Accepted,
                Pairs = [.. pairs],
            };
        }
        catch (HubException) when (claim.Source == TemporarySyncSource.Party && !session.Lifetime.IsCancellationRequested)
        {
            // Older servers can reject a clear when the claim has already expired.
            // An empty replacement returns the repair snapshot for those servers.
            return await TemporarySyncUpdateClaimsV2(session, claim, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<UserProfileDto> UserGetProfile(UserDto dto)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<UserProfileDto>(nameof(UserGetProfile), dto).ConfigureAwait(false);
    }

    public async Task<UserProfileDto?> UserGetLightfinderProfile(string hashedCid)
    {
        CheckConnection();
        return await _lightlessHub!.InvokeAsync<UserProfileDto?>(nameof(UserGetLightfinderProfile), hashedCid).ConfigureAwait(false);
    }

    public async Task UserPushData(UserCharaDataMessageDto dto)
        => _ = await TryUserPushDataAsync(dto).ConfigureAwait(false);

    public async Task PairPushVisualDelta(PairOutboundDto<PairVisualDeltaDto> dto)
        => _ = await TryPushPairSyncPayloadAsync(nameof(PairPushVisualDelta), dto.Recipients, dto).ConfigureAwait(false);

    public async Task PairPushVisualSingle(PairOutboundDto<PairVisualDeltaDto> dto)
        => _ = await TryPushPairSyncPayloadAsync(nameof(PairPushVisualSingle), dto.Recipients, dto).ConfigureAwait(false);

    public async Task PairPushModDelta(UserModDataMessageDto dto)
        => _ = await TryPushPairSyncPayloadAsync(nameof(PairPushModDelta), dto.Recipients, dto).ConfigureAwait(false);

    public async Task<bool> TryPairPushVisualSingle(PairOutboundDto<PairVisualDeltaDto> dto)
    {
        try
        {
            if (!await TryPushPairSyncPayloadAsync(nameof(PairPushVisualSingle), dto.Recipients, dto).ConfigureAwait(false))
            {
                return false;
            }

            if (dto.Payload.TryGetSingleEntry(out var entry) && entry is not null)
            {
                Logger.LogInformation(
                    "Pushing pair visual single {type} for {targetObject} to {count} users",
                    entry.Type,
                    entry.TargetObject,
                    dto.Recipients.Count);
            }
            else
            {
                Logger.LogInformation(
                    "Pushing pair visual single with {entries} entries to {count} users",
                    dto.Payload.Entries.Count,
                    dto.Recipients.Count);
            }

            return true;
        }
        catch (Exception ex) when (HubExceptionClassifier.IsMissingMethod(ex))
        {
            Logger.LogDebug("PairPushVisualSingle route unavailable on server, falling back to visual batch or full push");
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to Push visual data single");
            return false;
        }
    }

    public async Task<bool> TryPairPushVisualDelta(PairOutboundDto<PairVisualDeltaDto> dto)
    {
        try
        {
            if (!await TryPushPairSyncPayloadAsync(nameof(PairPushVisualDelta), dto.Recipients, dto).ConfigureAwait(false))
            {
                return false;
            }

            Logger.LogInformation(
                "Pushing pair visual batch with {entries} entries to {count} users",
                dto.Payload.Entries.Count,
                dto.Recipients.Count);
            return true;
        }
        catch (Exception ex) when (HubExceptionClassifier.IsMissingMethod(ex))
        {
            Logger.LogDebug("PairPushVisualDelta route unavailable on server, falling back to full push");
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to Push visual data batch");
            return false;
        }
    }

    public async Task<bool> TryPairPushModDelta(UserModDataMessageDto dto)
    {
        try
        {
            if (!await TryPushPairSyncPayloadAsync(nameof(PairPushModDelta), dto.Recipients, dto).ConfigureAwait(false))
            {
                return false;
            }

            var replacementCount = 0;
            foreach (var replacements in dto.ModData.FileReplacements.Values)
            {
                replacementCount += replacements.Count;
            }

            Logger.LogInformation(
                "Pushing pair mod delta with {objects} objects and {replacements} files to {count} users (manipulation={manipulation})",
                dto.ModData.FileReplacements.Count,
                replacementCount,
                dto.Recipients.Count,
                dto.HasManipulationUpdate);
            return true;
        }
        catch (Exception ex) when (HubExceptionClassifier.IsMissingMethod(ex))
        {
            Logger.LogDebug("PairPushModDelta route unavailable on server, falling back to full push");
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to Push mod data");
            return false;
        }
    }

    public async Task SetBulkPermissions(BulkPermissionsDto dto)
    {
        await TrySetBulkPermissionsAsync(dto).ConfigureAwait(false);
    }

    private async Task<bool> TrySetBulkPermissionsAsync(BulkPermissionsDto dto)
    {
        List<string> trackedPauseRequestUids = [];
        try
        {
            CheckConnection();
            trackedPauseRequestUids = TrackBulkPauseRequests(dto);
            await _lightlessHub!.InvokeAsync(nameof(SetBulkPermissions), dto).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException ex)
        {
            CancelTrackedPauseRequests(trackedPauseRequestUids);
            if (IsExpectedConnectionCancellation())
            {
                Logger.LogDebug(ex, "Set permissions cancelled during connection shutdown");
            }
            else
            {
                Logger.LogWarning(ex, "Set permissions cancelled");
            }

            return false;
        }
        catch (Exception ex)
        {
            CancelTrackedPauseRequests(trackedPauseRequestUids);
            Logger.LogWarning(ex, "Failed to set permissions");
            return false;
        }
    }

    public async Task UserRemovePair(UserDto userDto)
    {
        if (!IsConnected) return;
        await _lightlessHub!.SendAsync(nameof(UserRemovePair), userDto).ConfigureAwait(false);
    }

    public async Task UserSetPairPermissions(UserPermissionsDto userPermissions)
    {
        await TryUserSetPairPermissionsAsync(userPermissions).ConfigureAwait(false);
    }

    private Task<bool> TryUserSetPairPermissionsAsync(UserPermissionsDto userPermissions)
    {
        return TrySetBulkPermissionsAsync(new(new(StringComparer.Ordinal)
        {
            { userPermissions.User.UID, userPermissions.Permissions }
        }, new(StringComparer.Ordinal)));
    }

    private async Task<bool> TryUserSetPairPermissionsAsync(ApiConnectionSession session, UserPermissionsDto userPermissions,
        CancellationToken cancellationToken)
    {
        List<string> trackedPauseRequestUids = [];
        try
        {
            if (!ReferenceEquals(session, ConnectionSession))
            {
                return false;
            }

            var dto = new BulkPermissionsDto(
                new Dictionary<string, UserPermissions>(StringComparer.Ordinal)
                {
                    { userPermissions.User.UID, userPermissions.Permissions }
                }, new Dictionary<string, GroupUserPreferredPermissions>(StringComparer.Ordinal));
            trackedPauseRequestUids = TrackBulkPauseRequests(dto);
            await session.InvokeAsync(nameof(SetBulkPermissions), [dto], cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException ex)
        {
            CancelTrackedPauseRequests(trackedPauseRequestUids);
            if (IsExpectedConnectionCancellation())
            {
                Logger.LogDebug(ex, "Set permissions cancelled during connection shutdown");
            }
            else
            {
                Logger.LogWarning(ex, "Set permissions cancelled");
            }

            return false;
        }
        catch (Exception ex)
        {
            CancelTrackedPauseRequests(trackedPauseRequestUids);
            Logger.LogWarning(ex, "Failed to set permissions");
            return false;
        }
    }

    private List<string> TrackBulkPauseRequests(BulkPermissionsDto dto)
    {
        var trackedUids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (uid, permissions) in dto.AffectedUsers)
        {
            TrackPauseRequest(uid, permissions.IsPaused(), trackedUids);
        }

        if (dto.AffectedGroups.Count == 0)
        {
            return trackedUids.ToList();
        }

        var snapshot = _pairManager.GetCollectionView();
        foreach (var (gid, permissions) in dto.AffectedGroups)
        {
            if (!snapshot.GroupsByGid.TryGetValue(gid, out var groupInfo)
                || !snapshot.GroupPairs.TryGetValue(groupInfo, out var groupPairs))
            {
                continue;
            }

            foreach (var pair in groupPairs)
            {
                if (pair.UserPair.OwnPermissions.IsSticky())
                {
                    continue;
                }

                TrackPauseRequest(pair.UserData.UID, permissions.IsPaused(), trackedUids);
            }
        }

        return trackedUids.ToList();
    }

    private void TrackPauseRequest(string uid, bool paused, HashSet<string> trackedUids)
    {
        if (_pauseService.TryTrackPauseRequest(uid, paused))
            trackedUids.Add(uid);
    }

    private void CancelTrackedPauseRequests(IEnumerable<string> trackedUids)
    {
        foreach (var uid in trackedUids)
        {
            _pauseService.CancelPauseRequest(uid);
        }
    }

    private bool IsExpectedConnectionCancellation()
        => ConnectionSession?.Lifetime.IsCancellationRequested != false
            || (_serverManager.CurrentServer?.FullPause ?? false)
            || ServerState is ServerState.Disconnecting or ServerState.Disconnected or ServerState.Offline;

    public Task UserSetProfile(UserProfileDto userDescription)
        => UserSetProfile(userDescription, CancellationToken.None);

    public async Task UserSetProfile(UserProfileDto userDescription, CancellationToken cancellationToken)
    {
        CheckConnection();
        await _lightlessHub!
            .InvokeAsync(nameof(UserSetProfile), userDescription, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UserUpdateVanityColors(UserVanityColorsDto dto)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(UserUpdateVanityColors), dto).ConfigureAwait(false);
    }

    public async Task UserUpdateDefaultPermissions(DefaultPermissionsDto defaultPermissionsDto)
    {
        CheckConnection();
        await _lightlessHub!.InvokeAsync(nameof(UserUpdateDefaultPermissions), defaultPermissionsDto).ConfigureAwait(false);
    }

    private async Task<bool> PushCharacterDataInternal(
        CharacterData character,
        List<UserData> visibleCharacters)
    {
        Logger.LogInformation("Pushing character data for {hash} to {charas}", character.DataHash.Value, string.Join(", ", visibleCharacters.Select(c => c.AliasOrUID)));
        StringBuilder sb = new();
        foreach (var kvp in character.FileReplacements.ToList())
        {
            sb.AppendLine($"FileReplacements for {kvp.Key}: {kvp.Value.Count}");
        }
        foreach (var item in character.GlamourerData)
        {
            sb.AppendLine($"GlamourerData for {item.Key}: {!string.IsNullOrEmpty(item.Value)}");
        }
        Logger.LogDebug("Chara data contained: {nl} {data}", Environment.NewLine, sb.ToString());

        CensusDataDto? censusDto = null;
        if (_serverManager.SendCensusData && _lastCensus != null)
        {
            var world = _dalamudUtil.GetWorldId();
            censusDto = new((ushort)world, _lastCensus.RaceId, _lastCensus.TribeId, _lastCensus.Gender);
            Logger.LogDebug("Attaching Census Data: {data}", censusDto);
        }

        return await TryUserPushDataAsync(new UserCharaDataMessageDto(visibleCharacters, character, censusDto)).ConfigureAwait(false);
    }

    private async Task<bool> TryPushSelectedCharacterDataExactAsync(ApiConnectionSession session, CharacterData character,
        List<UserData> recipients, CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            return false;
        }

        CensusDataDto? censusDto = null;
        if (_serverManager.SendCensusData && _lastCensus != null)
        {
            censusDto = new CensusDataDto((ushort)_dalamudUtil.GetWorldId(), _lastCensus.RaceId, _lastCensus.TribeId,
                _lastCensus.Gender);
        }

        Logger.LogInformation("Pushing character data for {hash} to {charas}", character.DataHash.Value,
            string.Join(", ", recipients.Select(static recipient => recipient.AliasOrUID)));
        return await TryPushPairSyncPayloadExactAsync(session, nameof(UserPushData), recipients,
                new UserCharaDataMessageDto(recipients, character, censusDto), cancellationToken, "full character data")
            .ConfigureAwait(false);
    }

    private async Task<bool> TryPushPairSyncPayloadExactAsync<T>(ApiConnectionSession session, string method,
        List<UserData> recipients, T payload, CancellationToken cancellationToken, string description) where T : notnull
    {
        if (recipients.Count == 0)
        {
            return false;
        }

        try
        {
            await session.InvokeAsync(method, [payload], cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (HubExceptionClassifier.IsMissingMethod(exception))
        {
            Logger.LogDebug("Pair {description} route unavailable on server", description);
            return false;
        }
    }

    private async Task<bool> TryUserPushDataAsync(UserCharaDataMessageDto dto)
    {
        try
        {
            return await TryPushPairSyncPayloadAsync(nameof(UserPushData), dto.Recipients, dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to Push character data");
            return false;
        }
    }

    private async Task<bool> TryPushPairSyncPayloadAsync<T>(string method, List<UserData> recipients, T payload)
        where T : notnull
    {
        if (recipients.Count == 0)
        {
            return false;
        }

        await _lightlessHub!.InvokeAsync(method, payload).ConfigureAwait(false);
        return true;
    }

    public Task UpdateLocation(LocationDto locationDto, bool offline = false)
    {
        ApiConnectionSession? session = ConnectionSession;
        return session is null ? Task.CompletedTask : UpdateLocation(session, locationDto, CancellationToken.None, offline);
    }

    internal async Task<bool> UpdateLocation(ApiConnectionSession session, LocationDto locationDto,
        CancellationToken cancellationToken, bool offline = false)
    {
        if (!IsConnected || !IsCurrentConnectionSession(session)) return false;
        await session.SendAsync(nameof(UpdateLocation), [locationDto, offline], cancellationToken).ConfigureAwait(false);
        return !cancellationToken.IsCancellationRequested && IsCurrentConnectionSession(session);
    }
    public async Task<(List<LocationWithTimeDto>, List<SharingStatusDto>)> RequestAllLocationInfo()
    {
        if (!IsConnected) return ([],[]);
        return await _lightlessHub!.InvokeAsync<(List<LocationWithTimeDto>, List<SharingStatusDto>)>(nameof(RequestAllLocationInfo)).ConfigureAwait(false);
    }
    public async Task<bool> ToggleLocationSharing(LocationSharingToggleDto dto)
    {
        if (!IsConnected) return false;
        return await _lightlessHub!.InvokeAsync<bool>(nameof(ToggleLocationSharing), dto).ConfigureAwait(false);
    }

    public async Task ApplyMoodles(UserData target, string data)
    {
        if (!IsConnected) return;
        await _lightlessHub!.InvokeAsync(nameof(ApplyMoodles), target, data).ConfigureAwait(false);
    }

    private async Task RequestApplyMoodles(nint target, string data)
    {
       var (success, hashedCID) = await _dalamudUtil.TryGetHashedCIDFromAddressAsync(target).ConfigureAwait(false);
       if (!success) return;

       var pair = _pairManager.GetPairByHashedCID(hashedCID);
       if (pair is null) return;
       if (!pair.IsVisible) return;
       await ApplyMoodles(pair.UserData, data);
    }
}
#pragma warning restore MA0040
