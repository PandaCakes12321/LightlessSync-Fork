using LightlessSync.Utils;
using Lumina.Data.Files;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace LightlessSync.Services.TextureCompression;

using EncoderLease = TextureNativeLibrary<Bc7FNativeModule.Bc7FNativeBindings>.Lease;

public sealed partial class TextureDownscaleService
{
    internal DownloadCompression? TryBeginDownloadCompression(string hash, string gamePath, TextureMapKind mapKind, CancellationToken token)
    {
        if (!_playerPerformanceConfigService.Current.EnableUncompressedTextureCompression
            || _suppressedHashes.ContainsKey(hash) || token.IsCancellationRequested)
            return null;

        var hashAlgorithm = Crypto.DetectAlgo(hash);
        var encoder = Bc7FNativeModule.TryAcquireEncoder(out _);
        return encoder is null ? null : new DownloadCompression(this, encoder, gamePath, mapKind, hashAlgorithm, token);
    }

    private bool CanCompressDownload(TexHeaderInfo header, string? gamePath, TextureMapKind mapKind)
    {
        var config = _playerPerformanceConfigService.Current;
        return header.IsSupported2D && header.Format == TexFile.TextureFormat.B8G8R8A8
            && TextureCompressionCapabilities.SupportsBlockCompressedDimensions(header.Width, header.Height)
            && (!config.EnableTextureDownscale || Math.Max(header.Width, header.Height) <= ResolveTargetMaxDimension())
            && TryResolveInlineAutoCompressionTarget(gamePath, mapKind, header, OtterTex.DXGIFormat.Unknown,
                out var target, out bool includeMips)
            && target == TextureCompressionTarget.BC7
            && (!includeMips || header.MipLevels == Math.Min(TexFileHelper.MaxSupportedMipLevels,
                1 + System.Numerics.BitOperations.Log2((uint)Math.Max(header.Width, header.Height))));
    }

    internal readonly record struct PreparedDownloadCompression(string Path, TexHeaderInfo Header, IDisposable Write);

    internal sealed class DownloadCompression : IAsyncDisposable
    {
        private const int AssistedPrefixMinBytes = 512 * 1024;
        private const int HelperRepeatCacheBytes = 88 * 1024;

        private readonly TextureDownscaleService _owner;
        private readonly EncoderLease _encoder;
        private readonly string _gamePath;
        private readonly TextureMapKind _mapKind;
        private readonly Crypto.HashAlgo _hashAlgorithm;
        private readonly CancellationToken _token;
        private CancellationTokenSource? _stop;
        private readonly byte[] _header = new byte[80];
        private Channel<byte>? _changed;
        private TexFileHelper.TexLayout _layout;
        private TexHeaderInfo _info;
        private IAsyncDisposable? _memory;
        private nint _source;
        private nint _output;
        private int[] _outputOffsets = [];
        private Task _worker = Task.CompletedTask;
        private MipWork? _work;
        private int _headerBytes, _mip, _written;
        private bool _declined, _started, _allowEncodingHelper;
        private string? _preparedPath;
        private string? _preparedHash;
        private IDisposable? _preparedWrite;

        private sealed class MipWork(int mip, int width, int height, int bytes)
        {
            internal readonly int Mip = mip, Width = width, Height = height, Bytes = bytes;
            internal int Available;
            internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private Bc7FNativeModule.Bc7FNativeBindings Bindings => _encoder.Bindings;

        internal DownloadCompression(TextureDownscaleService owner, EncoderLease encoder,
            string gamePath, TextureMapKind mapKind, Crypto.HashAlgo hashAlgorithm, CancellationToken token)
        {
            _owner = owner;
            _encoder = encoder;
            _gamePath = gamePath;
            _mapKind = mapKind;
            _hashAlgorithm = hashAlgorithm;
            _token = token;
        }

        internal async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, long rawSize, CancellationToken token)
        {
            if (_declined)
                return;
            try
            {
                await WriteCoreAsync(bytes, rawSize, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await DeclineAsync(ex).ConfigureAwait(false);
            }
        }

        private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> bytes, long rawSize, CancellationToken token)
        {
            if (_worker.IsFaulted)
                await _worker.ConfigureAwait(false);
            while (!bytes.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                if (_headerBytes < _header.Length)
                {
                    int count = Math.Min(_header.Length - _headerBytes, bytes.Length);
                    bytes.Span[..count].CopyTo(_header.AsSpan(_headerBytes));
                    _headerBytes += count;
                    bytes = bytes[count..];
                    if (_headerBytes < _header.Length)
                        continue;
                    if (!TryInitialize(rawSize, bytes.Length))
                    {
                        _declined = true;
                        _encoder.Dispose();
                        return;
                    }
                }
                if (_mip == _layout.MipCount)
                    throw new InvalidDataException("Unexpected data after the texture mip chain.");
                int sourceBytes = _layout.GetMipSize(_mip);
                if (_work is null && bytes.Length >= sourceBytes)
                {
                    FreePixels(ref _source);
                    await using var cpu = await _owner._textureCompressionService.AcquireEncodingAsync(token).ConfigureAwait(false);
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        sourceBytes = _layout.GetMipSize(_mip);
                        EncodeComplete(bytes.Span[..sourceBytes], Math.Max(1, _layout.Meta.Width >> _mip),
                            Math.Max(1, _layout.Meta.Height >> _mip), _mip);
                        bytes = bytes[sourceBytes..];
                        _mip++;
                    }
                    while (_mip < _layout.MipCount && bytes.Length >= _layout.GetMipSize(_mip));
                    continue;
                }
                if (_work is null)
                {
                    ResizePixels(ref _source, sourceBytes);
                    Volatile.Write(ref _work, new MipWork(_mip, Math.Max(1, _layout.Meta.Width >> _mip),
                        Math.Max(1, _layout.Meta.Height >> _mip), sourceBytes));
                    if (!_started)
                    {
                        _stop = CancellationTokenSource.CreateLinkedTokenSource(_token);
                        _changed = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
                        {
                            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite,
                        });
                        _worker = Task.Run(EncodeAsync, CancellationToken.None);
                        _started = true;
                    }
                }
                int copied = Math.Min(sourceBytes - _written, bytes.Length);
                bytes.Span[..copied].CopyTo(SourcePixels(sourceBytes)[_written..]);
                _written += copied;
                bytes = bytes[copied..];
                Volatile.Write(ref _work.Available, _written);
                _changed!.Writer.TryWrite(0);
                if (_written == sourceBytes)
                {
                    await _work.Completion.Task.WaitAsync(token).ConfigureAwait(false);
                    _written = 0;
                    _mip++;
                    Volatile.Write(ref _work, null);
                    if (bytes.IsEmpty || _mip == _layout.MipCount)
                        FreePixels(ref _source);
                }
            }
        }

        private bool TryInitialize(long rawSize, int remaining)
        {
            if (!TexFileHelper.TryReadCompleteLayout(_header, rawSize, out _layout))
                return false;
            var header = _layout.Header;
            _info = new TexHeaderInfo(header.Type, header.Width, header.Height, header.Depth, checked((byte)header.MipCount),
                header.ArraySize, header.Format);
            if (!_owner.CanCompressDownload(_info, _gamePath, _mapKind))
                return false;
            _outputOffsets = new int[_layout.MipCount + 1];
            for (int mip = 0; mip < _layout.MipCount; mip++)
                _outputOffsets[mip + 1] = checked(_outputOffsets[mip]
                    + TexFileHelper.GetBc7MipLayout(_layout.Meta.Width, _layout.Meta.Height, mip).Size);
            int sourceBytes = remaining == rawSize - _header.Length ? 0 : _layout.GetMipSize(0);
            long bytes = sourceBytes + (long)_outputOffsets[^1];
            long qualityBytes = ((_outputOffsets[1] + 1023L) / 1024) * sizeof(ulong);
            long reservedBytes = bytes + qualityBytes + 128 * 1024;
            _allowEncodingHelper = sourceBytes >= AssistedPrefixMinBytes && Bindings.EncodeAssisted is not null
                && _owner._memoryLimiter.TryAcquire(reservedBytes + HelperRepeatCacheBytes, out _memory);
            if (!_allowEncodingHelper && !_owner._memoryLimiter.TryAcquire(reservedBytes, out _memory))
                return false;
            ResizePixels(ref _output, _outputOffsets[^1]);
            return true;
        }

        private async Task EncodeAsync()
        {
            MipWork? current = null;
            CancellationToken token = _stop!.Token;
            try
            {
                while (await _changed!.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (_changed.Reader.TryRead(out _)) { }
                    var next = Volatile.Read(ref _work);
                    if (next is null || ReferenceEquals(current, next))
                        continue;
                    current = next;
                    nint encoder = 0;
                    try
                    {
                        int consumed = 0;
                        int bandBytes = current.Width * 16;
                        while (consumed < current.Bytes)
                        {
                            int required = Math.Min(current.Bytes, consumed + bandBytes);
                            while (Volatile.Read(ref current.Available) < required)
                                await _changed.Reader.ReadAsync(token).ConfigureAwait(false);
                            await using var cpu = await _owner._textureCompressionService.AcquireEncodingAsync(token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            int available = Volatile.Read(ref current.Available);
                            int ready = available == current.Bytes ? available : available / bandBytes * bandBytes;
                            if (encoder == 0)
                                encoder = Bindings.CreateBgra((uint)current.Width, (uint)current.Height);
                            if (encoder == 0)
                                throw new InvalidOperationException("Could not create BC7 encoder.");
                            EncodePrefix(encoder, ready, current.Mip, _allowEncodingHelper && ready - consumed >= AssistedPrefixMinBytes);
                            consumed = ready;
                        }
                    }
                    finally
                    {
                        if (encoder != 0)
                            Bindings.FreeBgra(encoder);
                    }
                    current.Completion.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                current?.Completion.TrySetCanceled(token);
                throw;
            }
            catch (Exception ex)
            {
                current?.Completion.TrySetException(ex);
                throw;
            }
        }

        private void EncodePrefix(nint encoder, int bytes, int mip, bool allowHelper)
        {
            if (!_owner._textureCompressionService.Bc7fScheduler.EncodePrefix(Bindings, encoder, _source, (ulong)bytes,
                _output + _outputOffsets[mip], (ulong)(_outputOffsets[mip + 1] - _outputOffsets[mip]), allowHelper))
                throw new InvalidDataException("BC7 encoder rejected the texture prefix.");
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "Pins the borrowed input for the synchronous native encoder call.")]
        private unsafe void EncodeComplete(ReadOnlySpan<byte> bytes, int width, int height, int mip)
        {
            fixed (byte* source = bytes)
            {
                if (Bindings.EncodeImage2D((uint)width, (uint)height, (nint)source, (uint)width * 4, TextureDirectColorLayout.Bgra32,
                    _output + _outputOffsets[mip], (uint)Math.Max(1, (width + 3) / 4) * 16,
                    (uint)(_outputOffsets[mip + 1] - _outputOffsets[mip])) == 0)
                    throw new InvalidDataException("BC7 encoder rejected the texture.");
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "Owned native allocations keep texture pixels off the managed large object heap.")]
        private static unsafe void ResizePixels(ref nint pixels, int bytes)
            => pixels = (nint)NativeMemory.Realloc((void*)pixels, checked((nuint)bytes));

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "Access is bounded to the current source mip and ends before the encoder allocation is freed.")]
        private unsafe Span<byte> SourcePixels(int bytes) => new((void*)_source, bytes);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "Access is bounded to the validated BC7 mip chain and ends before the encoder allocation is freed.")]
        private unsafe ReadOnlySpan<byte> OutputPixels => new((void*)_output, _outputOffsets[^1]);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S6640", Justification = "Release pixels only after the mip completes or the worker has stopped.")]
        private static unsafe void FreePixels(ref nint pixels)
        {
            NativeMemory.Free((void*)pixels);
            pixels = 0;
        }

        internal async Task PrepareAsync(string path, CancellationToken token)
        {
            try
            {
                if (_declined || _output == 0)
                    return;
                if (_mip != _layout.MipCount)
                    throw new InvalidDataException("Incomplete texture mip chain.");
                _changed?.Writer.TryComplete();
                await _worker.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                string preparedPath = path + ".bc7.tex";
                _preparedWrite = _owner._fileCacheManager.BeginManagedCacheWrite(preparedPath);
                using (var output = new FileStream(preparedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    _preparedPath = preparedPath;
                    _preparedHash = TexFileHelper.SaveBc7(output, _layout.Meta, OutputPixels,
                        _owner._playerPerformanceConfigService.Current.KeepOriginalTextureFiles ? null : _hashAlgorithm);
                }
                await ReleaseEncoderAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await DeclineAsync(ex).ConfigureAwait(false);
            }
        }

        private async ValueTask DeclineAsync(Exception exception)
        {
            _declined = true;
            _owner._logger.LogDebug(exception, "Deferring download texture compression for {GamePath}", _gamePath);
            await ReleaseEncoderAsync().ConfigureAwait(false);
            ReleasePrepared();
        }

        private void ReleasePrepared()
        {
            _owner._fileCacheManager.TryDeleteCacheFile(_preparedPath);
            _preparedWrite?.Dispose();
            _preparedWrite = null;
            _preparedPath = null;
            _preparedHash = null;
        }

        internal PreparedDownloadCompression? TakePrepared()
        {
            string? path = _preparedPath;
            var write = _preparedWrite;
            _preparedPath = null;
            _preparedHash = null;
            _preparedWrite = null;
            return path is null ? null : new PreparedDownloadCompression(path, _info, write!);
        }

        internal bool MatchesSelection((string GamePath, TextureMapKind MapKind) selection)
            => selection == (_gamePath, _mapKind);

        internal bool CanDeferOriginal
            => !_declined && !_owner._playerPerformanceConfigService.Current.KeepOriginalTextureFiles;

        internal bool CanReplaceOriginal(string hash)
            => _preparedPath is not null && _preparedHash is not null && !_owner._playerPerformanceConfigService.Current.KeepOriginalTextureFiles
                && !_owner._suppressedHashes.ContainsKey(hash) && _owner.CanCompressDownload(_info, _gamePath, _mapKind);

        internal string? PreparedPath => _preparedPath;

        internal async Task<(string Path, string ContentHash)?> TryPrepareReplacementAsync(string hash, CancellationToken token)
        {
            if (!CanReplaceOriginal(hash))
                return null;
            try
            {
                string path = _preparedPath!;
                using var input = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                long length = RandomAccess.GetLength(input);
                if (!TexFileHelper.IsValidBc7TexFile(input, length))
                    throw new InvalidDataException("Invalid prepared BC7 texture.");
                using var stream = new FileStream(input, FileAccess.Read, bufferSize: 1, isAsync: true);
                string contentHash = await Crypto.ComputeStreamHashAsync(stream, _hashAlgorithm, length, token).ConfigureAwait(false);
                if (!string.Equals(contentHash, _preparedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Prepared BC7 texture changed before publication.");
                return (path, contentHash);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await DeclineAsync(ex).ConfigureAwait(false);
                return null;
            }
        }

        internal AssetOptimizationJob? Schedule(string hash, string path, string gamePath, TextureMapKind kind,
            AssetProcessingPriority priority, CancellationToken token)
            => _owner.ScheduleDownscaleCore(hash, path, gamePath, new(kind),
                _owner._playerPerformanceConfigService.Current.KeepOriginalTextureFiles, token, priority, this);

        private async ValueTask ReleaseEncoderAsync()
        {
            _stop?.Cancel();
            try { await _worker.ConfigureAwait(false); }
            catch (Exception) { /* The producer observes worker failures before falling back. */ }
            // A canceled producer may no longer be awaiting this mip's completion.
            _ = _work?.Completion.Task.Exception;
            _encoder.Dispose();
            FreePixels(ref _source);
            FreePixels(ref _output);
            if (_memory is not null)
            {
                await _memory.DisposeAsync().ConfigureAwait(false);
                _memory = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseEncoderAsync().ConfigureAwait(false);
            _stop?.Dispose();
            ReleasePrepared();
        }
    }
}
