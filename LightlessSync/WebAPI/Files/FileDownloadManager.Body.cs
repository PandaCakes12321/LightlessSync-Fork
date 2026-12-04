using ASCF;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.TextureCompression;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager
{
    private const int DownloadReadSize = 64 * 1024;
    private const int _maxBufferedAscfDownloads = 16;
    private const int _maxBufferedXubc7Downloads = 2;
    private int _bufferedAscfDownloads;
    private int _bufferedXubc7Downloads;

    private enum DownloadBufferReservation { None, Ascf, Xubc7 }

    private readonly record struct DownloadBodyTarget(string Path, DownloadWireKind WireKind,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? StreamConsumer,
        AscfDownloadConsumer? AscfConsumer, Xubc7DownloadRange? Range);

    internal async Task<DownloadTransferResult> DownloadFileThrottled(
        Uri requestUrl,
        string destinationFilename,
        DownloadProgress progress,
        DownloadSlotLease downloadSlot,
        CancellationToken ct,
        FileTransferConnection connection,
        DownloadWireKind wireKind = DownloadWireKind.Direct,
        TimeSpan? readIdleTimeout = null,
        DirectDownloadResumeState? preparedResume = null,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? streamConsumer = null,
        AscfDownloadConsumer? ascfConsumer = null,
        Xubc7DownloadRange? xubc7Range = null)
    {
        DirectDownloadResumeState resume = DirectDownloadResumeState.Restart;
        if (wireKind == DownloadWireKind.ResumableDirect)
        {
            try
            {
                resume = preparedResume ?? await ReadSavedResumeAsync(destinationFilename, ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Restart if the saved partial could not be inspected.
            }
            catch
            {
                downloadSlot.Release();
                throw;
            }
        }

        var opened = await OpenDownloadResponseAsync(requestUrl, connection, progress, downloadSlot,
            wireKind == DownloadWireKind.QueuedBlock, resume, xubc7Range, ct).ConfigureAwait(false);
        var target = new DownloadBodyTarget(destinationFilename, wireKind, streamConsumer, ascfConsumer, xubc7Range);
        using var destination = new DownloadBodyDestination(this, target, opened);
        try
        {
            await destination.ReceiveAsync(progress, downloadSlot,
                readIdleTimeout ?? FileHttpResponseReader.NoProgressTimeout, ct).ConfigureAwait(false);
            return destination.Complete(ct);
        }
        catch (Exception ex)
        {
            Exception? abortFailure = null;
            try { await destination.AbortAsync(ex).ConfigureAwait(false); }
            catch (Exception failure) { abortFailure = failure; }

            try
            {
                if (!await destination.TryKeepPartialAsync(abortFailure ?? ex, ct).ConfigureAwait(false))
                    TryDeleteDownloadArtifacts(destinationFilename);
                else if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.LogDebug("Preserving partial download for {url} after failure ({type})",
                        SanitizeDirectUrl(requestUrl.AbsoluteUri), (abortFailure ?? ex).GetType().Name);
            }
            catch
            {
                // Preserve the original transfer error.
            }

            if (abortFailure is not null)
                ExceptionDispatchInfo.Throw(abortFailure);
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadDownloadBodyAsync(Stream body, DownloadBodyDestination destination,
        Xubc7DownloadRange.FullResponsePrefix? prefixCheck, DownloadProgress progress, DownloadSlotLease downloadSlot,
        TimeSpan readIdleTimeout, CancellationToken ct)
    {
        var timingProfile = OperationTimingProfile.Current;
        CancellationToken transferToken = destination.TransferToken(ct);
        using var stream = new ThrottledDownloadBody(body, _orchestrator.DownloadBandwidth, transferToken);
        var readCts = CancellationTokenSource.CreateLinkedTokenSource(transferToken);
        long transferStarted = Stopwatch.GetTimestamp();
        try
        {
            bool completedAtPrefix = false;
            while (!completedAtPrefix)
            {
                transferToken.ThrowIfCancellationRequested();

                int readOffset = destination.PendingBytes;
                Memory<byte> readBuffer = destination.GetReadBuffer();
                if (prefixCheck is not null)
                    readBuffer = readBuffer[..prefixCheck.LimitRead(destination.BytesTransferred, readBuffer.Length)];
                ValueTask<int> read = stream.ReadAsync(readBuffer, readCts.Token);
                bool readPending = !read.IsCompleted;
                bool deadlineArmed = readPending && readIdleTimeout > TimeSpan.Zero;
                if (deadlineArmed)
                    readCts.CancelAfter(readIdleTimeout);

                if (readPending && destination.HasSpoolConsumer && readOffset > 0)
                {
                    try { await destination.WritePendingAsync(transferToken).ConfigureAwait(false); }
                    catch
                    {
                        await CancelPendingReadAsync(readCts, read).ConfigureAwait(false);
                        throw;
                    }
                }

                int bytesRead;
                try { bytesRead = await read.ConfigureAwait(false); }
                catch (OperationCanceledException ex) when (deadlineArmed && readCts.IsCancellationRequested
                    && !transferToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Download stalled for {readIdleTimeout}.", ex);
                }

                if (bytesRead == 0)
                {
                    destination.ValidateEndOfBody();
                    break;
                }
                if (deadlineArmed)
                    FileHttpResponseReader.ResetReadDeadline(ref readCts, transferToken);

                completedAtPrefix = destination.AcceptRead(readOffset, bytesRead, prefixCheck);
                if (!completedAtPrefix && destination.NeedsPrefixSpool)
                {
                    await destination.SpillPrefixAsync(ct).ConfigureAwait(false);
                    var spoolToken = destination.TransferToken(ct);
                    if (spoolToken != transferToken)
                    {
                        transferToken = spoolToken;
                        stream.UpdateTransferToken(transferToken);
                        readCts.Dispose();
                        readCts = CancellationTokenSource.CreateLinkedTokenSource(transferToken);
                    }
                }

                long pacingDeadline = stream.GetPacingDeadline(bytesRead);
                if (destination.ShouldWritePending(pacingDeadline))
                    await destination.WritePendingAsync(transferToken).ConfigureAwait(false);

                progress.Report(bytesRead);
                if (pacingDeadline != 0)
                    await stream.WaitForPacingAsync(pacingDeadline).ConfigureAwait(false);
            }

            destination.IsXubc7Prefix |= completedAtPrefix;
            long bodyEnded = Stopwatch.GetTimestamp();
            downloadSlot.Routing?.Complete(destination.BytesTransferred, Stopwatch.GetElapsedTime(transferStarted, bodyEnded),
                stream.WasBandwidthLimited);
            downloadSlot.Release();
            if (timingProfile is not null && bodyEnded > transferStarted)
                timingProfile.RecordTicks("download.http_body", bodyEnded - transferStarted);
        }
        finally
        {
            readCts.Dispose();
            if (destination.HasSpool && destination.PendingBytes > 0 && !transferToken.IsCancellationRequested)
                await destination.WritePendingAsync(transferToken).ConfigureAwait(false);
        }
    }

    private sealed class DownloadBodyDestination(FileDownloadManager owner, DownloadBodyTarget target, DownloadResponse response)
        : IDisposable
    {
        private readonly HttpResponseMessage _message = response.Message;
        private string? _etagPath;
        private EntityTagHeaderValue? _responseTag;
        private byte[]? _buffer;
        private int _readCapacity;
        private int _prefixSpillLength;
        private DownloadBufferReservation _reservation;
        private FileStream? _spool;
        private ProgressiveDownloadPipeline? _pipeline;
        private long? _expectedBodyLength;

        public long ResumeOffset { get; } = response.ResumeOffset;
        public bool IsXubc7Prefix { get; set; } = response.IsXubc7Prefix;
        private long? AdvertisedTotal => _expectedBodyLength + ResumeOffset;
        public long BytesTransferred { get; private set; }
        public int PendingBytes { get; private set; }
        public bool HasSpool => _spool is not null;
        public bool HasSpoolConsumer => _pipeline is not null;
        public bool NeedsPrefixSpool => _prefixSpillLength != 0 && PendingBytes == _prefixSpillLength;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask ReceiveAsync(DownloadProgress progress, DownloadSlotLease downloadSlot,
            TimeSpan readIdleTimeout, CancellationToken token)
        {
            bool bodyCompleted = false;
            try
            {
                try
                {
                    var headers = _message.Content.Headers;
                    long? total = IsXubc7Prefix ? headers.ContentLength : headers.ContentRange?.Length ?? headers.ContentLength;
                    _expectedBodyLength = total - ResumeOffset;
                    progress.BeginAttempt(ResumeOffset, total is > 0 ? total : null);
                    using var prefixCheck = target.WireKind == DownloadWireKind.Direct && !IsXubc7Prefix
                        ? target.Range?.TryReadPrefixFromFullResponse(_message) : null;
                    await OpenAsync(prefixCheck is not null, token).ConfigureAwait(false);

                    var body = await _message.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    StartSpoolConsumer(prefixCheck?.NeedsFullBody, token);
                    await owner.ReadDownloadBodyAsync(body, this, prefixCheck, progress, downloadSlot, readIdleTimeout, token)
                        .ConfigureAwait(false);

                    var transferToken = TransferToken(token);
                    if (_spool is not null)
                        await _spool.FlushAsync(transferToken).ConfigureAwait(false);
                    else
                        transferToken.ThrowIfCancellationRequested();
                    progress.CompleteAttempt(_spool?.Position ?? BytesTransferred);
                    if (target.Range is { } range)
                    {
                        if (_message.StatusCode == HttpStatusCode.PartialContent)
                            OperationTimingProfile.CountCurrent("download.xubc7.partial_response");
                        else if (IsXubc7Prefix)
                            OperationTimingProfile.CountCurrent("download.xubc7.full_response_prefix");
                        else
                        {
                            OperationTimingProfile.CountCurrent(prefixCheck is null
                                ? "download.xubc7.full_response_headers" : "download.xubc7.full_response_digest_mismatch");
                            if (owner.Logger.IsEnabled(LogLevel.Debug))
                            {
                                string? cacheStatus = _message.Headers.TryGetValues("cf-cache-status", out var values) ? values.FirstOrDefault() : null;
                                owner.Logger.LogDebug("XUBC7 full response from {host} with HTTP/{version} and CDN status {cacheStatus}. "
                                    + "Cutoff check {cutoffCheck}. Received {receivedBytes} bytes for a {cutoffBytes} byte cutoff and {archiveBytes} byte catalog archive",
                                    _message.RequestMessage?.RequestUri?.Host, _message.Version, cacheStatus,
                                    prefixCheck is null ? "skipped" : "digest mismatch", BytesTransferred, range.Prefix.EncodedBytes, range.Prefix.EncodedSize);
                            }
                        }
                    }
                }
                finally
                {
                    if (_spool is not null)
                        await _spool.DisposeAsync().ConfigureAwait(false);
                }
                bodyCompleted = true;
            }
            finally
            {
                try
                {
                    using (_message)
                        progress.Flush();
                }
                catch (Exception ex) when (!bodyCompleted)
                {
                    owner.Logger.LogDebug(ex, "Could not close the failed download response.");
                }
                finally
                {
                    downloadSlot.Release();
                }
            }
        }

        private async ValueTask OpenAsync(bool checksFullResponsePrefix, CancellationToken token)
        {
            _etagPath = target.WireKind == DownloadWireKind.ResumableDirect ? target.Path + ".etag" : null;
            _responseTag = _etagPath is null ? null : _message.Headers.ETag;
            int bufferedLength = ReserveBuffer(checksFullResponsePrefix);
            _readCapacity = bufferedLength switch { 0 => DownloadReadSize, < DownloadReadSize => bufferedLength + 1, _ => bufferedLength };
            _buffer = ArrayPool<byte>.Shared.Rent(_readCapacity);
            if (_reservation != DownloadBufferReservation.None)
                return;

            bool resuming = ResumeOffset > 0;
            if (!resuming && _etagPath is not null)
                File.Delete(_etagPath);
            _spool = OpenSpool();

            if (resuming && _spool.Position != ResumeOffset)
                throw new IOException("The partial download changed before it could be resumed.");

            if (!resuming && _etagPath is not null && FileHttpResponseReader.HasStrongWireBlake3Tag(_responseTag))
                await File.WriteAllTextAsync(_etagPath, _responseTag!.ToString(), token).ConfigureAwait(false);
        }

        private int ReserveBuffer(bool checksFullResponsePrefix)
        {
            const int maxXubc7Buffer = Xubc7TextureDecodePipeline.MaximumBufferedPrefixBytes;
            bool prefixOnly = checksFullResponsePrefix && _expectedBodyLength > maxXubc7Buffer;
            long? xubc7Length = prefixOnly ? target.Range!.Prefix.EncodedBytes : _expectedBodyLength;
            if (target.Range?.ConsumeBufferedAsync is not null &&
                (IsXubc7Prefix || (checksFullResponsePrefix && target.StreamConsumer is null && target.AscfConsumer is not null)) &&
                xubc7Length is > 0 and <= maxXubc7Buffer &&
                TryReserveBufferedDownload(ref owner._bufferedXubc7Downloads, _maxBufferedXubc7Downloads))
            {
                _reservation = DownloadBufferReservation.Xubc7;
                int length = (int)xubc7Length.Value;
                if (prefixOnly)
                    _prefixSpillLength = length;
                return length;
            }

            if (!IsXubc7Prefix && target.AscfConsumer is not null && _etagPath is not null && ResumeOffset == 0 &&
                _expectedBodyLength is > 0 and <= DownloadReadSize && !File.Exists(target.Path) &&
                TryReserveBufferedDownload(ref owner._bufferedAscfDownloads, _maxBufferedAscfDownloads))
            {
                _reservation = DownloadBufferReservation.Ascf;
                return (int)_expectedBodyLength.Value;
            }

            return 0;
        }

        private void StartSpoolConsumer(Task<bool>? fullBodyRequired, CancellationToken token)
        {
            if (_spool is null || IsXubc7Prefix)
                return;

            var consumer = target.StreamConsumer;
            if (consumer is null && target.AscfConsumer is { } ascfConsumer)
                consumer = (input, ct) => owner.ConsumeSpooledAscfAsync(input, ascfConsumer, AdvertisedTotal, ct);
            if (consumer is null)
                return;

            int recentByteCapacity = _etagPath is not null && target.AscfConsumer is not null && _expectedBodyLength is long receivedLength
                && receivedLength > 0 && receivedLength > DownloadReadSize - ResumeOffset
                && receivedLength <= RecentSpoolBytes.MaxCapacity - ResumeOffset ? (int)receivedLength : 0;
            _pipeline = new ProgressiveDownloadPipeline(target.Path, _spool.Position, consumer,
                owner._downloadDecodeLimiter.AcquireContextAsync, token, recentByteCapacity, fullBodyRequired);
        }

        public CancellationToken TransferToken(CancellationToken token) => _pipeline?.TransferToken ?? token;

        public Memory<byte> GetReadBuffer()
            => PendingBytes == _readCapacity ? new byte[1]
                : _buffer.AsMemory(PendingBytes, Math.Min(DownloadReadSize, _readCapacity - PendingBytes));

        public void ValidateEndOfBody()
        {
            if (_expectedBodyLength is { } length && BytesTransferred != length)
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "Download body ended before its declared length.");
        }

        public bool AcceptRead(int offset, int count, Xubc7DownloadRange.FullResponsePrefix? prefixCheck)
        {
            if (_expectedBodyLength is { } length && BytesTransferred > length - count)
                throw new HttpRequestException(HttpRequestError.InvalidResponse, "Download body exceeded its size limit.");

            var received = _buffer.AsSpan(PendingBytes, count);
            if (offset != PendingBytes)
                _buffer.AsSpan(offset, count).CopyTo(received);
            if (target.WireKind == DownloadWireKind.QueuedBlock)
                MungeBuffer(received);

            PendingBytes += count;
            BytesTransferred += count;
            return prefixCheck?.Append(received, BytesTransferred) == true;
        }

        public bool ShouldWritePending(long pacingDeadline)
            => _spool is not null && (PendingBytes == _readCapacity || (pacingDeadline != 0
                && _pipeline?.WouldUnblockReader(_spool.Position + PendingBytes) == true));

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask WritePendingAsync(CancellationToken token)
        {
            var bytes = _buffer.AsMemory(0, PendingBytes);
            PendingBytes = 0;
            await _spool!.WriteAsync(bytes, token).ConfigureAwait(false);
            _pipeline?.Publish(_spool.Position, bytes.Span);
        }

        public async ValueTask SpillPrefixAsync(CancellationToken token)
        {
            _spool = OpenSpool();
            await WritePendingAsync(token).ConfigureAwait(false);
            _prefixSpillLength = 0;
            var spoolBuffer = ArrayPool<byte>.Shared.Rent(DownloadReadSize);
            ReleaseBuffer();
            _buffer = spoolBuffer;
            _readCapacity = DownloadReadSize;
            StartSpoolConsumer(null, token);
        }

        private FileStream OpenSpool()
            => new(target.Path, ResumeOffset > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, !IsXubc7Prefix && (target.StreamConsumer is not null || target.AscfConsumer is not null)
                    ? FileShare.Read : FileShare.None, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

        public Task AbortAsync(Exception error) => _pipeline?.AbortAsync(error) ?? Task.CompletedTask;

        public async ValueTask<bool> TryKeepPartialAsync(Exception error, CancellationToken token)
        {
            if (target.WireKind != DownloadWireKind.ResumableDirect || !ShouldPreservePartialDownload(error, token))
                return false;

            if (_reservation == DownloadBufferReservation.None)
                return true;

            if (_buffer is null || BytesTransferred == 0 || _etagPath is null || !FileHttpResponseReader.HasStrongWireBlake3Tag(_responseTag))
                return false;

            try
            {
                File.Delete(_etagPath);
                await File.WriteAllBytesAsync(target.Path, _buffer.AsMemory(0, (int)BytesTransferred), token).ConfigureAwait(false);
                await File.WriteAllTextAsync(_etagPath, _responseTag!.ToString(), token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                return false;
            }
        }

        public DownloadTransferResult Complete(CancellationToken token)
        {
            if (_reservation == DownloadBufferReservation.None)
                return new(BytesTransferred, _pipeline?.CompleteAsync() ?? Task.CompletedTask, IsXubc7Prefix);

            var input = new BufferedDownloadInput(owner, _buffer!, checked((int)BytesTransferred), _reservation);
            _buffer = null;
            _reservation = DownloadBufferReservation.None;
            var completion = ConsumeBufferedDownloadAsync(input, target.AscfConsumer, IsXubc7Prefix ? target.Range : null, token);
            return new(BytesTransferred, completion, IsXubc7Prefix, IsBuffered: true);
        }

        public void Dispose() => ReleaseBuffer();

        private void ReleaseBuffer()
        {
            if (_buffer is { } bytes)
            {
                _buffer = null;
                ArrayPool<byte>.Shared.Return(bytes);
            }

            if (_reservation != DownloadBufferReservation.None)
            {
                owner.ReleaseBufferedDownload(_reservation);
                _reservation = DownloadBufferReservation.None;
            }
        }
    }

    private static bool TryReserveBufferedDownload(ref int active, int maximum)
    {
        if (Interlocked.Increment(ref active) <= maximum)
            return true;

        Interlocked.Decrement(ref active);
        return false;
    }

    private static async Task ConsumeBufferedDownloadAsync(BufferedDownloadInput input, AscfDownloadConsumer? ascfConsumer,
        Xubc7DownloadRange? prefix, CancellationToken token)
    {
        await using (input.ConfigureAwait(false))
        {
            if (prefix is { ConsumeBufferedAsync: { } consume })
            {
                await Task.Yield();
                await consume(new(input.Payload, prefix.Prefix, input), token).ConfigureAwait(false);
                return;
            }

            await input.AcquireContextAsync(token).ConfigureAwait(false);
            await ascfConsumer!(input.Stream, input, token).ConfigureAwait(false);
        }
    }

    private sealed class BufferedDownloadInput(FileDownloadManager owner, byte[] body, int length, DownloadBufferReservation reservation)
        : IAscfStreamDecodeScheduler, IAsyncDisposable
    {
        private MemoryStream? _stream;
        private byte[]? _body = body;
        private IAsyncDisposable? _context;

        private byte[] Body => _body ?? throw new ObjectDisposedException(nameof(BufferedDownloadInput));
        public ReadOnlyMemory<byte> Payload => Body.AsMemory(0, length);
        public Stream Stream => _stream ??= new MemoryStream(Body, 0, length, writable: false);
        public long? ExpectedEncodedLength => length;

        public ArrayPool<byte> GetScratchPool(int minimumLength)
            => AscfDownloadBufferPool.ForSize(minimumLength);

        public async ValueTask AcquireContextAsync(CancellationToken token)
            => _context = await owner._downloadDecodeLimiter.AcquireContextAsync(token).ConfigureAwait(false);

        public ValueTask WaitForBytesAsync(long encodedLength, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (encodedLength > length)
                throw new EndOfStreamException("ASCF payload exceeded the downloaded body.");

            return ValueTask.CompletedTask;
        }

        public ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken token)
            => owner._downloadDecodeLimiter.AcquireAsync(token);

        public ValueTask DisposeAsync()
        {
            if (_body is not { } buffer)
                return ValueTask.CompletedTask;

            _stream?.Dispose();
            _stream = null;
            _body = null;
            ArrayPool<byte>.Shared.Return(buffer);
            owner.ReleaseBufferedDownload(reservation);
            var context = _context;
            _context = null;
            return context?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }

    private void ReleaseBufferedDownload(DownloadBufferReservation reservation)
        => Interlocked.Decrement(ref (reservation == DownloadBufferReservation.Xubc7 ? ref _bufferedXubc7Downloads : ref _bufferedAscfDownloads));

    private static async Task CancelPendingReadAsync(CancellationTokenSource readCancellation, ValueTask<int> pendingRead)
    {
        try
        {
            try { await readCancellation.CancelAsync().ConfigureAwait(false); }
            finally { await pendingRead.ConfigureAwait(false); }
        }
        catch
        {
            //  preserve the write failure after the pending read releases the pooled buffer
        }
    }

    internal static bool ShouldPreservePartialDownload(Exception exception, CancellationToken token)
        => !token.IsCancellationRequested
            && exception is TimeoutException or OperationCanceledException or HttpRequestException or IOException;
}
