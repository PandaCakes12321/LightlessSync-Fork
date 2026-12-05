using ASCF;
using LightlessSync.API.Dto.Files;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace LightlessSync.WebAPI.Files
{
    internal sealed record Xubc7DownloadRange
    {
        internal Xubc7DownloadRange(Xubc7MipArchiveDto archive, Xubc7MipCutoffDto cutoff)
        {
            WireBlake3 = archive.WireBlake3;
            Prefix = new(archive.EncodedSize, archive.RawSize, cutoff);
        }

        internal Xubc7TexturePrefix Prefix { get; }
        private string WireBlake3 { get; }
        internal Func<Xubc7TextureInput, CancellationToken, Task>? ConsumeBufferedAsync { get; init; }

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
            if (archive.WireBlake3 is not { Length: Crypto.Blake3HexLength } digest || !Crypto.HasOnlyHexDigits(digest)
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
            => request.Headers.Range = new RangeHeaderValue(0, Prefix.EncodedBytes - 1);

        internal void Validate(HttpResponseMessage response)
        {
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent
                || (response.Headers.ETag is { } tag && !FileHttpResponseReader.MatchesWireBlake3Tag(tag, WireBlake3))
                || FileHttpResponseReader.GetSinglePartByteRange(headers) is not { } range
                || range.From != 0 || range.To != Prefix.EncodedBytes - 1 || range.Length != Prefix.EncodedSize
                || headers.ContentLength != Prefix.EncodedBytes || !FileHttpResponseReader.HasArchiveContentEncoding(headers))
                throw new HttpRequestException("XUBC7 prefix response does not match its archive metadata.", null, response.StatusCode);
        }

        internal FullResponsePrefix? TryReadPrefixFromFullResponse(HttpResponseMessage response)
            => response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == Prefix.EncodedSize
                && Prefix.EncodedBytes > 0 && Prefix.EncodedBytes < Prefix.EncodedSize
                && Prefix.Blake3.Length == AscfFileFormat.Blake3HashSize
                && (response.Headers.ETag is not { } tag || FileHttpResponseReader.MatchesWireBlake3Tag(tag, WireBlake3))
                ? new(Prefix) : null;

        internal sealed class FullResponsePrefix(Xubc7TexturePrefix prefix) : IDisposable
        {
            private readonly AscfRawContentHasher _hasher = new(AscfRawHashAlgorithms.Blake3, preferNativeBlake3: true);
            private readonly TaskCompletionSource<bool> _useFullBody = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal int LimitRead(long received, int requested)
                => _useFullBody.Task.IsCompleted ? requested : (int)Math.Min(requested, prefix.EncodedBytes - received);

            internal bool Append(ReadOnlySpan<byte> data, long received)
            {
                if (_useFullBody.Task.IsCompleted)
                    return false;

                _hasher.AppendData(data);
                if (received < prefix.EncodedBytes)
                    return false;

                Span<byte> actual = stackalloc byte[AscfFileFormat.Blake3HashSize];
                _hasher.GetCurrentHash(AscfRawHashAlgorithms.Blake3, actual);
                bool matches = CryptographicOperations.FixedTimeEquals(actual, prefix.Blake3.Span);
                _useFullBody.SetResult(!matches);
                return matches;
            }

            internal Task<bool> NeedsFullBody => _useFullBody.Task;

            public void Dispose() => _hasher.Dispose();
        }
    }
}
