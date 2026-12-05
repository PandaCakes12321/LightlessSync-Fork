using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Profile;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.UI;
using LightlessSync.UI.CommunityBoard;
using LightlessSync.UI.Style;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class UiService : DisposableMediatorSubscriberBase
{
    private readonly List<WindowMediatorSubscriberBase> _createdWindows = [];
    private readonly List<WindowMediatorSubscriberBase> _registeredWindows = [];
    private readonly IUiBuilder _uiBuilder;
    private readonly FileDialogManager _fileDialogManager;
    private readonly ILogger<UiService> _logger;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly WindowSystem _windowSystem;
    private readonly UiFactory _uiFactory;
    private readonly LightlessProfileManager _profileManager;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private ProfilePreviewLease? _editorPreviewLease;
    private bool _uiHideActive;
    private long _latestProfileOpenRequest;

    public UiService(ILogger<UiService> logger, IUiBuilder uiBuilder,
        LightlessConfigService lightlessConfigService, DalamudUtilService dalamudUtilService, WindowSystem windowSystem,
        IEnumerable<WindowMediatorSubscriberBase> windows,
        UiFactory uiFactory, FileDialogManager fileDialogManager,
        LightlessProfileManager profileManager,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator)
    {
        _logger = logger;
        _logger.LogTrace("Creating {type}", GetType().Name);
        _uiBuilder = uiBuilder;
        _lightlessConfigService = lightlessConfigService;
        _dalamudUtilService = dalamudUtilService;
        _windowSystem = windowSystem;
        _uiFactory = uiFactory;
        _fileDialogManager = fileDialogManager;
        _profileManager = profileManager;
        _disposeToken = _disposeCts.Token;

        Mediator.Subscribe<OpenMainUiMessage>(this, _ => ToggleMainUi());
        Mediator.Subscribe<OpenSettingsUiMessage>(this, _ => ToggleUi());

        _uiBuilder.DisableGposeUiHide = true;
        foreach (var window in windows)
        {
            _registeredWindows.Add(window);
            _windowSystem.AddWindow(window);
        }

        Mediator.Subscribe<ProfileOpenRequestedMessage>(this, HandleProfileOpenRequest);

        Mediator.Subscribe<GroupProfileOpenStandaloneMessage>(this, msg =>
        {
            long requestVersion = Interlocked.Increment(ref _latestProfileOpenRequest);
            RunOnFramework(() =>
            {
                if (!ShouldOpenProfile(requestVersion, quick: false))
                {
                    return;
                }

                var existing = _createdWindows.Find(p => p is StandaloneProfileUi ui
                    && ui.IsGroupProfile
                    && ui.ProfileGroupData is not null
                    && string.Equals(ui.ProfileGroupData.GID, msg.Group.GID, StringComparison.Ordinal)) as StandaloneProfileUi;
                OpenProfileWindow(existing ?? _uiFactory.CreateStandaloneGroupProfileUi(msg.Group));
            });
        });

        Mediator.Subscribe<OpenGroupProfilePreviewMessage>(this, msg => RunOnFramework(() =>
            OpenGroupProfilePreview(msg.Group)));

        Mediator.Subscribe<CloseGroupProfilePreviewMessage>(this, msg => RunOnFramework(() =>
        {
            CloseEditorPreview(window => window.IsGroupProfile
                && window.ProfileGroupData is not null
                && string.Equals(window.ProfileGroupData.GID, msg.Group.Group.GID, StringComparison.Ordinal));
        }));

        Mediator.Subscribe<OpenSelfProfilePreviewMessage>(this, msg => RunOnFramework(() =>
        {
            var window = _createdWindows.Find(p => p is StandaloneProfileUi ui
                && ui.Pair is null
                && !ui.IsGroupProfile
                && !ui.IsLightfinderContext
                && string.Equals(ui.ProfileUserData.UID, msg.User.UID, StringComparison.Ordinal)) as StandaloneProfileUi;
            bool createdForEditor = _editorPreviewLease is { } currentLease
                && currentLease.Window == window
                && currentLease.CreatedForEditor;
            if (window is null)
            {
                window = _uiFactory.CreateStandaloneProfileUi(msg.User);
                AddCreatedWindow(window);
                createdForEditor = true;
            }

            window.UpdateProfileUserData(msg.User);
            window.IsOpen = true;
            _editorPreviewLease = new ProfilePreviewLease(window, createdForEditor);
        }));

        Mediator.Subscribe<CloseSelfProfilePreviewMessage>(this, msg => RunOnFramework(() =>
        {
            CloseEditorPreview(window => window.Pair is null
                && !window.IsGroupProfile
                && !window.IsLightfinderContext
                && string.Equals(window.ProfileUserData.UID, msg.User.UID, StringComparison.Ordinal));
        }));

        Mediator.Subscribe<OpenSyncshellAdminPanel>(this, (msg) => RunOnFramework(() =>
        {
            if (!_createdWindows.Exists(p => p is SyncshellAdminUI ui
                && string.Equals(ui.GroupFullInfo.GID, msg.GroupInfo.GID, StringComparison.Ordinal)))
            {
                AddCreatedWindow(_uiFactory.CreateSyncshellAdminUi(msg.GroupInfo));
            }
        }));

        Mediator.Subscribe<OpenPermissionWindow>(this, (msg) => RunOnFramework(() =>
        {
            var resolvedPair = msg.Pair;
            if (!_createdWindows.Exists(p => p is PermissionWindowUI ui
                && ui.Pair is not null
                && ui.Pair.UniqueIdent == resolvedPair.UniqueIdent))
            {
                AddCreatedWindow(_uiFactory.CreatePermissionPopupUi(resolvedPair));
            }
        }));

        Mediator.Subscribe<OpenPostingDetailMessage>(this, msg => RunOnFramework(() =>
        {
            var existing = _createdWindows.Find(p => p is PostingDetailUi ui
                && ui.PostingGuid == msg.Posting.Guid
                && ui.IsPreview == msg.Preview);
            if (existing is PostingDetailUi found)
            {
                found.UpdatePreview(msg.Posting, msg.Image, msg.Banner);
                found.IsOpen = true;
                return;
            }

            AddCreatedWindow(_uiFactory.CreatePostingDetailUi(msg.Posting, msg.Preview, msg.Image, msg.Banner));
        }));

        Mediator.Subscribe<RemoveWindowMessage>(this, (msg) => RunOnFramework(() =>
        {
            RemoveManagedWindow(msg.Window);
        }));

        _uiBuilder.Draw += Draw;
    }

    public void ToggleMainUi()
    {
        if (!OpenSetupIfRequired())
            Mediator.Publish(new UiToggleMessage(typeof(CompactUi)));
    }

    public void ToggleUi()
    {
        if (!OpenSetupIfRequired())
            Mediator.Publish(new UiToggleMessage(typeof(SettingsUi)));
    }

    internal bool OpenSetupIfRequired()
    {
        if (_lightlessConfigService.Current.HasValidSetup())
            return false;

        Mediator.Publish(new SwitchToIntroUiMessage());
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _logger.LogTrace("Disposing {type}", GetType().Name);
        if (!disposing)
        {
            return;
        }

        _disposeCts.Cancel();
        _uiBuilder.Draw -= Draw;
        _windowSystem.RemoveAllWindows();

        foreach (var window in _createdWindows)
        {
            window.Dispose();
        }

        _createdWindows.Clear();
        _registeredWindows.Clear();
        _editorPreviewLease = null;
        _disposeCts.Dispose();
    }

    private void RunOnFramework(Action action)
    {
        if (_disposeToken.IsCancellationRequested)
            return;

        _ = RunOnFrameworkAsync(action);
    }

    private async Task RunOnFrameworkAsync(Action action)
    {
        try
        {
            await _dalamudUtilService.RunOnFrameworkThread(action, _disposeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process queued UI action");
        }
    }

    private void HandleProfileOpenRequest(ProfileOpenRequestedMessage request)
    {
        long requestVersion = Interlocked.Increment(ref _latestProfileOpenRequest);
        switch (request.Intent)
        {
            case ProfileOpenIntent.QuickProfile:
                RunOnFramework(() =>
                {
                    if (ShouldOpenProfile(requestVersion, quick: true))
                        OpenQuickProfile(request);
                });
                break;
            case ProfileOpenIntent.FullProfile:
                RunOnFramework(() =>
                {
                    if (ShouldOpenProfile(requestVersion, quick: false))
                    {
                        OpenFullProfile(request);
                    }
                });
                break;
            default:
                _ = OpenRequestedProfileAsync(request, requestVersion, _disposeToken);
                break;
        }
    }

    private async Task OpenRequestedProfileAsync(
        ProfileOpenRequestedMessage request,
        long requestVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            LightlessUserProfileData profile = request.LightfinderCid is { } hashedCid
                ? await _profileManager
                    .GetLightfinderProfileAsync(hashedCid, cancellationToken)
                    .ConfigureAwait(false)
                : await _profileManager
                    .GetLightlessUserProfileAsync(request.User, cancellationToken)
                    .ConfigureAwait(false);
            profile = ProfileEditorPreviewStore.Apply(request.User.UID, profile);
            cancellationToken.ThrowIfCancellationRequested();
            RunOnFramework(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                OpenResolvedProfile(request, profile, requestVersion);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open profile for {uid}", request.User.UID);
        }
    }

    internal void OpenResolvedProfile(ProfileOpenRequestedMessage request, LightlessUserProfileData profile, long requestVersion)
    {
        bool quick = profile.Presentation.OpenMode == ProfileOpenMode.QuickPortrait && !profile.PortraitImage.IsEmpty;
        if (!ShouldOpenProfile(requestVersion, quick))
            return;
        if (quick)
            OpenQuickProfile(request);
        else
            OpenFullProfile(request);
    }

    private bool ShouldOpenProfile(long requestVersion, bool quick)
        => (!_lightlessConfigService.Current.SingleProfileWindow && !quick)
            || requestVersion == Volatile.Read(ref _latestProfileOpenRequest);

    private void OpenFullProfile(ProfileOpenRequestedMessage request)
    {
        if (request.Pair is { } pair)
            OpenFullProfile(pair);
        else if (request.LightfinderCid is { } hashedCid)
            OpenLightfinderProfile(request.User, hashedCid);
        else
            OpenUserProfile(request.User);
    }

    private void OpenFullProfile(Pair pair)
    {
        var existing = _createdWindows.Find(p => p is StandaloneProfileUi ui
            && ui.Pair != null
            && ui.Pair.UniqueIdent == pair.UniqueIdent) as StandaloneProfileUi;
        OpenProfileWindow(existing ?? _uiFactory.CreateStandaloneProfileUi(pair));
    }

    private void OpenUserProfile(UserData user)
    {
        var existing = _createdWindows.Find(p => p is StandaloneProfileUi ui
            && !ui.IsLightfinderContext
            && !ui.IsGroupProfile
            && ui.Pair is null
            && string.Equals(ui.ProfileUserData.UID, user.UID, StringComparison.Ordinal)) as StandaloneProfileUi;
        if (existing is not null)
            existing.UpdateProfileUserData(user);

        OpenProfileWindow(existing ?? _uiFactory.CreateStandaloneProfileUi(user));
    }

    private void OpenLightfinderProfile(UserData user, string hashedCid)
    {
        var existing = _createdWindows.Find(p => p is StandaloneProfileUi ui
            && ui.IsLightfinderContext
            && string.Equals(ui.LightfinderCid, hashedCid, StringComparison.Ordinal)) as StandaloneProfileUi;
        OpenProfileWindow(existing ?? _uiFactory.CreateLightfinderProfileUi(user, hashedCid));
    }

    private void OpenProfileWindow(StandaloneProfileUi window)
    {
        CloseOtherProfiles(window);

        if (!_createdWindows.Contains(window))
            AddCreatedWindow(window);
        window.IsOpen = true;
        window.BringToFront();
        ClaimEditorPreview(window);
    }

    private void OpenQuickProfile(ProfileOpenRequestedMessage request)
    {
        CloseOtherProfiles();
        Mediator.Publish(new QuickProfileOpenMessage(request.User, request.Pair, request.LightfinderCid));
    }

    private void CloseOtherProfiles(StandaloneProfileUi? retainedWindow = null)
    {
        if (!_lightlessConfigService.Current.SingleProfileWindow)
            return;

        for (int i = _createdWindows.Count - 1; i >= 0; i--)
        {
            if (_createdWindows[i] is StandaloneProfileUi other
                && other != retainedWindow
                && other != _editorPreviewLease?.Window)
            {
                RemoveManagedWindow(other);
            }
        }

        foreach (var window in _registeredWindows)
            if (window is QuickProfileUi quickProfile)
                quickProfile.ClosePinnedProfile();
    }

    private void Draw()
    {
        foreach (var window in _registeredWindows)
            window.ProcessUiActions();
        foreach (var window in _createdWindows)
            window.ProcessUiActions();

        MainStyle.PushStyle();
        try
        {
            var hideOtherUi = ShouldHideOtherUi();
            UpdateUiHideState(hideOtherUi);
            _windowSystem.Draw();
            if (!hideOtherUi)
                _fileDialogManager.Draw();
        }
        finally
        {
            MainStyle.PopStyle();
        }
    }

    private bool ShouldHideOtherUi()
    {
        var config = _lightlessConfigService.Current;
        if (!config.ShowUiWhenUiHidden && _dalamudUtilService.IsGameUiHidden)
            return true;

        if (!config.ShowUiInGpose && _dalamudUtilService.IsInGpose)
            return true;

        return false;
    }

    private void UpdateUiHideState(bool hideOtherUi)
    {
        if (_uiHideActive == hideOtherUi)
            return;

        _uiHideActive = hideOtherUi;
        foreach (var window in EnumerateManagedWindows())
        {
            if (window is ZoneChatUi)
                continue;

            if (hideOtherUi && window is QuickProfileUi quickProfile)
                quickProfile.DismissTransientForUiHide();
            window.IsTemporarilyHidden = hideOtherUi;
            if (!hideOtherUi && window is EditProfileUi editor)
                editor.ReopenEditorModals();
        }
    }

    private void AddCreatedWindow(WindowMediatorSubscriberBase window)
    {
        if (_uiHideActive && window is not ZoneChatUi)
            window.IsTemporarilyHidden = true;

        _createdWindows.Add(window);
        _windowSystem.AddWindow(window);
    }

    private void RemoveManagedWindow(WindowMediatorSubscriberBase window)
    {
        bool created = _createdWindows.Remove(window);
        bool registered = _registeredWindows.Remove(window);
        if (!created && !registered)
            return;

        if (_editorPreviewLease is { } lease && lease.Window == window)
        {
            _editorPreviewLease = null;
            StandaloneProfileUi preview = lease.Window;
            if (preview.IsGroupProfile && preview.ProfileGroupData is { } group)
            {
                ProfileEditorLayoutCoordinator.Disable(group.GID);
            }
            else if (!preview.IsLightfinderContext && preview.Pair is null)
            {
                ProfileEditorLayoutCoordinator.Disable(preview.ProfileUserData.UID);
            }
        }
        window.IsTemporarilyHidden = false;
        _windowSystem.RemoveWindow(window);
        window.Dispose();
    }

    private void OpenGroupProfilePreview(GroupData group)
    {
        var window = _createdWindows.Find(p => p is StandaloneProfileUi ui
            && ui.IsGroupProfile
            && ui.ProfileGroupData is not null
            && string.Equals(ui.ProfileGroupData.GID, group.GID, StringComparison.Ordinal)) as StandaloneProfileUi;
        bool createdForEditor = _editorPreviewLease is { } currentLease
            && currentLease.Window == window
            && currentLease.CreatedForEditor;
        if (window is null)
        {
            window = _uiFactory.CreateStandaloneGroupProfileUi(group);
            AddCreatedWindow(window);
            createdForEditor = true;
        }

        window.IsOpen = true;
        _editorPreviewLease = new ProfilePreviewLease(window, createdForEditor);
    }

    private void CloseEditorPreview(Func<StandaloneProfileUi, bool> matches)
    {
        if (_editorPreviewLease is not { } lease || !matches(lease.Window))
            return;

        _editorPreviewLease = null;
        if (lease.CreatedForEditor)
            RemoveManagedWindow(lease.Window);
    }

    private void ClaimEditorPreview(StandaloneProfileUi window)
    {
        if (_editorPreviewLease is { } lease && lease.Window == window && lease.CreatedForEditor)
            _editorPreviewLease = lease with { CreatedForEditor = false };
    }

    private IEnumerable<WindowMediatorSubscriberBase> EnumerateManagedWindows()
    {
        foreach (var window in _registeredWindows)
        {
            yield return window;
        }

        foreach (var window in _createdWindows)
        {
            yield return window;
        }
    }

    private readonly record struct ProfilePreviewLease(StandaloneProfileUi Window, bool CreatedForEditor);
}
