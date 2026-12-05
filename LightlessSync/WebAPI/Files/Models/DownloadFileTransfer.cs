using LightlessSync.API.Dto.Files;

namespace LightlessSync.WebAPI.Files.Models;

public class DownloadFileTransfer : FileTransfer
{
    public DownloadFileTransfer(DownloadFileDto dto) : this(dto, null)
    {
    }

    internal DownloadFileTransfer(DownloadFileDto dto, DownloadRoutingContext? routing) : base(CloneDto(dto))
    {
        Routing = routing;
    }

    internal DownloadRoutingContext? Routing { get; private set; }

    public override bool CanBeTransferred => Dto.FileExists && !Dto.IsForbidden && Dto.Size > 0;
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
    public IReadOnlyList<DownloadFileDerivedDto> DerivedFiles => Dto.DerivedFiles ?? [];

    public long TotalRaw => Dto.RawSize;
    private DownloadFileDto Dto => (DownloadFileDto)TransferDto;

    public void UpdateFromDto(DownloadFileDto dto) => UpdateFromDto(dto, null);

    internal void UpdateFromDto(DownloadFileDto dto, DownloadRoutingContext? routing)
    {
        TransferDto = CloneDto(dto);
        Routing = routing;
    }

    public DownloadFileDerivedDto? FindDerivedFile(string kind, string profile)
    {
        var requestedProfile = profile.AsSpan().Trim();
        foreach (var derived in DerivedFiles)
        {
            if (string.Equals(derived.Kind, kind, StringComparison.OrdinalIgnoreCase)
                && derived.Profile.AsSpan().Trim().Equals(requestedProfile, StringComparison.OrdinalIgnoreCase))
                return derived;
        }

        return null;
    }

    internal static DownloadFileDto CloneDto(DownloadFileDto dto)
    {
        return dto with
        {
            HasFileDirectUrls = dto.HasFileDirectUrls is null ? [] : [.. dto.HasFileDirectUrls],
            PullThroughDirectUrls = dto.PullThroughDirectUrls is null ? [] : [.. dto.PullThroughDirectUrls],
            QueueRouteHashes = dto.QueueRouteHashes is null ? [] : [.. dto.QueueRouteHashes],
            DerivedFiles = dto.DerivedFiles?.ConvertAll(static file => file with
            {
                DirectUrls = file.DirectUrls is null ? [] : [.. file.DirectUrls],
            }),
        };
    }
}
