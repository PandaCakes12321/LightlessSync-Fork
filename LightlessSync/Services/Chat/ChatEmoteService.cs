using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata;
using SixLabors.ImageSharp.PixelFormats;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace LightlessSync.Services.Chat;

public sealed class ChatEmoteService : IDisposable
{
    private const string GlobalEmoteSetUrl = "https://7tv.io/v3/emote-sets/global";
    private const int DefaultFrameDelayMs = 100;
    private const int MinFrameDelayMs = 20;

    private readonly ILogger<ChatEmoteService> _logger;
    private readonly HttpClient _httpClient;
    private readonly ITextureProvider _textureProvider;
    private readonly ChatConfigService _chatConfigService;
    private readonly ConcurrentDictionary<string, EmoteEntry> _emotes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _downloadGate = new(3, 3);
    private readonly CancellationTokenSource _lifetimeCts = new();

    private readonly Lock _loadLock = new();
    private readonly Lock _downloadLock = new();
    private readonly HashSet<Task> _downloadTasks = [];
    private IReadOnlyList<string>? _emoteNames;
    private Task? _loadTask;
    private int _disposeState;

    public ChatEmoteService(ILogger<ChatEmoteService> logger, HttpClient httpClient, ITextureProvider textureProvider, ChatConfigService chatConfigService)
    {
        _logger = logger;
        _httpClient = httpClient;
        _textureProvider = textureProvider;
        _chatConfigService = chatConfigService;
    }

    public void EnsureGlobalEmotesLoaded()
    {
        if (Volatile.Read(ref _emoteNames) is not null)
            return;

        lock (_loadLock)
        {
            if (_disposeState != 0)
            {
                return;
            }

            if (_loadTask is not null && !_loadTask.IsCompleted)
            {
                return;
            }

            if (_emotes.Count > 0)
            {
                return;
            }

            var token = _lifetimeCts.Token;
            _loadTask = Task.Run(() => LoadGlobalEmotesAsync(token), token);
        }
    }

    public IReadOnlyList<string> GetEmoteNames()
    {
        EnsureGlobalEmotesLoaded();
        return Volatile.Read(ref _emoteNames) ?? Array.Empty<string>();
    }

    public bool TryGetEmote(string code, out IDalamudTextureWrap? texture)
    {
        texture = null;
        if (_disposeState != 0)
        {
            return false;
        }

        EnsureGlobalEmotesLoaded();

        if (!_emotes.TryGetValue(code, out var entry))
        {
            return false;
        }

        var allowAnimation = _chatConfigService.Current.EnableAnimatedEmotes;
        if (entry.TryGetTexture(allowAnimation, out texture))
        {
            if (allowAnimation && entry.NeedsAnimationLoad && !entry.HasAttemptedAnimation)
            {
                entry.EnsureLoading(allowAnimation, QueueEmoteDownload, allowWhenStaticLoaded: true);
            }
            return true;
        }

        entry.EnsureLoading(allowAnimation, QueueEmoteDownload);
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _lifetimeCts.Cancel();
        WaitForOwnedTasks();

        foreach (var entry in _emotes.Values)
        {
            entry.Dispose();
        }

        _downloadGate.Dispose();
        _lifetimeCts.Dispose();
    }

    private async Task LoadGlobalEmotesAsync(CancellationToken cancellationToken)
    {
        bool loaded = false;
        try
        {
            using var stream = await _httpClient.GetStreamAsync(GlobalEmoteSetUrl, cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("emotes", out var emotes))
            {
                _logger.LogWarning("7TV emote set response missing emotes array");
                return;
            }

            foreach (var emoteElement in emotes.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!emoteElement.TryGetProperty("name", out var nameElement))
                {
                    continue;
                }

                var name = nameElement.GetString();
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var source = TryBuildEmoteSource(emoteElement);
                if (source is null || (!source.Value.HasStatic && !source.Value.HasAnimation))
                {
                    continue;
                }

                _emotes.TryAdd(name, new EmoteEntry(name, source.Value));
            }
            loaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load 7TV emote set");
        }
        finally
        {
            var names = _emotes.SnapshotKeys();
            if (loaded || names.Count > 0)
            {
                names.Sort(StringComparer.OrdinalIgnoreCase);
                Volatile.Write(ref _emoteNames, names.AsReadOnly());
            }
        }
    }

    private static EmoteSource? TryBuildEmoteSource(JsonElement emoteElement)
    {
        if (!emoteElement.TryGetProperty("data", out var dataElement))
        {
            return null;
        }

        if (!dataElement.TryGetProperty("host", out var hostElement))
        {
            return null;
        }

        if (!hostElement.TryGetProperty("url", out var urlElement))
        {
            return null;
        }

        var baseUrl = urlElement.GetString();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        if (baseUrl.StartsWith("//", StringComparison.Ordinal))
        {
            baseUrl = "https:" + baseUrl;
        }

        if (!hostElement.TryGetProperty("files", out var filesElement))
        {
            return null;
        }

        var files = ReadEmoteFiles(filesElement);
        if (files.Count == 0)
        {
            return null;
        }

        var animatedFile = PickBestAnimatedFile(files);
        var animatedUrl = animatedFile is null ? null : BuildEmoteUrl(baseUrl, animatedFile.Value.Name);

        var staticName = animatedFile?.StaticName;
        if (string.IsNullOrWhiteSpace(staticName))
        {
            staticName = PickBestStaticFileName(files);
        }

        var staticUrl = string.IsNullOrWhiteSpace(staticName) ? null : BuildEmoteUrl(baseUrl, staticName);
        if (string.IsNullOrWhiteSpace(animatedUrl) && string.IsNullOrWhiteSpace(staticUrl))
        {
            return null;
        }

        return new EmoteSource(staticUrl, animatedUrl);
    }

    private static string BuildEmoteUrl(string baseUrl, string fileName)
        => baseUrl.TrimEnd('/') + "/" + fileName;

    private static List<EmoteFile> ReadEmoteFiles(JsonElement filesElement)
    {
        var files = new List<EmoteFile>();
        foreach (var file in filesElement.EnumerateArray())
        {
            if (!file.TryGetProperty("name", out var nameElement))
            {
                continue;
            }

            var name = nameElement.GetString();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            string? staticName = null;
            if (file.TryGetProperty("static_name", out var staticNameElement) && staticNameElement.ValueKind == JsonValueKind.String)
            {
                staticName = staticNameElement.GetString();
            }

            var frameCount = 1;
            if (file.TryGetProperty("frame_count", out var frameCountElement) && frameCountElement.ValueKind == JsonValueKind.Number)
            {
                frameCountElement.TryGetInt32(out frameCount);
                frameCount = Math.Max(frameCount, 1);
            }

            string? format = null;
            if (file.TryGetProperty("format", out var formatElement) && formatElement.ValueKind == JsonValueKind.String)
            {
                format = formatElement.GetString();
            }

            files.Add(new EmoteFile(name, staticName, frameCount, format));
        }

        return files;
    }

    private static EmoteFile? PickBestAnimatedFile(IReadOnlyList<EmoteFile> files)
    {
        EmoteFile? webp1x = null;
        EmoteFile? gif1x = null;
        EmoteFile? webpFallback = null;
        EmoteFile? gifFallback = null;

        foreach (var file in files)
        {
            if (file.FrameCount <= 1 || !IsAnimatedFormatSupported(file))
            {
                continue;
            }

            if (file.Name.Equals("1x.webp", StringComparison.OrdinalIgnoreCase))
            {
                webp1x = file;
            }
            else if (file.Name.Equals("1x.gif", StringComparison.OrdinalIgnoreCase))
            {
                gif1x = file;
            }
            else if (file.Name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) && webpFallback is null)
            {
                webpFallback = file;
            }
            else if (file.Name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && gifFallback is null)
            {
                gifFallback = file;
            }
        }

        return webp1x ?? gif1x ?? webpFallback ?? gifFallback;
    }

    private static string? PickBestStaticFileName(IReadOnlyList<EmoteFile> files)
    {
        string? png1x = null;
        string? webp1x = null;
        string? gif1x = null;
        string? pngFallback = null;
        string? webpFallback = null;
        string? gifFallback = null;

        foreach (var file in files)
        {
            if (file.FrameCount > 1)
            {
                continue;
            }

            var name = file.StaticName ?? file.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name.Equals("1x.png", StringComparison.OrdinalIgnoreCase))
            {
                png1x = name;
            }
            else if (name.Equals("1x.webp", StringComparison.OrdinalIgnoreCase))
            {
                webp1x = name;
            }
            else if (name.Equals("1x.gif", StringComparison.OrdinalIgnoreCase))
            {
                gif1x = name;
            }
            else if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && pngFallback is null)
            {
                pngFallback = name;
            }
            else if (name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) && webpFallback is null)
            {
                webpFallback = name;
            }
            else if (name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && gifFallback is null)
            {
                gifFallback = name;
            }
        }

        return png1x ?? webp1x ?? gif1x ?? pngFallback ?? webpFallback ?? gifFallback;
    }

    private static bool IsAnimatedFormatSupported(EmoteFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.Format))
        {
            return file.Format.Equals("WEBP", StringComparison.OrdinalIgnoreCase)
                || file.Format.Equals("GIF", StringComparison.OrdinalIgnoreCase);
        }

        return file.Name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
            || file.Name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct EmoteSource(string? StaticUrl, string? AnimatedUrl)
    {
        public bool HasStatic => !string.IsNullOrWhiteSpace(StaticUrl);
        public bool HasAnimation => !string.IsNullOrWhiteSpace(AnimatedUrl);
    }

    private readonly record struct EmoteFile(string Name, string? StaticName, int FrameCount, string? Format);

    private void QueueEmoteDownload(EmoteEntry entry, bool allowAnimation)
    {
        Task task;
        lock (_downloadLock)
        {
            if (_disposeState != 0)
            {
                return;
            }

            var token = _lifetimeCts.Token;
            task = Task.Run(() => DownloadEmoteAsync(entry, allowAnimation, token), token);
            _downloadTasks.Add(task);
        }

        _ = RemoveDownloadWhenCompleteAsync(task);
    }

    private async Task DownloadEmoteAsync(EmoteEntry entry, bool allowAnimation, CancellationToken cancellationToken)
    {
        var enteredGate = false;
        try
        {
            await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            enteredGate = true;

            var loaded = allowAnimation
                ? await TryLoadAnimationAsync(entry, cancellationToken).ConfigureAwait(false)
                    || (!entry.HasStaticTexture && await TryLoadStaticEmoteAsync(entry, cancellationToken).ConfigureAwait(false))
                : await TryLoadStaticEmoteAsync(entry, cancellationToken).ConfigureAwait(false)
                    || await TryLoadAnimationAsync(entry, cancellationToken).ConfigureAwait(false);
            if (!loaded)
                entry.MarkFailed();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load 7TV emote {Emote}", entry.Code);
            entry.MarkFailed();
        }
        finally
        {
            if (enteredGate)
            {
                _downloadGate.Release();
            }
        }
    }

    private async Task<bool> TryLoadAnimationAsync(EmoteEntry entry, CancellationToken cancellationToken)
    {
        if (!entry.HasAnimatedSource)
            return false;

        entry.MarkAnimationAttempted();
        return await TryLoadAnimatedEmoteAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryLoadAnimatedEmoteAsync(EmoteEntry entry, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.AnimatedUrl))
        {
            return false;
        }

        try
        {
            var data = await _httpClient.GetByteArrayAsync(entry.AnimatedUrl, cancellationToken).ConfigureAwait(false);
            var isWebp = entry.AnimatedUrl.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
            var animation = await DecodeAnimationAsync(data, isWebp, cancellationToken).ConfigureAwait(false);
            if (animation is null)
            {
                return false;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                animation.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            entry.SetAnimation(animation);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to decode animated 7TV emote {Emote}", entry.Code);
            return false;
        }
    }

    private async Task<bool> TryLoadStaticEmoteAsync(EmoteEntry entry, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.StaticUrl))
        {
            return false;
        }

        try
        {
            var data = await _httpClient.GetByteArrayAsync(entry.StaticUrl, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var texture = await _textureProvider.CreateFromImageAsync(data, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                texture.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            entry.SetStaticTexture(texture);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to decode static 7TV emote {Emote}", entry.Code);
            return false;
        }
    }

    private async Task RemoveDownloadWhenCompleteAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_downloadLock)
            {
                _downloadTasks.Remove(task);
            }
        }
    }

    private void WaitForOwnedTasks()
    {
        Task? loadTask;
        lock (_loadLock)
        {
            loadTask = _loadTask;
        }

        Task[] downloadTasks;
        lock (_downloadLock)
        {
            downloadTasks = [.. _downloadTasks];
        }

        try
        {
            var tasks = loadTask is null ? downloadTasks : [loadTask, .. downloadTasks];
            Task.WhenAll(tasks).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
    }

    private async Task<EmoteAnimation?> DecodeAnimationAsync(byte[] data, bool isWebp, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(data);
        using Image<Rgba32> image = isWebp
            ? await WebpDecoder.Instance.DecodeAsync<Rgba32>(
                new WebpDecoderOptions { BackgroundColorHandling = BackgroundColorHandling.Ignore }, stream, cancellationToken).ConfigureAwait(false)
            : await Image.LoadAsync<Rgba32>(stream, cancellationToken).ConfigureAwait(false);

        if (image.Frames.Count <= 1)
            return null;

        List<EmoteFrame> frames = new(image.Frames.Count);
        var specification = RawImageSpecification.Rgba32(image.Width, image.Height);
        int byteCount = checked(specification.Pitch * specification.Height);
        byte[] pixels = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            foreach (ImageFrame<Rgba32> frame in image.Frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                frame.CopyPixelDataTo(pixels.AsSpan(0, byteCount));
                var texture = await _textureProvider.CreateFromRawAsync(specification, pixels.AsMemory(0, byteCount),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                frames.Add(new EmoteFrame(texture, GetFrameDelayMs(frame.Metadata, isWebp)));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new EmoteAnimation(frames);
        }
        catch
        {
            foreach (var frame in frames)
                frame.Texture.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    private static int GetFrameDelayMs(ImageFrameMetadata metadata, bool isWebp)
    {
        long delayMs = isWebp
            ? metadata.GetWebpMetadata().FrameDelay
            : (long)metadata.GetGifMetadata().FrameDelay * 10L;
        return NormalizeFrameDelayMs(delayMs);
    }

    private static int NormalizeFrameDelayMs(long delayMs)
    {
        if (delayMs <= 0)
        {
            return DefaultFrameDelayMs;
        }

        var clamped = delayMs > int.MaxValue ? int.MaxValue : (int)delayMs;
        return Math.Max(clamped, MinFrameDelayMs);
    }

    private sealed class EmoteAnimation : IDisposable
    {
        private readonly EmoteFrame[] _frames;
        private readonly int _durationMs;
        private readonly long _startTimestamp;

        public EmoteAnimation(IReadOnlyList<EmoteFrame> frames)
        {
            _frames = frames.ToArray();
            _durationMs = Math.Max(1, frames.Sum(frame => frame.DurationMs));
            _startTimestamp = Stopwatch.GetTimestamp();
        }

        public IDalamudTextureWrap? GetCurrentFrame()
        {
            if (_frames.Length == 0)
            {
                return null;
            }

            if (_frames.Length == 1)
            {
                return _frames[0].Texture;
            }

            var elapsedTicks = Stopwatch.GetTimestamp() - _startTimestamp;
            var elapsedMs = (elapsedTicks * 1000L) / Stopwatch.Frequency;
            var targetMs = (int)(elapsedMs % _durationMs);
            var accumulated = 0;

            foreach (var frame in _frames)
            {
                accumulated += frame.DurationMs;
                if (targetMs < accumulated)
                {
                    return frame.Texture;
                }
            }

            return _frames[^1].Texture;
        }

        public IDalamudTextureWrap? GetStaticFrame()
        {
            if (_frames.Length == 0)
            {
                return null;
            }

            return _frames[0].Texture;
        }

        public void Dispose()
        {
            foreach (var frame in _frames)
            {
                frame.Texture.Dispose();
            }
        }
    }

    private readonly record struct EmoteFrame(IDalamudTextureWrap Texture, int DurationMs);

    private sealed class EmoteEntry : IDisposable
    {
        private int _loadingState;
        private int _animationAttempted;
        private IDalamudTextureWrap? _staticTexture;
        private EmoteAnimation? _animation;

        public EmoteEntry(string code, EmoteSource source)
        {
            Code = code;
            StaticUrl = source.StaticUrl;
            AnimatedUrl = source.AnimatedUrl;
        }

        public string Code { get; }
        public string? StaticUrl { get; }
        public string? AnimatedUrl { get; }
        public bool HasAnimatedSource => !string.IsNullOrWhiteSpace(AnimatedUrl);
        public bool HasStaticTexture => Volatile.Read(ref _staticTexture) is not null;
        public bool HasAttemptedAnimation => Interlocked.CompareExchange(ref _animationAttempted, 0, 0) != 0;
        public bool NeedsAnimationLoad => Volatile.Read(ref _animation) is null && HasAnimatedSource;

        public void MarkAnimationAttempted()
        {
            Interlocked.Exchange(ref _animationAttempted, 1);
        }

        public bool TryGetTexture(bool allowAnimation, out IDalamudTextureWrap? texture)
        {
            var animation = Volatile.Read(ref _animation);
            var staticTexture = Volatile.Read(ref _staticTexture);

            if (allowAnimation && animation is not null)
            {
                texture = animation.GetCurrentFrame();
                return true;
            }

            if (staticTexture is not null)
            {
                texture = staticTexture;
                return true;
            }

            if (!allowAnimation && animation is not null)
            {
                texture = animation.GetStaticFrame();
                return true;
            }

            texture = null;
            return false;
        }

        public void EnsureLoading(bool allowAnimation, Action<EmoteEntry, bool> queueDownload, bool allowWhenStaticLoaded = false)
        {
            if (Volatile.Read(ref _animation) is not null)
            {
                return;
            }

            if (!allowWhenStaticLoaded && Volatile.Read(ref _staticTexture) is not null)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _loadingState, 1, 0) != 0)
            {
                return;
            }

            queueDownload(this, allowAnimation);
        }

        public void SetAnimation(EmoteAnimation animation)
        {
            if (Interlocked.CompareExchange(ref _animation, animation, null) is not null)
            {
                animation.Dispose();
            }

            Interlocked.Exchange(ref _loadingState, 0);
        }

        public void SetStaticTexture(IDalamudTextureWrap texture)
        {
            if (Interlocked.CompareExchange(ref _staticTexture, texture, null) is not null)
            {
                texture.Dispose();
            }

            Interlocked.Exchange(ref _loadingState, 0);
        }

        public void MarkFailed()
        {
            Interlocked.Exchange(ref _loadingState, 0);
        }

        public void Dispose()
        {
            _animation?.Dispose();
            _staticTexture?.Dispose();
        }
    }
}
