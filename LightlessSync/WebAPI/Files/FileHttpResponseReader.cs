using LightlessSync.API.Routes;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

internal static class FileHttpResponseReader
{
    internal static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(30);
    private const string WireBlake3TagPrefix = "\"wire-blake3-";

    internal static bool HasArchiveContentEncoding(HttpContentHeaders headers, bool allowWrappedLz4 = false)
    {
        var encodings = headers.ContentEncoding;
        if (encodings.Count == 0)
            return true;
        if (encodings.Count != 1)
            return false;

        string encoding = encodings.First();
        return string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(encoding, LightlessFiles.FileFormatAscf, StringComparison.OrdinalIgnoreCase)
            || (allowWrappedLz4 && string.Equals(encoding, LightlessFiles.FileFormatWrappedLz4, StringComparison.OrdinalIgnoreCase));
    }

    internal static ContentRangeHeaderValue? GetSinglePartByteRange(HttpContentHeaders headers)
    {
        return headers.ContentRange is { HasRange: true, HasLength: true } range
            && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(headers.ContentType?.MediaType, "multipart/byteranges", StringComparison.OrdinalIgnoreCase)
            ? range : null;
    }

    internal static bool HasStrongWireBlake3Tag(EntityTagHeaderValue? tag)
    {
        if (tag is not { IsWeak: false })
            return false;

        var digest = ReadWireBlake3Tag(tag);
        return !digest.IsEmpty && Crypto.HasOnlyHexDigits(digest);
    }

    internal static bool MatchesWireBlake3Tag(EntityTagHeaderValue tag, ReadOnlySpan<char> expectedHash)
        => expectedHash.Length == Crypto.Blake3HexLength && ReadWireBlake3Tag(tag).SequenceEqual(expectedHash);

    private static ReadOnlySpan<char> ReadWireBlake3Tag(EntityTagHeaderValue tag)
    {
        var text = tag.Tag.AsSpan();
        return text.Length == WireBlake3TagPrefix.Length + Crypto.Blake3HexLength + 1
            && text[^1] == '"' && text.StartsWith(WireBlake3TagPrefix, StringComparison.Ordinal)
            ? text.Slice(WireBlake3TagPrefix.Length, Crypto.Blake3HexLength) : default;
    }

    internal static async Task<BufferedContent> ReadAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        response.EnsureSuccessStatusCode();
        return await ReadContentAsync(response.Content, maximumBytes, NoProgressTimeout, token).ConfigureAwait(false);
    }

    internal static async Task<BufferedContent> ReadBufferedAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        try
        {
            return await ReadContentAsync(response.Content, maximumBytes, NoProgressTimeout, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new HttpRequestException(ex.Message, ex, response.IsSuccessStatusCode ? null : response.StatusCode);
        }
        catch (HttpRequestException ex) when (!response.IsSuccessStatusCode && ex.StatusCode is null)
        {
            throw new HttpRequestException(ex.Message, ex, response.StatusCode);
        }
        catch (TimeoutException ex) when (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(ex.Message, ex, response.StatusCode);
        }
    }

    internal static string RequireSuccessBody(HttpResponseMessage response, string operation, string content, ILogger logger)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = FileHttpResponseDiagnostics.TrimBody(content);
            logger.LogWarning("{operation} returned HTTP {status}: {body}", operation, response.StatusCode, body);
            throw new HttpRequestException(
                $"{operation} returned HTTP {(int)response.StatusCode} ({response.StatusCode}): {body}",
                null, response.StatusCode);
        }

        if (!string.IsNullOrWhiteSpace(content))
            return content;

        logger.LogWarning("{operation} returned blank success body (status={status}, contentLength={contentLength})",
            operation, response.StatusCode, response.Content.Headers.ContentLength);
        throw new HttpRequestException($"{operation} returned blank success body");
    }

    internal static void ResetReadDeadline(ref CancellationTokenSource deadline, CancellationToken token)
    {
        if (!deadline.TryReset())
        {
            deadline.Dispose();
            deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        }
    }

    internal static async Task<BufferedContent> ReadContentAsync(HttpContent content, int maximumBytes, TimeSpan readTimeout,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("File service response exceeds the response limit.");

        byte[]? buffer = null;
        try
        {
            CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            Stream? stream = null;
            int count = 0;
            try
            {
                int initialSize = (int)Math.Min(maximumBytes, content.Headers.ContentLength ?? 64 * 1024);
                buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, initialSize));
                Task<Stream> opening = content.ReadAsStreamAsync(deadline.Token);
                bool openingPending = !opening.IsCompleted;
                if (openingPending)
                    deadline.CancelAfter(readTimeout);
                stream = await opening.ConfigureAwait(false);
                if (openingPending)
                    ResetReadDeadline(ref deadline, token);

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    bool atLimit = count == maximumBytes;
                    if (!atLimit && count == buffer.Length)
                    {
                        byte[] expanded = ArrayPool<byte>.Shared.Rent((int)Math.Min(maximumBytes, buffer.Length * 2L));
                        buffer.AsSpan(0, count).CopyTo(expanded);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = expanded;
                    }
                    Memory<byte> destination = atLimit
                        ? new byte[1]
                        : buffer.AsMemory(count, Math.Min(buffer.Length - count, maximumBytes - count));
                    ValueTask<int> pendingRead = stream.ReadAsync(destination, deadline.Token);
                    bool readPending = !pendingRead.IsCompleted;
                    if (readPending)
                        deadline.CancelAfter(readTimeout);
                    int read = await pendingRead.ConfigureAwait(false);
                    if (readPending)
                        ResetReadDeadline(ref deadline, token);
                    if (read == 0) break;
                    if (atLimit)
                        throw new InvalidDataException("File service response exceeds the response limit.");
                    count += read;
                }
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new TimeoutException($"File service response stalled for {readTimeout}.", ex);
            }
            finally
            {
                deadline.Dispose();
                if (stream is not null)
                    await stream.DisposeAsync().ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            BufferedContent payload = new(buffer, count) { Headers = { ContentType = content.Headers.ContentType } };
            buffer = null;
            return payload;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal sealed class BufferedContent(byte[] buffer, int length) : HttpContent
    {
        private byte[]? _buffer = buffer;

        internal ReadOnlyMemory<byte> Payload => GetBuffer().AsMemory(0, length);

        internal async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, string operation, ILogger logger, CancellationToken token)
        {
            if (!response.IsSuccessStatusCode)
                RequireSuccessBody(response, operation, await ReadAsStringAsync(token).ConfigureAwait(false), logger);

            try
            {
                return await this.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, token).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                string content = RequireSuccessBody(response, operation, await ReadAsStringAsync(token).ConfigureAwait(false), logger);
                string body = FileHttpResponseDiagnostics.TrimBody(content);
                logger.LogWarning(ex, "{operation} returned unreadable payload (status={status}, length={length}): {body}",
                    operation, response.StatusCode, content.Length, body);
                throw new JsonException(
                    $"{operation} returned unreadable payload (status={response.StatusCode}, length={content.Length}): {body}", ex);
            }
        }

        private byte[] GetBuffer()
            => _buffer ?? throw new ObjectDisposedException(nameof(BufferedContent));

        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(Payload).AsTask();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => stream.WriteAsync(Payload, cancellationToken).AsTask();

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new MemoryStream(GetBuffer(), 0, length, writable: false, publiclyVisible: false));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CreateContentReadStreamAsync();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref _buffer, null) is { } owned)
                ArrayPool<byte>.Shared.Return(owned);
        }
    }
}
