using System.ComponentModel;
using System.Diagnostics;

namespace LightlessSync.Utils;

internal readonly record struct HostProcessIdentity(int Id, DateTime StartedAtUtc)
{
    internal static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(1);
    internal static HostProcessIdentity Current { get; } = new(Environment.ProcessId, ReadCurrentStartTime());

    internal bool IsCurrent => Matches(Current);

    internal bool Matches(HostProcessIdentity other)
        => Id == other.Id && (StartedAtUtc == DateTime.MinValue || other.StartedAtUtc == DateTime.MinValue
            || IsSameStartTime(StartedAtUtc, other.StartedAtUtc));

    internal bool IsRunning()
    {
        if (Id == Current.Id)
            return IsCurrent;

        try
        {
            using var process = Process.GetProcessById(Id);
            return !process.HasExited && (StartedAtUtc == DateTime.MinValue || IsSameStartTime(process.StartTime, StartedAtUtc));
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return true;
        }
    }

    internal static bool IsSameStartTime(DateTime left, DateTime right)
        => (left.ToUniversalTime() - right.ToUniversalTime()).Duration() <= StartTimeTolerance;

    private static DateTime ReadCurrentStartTime()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return DateTime.MinValue;
        }
    }
}
