using System.Diagnostics;
using System.Runtime.InteropServices;
using static LightlessSync.Services.TextureCompression.Bc7FNativeModule;

namespace LightlessSync.Services.TextureCompression
{
    internal sealed partial class Bc7FEncodeScheduler(AdjustableConcurrencyLimiter limiter)
    {
        private const ulong MinimumAdaptivePixels = 8 * 1024 * 1024;
        private const int BgraLayout = 1;
        private const long CpuTimeUncertainty = TimeSpan.TicksPerMillisecond * 16;
        private const long EarlyHelperBudget = TimeSpan.TicksPerMillisecond * 195;
        private const long HelperBudget = TimeSpan.TicksPerMillisecond * 80;

        private readonly int _processorCount = Environment.ProcessorCount;
        private int _helperInUse;

        internal readonly record struct Mip(
            uint Width, uint Height, nint Source, uint SourcePitch, int Layout,
            nint Destination, uint DestinationPitch, uint DestinationBytes);

        internal bool Encode(Bc7FNativeBindings bindings, in Mip mip, bool firstMip, CancellationToken token)
        {
            if (firstMip && (ulong)mip.Width * mip.Height >= MinimumAdaptivePixels && _processorCount > 1 && limiter.CurrentLimit > 1
                && bindings.EncodeAssisted is not null && mip.Layout == BgraLayout && mip.SourcePitch == (ulong)mip.Width * 4
                && mip.DestinationPitch == ((mip.Width + 3UL) / 4) * 16
                && mip.DestinationBytes == mip.DestinationPitch * ((mip.Height + 3UL) / 4)
                && OperatingSystem.IsWindows())
                return EncodeAdaptive(bindings, mip, limiter.HasUnqueuedCapacity(_processorCount), token);

            return EncodeWhole(bindings, mip);
        }

        internal bool EncodePrefix(Bc7FNativeBindings bindings, nint encoder, nint source, ulong availableBytes,
            nint destination, ulong destinationBytes, bool allowHelper)
            => allowHelper && TryAssist(bindings, encoder, source, availableBytes, destination, destinationBytes, out bool success)
                ? success
                : bindings.EncodePrefix(encoder, source, availableBytes, destination, destinationBytes) != 0;

        private bool EncodeAdaptive(Bc7FNativeBindings bindings, in Mip mip, bool startsWithCapacity, CancellationToken token)
        {
            nint thread = GetCurrentThread();
            if (!TryReadCpuTime(thread, out long previousCpu))
                return EncodeWhole(bindings, mip);

            nint encoder = bindings.CreateBgra(mip.Width, mip.Height);
            if (encoder == 0)
                return EncodeWhole(bindings, mip);

            ulong sourceBytes = (ulong)mip.SourcePitch * mip.Height;
            try
            {
                uint completed = 0;
                long totalCpu = 0, totalWall = 0;
                ReadOnlySpan<uint> checkpoints = startsWithCapacity ? [16, 8, 4, 2] : [4, 2];
                bool skipToHalf = false;
                foreach (uint denominator in checkpoints)
                {
                    if (skipToHalf && denominator > 2)
                        continue;

                    uint ready = (mip.Height / denominator) & ~3u;
                    if (ready <= completed)
                        continue;

                    token.ThrowIfCancellationRequested();
                    long started = Stopwatch.GetTimestamp();
                    if (bindings.EncodePrefix(encoder, mip.Source, (ulong)mip.SourcePitch * ready,
                        mip.Destination, mip.DestinationBytes) == 0)
                        return false;
                    long wall = Stopwatch.GetElapsedTime(started).Ticks;
                    uint remaining = mip.Height - ready;
                    if (!startsWithCapacity && denominator == 4 && wall * remaining < HelperBudget / 2 * ready)
                        break;
                    if (!TryReadCpuTime(thread, out long cpu) || cpu < previousCpu)
                        break;

                    long recentCpu = cpu - previousCpu;
                    totalCpu += recentCpu;
                    totalWall += wall;
                    long budget = denominator > 4 ? EarlyHelperBudget : HelperBudget;
                    bool worthHelping = EnoughWork(totalCpu, totalWall, ready, remaining, budget)
                        && EnoughWork(recentCpu, wall, ready - completed, remaining, budget);
                    if (worthHelping && TryAssist(bindings, encoder, mip.Source, sourceBytes,
                        mip.Destination, mip.DestinationBytes, out bool success))
                        return success;

                    completed = ready;
                    previousCpu = cpu;
                    skipToHalf = denominator == 16 && totalWall * remaining < HelperBudget * ready;
                }

                token.ThrowIfCancellationRequested();
                return bindings.EncodePrefix(encoder, mip.Source, sourceBytes, mip.Destination, mip.DestinationBytes) != 0;
            }
            finally
            {
                bindings.FreeBgra(encoder);
            }
        }

        private bool TryAssist(Bc7FNativeBindings bindings, nint encoder, nint source, ulong availableBytes,
            nint destination, ulong destinationBytes, out bool success)
        {
            success = false;
            if (bindings.EncodeAssisted is not { } assist || Interlocked.CompareExchange(ref _helperInUse, 1, 0) != 0)
                return false;

            try
            {
                using var lease = limiter.TryAcquireUnqueued(_processorCount);
                if (lease is null)
                    return false;

                success = assist(encoder, source, availableBytes, destination, destinationBytes) != 0;
                return true;
            }
            finally
            {
                Volatile.Write(ref _helperInUse, 0);
            }
        }

        private static bool EnoughWork(long cpu, long wall, uint processed, uint remaining, long budget)
            => Math.Min(wall, cpu - CpuTimeUncertainty) * remaining >= budget * processed;

        private static bool EncodeWhole(Bc7FNativeBindings bindings, in Mip mip)
            => bindings.EncodeImage2D(mip.Width, mip.Height, mip.Source, mip.SourcePitch, mip.Layout,
                mip.Destination, mip.DestinationPitch, mip.DestinationBytes) != 0;

        private static bool TryReadCpuTime(nint thread, out long ticks)
        {
            if (GetThreadTimes(thread, out _, out _, out ulong kernel, out ulong user) != 0)
            {
                ticks = (long)(kernel + user);
                return true;
            }

            ticks = 0;
            return false;
        }

        [LibraryImport("kernel32.dll")]
        private static partial nint GetCurrentThread();

        [LibraryImport("kernel32.dll")]
        private static partial int GetThreadTimes(nint thread, out ulong creation, out ulong exit, out ulong kernel, out ulong user);
    }
}
