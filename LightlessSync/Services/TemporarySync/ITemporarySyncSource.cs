using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;

namespace LightlessSync.Services.TemporarySync;

/// <summary>
/// Implemented to provide a source for temp sync hashed CIDs. The coordinator then
/// is responsible for pushing those claims to the server.
/// </summary>
public interface ITemporarySyncSource
{
    /// <summary>Which kind of source is implemented by this provider.</summary>
    TemporarySyncSource Source { get; }

    /// <summary>Capture the current source state. Called on the framework thread.</summary>
    TemporarySyncObservation Capture();
}

public enum TemporarySyncObservationStatus : byte
{
    Disabled,
    Unavailable,
    Ready,
}

/// <summary>
/// An observation from a temp sync source. Contains the status (including whether it's ready)
/// and a list of observed idents.
/// </summary>
public readonly record struct TemporarySyncObservation(
    TemporarySyncObservationStatus Status,
    IReadOnlyList<string> ObservedHashedCids,
    NearbySyncLocation? Location = null)
{
    public static TemporarySyncObservation Disabled { get; } =
        new(TemporarySyncObservationStatus.Disabled, []);

    public static TemporarySyncObservation Unavailable { get; } =
        new(TemporarySyncObservationStatus.Unavailable, []);

    public static TemporarySyncObservation Ready(IReadOnlyList<string> observedHashedCids, NearbySyncLocation? location = null)
        => new(TemporarySyncObservationStatus.Ready, observedHashedCids, location);

    internal static bool HaveSamePeers(IReadOnlyList<string> left, IReadOnlyList<string> right)
        => ReferenceEquals(left, right) || left.SequenceEqual(right, StringComparer.Ordinal);
}
