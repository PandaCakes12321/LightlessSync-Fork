using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using LightlessSync.UI;
using LightlessSync.UI.Models;
using LightlessSync.UI.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotificationType = LightlessSync.LightlessConfiguration.Models.NotificationType;

namespace LightlessSync.Services;

public class NotificationService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly ILogger<NotificationService> _logger;
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly BlacklistService _blacklistService;
    private readonly INotificationManager _notificationManager;
    private readonly IChatGui _chatGui;
    private readonly ICondition _condition;
    private readonly PairRequestService _pairRequestService;
    private readonly HashSet<string> _shownPairRequestNotifications = [];
    private readonly PairUiService _pairUiService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly NotificationAlertRegistry _alertRegistry = new();
    private int _stopped;

    public NotificationService(
        ILogger<NotificationService> logger,
        LightlessConfigService configService,
        DalamudUtilService dalamudUtilService,
        INotificationManager notificationManager,
        IChatGui chatGui,
        ICondition condition,
        LightlessMediator mediator,
        PairRequestService pairRequestService,
        PairUiService pairUiService,
        BlacklistService blacklistService,
        PlayerPerformanceConfigService playerPerformanceConfigService) : base(logger, mediator)
    {
        _logger = logger;
        _configService = configService;
        _dalamudUtilService = dalamudUtilService;
        _notificationManager = notificationManager;
        _chatGui = chatGui;
        _condition = condition;
        _pairRequestService = pairRequestService;
        _pairUiService = pairUiService;
        _blacklistService = blacklistService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Mediator.Subscribe<NotificationMessage>(this, msg => RunOnFramework(() => HandleNotificationMessage(msg)));
        Mediator.Subscribe<PairRequestReceivedMessage>(this, msg => RunOnFramework(() => HandlePairRequestReceived(msg)));
        Mediator.Subscribe<PairRequestsUpdatedMessage>(this, _ => RunOnFramework(HandlePairRequestsUpdated));
        Mediator.Subscribe<PairDownloadStatusMessage>(this, msg => RunOnFramework(() => HandlePairDownloadStatus(msg)));
        Mediator.Subscribe<PerformanceNotificationMessage>(this, msg => RunOnFramework(() => HandlePerformanceNotification(msg)));
        Mediator.Subscribe<NotificationAlertResolvedMessage>(this, msg => RunOnFramework(() => HandleAlertResolved(msg)));
        Mediator.Subscribe<DalamudLoginMessage>(this, _ => RunOnFramework(() => HandleLoginState(true)));
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => RunOnFramework(() => HandleLoginState(false)));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _stopped, 1);
        UnsubscribeAll();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _stopped, 1);
        base.Dispose(disposing);
    }

    private void RunOnFramework(Action action)
    {
        if (Volatile.Read(ref _stopped) != 0)
            return;

        _ = RunOnFrameworkAsync(action, MediatorExecutionScope.Capture());
    }

    private async Task RunOnFrameworkAsync(Action action, IMediatorExecutionGuard? guard)
    {
        try
        {
            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (Volatile.Read(ref _stopped) != 0)
                    return;

                if (guard is null)
                    action();
                else
                    guard.TryRun(action);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to display notification");
        }
    }

    public void ShowNotification(string title, string message, NotificationType type = NotificationType.Info,
        TimeSpan? duration = null, List<LightlessNotificationAction>? actions = null, uint? soundEffectId = null,
        UserData? profileUser = null)
        => ShowNotificationCore(title, message, type, duration, actions, soundEffectId, profileUser, null, false);

    private void ShowNotificationCore(string title, string message, NotificationType type, TimeSpan? duration,
        List<LightlessNotificationAction>? actions, uint? soundEffectId, UserData? profileUser, string? id,
        bool isActiveAlert)
    {
        var notification = CreateNotification(title, message, type, duration, actions, soundEffectId, profileUser, id,
            isActiveAlert);

        RunOnFramework(() =>
        {
            if (_configService.Current.AutoDismissOnAction && notification.Actions.Count != 0)
            {
                WrapActionsWithAutoDismiss(notification);
            }

            if (_condition[ConditionFlag.InCombat] && !_configService.Current.ShowNotificationInCombat)
            {
                _logger.LogInformation("In combat - skipping notification: {Title} - {Message}", title, message);
                return;
            }

            PublishNotification(notification);
        });
    }

    private LightlessNotification CreateNotification(string title, string message, NotificationType type,
        TimeSpan? duration, List<LightlessNotificationAction>? actions, uint? soundEffectId, UserData? profileUser,
        string? id, bool isActiveAlert)
    {
        return new LightlessNotification
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Title = title,
            Message = message,
            Type = type,
            Duration = duration ?? GetDefaultDurationForType(type),
            IsActiveAlert = isActiveAlert,
            Actions = actions?.Select(static action => action.Clone()).ToList() ?? [],
            SoundEffectId = GetSoundEffectId(type, soundEffectId),
            ShowProgress = _configService.Current.ShowNotificationProgress,
            CreatedAt = DateTime.UtcNow,
            ProfileUser = profileUser
        };
    }

    private void WrapActionsWithAutoDismiss(LightlessNotification notification)
    {
        foreach (var action in notification.Actions)
        {
            var originalOnClick = action.OnClick;
            action.OnClick = (n) =>
            {
                originalOnClick(n);
                if (_configService.Current.AutoDismissOnAction)
                {
                    DismissNotification(n);
                }
            };
        }
    }

    private static void DismissNotification(LightlessNotification notification)
    {
        notification.IsDismissed = true;
        notification.IsAnimatingOut = true;
    }

    public void ShowPairRequestNotification(string senderName, string senderId, Action onAccept, Action onDecline, Action onBlacklist, Action? onTarget = null)
    {
        RunOnFramework(() =>
        {
            var location = GetNotificationLocation(NotificationType.PairRequest);

            if ((location == NotificationLocation.LightlessUi || location == NotificationLocation.ChatAndLightlessUi)
                && _configService.Current.UseLightlessNotifications
                && _configService.Current.ShowPairRequestNotificationActions)
            {
                if (location == NotificationLocation.ChatAndLightlessUi)
                    ShowChat(new NotificationMessage("Pair Request Received", $"{senderName} wants to directly pair with you.", NotificationType.PairRequest));

                var notification = new LightlessNotification
                {
                    Id = $"pair_request_{senderId}",
                    Title = "Pair Request Received",
                    Message = $"{senderName} wants to directly pair with you.",
                    Type = NotificationType.PairRequest,
                    Duration = TimeSpan.FromSeconds(_configService.Current.PairRequestDurationSeconds),
                    SoundEffectId = GetSoundEffectId(NotificationType.PairRequest, null),
                    Actions = CreatePairRequestActions(onAccept, onDecline, onBlacklist, onTarget),
                };

                PublishNotification(notification);
            }
            else if (location != NotificationLocation.Nowhere)
            {
                HandleNotificationMessage(new NotificationMessage("Pair Request Received", $"{senderName} wants to directly pair with you.", NotificationType.PairRequest));
            }
        });
    }

    private List<LightlessNotificationAction> CreatePairRequestActions(
        Action onAccept,
        Action onDecline,
        Action onBlacklist,
        Action? onTarget = null)
    {
        var actions = CreatePairRequestActionsCore(onAccept, onDecline, onBlacklist);
        // (Target: picks the sender out in the crowd - right after Accept, so it's easy to find)
        if (onTarget != null)
        {
            actions.Insert(1, new()
            {
                Id = "target",
                Label = "Target",
                Icon = FontAwesomeIcon.Crosshairs,
                Color = UIColors.Get("LightlessBlue"),
                OnClick = (n) =>
                {
                    // (the request stays up: you can still accept, decline or blacklist after looking at them)
                    onTarget();
                }
            });
        }
        return actions;
    }

    private List<LightlessNotificationAction> CreatePairRequestActionsCore(
        Action onAccept,
        Action onDecline,
        Action onBlacklist)
    {
        return new List<LightlessNotificationAction>
    {
        new()
        {
            Id = "accept",
            Label = "Accept",
            Icon = FontAwesomeIcon.Check,
            Color = UIColors.Get("LightlessGreen"),
            IsPrimary = true,
            OnClick = (n) =>
            {
                _logger.LogInformation("Pair request accepted");
                onAccept();
                DismissNotification(n);
            }
        },
        new()
        {
            Id = "decline",
            Label = "Decline",
            Icon = FontAwesomeIcon.Times,
            Color = UIColors.Get("DimRed"),
            IsDestructive = true,
            OnClick = (n) =>
            {
                _logger.LogInformation("Pair request declined");
                onDecline();
                DismissNotification(n);
            }
        },
        new()
        {
            Id = "blacklist",
            Label = "Blacklist",
            Icon = FontAwesomeIcon.Ban,
            Color = UIColors.Get("DimRed"),
            IsDestructive = true,
            OnClick = (n) =>
            {
                onBlacklist();
                DismissNotification(n);
            },
        },
    };
    }

    public void ShowDownloadCompleteNotification(string fileName, int fileCount, Action? onOpenFolder = null)
    {
        RunOnFramework(() =>
        {
            var notification = new LightlessNotification
            {
                Title = "Download Complete",
                Message = FormatDownloadCompleteMessage(fileName, fileCount),
                Type = NotificationType.Info,
                Duration = TimeSpan.FromSeconds(8),
                Actions = CreateDownloadCompleteActions(onOpenFolder),
                SoundEffectId = GetSoundEffectId(NotificationType.Info, null)
            };

            PublishNotification(notification);
        });
    }

    private static string FormatDownloadCompleteMessage(string fileName, int fileCount)
    {
        return fileCount > 1
            ? $"Downloaded {fileCount} files successfully."
            : $"Downloaded {fileName} successfully.";
    }

    private List<LightlessNotificationAction> CreateDownloadCompleteActions(Action? onOpenFolder)
    {
        var actions = new List<LightlessNotificationAction>();

        if (onOpenFolder != null)
        {
            actions.Add(new LightlessNotificationAction
            {
                Id = "open_folder",
                Label = "Open Folder",
                Icon = FontAwesomeIcon.FolderOpen,
                Color = UIColors.Get("LightlessBlue"),
                OnClick = (n) =>
                {
                    onOpenFolder();
                    DismissNotification(n);
                }
            });
        }

        return actions;
    }

    public void ShowErrorNotification(string title, string message, Exception? exception = null, Action? onRetry = null,
        Action? onViewLog = null)
    {
        RunOnFramework(() =>
        {
            var notification = new LightlessNotification
            {
                Title = title,
                Message = FormatErrorMessage(message, exception),
                Type = NotificationType.Error,
                Duration = TimeSpan.FromSeconds(15),
                Actions = CreateErrorActions(onRetry, onViewLog),
                SoundEffectId = GetSoundEffectId(NotificationType.Error, null)
            };

            PublishNotification(notification);
        });
    }

    private static string FormatErrorMessage(string message, Exception? exception)
    {
        return exception != null ? $"{message}\n\nError: {exception.Message}" : message;
    }

    private List<LightlessNotificationAction> CreateErrorActions(Action? onRetry, Action? onViewLog)
    {
        var actions = new List<LightlessNotificationAction>();

        if (onRetry != null)
        {
            actions.Add(new LightlessNotificationAction
            {
                Id = "retry",
                Label = "Retry",
                Icon = FontAwesomeIcon.Redo,
                Color = UIColors.Get("LightlessBlue"),
                OnClick = (n) =>
                {
                    onRetry();
                    DismissNotification(n);
                }
            });
        }

        if (onViewLog != null)
        {
            actions.Add(new LightlessNotificationAction
            {
                Id = "view_log",
                Label = "View Log",
                Icon = FontAwesomeIcon.FileAlt,
                Color = UIColors.Get("LightlessYellow"),
                OnClick = (n) => onViewLog()
            });
        }

        return actions;
    }


    private string BuildPairDownloadMessage(List<(string PlayerName, float Progress, string Status)> userDownloads,
        int queueWaiting)
    {
        var messageParts = new List<string>();

        if (queueWaiting > 0)
        {
            messageParts.Add($"Queue: {queueWaiting} waiting");
        }

        if (userDownloads.Count > 0)
        {
            var completedCount = userDownloads.Count(x => x.Progress >= 1.0f);
            messageParts.Add($"Progress: {completedCount}/{userDownloads.Count} completed");
        }

        var activeDownloadLines = BuildActiveDownloadLines(userDownloads);
        if (!string.IsNullOrEmpty(activeDownloadLines))
        {
            messageParts.Add(activeDownloadLines);
        }

        return string.Join("\n", messageParts);
    }

    private string BuildActiveDownloadLines(List<(string PlayerName, float Progress, string Status)> userDownloads)
    {
        var activeDownloads = userDownloads
            .Where(x => x.Progress < 1.0f)
            .Take(_configService.Current.MaxConcurrentPairApplications);

        if (!activeDownloads.Any()) return string.Empty;

        return string.Join("\n", activeDownloads.Select(x => $"- {x.PlayerName}: {FormatDownloadStatus(x)}"));
    }

    private static string FormatDownloadStatus((string PlayerName, float Progress, string Status) download)
    {
        return download.Status switch
        {
            "queued" => "queued",
            "waiting" => "waiting for slot",
            _ => download.Status
        };
    }

    private TimeSpan GetDefaultDurationForType(NotificationType type) => type switch
    {
        NotificationType.Info => TimeSpan.FromSeconds(_configService.Current.InfoNotificationDurationSeconds),
        NotificationType.Warning => TimeSpan.FromSeconds(_configService.Current.WarningNotificationDurationSeconds),
        NotificationType.Error => TimeSpan.FromSeconds(_configService.Current.ErrorNotificationDurationSeconds),
        NotificationType.PairRequest => TimeSpan.FromSeconds(_configService.Current.PairRequestDurationSeconds),
        NotificationType.Download => TimeSpan.FromSeconds(_configService.Current.DownloadNotificationDurationSeconds),
        NotificationType.Performance => TimeSpan.FromSeconds(_configService.Current.PerformanceNotificationDurationSeconds),
        _ => TimeSpan.FromSeconds(10)
    };

    private uint? GetSoundEffectId(NotificationType type, uint? overrideSoundId)
        => ResolveSound(_configService.Current, type, overrideSoundId);

    internal static uint? ResolveSound(LightlessConfig config, NotificationType type, uint? overrideSoundId = null)
    {
        (bool disabled, uint sound) = type switch
        {
            NotificationType.Info => (config.DisableInfoSound, config.CustomInfoSoundId),
            NotificationType.Warning => (config.DisableWarningSound, config.CustomWarningSoundId),
            NotificationType.Error => (config.DisableErrorSound, config.CustomErrorSoundId),
            NotificationType.PairRequest => (config.DisablePairRequestSound, config.PairRequestSoundId),
            NotificationType.Performance => (config.DisablePerformanceSound, config.PerformanceSoundId),
            _ => (true, 0u),
        };
        return disabled ? null : overrideSoundId ?? sound;
    }

    private void PublishNotification(LightlessNotification notification)
    {
        if (notification.SoundEffectId.HasValue)
            PlayNotificationSound(notification.SoundEffectId.Value);
        Mediator.Publish(new LightlessNotificationMessage(notification));
    }

    private void PlayNotificationSound(uint soundEffectId)
    {
        try
        {
            UIGlobals.PlayChatSoundEffect(soundEffectId);
            _logger.LogDebug("Played notification sound effect {SoundId} via ChatGui", soundEffectId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to play notification sound effect {SoundId}", soundEffectId);
        }
    }

    private void HandleNotificationMessage(NotificationMessage msg)
    {
        if (msg.AlertKey is not null)
        {
            var change = _alertRegistry.Activate(msg, _dalamudUtilService.IsLoggedIn);
            if (change == NotificationAlertChange.None)
            {
                return;
            }

            _logger.LogInformation("{msg}", msg.ToString());
            if (change == NotificationAlertChange.Deliver)
            {
                DispatchNotification(msg);
            }
            else
            {
                RefreshActiveAlertVisual(msg);
            }
            return;
        }

        if (!_dalamudUtilService.IsLoggedIn)
        {
            return;
        }

        _logger.LogInformation("{msg}", msg.ToString());
        DispatchNotification(msg);
    }

    private void DispatchNotification(NotificationMessage msg)
    {
        var location = GetNotificationLocation(msg.Type);
        ShowNotificationLocationBased(msg, location);
        if (RequiresAdditionalChat(msg, location))
        {
            ShowChat(msg);
        }
    }

    internal static bool RequiresAdditionalChat(NotificationMessage message, NotificationLocation configuredLocation)
        => message.Delivery == NotificationDelivery.RequireChat
            && configuredLocation is not (NotificationLocation.Chat
                or NotificationLocation.Both
                or NotificationLocation.ChatAndLightlessUi);

    private void HandleAlertResolved(NotificationAlertResolvedMessage message)
    {
        if (_alertRegistry.Resolve(message.AlertKey))
        {
            Mediator.Publish(new LightlessNotificationDismissMessage(message.AlertKey));
        }
    }

    private void HandleLoginState(bool isLoggedIn)
    {
        foreach (var message in _alertRegistry.SetLoggedIn(isLoggedIn))
        {
            _logger.LogInformation("{msg}", message.ToString());
            DispatchNotification(message);
        }
    }

    private void RefreshActiveAlertVisual(NotificationMessage message)
    {
        var location = GetNotificationLocation(message.Type);
        if (location is NotificationLocation.LightlessUi or NotificationLocation.ChatAndLightlessUi)
        {
            ShowLightlessNotification(message);
        }
    }

    private NotificationLocation GetNotificationLocation(NotificationType type) =>
        _configService.Current.UseLightlessNotifications
            ? GetLightlessNotificationLocation(type)
            : GetClassicNotificationLocation(type);

    private NotificationLocation GetLightlessNotificationLocation(NotificationType type) => type switch
    {
        NotificationType.Info => _configService.Current.LightlessInfoNotification,
        NotificationType.Warning => _configService.Current.LightlessWarningNotification,
        NotificationType.Error => _configService.Current.LightlessErrorNotification,
        NotificationType.PairRequest => _configService.Current.LightlessPairRequestNotification,
        NotificationType.Download => _configService.Current.LightlessDownloadNotification,
        NotificationType.Performance => _configService.Current.LightlessPerformanceNotification,
        _ => NotificationLocation.LightlessUi
    };

    private NotificationLocation GetClassicNotificationLocation(NotificationType type) => type switch
    {
        NotificationType.Info => _configService.Current.InfoNotification,
        NotificationType.Warning => _configService.Current.WarningNotification,
        NotificationType.Error => _configService.Current.ErrorNotification,
        NotificationType.PairRequest => NotificationLocation.Toast,
        NotificationType.Download => NotificationLocation.Toast,
        _ => NotificationLocation.Nowhere
    };

    private void ShowNotificationLocationBased(NotificationMessage msg, NotificationLocation location)
    {
        switch (location)
        {
            case NotificationLocation.Toast:
                ShowToast(msg);
                break;

            case NotificationLocation.Chat:
                ShowChat(msg);
                break;

            case NotificationLocation.Both:
                ShowToast(msg);
                ShowChat(msg);
                break;

            case NotificationLocation.LightlessUi:
                ShowLightlessNotification(msg);
                break;

            case NotificationLocation.ChatAndLightlessUi:
                ShowChat(msg);
                ShowLightlessNotification(msg);
                break;

            case NotificationLocation.Nowhere:
                break;
        }
    }

    private void ShowLightlessNotification(NotificationMessage msg)
    {
        var duration = msg.TimeShownOnScreen ?? GetDefaultDurationForType(msg.Type);
        ShowNotificationCore(msg.Title, msg.Message, msg.Type, duration, msg.Actions, null, msg.ProfileUser, msg.AlertKey,
            msg.AlertKey is not null);
    }

    private void ShowToast(NotificationMessage msg)
    {
        var dalamudType = ConvertToDalamudNotificationType(msg.Type);

        _notificationManager.AddNotification(new Notification()
        {
            Content = msg.Message ?? string.Empty,
            Title = msg.Title,
            Type = dalamudType,
            Minimized = false,
            InitialDuration = msg.TimeShownOnScreen ?? TimeSpan.FromSeconds(3)
        });
    }

    private static Dalamud.Interface.ImGuiNotification.NotificationType
        ConvertToDalamudNotificationType(NotificationType type)
    {
        return type switch
        {
            NotificationType.Error => Dalamud.Interface.ImGuiNotification.NotificationType.Error,
            NotificationType.Warning => Dalamud.Interface.ImGuiNotification.NotificationType.Warning,
            _ => Dalamud.Interface.ImGuiNotification.NotificationType.Info
        };
    }

    private void ShowChat(NotificationMessage msg)
    {
        var content = FormatChatContent(msg.Title, msg.Message);
        switch (msg.Type)
        {
            case NotificationType.Info:
                PrintInfoChat(content);
                break;

            case NotificationType.Warning:
                PrintWarnChat(content);
                break;

            case NotificationType.Error:
                PrintErrorChat(content);
                break;

            case NotificationType.PairRequest:
                PrintCategoryChat("Pair Request: ", 541, content);
                break;

            case NotificationType.Performance:
                PrintCategoryChat("Performance: ", 508, content);
                break;
            
            case NotificationType.Download:
                break;
        }
    }

    internal static string FormatChatContent(string? title, string? message)
    {
        var normalizedTitle = title?.Trim() ?? string.Empty;
        var normalizedMessage = message?.Trim() ?? string.Empty;
        return (normalizedTitle.Length, normalizedMessage.Length) switch
        {
            (0, _) => normalizedMessage,
            (_, 0) => normalizedTitle,
            _ => $"{normalizedTitle}: {normalizedMessage}",
        };
    }

    private void PrintErrorChat(string? message)
    {
        SeStringBuilder se = new SeStringBuilder().AddText("[Lightless Sync] Error: " + message);
        _chatGui.PrintError(se.BuiltString);
    }

    private void PrintInfoChat(string? message)
    {
        SeStringBuilder se = new SeStringBuilder().AddText("[Lightless Sync] Info: ")
            .AddItalics(message ?? string.Empty);
        _chatGui.Print(se.BuiltString);
    }

    private void PrintWarnChat(string? message)
    {
        SeStringBuilder se = new SeStringBuilder().AddText("[Lightless Sync] ")
            .AddUiForeground("Warning: " + (message ?? string.Empty), 31).AddUiForegroundOff();
        _chatGui.Print(se.BuiltString);
    }

    private void PrintCategoryChat(string category, ushort color, string content)
    {
        SeStringBuilder se = new SeStringBuilder().AddText("[Lightless Sync] ")
            .AddUiForeground(category, color).AddUiForegroundOff()
            .AddText(content);
        _chatGui.Print(se.BuiltString);
    }

    private void HandlePairRequestReceived(PairRequestReceivedMessage msg)
    {
        if (IsBlacklistedPairRequest(msg.HashedCid))
        {
            Logger.LogDebug("Ignoring pair request from blacklisted sender {HashedCid}", msg.HashedCid);

            _pairRequestService.RemoveRequest(msg.HashedCid);
            return;
        }

        if (_pairRequestService.RegisterIncomingRequest(msg.HashedCid, msg.Message) is not { } request)
            return;
        var senderName = request.SenderName;

        _shownPairRequestNotifications.Add(request.HashedCid);
        ShowPairRequestNotification(
            senderName,
            request.HashedCid,
            onAccept: () => _ = _pairRequestService.AcceptPairRequestAsync(request),
            onDecline: () => _pairRequestService.DeclinePairRequest(request),
            onBlacklist: () => _ = _pairRequestService.BlacklistPairRequestAsync(request),
            onTarget: () => TargetPairRequestSender(request.HashedCid, senderName));
    }

    private void TargetPairRequestSender(string hashedCid, string senderName)
    {
        if (!_dalamudUtilService.TryTargetTrackedActorByHash(hashedCid))
        {
            HandleNotificationMessage(new NotificationMessage("Pair Request", $"{senderName} isn't near you to target.", NotificationType.Info));
        }
    }

    private bool IsBlacklistedPairRequest(string hashedCid)
    {
        if (string.IsNullOrWhiteSpace(hashedCid))
            return false;

        if (_blacklistService.IsBlacklisted(hashedCid))
            return true;

        var snapshot = _pairUiService.GetSnapshot();
        var pair = snapshot.PairsByUid.Values.FirstOrDefault(p => string.Equals(p.Ident, hashedCid, StringComparison.Ordinal));
        var uid = pair?.UserData?.UID;
        if (!string.IsNullOrEmpty(uid) && _blacklistService.IsBlacklisted(uid))
             return true;

        return false;
    }

    private void HandlePairRequestsUpdated()
    {
        var activeRequests = _pairRequestService.GetActiveRequests();
        var activeRequestIds = activeRequests.Select(r => r.HashedCid).ToHashSet(StringComparer.Ordinal);

        // Dismiss notifications for requests that are no longer active (expired)
        var notificationsToRemove = _shownPairRequestNotifications
            .Where(hashedCid => !activeRequestIds.Contains(hashedCid))
            .ToList();

        foreach (var hashedCid in notificationsToRemove)
        {
            var notificationId = $"pair_request_{hashedCid}";
            Mediator.Publish(new LightlessNotificationDismissMessage(notificationId));
            _shownPairRequestNotifications.Remove(hashedCid);
        }
    }

    private void HandlePairDownloadStatus(PairDownloadStatusMessage msg)
    {
        var userDownloads = msg.DownloadStatus.Where(x => !string.Equals(x.PlayerName, "Pair Queue", StringComparison.Ordinal)).ToList();
        var totalProgress = userDownloads.Count > 0 ? userDownloads.Average(x => x.Progress) : 0f;
        var message = BuildPairDownloadMessage(userDownloads, msg.QueueWaiting);

        var notification = new LightlessNotification
        {
            Id = "pair_download_progress",
            Title = "Preparing Pair Data",
            Message = message,
            Type = NotificationType.Download,
            Duration = TimeSpan.FromSeconds(_configService.Current.DownloadNotificationDurationSeconds),
            ShowProgress = true,
            Progress = totalProgress
        };

        Mediator.Publish(new LightlessNotificationMessage(notification));
    }

    private void HandlePerformanceNotification(PerformanceNotificationMessage msg)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairPerformanceNotification);
        var location = GetNotificationLocation(NotificationType.Performance);
        
        // Show Lightless notification if configured and action buttons are enabled
        if ((location == NotificationLocation.LightlessUi || location == NotificationLocation.ChatAndLightlessUi) 
            && _configService.Current.UseLightlessNotifications 
            && _configService.Current.ShowPerformanceNotificationActions)
        {
            if (location == NotificationLocation.ChatAndLightlessUi)
                ShowChat(new NotificationMessage(msg.Title, msg.Message, NotificationType.Performance));

            var actions = CreatePerformanceActions(msg.UserData, msg.IsPaused, msg.PlayerName, msg.ThresholdKind);
            var notification = new LightlessNotification
            {
                Title = msg.Title,
                Message = msg.Message,
                Type = NotificationType.Performance,
                Duration = TimeSpan.FromSeconds(_configService.Current.PerformanceNotificationDurationSeconds),
                Actions = actions,
                SoundEffectId = GetSoundEffectId(NotificationType.Performance, null)
            };

            PublishNotification(notification);
        }
        else if (location != NotificationLocation.Nowhere)
        {
            // Fall back to regular notification without action buttons
            HandleNotificationMessage(new NotificationMessage(msg.Title, msg.Message, NotificationType.Performance));
        }
    }

    private static string DescribeThreshold(PerformanceThresholdKind thresholdKind)
        => thresholdKind == PerformanceThresholdKind.Height ? "height" : "performance";

    private List<LightlessNotificationAction> CreatePerformanceActions(
        UserData userData,
        bool isPaused,
        string playerName,
        PerformanceThresholdKind thresholdKind)
    {
        var actions = new List<LightlessNotificationAction>();

        if (isPaused)
        {
            actions.Add(new LightlessNotificationAction
            {
                Label = "Add to whitelist",
                Icon = FontAwesomeIcon.UserCheck,
                Color = UIColors.Get("LightlessGreen"),
                IsPrimary = true,
                OnClick = (notification) =>
                {
                    try
                    {
                        Mediator.Publish(new AddPerformanceWhitelistMessage(userData, thresholdKind));
                        DismissNotification(notification);

                        var displayName = GetUserDisplayName(userData, playerName);
                        ShowNotification(
                            "Player Whitelisted",
                            $"{displayName} was unpaused and will no longer be auto-paused by {DescribeThreshold(thresholdKind)} thresholds",
                            NotificationType.Info,
                            TimeSpan.FromSeconds(3));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to whitelist player {uid}", userData.UID);
                        var displayName = GetUserDisplayName(userData, playerName);
                        ShowNotification(
                            "Whitelist Failed",
                            $"Failed to whitelist {displayName}",
                            NotificationType.Error,
                            TimeSpan.FromSeconds(5));
                    }
                }
            });

            var snoozeMinutes = Math.Clamp(
                _playerPerformanceConfigService.Current.AutoPauseSnoozeDurationMinutes,
                AutoPauseSnoozeDisplay.MinimumMinutes,
                AutoPauseSnoozeDisplay.MaximumMinutes);
            actions.Add(new LightlessNotificationAction
            {
                Label = $"Allow {AutoPauseSnoozeDisplay.FormatDuration(snoozeMinutes)}",
                Icon = FontAwesomeIcon.Clock,
                Color = UIColors.Get("LightlessBlue"),
                IsPrimary = false,
                OnClick = (notification) =>
                {
                    try
                    {
                        Mediator.Publish(new SnoozeAutoPauseMessage(userData, snoozeMinutes));
                        DismissNotification(notification);

                        var displayName = GetUserDisplayName(userData, playerName);
                        ShowNotification(
                            "Auto-pause Snoozed",
                            $"{displayName} will not be auto-paused for {AutoPauseSnoozeDisplay.FormatDuration(snoozeMinutes)}",
                            NotificationType.Info,
                            TimeSpan.FromSeconds(3));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to snooze auto-pause for player {uid}", userData.UID);
                        var displayName = GetUserDisplayName(userData, playerName);
                        ShowNotification(
                            "Snooze Failed",
                            $"Failed to snooze auto-pause for {displayName}",
                            NotificationType.Error,
                            TimeSpan.FromSeconds(5));
                    }
                }
            });
        }
        else
        {
            actions.Add(new LightlessNotificationAction
            {
                Label = "Pause",
                Icon = FontAwesomeIcon.Pause,
                Color = UIColors.Get("LightlessOrange"),
                IsPrimary = true,
                OnClick = (notification) =>
                {
                    try
                    {
                        Mediator.Publish(new PauseMessage(userData));
                        DismissNotification(notification);
                        
                        var displayName = GetUserDisplayName(userData, playerName);
                        ShowNotification(
                            "Player Paused",
                            $"Successfully paused {displayName}",
                            NotificationType.Info,
                            TimeSpan.FromSeconds(3));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to pause player {uid}", userData.UID);
                        var displayName = GetUserDisplayName(userData, playerName);
                        ShowNotification(
                            "Pause Failed",
                            $"Failed to pause {displayName}",
                            NotificationType.Error,
                            TimeSpan.FromSeconds(5));
                    }
                }
            });
        }

        // Add dismiss button
        actions.Add(new LightlessNotificationAction
        {
            Label = "Dismiss",
            Icon = FontAwesomeIcon.Times,
            Color = UIColors.Get("DimRed"),
            IsPrimary = false,
            OnClick = (notification) =>
            {
                DismissNotification(notification);
            }
        });

        return actions;
    }

    private static string GetUserDisplayName(UserData userData, string playerName)
    {
        if (!string.IsNullOrEmpty(userData.Alias) && !string.Equals(userData.Alias, userData.UID, StringComparison.Ordinal))
        {
            return $"{playerName} ({userData.Alias})";
        }
        return $"{playerName} ({userData.UID})";
    }
}
