using LightlessSync.API.Dto.Files;
using LightlessSync.FileCache;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Caching.Memory;
using System.Text;

namespace LightlessSync.WebAPI.Files;

internal sealed class DownloadSourceHistory : IDisposable
{
    private enum TextureKey { Source, Alias }
    private sealed record PublishedTexture(DownloadedTexture Texture, string? AlternateHash);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 8192 });
    private static readonly MemoryCacheEntryOptions Entry = new() { Size = 1, SlidingExpiration = TimeSpan.FromHours(1) };

    public void RememberTexture(string service, DownloadFileTransfer transfer, string? profile, long archiveSize, DownloadedTexture texture)
    {
        if (!TryGetRouteHashes(transfer, out var hash, out var other)
            || !string.Equals(texture.Hash, hash, StringComparison.Ordinal))
            return;

        var profileKey = ProfileKey(profile);
        var published = new PublishedTexture(texture, other);
        _cache.Set((service, profileKey, archiveSize, hash, texture.Policy, TextureKey.Source), published, Entry);
        if (other is not null)
            _cache.Set((service, profileKey, archiveSize, other, texture.Policy, TextureKey.Alias), published, Entry);
    }

    public (string? AlternateHash, DownloadedTextureCandidates Textures) FindSources(string service, DownloadFileTransfer transfer,
        DownloadFileDerivedDto? file = null, Xubc7TextureOutputPolicy policy = default)
    {
        if (!TryGetRouteHashes(transfer, out var hash, out var alternate))
            return default;
        if (alternate is not null)
        {
            RememberAlias(service, alternate, hash);
            RememberAlias(service, hash, alternate);
        }
        var expectedSource = alternate ?? _cache.Get<string>((service, hash));
        if (alternate is null && expectedSource is not null && ConflictsWithRoute(service, expectedSource, hash))
            return default;
        if (file is null)
            return (expectedSource, default);

        var profile = ProfileKey(file.Profile);
        var key = alternate is null ? TextureKey.Alias : TextureKey.Source;
        return (expectedSource, new(Find(policy), policy.IsFull ? null : Find(policy.FullSize)));

        DownloadedTexture? Find(Xubc7TextureOutputPolicy outputPolicy)
        {
            if (_cache.Get<PublishedTexture>((service, profile, file.Size, alternate ?? hash, outputPolicy, key)) is not { } published)
                return null;
            if (alternate is not null)
                return published.AlternateHash is null || string.Equals(published.AlternateHash, hash, StringComparison.Ordinal)
                    ? published.Texture : null;

            var sourceHash = published.Texture.Hash;
            if (expectedSource is not null)
                return string.Equals(sourceHash, expectedSource, StringComparison.Ordinal) ? published.Texture : null;
            return ConflictsWithRoute(service, sourceHash, hash) ? null : published.Texture;
        }
    }

    private void RememberAlias(string service, string lookupHash, string mappedHash)
    {
        object key = (service, lookupHash);
        if (!string.Equals(_cache.Get<string>(key), mappedHash, StringComparison.Ordinal))
            _cache.Set(key, mappedHash, Entry);
    }

    private bool ConflictsWithRoute(string service, string hash, string alternate)
        => _cache.Get<string>((service, hash)) is { } known && !string.Equals(known, alternate, StringComparison.Ordinal);

    private static string ProfileKey(string? profile) => profile?.Trim().ToUpperInvariant() ?? string.Empty;

    private static bool TryGetRouteHashes(DownloadFileTransfer transfer, out string hash, out string? alternate)
    {
        alternate = null;
        if (!FileCacheKey.TryNormalizeHash(transfer.Hash, out hash) || !transfer.CanBeTransferred)
            return false;
        var routes = transfer.QueueRouteHashes;
        for (var index = 0; index < routes.Count; ++index)
        {
            var route = routes[index];
            var trimmed = route.AsSpan().Trim();
            var expected = trimmed.Length == hash.Length ? hash : alternate;
            if (expected is null)
            {
                if (!FileCacheKey.TryNormalizeHash(route, out alternate))
                    return false;
            }
            else if (!Ascii.EqualsIgnoreCase(trimmed, expected))
                return false;
        }
        return true;
    }

    public void Dispose() => _cache.Dispose();
}
