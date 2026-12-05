using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

internal static class FileHttpResponseReader
{
    internal static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(30);

    internal static async Task<BufferedContent> ReadAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        response.EnsureSuccessStatusCode();
        return await ReadContentAsync(response.Content, maximumBytes, token).ConfigureAwait(false);
    }

    internal static async Task<BufferedContent> ReadBufferedAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        try
        {
            return await ReadContentAsync(response.Content, maximumBytes, token).ConfigureAwait(false);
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

    private static async Task<BufferedContent> ReadContentAsync(HttpContent content, int maximumBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("File service response exceeds the response limit.");

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(NoProgressTimeout);
        int initialSize = (int)Math.Min(maximumBytes, content.Headers.ContentLength ?? 64 * 1024);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, initialSize));
        bool ownsBuffer = true;
        try
        {
            int count = 0;
            await using (Stream stream = await content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
            {
                while (true)
                {
                    deadline.CancelAfter(NoProgressTimeout);
                    if (count == maximumBytes)
                    {
                        if (await stream.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false) != 0)
                            throw new InvalidDataException("File service response exceeds the response limit.");
                        break;
                    }
                    if (count == buffer.Length)
                    {
                        byte[] expanded = ArrayPool<byte>.Shared.Rent((int)Math.Min(maximumBytes, buffer.Length * 2L));
                        buffer.AsSpan(0, count).CopyTo(expanded);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = expanded;
                    }
                    int read = await stream.ReadAsync(buffer.AsMemory(count, Math.Min(buffer.Length - count, maximumBytes - count)), deadline.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    count += read;
                }
            }
            deadline.Token.ThrowIfCancellationRequested();
            BufferedContent payload = new(buffer, count) { Headers = { ContentType = content.Headers.ContentType } };
            ownsBuffer = false;
            return payload;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"File service response stalled for {NoProgressTimeout}.", ex);
        }
        finally
        {
            if (ownsBuffer)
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
