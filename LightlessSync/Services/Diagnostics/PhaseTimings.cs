using System.Globalization;

namespace LightlessSync.Services.Diagnostics;

/// <summary> Records consecutive phases of one operation in completion order, including time spent awaiting work. </summary>
internal sealed class PhaseTimings(TimeProvider clock)
{
    private readonly List<(string Name, TimeSpan Duration)> _phases = [];
    private readonly long _startedAt = clock.GetTimestamp();

    /// <summary> Elapsed time from construction through the last completed phase. </summary>
    public TimeSpan Total { get; private set; }

    public void CompletePhase(string name)
    {
        var elapsed = clock.GetElapsedTime(_startedAt);
        _phases.Add((name, elapsed - Total));
        Total = elapsed;
    }

    public string FormatSummary() => string.Join(", ", _phases.Select(static phase =>
        string.Create(CultureInfo.InvariantCulture, $"{phase.Name} {phase.Duration.TotalMilliseconds:0.###} ms")));
}
