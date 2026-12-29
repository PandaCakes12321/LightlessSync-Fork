using LightlessSync.API.SignalR;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class PairRequestService : DisposableMediatorSubscriberBase
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PairManager _pairs;
    private readonly BlacklistService _blacklistService;
    private readonly ApiConnectionSessionSource _sessions;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly Lock _syncRoot = new();
    private readonly List<PairRequestEntry> _requests = [];
    // Accepted senders (hashed CID -> character name) whose UID is not known until the server adds the pair.
    private readonly Dictionary<string, string> _pendingAcceptedNotes = new(StringComparer.Ordinal);
    private int _displayVersion;

    internal int DisplayVersion => Volatile.Read(ref _displayVersion);

    private static readonly TimeSpan _expiration = TimeSpan.FromMinutes(5);

    public PairRequestService(
        ILogger<PairRequestService> logger,
        LightlessMediator mediator,
        DalamudUtilService dalamudUtil,
        PairManager pairs,
        BlacklistService blacklistService,
        ApiConnectionSessionSource sessions,
        ServerConfigurationManager serverConfigurationManager)
        : base(logger, mediator)
    {
        _dalamudUtil = dalamudUtil;
        _pairs = pairs;
        _blacklistService = blacklistService;
        _sessions = sessions;
        _serverConfigurationManager = serverConfigurationManager;

        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearRequests());
        Mediator.Subscribe<ActiveServerChangedMessage>(this, _ =>
        {
            // Notes are stored per server, so names waiting for the old one no longer apply.
            lock (_syncRoot)
                _pendingAcceptedNotes.Clear();
            ClearRequests();
        });

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ =>
        {
            bool removed;
            lock (_syncRoot)
            {
                removed = CleanupExpiredUnsafe();
            }

            if (removed)
            {
                Mediator.Publish(new PairRequestsUpdatedMessage());
            }

            ApplyAcceptedNotes();
        });
    }

    /// <summary>Uses the sender's character name as their note once the accepted pair arrives.</summary>
    internal void NoteAcceptedSender(string hashedCid, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(hashedCid))
            return;

        // Display names read "Name @ World"; notes hold the character name only.
        var name = (displayName ?? string.Empty).Split(" @ ", 2)[0].Trim();
        lock (_syncRoot)
            _pendingAcceptedNotes[hashedCid] = name;
    }

    private void ApplyAcceptedNotes()
    {
        KeyValuePair<string, string>[] pending;
        lock (_syncRoot)
        {
            if (_pendingAcceptedNotes.Count == 0)
                return;
            pending = [.. _pendingAcceptedNotes];
        }

        foreach (var (hashedCid, acceptedName) in pending)
        {
            if (!_pairs.TryGetOnlinePairByIdent(hashedCid, out var pair) || !pair.IsDirectlyPaired)
                continue;

            // The accepted name can be missing or just the UID/alias when the sender was out of range.
            var name = acceptedName;
            if (name.Length == 0 || string.Equals(name, pair.UserData.AliasOrUID, StringComparison.Ordinal))
                name = pair.PlayerName;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            _serverConfigurationManager.SetNoteForUidIfEmpty(pair.UserData.UID, name);
            lock (_syncRoot)
                _pendingAcceptedNotes.Remove(hashedCid);
        }
    }

    public PairRequestDisplay? RegisterIncomingRequest(string hashedCid, string messageTemplate)
    {
        ApiConnectionSession? session = _sessions.Current;
        if (string.IsNullOrWhiteSpace(hashedCid) || session is null)
            return null;

        messageTemplate ??= string.Empty;

        PairRequestEntry entry = new(hashedCid, messageTemplate, DateTime.UtcNow, session);
        lock (_syncRoot)
        {
            if (!IsActiveSession(session))
                return null;

            CleanupExpiredUnsafe();
            var index = _requests.FindIndex(r => string.Equals(r.HashedCid, hashedCid, StringComparison.Ordinal));

            if (index >= 0)
            {
                if (ReferenceEquals(_requests[index].Session, session))
                    entry.DisplayName = _requests[index].DisplayName;
                _requests[index] = entry;
            }
            else
            {
                _requests.Add(entry);
            }
            ++_displayVersion;
        }

        var display = ToDisplay(entry);

        Mediator.Publish(new PairRequestsUpdatedMessage());
        return display;
    }

    public IReadOnlyList<PairRequestDisplay> GetActiveRequests()
    {
        List<PairRequestEntry> entries;
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            if (_requests.Count == 0)
                return [];
            entries = [.. _requests.OrderByDescending(r => r.ReceivedAt)];
        }

        return [.. entries.Select(ToDisplay)];
    }

    public int GetActiveRequestCount()
    {
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            return _requests.Count;
        }
    }

    public bool RemoveRequest(string hashedCid)
        => RemoveRequests(entry => string.Equals(entry.HashedCid, hashedCid, StringComparison.Ordinal));

    public bool RemoveRequest(PairRequestDisplay request)
        => RemoveRequests(entry => entry.Id == request.Id);

    public bool HasPendingRequests() => GetActiveRequestCount() != 0;

    private bool RemoveRequests(Predicate<PairRequestEntry> matches)
    {
        lock (_syncRoot)
        {
            if (_requests.RemoveAll(matches) == 0)
                return false;

            ++_displayVersion;
        }

        Mediator.Publish(new PairRequestsUpdatedMessage());
        return true;
    }

    private PairRequestDisplay ToDisplay(PairRequestEntry entry)
    {
        var name = Volatile.Read(ref entry.DisplayName);
        if (name is null)
        {
            name = _dalamudUtil.GetTrackedPlayerDisplayName(entry.HashedCid) ?? ResolvePairDisplayName(entry.HashedCid);
            if (!string.IsNullOrEmpty(name))
            {
                lock (_syncRoot)
                {
                    if (entry.DisplayName is null)
                    {
                        Volatile.Write(ref entry.DisplayName, name);
                        ++_displayVersion;
                    }
                    else
                        name = entry.DisplayName;
                }
            }
        }

        return new(entry.HashedCid, name, FormatMessage(entry.MessageTemplate, name), entry.ReceivedAt) { Id = entry.Id };
    }

    private string ResolvePairDisplayName(string hashedCid)
    {
        if (!_pairs.TryGetOnlinePairByIdent(hashedCid, out var pair) || !string.Equals(pair.Ident, hashedCid, StringComparison.Ordinal)
            || string.IsNullOrEmpty(pair.GetPlayerNameHash()))
            return string.Empty;

        var name = pair.PlayerName;
        return string.IsNullOrWhiteSpace(name) ? pair.UserData.AliasOrUID : name;
    }

    private static string FormatMessage(string template, string displayName)
    {
        var safeName = string.IsNullOrWhiteSpace(displayName) ? "Someone" : displayName;
        if (string.IsNullOrWhiteSpace(template))
            return $"{safeName} sent you a pair request.";

        const string placeholder = "{DisplayName}";
        return template.Contains(placeholder, StringComparison.Ordinal)
            ? template.Replace(placeholder, safeName, StringComparison.Ordinal)
            : $"{safeName}: {template}";
    }

    private bool CleanupExpiredUnsafe()
    {
        int originalCount = _requests.Count;
        if (originalCount == 0)
            return false;

        var cutoff = DateTime.UtcNow - _expiration;
        for (int i = originalCount - 1; i >= 0; --i)
        {
            if (_requests[i].ReceivedAt < cutoff)
                _requests.RemoveAt(i);
        }
        if (originalCount == _requests.Count)
            return false;

        ++_displayVersion;
        return true;
    }

    public bool IsHandlingRequest(PairRequestDisplay request)
    {
        lock (_syncRoot)
            return _requests.Any(entry => entry.Id == request.Id && entry.Handling);
    }

    private PairRequestEntry? BeginRequestAction(PairRequestDisplay request)
    {
        lock (_syncRoot)
        {
            CleanupExpiredUnsafe();
            PairRequestEntry? entry = _requests.FirstOrDefault(candidate => candidate.Id == request.Id);
            if (entry is null || entry.Handling || !IsActiveSession(entry.Session))
                return null;

            entry.Handling = true;
            return entry;
        }
    }

    public async Task AcceptPairRequestAsync(PairRequestDisplay request)
    {
        PairRequestEntry? entry = BeginRequestAction(request);
        if (entry is null)
            return;

        try
        {
            await entry.Session.InvokeAsync(nameof(ILightlessHub.TryPairWithContentId), [entry.HashedCid], CancellationToken.None)
                .ConfigureAwait(false);
            NoteAcceptedSender(entry.HashedCid, request.DisplayName);
            lock (_syncRoot)
            {
                if (!IsActiveSession(entry.Session) || !_requests.Remove(entry))
                    return;

                ++_displayVersion;
            }

            Mediator.Publish(new PairRequestsUpdatedMessage());
            string displayText = string.IsNullOrEmpty(request.DisplayName) ? entry.HashedCid : request.DisplayName;
            Mediator.Publish(new NotificationMessage(
                "Pair request accepted",
                $"Sent a pair request back to {displayText}.",
                NotificationType.Info,
                TimeSpan.FromSeconds(3)));
        }
        catch (OperationCanceledException) when (entry.Session.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to accept pair request for {HashedCid}", entry.HashedCid);
            Mediator.Publish(new NotificationMessage(
                "Failed to Accept Pair Request",
                ex.Message,
                NotificationType.Error,
                TimeSpan.FromSeconds(5)));
        }
        finally
        {
            lock (_syncRoot)
                entry.Handling = false;
        }
    }

    public async Task BlacklistPairRequestAsync(PairRequestDisplay request)
    {
        PairRequestEntry? entry = BeginRequestAction(request);
        if (entry is null)
            return;

        try
        {
            if (await _blacklistService.TryBlockCIDAsync(entry.Session, entry.HashedCid).ConfigureAwait(false))
            {
                RemoveRequest(request);
            }
            else if (IsActiveSession(entry.Session))
            {
                Mediator.Publish(new NotificationMessage("Could not blacklist user",
                    "The request was not declined. Check your connection and try again.", NotificationType.Error,
                    TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            lock (_syncRoot)
                entry.Handling = false;
        }
    }

    public void DeclinePairRequest(PairRequestDisplay request)
    {
        if (!RemoveRequest(request))
            return;

        string displayName = string.IsNullOrEmpty(request.DisplayName) ? request.HashedCid : request.DisplayName;
        Mediator.Publish(new NotificationMessage("Pair request declined",
            "Declined " + displayName + "'s pending pair request.",
            NotificationType.Info,
            TimeSpan.FromSeconds(3)));
        Logger.LogDebug("Declined pair request from {HashedCid}", request.HashedCid);
    }

    private bool IsActiveSession(ApiConnectionSession session)
        => ReferenceEquals(session, _sessions.Current) && !session.Lifetime.IsCancellationRequested;

    private void ClearRequests()
    {
        lock (_syncRoot)
        {
            _requests.Clear();
            ++_displayVersion;
        }
        Mediator.Publish(new PairRequestsUpdatedMessage());
    }

    private sealed record PairRequestEntry(string HashedCid, string MessageTemplate, DateTime ReceivedAt, ApiConnectionSession Session)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool Handling { get; set; }
        public string? DisplayName;
    }

    public readonly record struct PairRequestDisplay(string HashedCid, string DisplayName, string Message, DateTime ReceivedAt)
    {
        internal Guid Id { get; init; }
        internal string SenderName => string.IsNullOrEmpty(DisplayName) ? "Unknown User" : DisplayName;
    }
}
