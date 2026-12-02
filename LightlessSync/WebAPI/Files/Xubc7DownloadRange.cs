using System.Net;
using System.Net.Http.Headers;
using ASCF;
using LightlessSync.API.Dto.Files;
using LightlessSync.Services.TextureCompression;

namespace LightlessSync.WebAPI.Files
{
    internal sealed record Xubc7DownloadRange(Xubc7MipArchiveDto Archive, Xubc7MipCutoffDto Cutoff)
    {
        internal Xubc7TexturePrefix Prefix => new(Archive.EncodedSize, Archive.RawSize, Cutoff);
        internal Func<Stream, CancellationToken, Task>? ConsumeBufferedAsync { get; init; }

        private string Tag => $"\"wire-blake3-{Archive.WireBlake3}\"";

        internal static Xubc7DownloadRange?[]? SelectByRoute(DownloadFileDerivedDto file, Xubc7TextureOutputPolicy policy)
        {
            if (policy.IsFull || file.Xubc7MipArchives is not { Length: > 0 } archives)
                return null;

            int routeCount = file.DirectUrls.Count;
            Xubc7DownloadRange?[]? ranges = null;
            foreach (var archive in archives)
            {
                if (archive?.DirectUrlIndexes is not { Length: > 0 } urls
                    || FindCutoff(archive, policy.MaxDimension) is not { } cutoff)
                    continue;

                Xubc7DownloadRange? range = null;
                foreach (int index in urls)
                {
                    if ((uint)index >= (uint)routeCount)
                        continue;

                    ranges ??= new Xubc7DownloadRange?[routeCount];
                    ranges[index] ??= range ??= new(archive, cutoff);
                }
            }

            return ranges;
        }

        private static Xubc7MipCutoffDto? FindCutoff(Xubc7MipArchiveDto archive, int maxDimension)
        {
            if (archive.WireBlake3 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit)
                || archive.Width is < 1 or > ushort.MaxValue || archive.Height is < 1 or > ushort.MaxValue
                || archive.MipCount is < 2 or > 13 || archive.RawSize is <= 0 or > AscfFileFormat.DefaultMaxInMemoryDecodeBytes
                || archive.EncodedSize <= AscfFileFormat.HeaderSize || archive.Cutoffs is not { } cutoffs)
                return null;

            int mip = Xubc7TextureDecodePipeline.SelectFirstMip(archive.Width, archive.Height, archive.MipCount, maxDimension);
            if (mip <= 0)
                return null;

            foreach (var cutoff in cutoffs)
            {
                if (cutoff?.FirstMip != mip)
                    continue;

                return cutoff is { PrefixBlake3.Length: AscfFileFormat.Blake3HashSize }
                    && cutoff.RawBytes >= 80 && cutoff.RawBytes < archive.RawSize
                    && cutoff.EncodedBytes > cutoff.RawBytes && cutoff.EncodedBytes < archive.EncodedSize ? cutoff : null;
            }
            return null;
        }

        // Cached responses may lack an ETag. The decoder verifies the complete prefix before using it.
        internal void Configure(HttpRequestMessage request)
            => request.Headers.Range = new RangeHeaderValue(0, Cutoff.EncodedBytes - 1);

        internal void Validate(HttpResponseMessage response)
        {
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent
                || (response.Headers.ETag is { } tag && !string.Equals(Tag, tag.Tag, StringComparison.Ordinal))
                || FileHttpResponseReader.GetSinglePartByteRange(headers) is not { } range
                || range.From != 0 || range.To != Cutoff.EncodedBytes - 1 || range.Length != Archive.EncodedSize
                || headers.ContentLength != Cutoff.EncodedBytes || !FileHttpResponseReader.HasArchiveContentEncoding(headers))
                throw new HttpRequestException("XUBC7 prefix response does not match its archive metadata.", null, response.StatusCode);
        }
    }
}
