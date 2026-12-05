using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using System.Runtime.InteropServices;

namespace LightlessSync.WebAPI.Files.Models;

public class DownloadFileTransfer : FileTransfer
{
    public DownloadFileTransfer(DownloadFileDto dto) : this(dto, null)
    {
    }

    internal DownloadFileTransfer(DownloadFileDto dto, DownloadRoutingContext? routing,
        Task<DownloadDerivedRoute?>? pendingRoute = null, DownloadDerivedRoute? readyRoute = null)
        : base(CloneDto(dto, readyRoute?.File))
    {
        Routing = routing;
        PendingDerivedRoute = pendingRoute;
        DerivedRouting = readyRoute?.Routing;
    }

    internal DownloadRoutingContext? Routing { get; private set; }
    internal DownloadRoutingContext? DerivedRouting { get; private set; }
    internal Task<DownloadDerivedRoute?>? PendingDerivedRoute { get; private set; }
    internal bool RequestedPreservedTexture { get; init; }
    internal bool RequestedMipRanges { get; set; }

    public override bool CanBeTransferred => Dto.FileExists && !Dto.IsForbidden && Dto.Size > 0;
    internal string QueueDownloadUrl => Dto.Url;
    public Uri DownloadUri => new(Dto.Url);
    public override long Total
    {
        set
        {
            // nothing to set
        }
        get => Dto.Size;
    }
    public string? DirectDownloadUrl => Dto.CDNDownloadUrl;
    public IReadOnlyList<string> HasFileDirectUrls => Dto.HasFileDirectUrls;
    public IReadOnlyList<string> PullThroughDirectUrls => Dto.PullThroughDirectUrls;
    public IReadOnlyList<string> QueueRouteHashes => Dto.QueueRouteHashes;
    public IReadOnlyList<DownloadFileDerivedDto> DerivedFiles
        => Dto.DerivedFiles is { } files ? files : Array.Empty<DownloadFileDerivedDto>();

    public long TotalRaw => Dto.RawSize;
    private DownloadFileDto Dto => (DownloadFileDto)TransferDto;

    public void UpdateFromDto(DownloadFileDto dto)
    {
        TransferDto = CloneDto(dto);
        Routing = null;
        DerivedRouting = null;
        PendingDerivedRoute = null;
        RequestedMipRanges = false;
    }

    internal DownloadDerivedRoute? GetCompletedDerivedRoute(out Task<DownloadDerivedRoute?>? pendingRoute)
    {
        pendingRoute = PendingDerivedRoute;
        if (pendingRoute is not { IsCompletedSuccessfully: true } completed)
            return null;

        pendingRoute = null;
        return completed.Result;
    }

    public DownloadFileDerivedDto? FindDerivedFile(string kind, string profile)
        => FindDerivedFile(kind, profile, null);

    internal DownloadFileDerivedDto? FindDerivedFile(string kind, string profile, DownloadFileDerivedDto? completedFile,
        Xubc7DecoderCapabilities xubc7Capabilities = Xubc7DecoderCapabilities.None, bool allowUnprofiled = false)
    {
        var requestedProfile = profile.AsSpan().Trim();
        DownloadFileDerivedDto? alternate = null;
        DownloadFileDerivedDto? unprofiled = null;
        ReadOnlySpan<DownloadFileDerivedDto> candidates = completedFile is null
            ? CollectionsMarshal.AsSpan(Dto.DerivedFiles)
            : [completedFile];
        foreach (var derived in candidates)
        {
            if (!string.Equals(derived.Kind, kind, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidateProfile = derived.Profile.AsSpan().Trim();
            if (candidateProfile.Equals(requestedProfile, StringComparison.OrdinalIgnoreCase))
                return derived;
            if (alternate is null && LightlessFiles.SupportsXubc7AlternateProfile(candidateProfile, xubc7Capabilities))
                alternate = derived;
            if (allowUnprofiled && candidateProfile.IsEmpty)
                unprofiled ??= derived;
        }

        return alternate ?? unprofiled;
    }

    internal static DownloadFileDto CloneDto(DownloadFileDto dto, DownloadFileDerivedDto? derived = null)
    {
        return dto with
        {
            HasFileDirectUrls = dto.HasFileDirectUrls is null ? [] : [.. dto.HasFileDirectUrls],
            PullThroughDirectUrls = dto.PullThroughDirectUrls is null ? [] : [.. dto.PullThroughDirectUrls],
            QueueRouteHashes = dto.QueueRouteHashes is null ? [] : [.. dto.QueueRouteHashes],
            DerivedFiles = derived is null ? dto.DerivedFiles?.ConvertAll(CloneDerived) : [CloneDerived(derived)],
        };

        static DownloadFileDerivedDto CloneDerived(DownloadFileDerivedDto file)
            => file with
            {
                DirectUrls = file.DirectUrls is null ? [] : [.. file.DirectUrls],
                Xubc7MipArchives = file.Xubc7MipArchives is { } archives ? Array.ConvertAll(archives, CloneArchive) : null,
            };

        static Xubc7MipArchiveDto CloneArchive(Xubc7MipArchiveDto archive)
            => archive is null ? null! : archive with
            {
                DirectUrlIndexes = archive.DirectUrlIndexes is { } indexes ? [.. indexes] : [],
                Cutoffs = archive.Cutoffs is { } cutoffs ? Array.ConvertAll(cutoffs, CloneCutoff) : [],
            };

        static Xubc7MipCutoffDto CloneCutoff(Xubc7MipCutoffDto cutoff)
            => cutoff is null ? null! : cutoff with
            {
                PrefixBlake3 = cutoff.PrefixBlake3 is { } digest ? [.. digest] : [],
            };
    }
}
