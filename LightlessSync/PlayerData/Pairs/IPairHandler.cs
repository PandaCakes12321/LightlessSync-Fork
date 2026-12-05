namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     orchestrates the lifecycle of a paired character
/// </summary>
public interface IPairHandler : IPairPerformanceSubject
{
    new string Ident { get; }
    bool Initialized { get; }
    bool IsVisible { get; }
    bool ScheduledForDeletion { get; }
    ValueTask<long> GetLastAppliedDataBytesAsync();
    PairTriangleMetrics? Triangles { get; }
    new string? PlayerName { get; }
    string PlayerNameHash { get; }
    nint PlayerCharacter { get; }
    uint PlayerCharacterId { get; }
    ulong PlayerObjectId { get; }
    DateTime? LastDataReceivedAt { get; }
    DateTime? LastApplyAttemptAt { get; }
    DateTime? LastSuccessfulApplyAt { get; }
    DateTime? LastVisibilityLossAt { get; }
    string? LastDownloadCancelReason { get; }
    DateTime? LastDownloadCancelAt { get; }
    string? LastFailureReason { get; }
    IReadOnlyList<string> LastBlockingConditions { get; }
    bool IsApplying { get; }
    bool IsDownloading { get; }
    int PendingDownloadCount { get; }
    int ForbiddenDownloadCount { get; }
    int MissingCriticalMods { get; }
    int MissingNonCriticalMods { get; }
    int MissingForbiddenMods { get; }
    int MissingInvalidMods { get; }
    Guid PenumbraCollectionId { get; }
    ushort LastKnownObjectIndex { get; }
    IReadOnlyDictionary<string, string>? LastAppliedModPaths { get; }
    string? LastAppliedManipulationData { get; }
    PairApplyMetricsInfo GetApplyMetrics();
    AnimationValidationSnapshot? LastAnimationValidationSnapshot { get; }
    Task RefreshRenderedSkeletonSnapshotAsync();

    Task InitializeAsync(CancellationToken cancellationToken = default);
    void ApplyLastReceivedData(bool forced = false);
    void InvalidateRemoteBaseline();
    Task RetireAsync(string reason);

    Task RetireAsync(string reason, CancellationToken cancellationToken)
    {
        return RetireAsync(reason);
    }

    Task RetireAsync(string reason, CancellationToken cancellationToken, Task appearanceRelease);

    void SetUploading(bool uploading);
    Task SetPaused(bool paused);
    PairVisibilityDebugInfo GetVisibilityDebugInfo();
    PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo();
    Dictionary<string, object?>? GetDownloadManagerDiagnostics();
}
