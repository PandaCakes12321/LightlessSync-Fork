using LightlessSync.FileCache;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Collections.Concurrent;

namespace LightlessSync.Services.ModelDecimation
{
    internal sealed class MdlCachedOutputValidator(ILogger logger)
    {
        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

        public bool IsUsable(string path)
        {
            Entry entry = _entries.GetOrAdd(path, static _ => new Entry());
            lock (entry.Sync)
            {
                try
                {
                    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                    long length = stream.Length;
                    bool usable = false;
                    string? reason = "The model file length is invalid.";
                    if (length > 0 && length <= Array.MaxLength)
                    {
                        if (entry.Validation is { } cached && length == cached.Length)
                        {
                            if (Matches(stream, cached))
                                return cached.Usable;
                            stream.Position = 0;
                        }

                        var handle = stream.SafeFileHandle;
                        bool hasGeneration = FileGenerationIdentityReader.TryRead(handle, out var generation);
                        byte[] data = new byte[(int)length];
                        stream.ReadExactly(data);
                        if (stream.Length != data.Length)
                            return false;
                        usable = MdlPreservedMetadata.TryValidate(data, out var ranges, out reason);
                        if (hasGeneration && (!FileGenerationIdentityReader.TryRead(handle, out var after, generation.Identity)
                            || generation != after))
                            return false;
                        using var hasher = Crypto.CreateBlake3Hasher();
                        hasher.Update(data.AsSpan(0, ranges.PrefixLength));
                        hasher.Update(data.AsSpan(ranges.IndexOffset, ranges.IndexLength));
                        entry.Validation = new Validation(length, ranges, hasher.Finalize(), usable);
                    }

                    if (!usable)
                        logger.LogWarning("Ignoring invalid decimated model {Path}: {Reason}", path, reason);
                    return usable;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _entries.TryRemove(new KeyValuePair<string, Entry>(path, entry));
                    logger.LogTrace(ex, "Failed to validate decimated model {Path}", path);
                    return false;
                }
            }
        }

        public void Forget(string path)
            => _entries.TryRemove(path, out _);

        private static bool Matches(FileStream stream, Validation cached)
        {
            using var hasher = Crypto.CreateBlake3Hasher();
            var ranges = cached.Ranges;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(65536, Math.Max(ranges.PrefixLength, ranges.IndexLength)));
            try
            {
                Append(ranges.PrefixLength);
                if (ranges.IndexLength != 0)
                {
                    stream.Position = ranges.IndexOffset;
                    Append(ranges.IndexLength);
                }
                return hasher.Finalize().Equals(cached.Digest);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            void Append(int remaining)
            {
                while (remaining > 0)
                {
                    var chunk = buffer.AsSpan(0, Math.Min(remaining, buffer.Length));
                    stream.ReadExactly(chunk);
                    hasher.Update(chunk);
                    remaining -= chunk.Length;
                }
            }
        }

        private sealed class Entry
        {
            internal readonly Lock Sync = new();
            internal Validation? Validation;
        }

        private readonly record struct Validation(long Length, MdlValidationRanges Ranges, Blake3.Hash Digest, bool Usable);
    }
}
