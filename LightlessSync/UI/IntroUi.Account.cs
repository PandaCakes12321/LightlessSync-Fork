using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.OAuth;
using LightlessSync.UI.Components;
using LightlessSync.UI.Style;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;
using static LightlessSync.UI.Style.SetupWidgets;

namespace LightlessSync.UI
{
    public partial class IntroUi
    {
        private Task? _connectionTask;
        private string _secretKey = string.Empty;
        private bool _connectionAttempted;
        private ServerStorage? _accountServer;

        private void DrawAccount()
        {
            _widgets.Heading("Connect your account");
            float links = ImGui.CalcTextSize("Website · Discord").X + ImGui.GetStyle().ItemSpacing.X * 2;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, (ImGui.GetContentRegionAvail().X - links) / 2));
            _widgets.Link("Website", "https://lightless-sync.org/");
            ImGui.SameLine();
            UiSharedService.ColorText("·", PopupSurfaceStyle.Muted);
            ImGui.SameLine();
            _widgets.Link("Discord", "https://discord.gg/Lightless");
            if (!_dalamudUtil.IsLoggedIn)
            {
                Note("Log in to a character to connect your account.");
                return;
            }
            ServerStorage server = _servers.CurrentServer;
            if (!ReferenceEquals(_accountServer, server))
            {
                if (_accountServer is not null) _oauth.CancelSignIn(_accountServer);
                _accountServer = server;
                _secretKey = string.Empty;
                _connectionAttempted = false;
            }
            _oauth.EnsureCapabilityFetched(server);
            _oauth.NotifyPanelVisible(server);
            Section("Connecting this character");
            using (_uiShared.SetupHeadingFont.Push()) ImGui.TextUnformatted(_dalamudUtil.GetPlayerName());
            if (_uiShared.WorldData.TryGetValue((ushort)_dalamudUtil.GetHomeWorldId(), out string? world))
            {
                ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(world).X));
                UiSharedService.ColorText(world, PopupSurfaceStyle.Muted);
            }
            bool connected = _uiShared.ApiController.IsConnected;
            OAuth2UiState state = _oauth.ComputeState(server);
            bool legacyReady = !server.UseOAuth2 && (_oauth.GetCurrentCharacterAuth(server) is { } auth && server.SecretKeys.ContainsKey(auth.SecretKeyIdx));
            bool signedIn = connected || state is OAuth2UiState.Linked or OAuth2UiState.LinkedNoUid or OAuth2UiState.LinkedWrongUid;
            bool identityReady = connected || legacyReady || state == OAuth2UiState.Linked;
            bool connecting = _connectionTask is { IsCompleted: false }
                || _uiShared.ApiController.ServerState is ServerState.Connecting or ServerState.Reconnecting;
            ImGui.Dummy(new Vector2(0, 4 * ImGuiHelpers.GlobalScale));
            Vector2 step = _widgets.AccountStep(1, "Sign in", legacyReady ? "Secret key saved" : signedIn ? _oauth.GetLinkedUsername(server) ?? "Account linked" : "", signedIn || legacyReady, !signedIn && !legacyReady);
            using (ImRaii.PushIndent(30 * ImGuiHelpers.GlobalScale))
            {
                if (_oauth.GetPendingSignInConfirmation(server) is { } confirmation)
                {
                    OAuth2StatusPanel.DrawSignInConfirmation(_oauth, server, confirmation);
                }
                else if (legacyReady && !connected)
                {
                    DrawSecretKey(server);
                    if (ImGui.SmallButton("Use browser sign-in"))
                    {
                        _oauth.Unlink(server);
                        server.UseOAuth2 = true;
                        _servers.Save();
                    }
                }
                else if (!signedIn && state == OAuth2UiState.SigningIn)
                {
                    OAuth2StatusPanel.DrawSignInProgress(_oauth, server);
                }
                else if (!signedIn)
                {
                    if (state == OAuth2UiState.Stale) Note("Your sign-in has expired. Sign in again to continue.");
                    UiSharedService.TextWrapped("Choose the account you use with Lightless.");
                    OAuth2CapabilityInfo? capabilities = _oauth.GetCapability(server);
                    float width = (ImGui.GetContentRegionAvail().X - 6 * ImGuiHelpers.GlobalScale) / 2;
                    ProviderButton(server, OAuth2Provider.XIVAuth, capabilities, width);
                    ImGui.SameLine(0, 6 * ImGuiHelpers.GlobalScale);
                    ProviderButton(server, OAuth2Provider.Discord, capabilities, width);
                    Note("Sign in through your browser, then come back here. Hold Shift when choosing a provider to copy the sign-in link instead.");
                    if (state == OAuth2UiState.Unknown)
                    {
                        UiSharedService.TextWrapped("Checking available sign-in methods...");
                        if (ImGui.SmallButton("Retry sign-in check")) _oauth.InvalidateCapability(server);
                    }
                    if (state == OAuth2UiState.Unsupported) Note("This service does not support browser sign-in. Use a secret key below.");
                    if (_oauth.GetLastSignInFailure(server) is { } failure)
                        UiSharedService.ColorTextWrapped(failure.Reason, SetupStyle.Negative);
                    DrawSecretKey(server);
                }
            }
            EndAccountStep(step);
            string identity = legacyReady ? "Secret key" : _oauth.GetCurrentCharacterAuth(server)?.UID ?? "";
            step = _widgets.AccountStep(2, "UID", identityReady ? identity : !signedIn ? "After sign-in" : "", identityReady, signedIn && !identityReady);
            if (signedIn && !connected)
            {
                using (ImRaii.PushIndent(30 * ImGuiHelpers.GlobalScale)) DrawIdentity(server, state);
            }
            EndAccountStep(step);
            _widgets.AccountStep(3, "Connect", !identityReady ? "Once ready" : "", connected, identityReady && !connected);
            using (ImRaii.PushIndent(30 * ImGuiHelpers.GlobalScale))
            {
                if (connected) UiSharedService.ColorText("You’re connected. Continue to finish setup.", SetupStyle.Positive);
                else if (identityReady)
                {
                    using (ImRaii.Disabled(connecting))
                    {
                        if (ImGui.Button(connecting ? "Connecting..." : "Connect to Lightless")) StartConnection(server);
                    }
                    if (_connectionAttempted && !connecting)
                    {
                        string failure = _uiShared.ApiController.AuthFailureMessage;
                        Note(string.IsNullOrEmpty(failure) ? $"Could not connect ({_uiShared.ApiController.ServerState}). Check your account and try again." : failure);
                    }
                }
            }
            if (signedIn && !connected)
            {
                ImGui.Separator();
                ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - ImGuiHelpers.GetButtonSize("Use another account").X);
                if (ImGui.Button("Use another account"))
                {
                    _oauth.Unlink(server);
                    _connectionAttempted = false;
                }
            }
            using (ImRaii.TreeNodeDisposable advanced = ImRaii.TreeNode("Other services"))
            {
                if (advanced)
                {
                    Note("Use this only if you have an account with another Lightless service.");
                    using (ImRaii.Disabled(connecting || state == OAuth2UiState.SigningIn))
                        _uiShared.DrawServiceSelection(selectOnChange: true, showConnect: false);
                }
            }
        }

        private void ProviderButton(ServerStorage server, OAuth2Provider provider, OAuth2CapabilityInfo? capabilities, float width)
        {
            if (!_widgets.ProviderButton(provider.DisplayName(),
                provider == OAuth2Provider.XIVAuth ? FontAwesomeIcon.Star : FontAwesomeIcon.CommentDots,
                capabilities?.For(provider).IsSupported == true, width)) return;
            server.UseOAuth2 = true;
            _servers.Save();
            _connectionAttempted = false;
            _ = _oauth.SignInAsync(server, provider, OAuth2StatusPanel.GetClickUrlHandling());
        }

        private void DrawIdentity(ServerStorage server, OAuth2UiState state)
        {
            string selected = _oauth.GetCurrentCharacterAuth(server)?.UID ?? string.Empty;
            IReadOnlyList<string>? uids = _oauth.GetCachedUids(server);
            float refreshWidth = ImGuiHelpers.GetButtonSize("Refresh").X;
            ImGui.SetNextItemWidth(MathF.Max(1, ImGui.GetContentRegionAvail().X - refreshWidth - ImGui.GetStyle().ItemSpacing.X));
            using (ImRaii.ComboDisposable combo = ImRaii.Combo("##identity", string.IsNullOrEmpty(selected) ? "Choose a UID..." : selected))
            {
                if (combo.Success && uids is not null)
                {
                    foreach (string uid in uids)
                    {
                        if (ImGui.Selectable(uid, string.Equals(uid, selected, StringComparison.Ordinal)))
                            _oauth.SetUidForCurrentCharacter(server, uid);
                    }
                }
            }
            ImGui.SameLine();
            using (ImRaii.Disabled(_oauth.GetUidFetchState(server) is UidFetchState.InFlight))
            {
                if (ImGui.Button("Refresh")) _ = _oauth.RefreshUidsAsync(server);
            }
            if (_oauth.GetUidFetchState(server) is UidFetchState.InFlight) Note("Loading your UIDs...");
            else if (_oauth.GetUidFetchState(server) is UidFetchState.Failed) Note("Could not load your UIDs. Check your connection and refresh.");
            else if (uids is { Count: 0 }) Note("No UIDs found. Check that you used the right account, or visit the Lightless Discord for help.");
            else if (state == OAuth2UiState.LinkedWrongUid) Note("This UID is no longer on your account. Choose another UID.");
            else Note("This is the UID other pairs will see. You can use the same UID on multiple characters.");
        }

        private void DrawSecretKey(ServerStorage server)
        {
            using ImRaii.TreeNodeDisposable disclosure = ImRaii.TreeNode("Have a secret key?");
            if (!disclosure) return;
            Note("Enter the 64-character key issued by the Lightless service. This is not a Lodestone verification code.");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputText("##secret-key", ref _secretKey, 64, ImGuiInputTextFlags.Password);
            bool valid = _secretKey.Length == 64 && _secretKey.All(char.IsAsciiHexDigit);
            using (ImRaii.Disabled(!valid))
            {
                if (ImGui.Button("Save key & connect"))
                {
                    _oauth.Unlink(server);
                    int index = server.AddSecretKey(new SecretKey { FriendlyName = $"Setup ({DateTime.Now:yyyy-MM-dd})", Key = _secretKey.ToUpperInvariant() });
                    server.UseOAuth2 = false;
                    server.AuthProvider = AuthProvider.SecretKey;
                    _servers.AddCurrentCharacterToServer();
                    Authentication? character = _oauth.GetCurrentCharacterAuth(server);
                    if (character is not null) character.SecretKeyIdx = index;
                    _servers.Save();
                    _secretKey = string.Empty;
                    StartConnection(server);
                }
            }
        }

        private void StartConnection(ServerStorage server)
        {
            if (_connectionTask is { IsCompleted: false }) return;
            server.FullPause = false;
            Authentication? character = _oauth.GetCurrentCharacterAuth(server);
            if (character is not null) character.AutoLogin = true;
            _servers.Save();
            _connectionAttempted = true;
            _connectionTask = ConnectAsync();
        }

        private async Task ConnectAsync()
        {
            try { await _uiShared.ApiController.CreateConnectionsAsync().ConfigureAwait(false); }
            catch (Exception exception) { _logger.LogWarning(exception, "Setup could not connect to the service"); }
        }
    }
}
