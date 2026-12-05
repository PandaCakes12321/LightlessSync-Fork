using LightlessSync.API.Data;
using LightlessSync.Services;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     performance metrics for each pair handler
/// </summary>
public interface IPairPerformanceSubject
{
    string Ident { get; }
    string PlayerName { get; }
    UserData UserData { get; }
    bool IsPaused { get; }
    bool IsDirectlyPaired { get; }
    bool HasStickyPermissions { get; }
    /// <summary>Whether this pair should prefer smaller network texture downloads.</summary>
    bool PreferXubc7Downloads => false;
    /// <summary>Gets or sets the VRAM measurement from the last successful apply.</summary>
    PlayerPerformanceMeasurement LastAppliedVram { get; set; }
    /// <summary> returns whether this subject still owns the retained height state </summary>
    /// <param name="inputFingerprint">height input to validate, or null to validate only the subject lifetime</param>
    /// <returns>true when the subject and optional input are current</returns>
    bool IsCurrentHeightThresholdState(string? inputFingerprint);
    /// <summary>Gets a single snapshot of the pair's original asset choices.</summary>
    PairOriginalAssetOverrides OriginalAssetOverrides { get; }
}

internal static class PairPerformanceSubjectExtensions
{
    public static string GetRuntimeOwnerKey(this IPairPerformanceSubject subject)
    {
        var uid = subject.UserData.UID;
        return string.IsNullOrWhiteSpace(uid) ? subject.Ident : uid;
    }

    public static string GetAliasOrIdent(this IPairPerformanceSubject subject)
    {
        var alias = subject.UserData.AliasOrUID;
        return string.IsNullOrEmpty(alias) ? subject.Ident : alias;
    }

    public static string GetPairLogIdentifier(this IPairPerformanceSubject subject)
    {
        var alias = subject.GetAliasOrIdent();
        return string.Equals(alias, subject.Ident, StringComparison.Ordinal) ? alias : $"{alias} ({subject.Ident})";
    }

    public static DownloadPriority GetDownloadPriority(this IPairPerformanceSubject subject, bool prioritize)
        => prioritize && (subject.IsDirectlyPaired || subject.HasStickyPermissions)
            ? DownloadPriority.High
            : DownloadPriority.Normal;
}
