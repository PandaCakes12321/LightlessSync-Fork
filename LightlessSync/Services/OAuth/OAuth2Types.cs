namespace LightlessSync.Services.OAuth;

public enum OAuth2Provider
{
    Discord = 1,
    XIVAuth = 2,
}

public enum OAuth2UrlHandling
{
    OpenBrowser, // Opens browser to the URL directly
    CopyToClipboard, // Copies the URL to the clipboard and prompts the user to open it manually.
}

public enum OAuth2UiState
{
    Unknown,
    Unsupported,
    Disconnected,
    SigningIn,
    LinkedNoUid,
    LinkedWrongUid,
    Linked,
    Stale,
}

public enum CapabilityKind
{
    Unknown,      // probe hasn't completed, or completed with a transient failure
    Supported,    // server returned a non-null endpoint
    Unsupported,  // server returned a null endpoint or does not have the provider route
}

public sealed record ProviderCapability(CapabilityKind Kind, Uri? Endpoint, DateTime ObservedAt)
{
    public bool IsSupported   => Kind == CapabilityKind.Supported;
    public bool IsUnsupported => Kind == CapabilityKind.Unsupported;
    public bool IsUnknown     => Kind == CapabilityKind.Unknown;
    public bool IsTerminal    => Kind != CapabilityKind.Unknown;

    public static ProviderCapability OfUnknown(DateTime at)              => new(CapabilityKind.Unknown,     null, at);
    public static ProviderCapability OfUnsupported(DateTime at)          => new(CapabilityKind.Unsupported, null, at);
    public static ProviderCapability OfSupported(Uri endpoint, DateTime at) => new(CapabilityKind.Supported, endpoint, at);
}

public sealed record OAuth2CapabilityInfo(
    ProviderCapability Discord,
    ProviderCapability XIVAuth)
{
    public bool SupportsAny  => Discord.IsSupported || XIVAuth.IsSupported;
    public bool SupportsNone => Discord.IsUnsupported && XIVAuth.IsUnsupported;
    public bool AnyUnknown   => Discord.IsUnknown || XIVAuth.IsUnknown;

    public ProviderCapability For(OAuth2Provider provider) => provider switch
    {
        OAuth2Provider.Discord => Discord,
        OAuth2Provider.XIVAuth => XIVAuth,
        _                      => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    public Uri? EndpointFor(OAuth2Provider provider) => For(provider).Endpoint;
}

public sealed record OAuth2SignInFailure(string Reason);

public sealed record OAuth2SignInConfirmation(Guid AttemptId, OAuth2Provider Provider, string ServiceUri, string AccountName, string? Uid);

public static class OAuth2ProviderExtensions
{
    public static string DisplayName(this OAuth2Provider provider) => provider switch
    {
        OAuth2Provider.Discord => "Discord",
        OAuth2Provider.XIVAuth => "XIVAuth",
        _ => provider.ToString(),
    };
}

public abstract record UidFetchState
{
    public sealed record InFlight : UidFetchState;
    public sealed record Loaded(IReadOnlyList<string> Uids) : UidFetchState;
    public sealed record Failed(DateTime At) : UidFetchState;
}
