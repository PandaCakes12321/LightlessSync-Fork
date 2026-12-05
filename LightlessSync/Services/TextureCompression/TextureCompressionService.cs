using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Platform;
using Microsoft.Extensions.Logging;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService : IDisposable
{
    private const int MaxTexMipLevels = 13;

    private readonly ILogger<TextureCompressionService> _logger;
    private readonly IpcManager _ipcManager;
    private readonly FileCacheManager _fileCacheManager;
    private readonly Bc7FEncoder _bc7fEncoder;
    private readonly OptimizationQueueThresholdService _thresholds;
    private readonly AdjustableConcurrencyLimiter _compressionLimiter;

    private readonly bool _isWine;

    public IReadOnlyList<TextureCompressionTarget> SelectableTargets => TextureCompressionCapabilities.SelectableTargets;
    public TextureCompressionTarget DefaultTarget => TextureCompressionCapabilities.DefaultTarget;
    internal Bc7FEncodeScheduler Bc7fScheduler { get; }

    public TextureCompressionService(
        ILogger<TextureCompressionService> logger,
        IpcManager ipcManager,
        FileCacheManager fileCacheManager,
        IPlatformPaths platformPaths,
        OptimizationQueueThresholdService thresholds)
    {
        _logger = logger;
        _ipcManager = ipcManager;
        _fileCacheManager = fileCacheManager;
        _isWine = platformPaths.IsWine;
        _thresholds = thresholds;
        _compressionLimiter = new AdjustableConcurrencyLimiter(_logger, "TextureCompression", thresholds.Current.TextureCompressionConcurrency);
        Bc7fScheduler = new Bc7FEncodeScheduler(_compressionLimiter);
        _bc7fEncoder = new Bc7FEncoder(_logger, Bc7fScheduler);
        _thresholds.ThresholdsChanged += HandleThresholdsChanged;
    }

    public bool IsTargetSelectable(TextureCompressionTarget target)
        => TextureCompressionCapabilities.IsSelectable(target);

    public TextureCompressionTarget NormalizeTarget(TextureCompressionTarget? desired)
        => TextureCompressionCapabilities.Normalize(desired);

    public void Dispose()
    {
        _thresholds.ThresholdsChanged -= HandleThresholdsChanged;
        _compressionLimiter.Dispose();
    }

    internal ValueTask<IAsyncDisposable> AcquireEncodingAsync(CancellationToken token)
        => _compressionLimiter.AcquireAsync(token);

    private void HandleThresholdsChanged(OptimizationQueueThresholds thresholds)
        => _compressionLimiter.UpdateLimit(thresholds.TextureCompressionConcurrency);
}
