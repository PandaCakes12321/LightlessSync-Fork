using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace LightlessSync.PlayerData.Pairs
{
    internal sealed partial class PairHandler
    {
        private PairTriangleMetrics? _triangles;
        private PairTriangleMetrics? _lastMeasuredTriangles;
        private long _nextTriangleSample;
        private int _trianglesInvalidated = 1;
        private readonly LoadedModelTriangleReader _triangleReader = new();
        private PenumbraModState? _triangleSourceState;
        private Task<ImmutableDictionary<string, ModelTriangleSource>>? _triangleSourcesTask;
        private readonly Dictionary<string, ModelTriangleSource> _triangleModelSources = new(StringComparer.OrdinalIgnoreCase);

        public PairTriangleMetrics? Triangles
            => !IsApplying && CanShowTriangleMeasurements ? Volatile.Read(ref _triangles) : null;

        internal PairTriangleMetrics? DisplayTriangles
            => CanShowTriangleMeasurements ? Volatile.Read(ref _lastMeasuredTriangles) : null;

        private bool CanShowTriangleMeasurements
            => IsVisible && !IsPauseBlockingRuntimeWork() && !_dalamudUtil.IsZoning;

        internal bool RefreshTriangles(LoadedModelTriangleMetadata metadata)
        {
            long now = Environment.TickCount64;
            if (Volatile.Read(ref _trianglesInvalidated) == 0 && now < Volatile.Read(ref _nextTriangleSample)
                && _triangleSourcesTask is not { IsCompletedSuccessfully: true })
                return false;

            bool sampled = false;
            PairTriangleMetrics? counts = null;
            lock (_realizationTargetGate)
            {
                if (_trianglesInvalidated != 0)
                {
                    Volatile.Write(ref _trianglesInvalidated, 0);
                    _triangleReader.Reset();
                    _triangleSourceState = null;
                }

                if (_framework.IsInFrameworkUpdateThread && !IsHandlerDisposing() && !IsApplying
                    && !_dalamudUtil.IsZoning && _playerRealizationTarget is { } target
                    && CanExecutePlayerTargetEffectUnsafe(target, requireVisible: true)
                    && _penumbraSession.Current is { IsQuiesced: false } session && session.IsAssignedTo(target)
                    && _actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(target.Address, out var state)
                    && state.IsReady)
                {
                    sampled = true;
                    Volatile.Write(ref _nextTriangleSample, now + 1000);
                    counts = ReadTriangles(target.Address, session, metadata);
                    if (!ReferenceEquals(session, _penumbraSession.Current))
                        counts = null;
                }

                PublishTriangles(counts);
                if (counts != null)
                    _playerPerformanceService.CheckActiveTriangleUsageThresholds(this, counts.Active);
            }
            return sampled;
        }

        private unsafe PairTriangleMetrics? ReadTriangles(nint address, PairPenumbraSessionSnapshot session,
            LoadedModelTriangleMetadata metadata)
        {
            if (!ReferenceEquals(_triangleSourceState, session.ModState))
            {
                _triangleReader.Reset();
                _triangleModelSources.Clear();
                foreach (KeyValuePair<string, string> entry in session.ModPaths)
                {
                    if (entry.Key.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                        _triangleModelSources[LoadedModelTriangleReader.NormalizePath(entry.Value)] = default;
                }

                _triangleSourceState = session.ModState;
                _triangleSourcesTask = session.ModState.ModelHashes.Count == 0
                    ? null : Task.Run(() => PrepareTriangleSourcesAsync(session.ModState));
            }

            if (_triangleModelSources.Count == 0)
                return PairTriangleMetrics.Empty;

            if (_triangleSourcesTask is { IsCompletedSuccessfully: true } sources)
            {
                foreach (var entry in sources.Result)
                    _triangleModelSources[entry.Key] = entry.Value;

                _triangleSourcesTask = null;
                _triangleReader.UpdateSources(_triangleModelSources);
            }

            GameObject* actor = (GameObject*)address;
            if (actor->DrawObject == null || actor->DrawObject->Object.GetObjectType() != ObjectType.CharacterBase)
                return null;

            return _triangleReader.TryRead((CharacterBase*)actor->DrawObject, _triangleModelSources, metadata, out PairTriangleMetrics? counts)
                ? counts
                : null;
        }

        private async Task<ImmutableDictionary<string, ModelTriangleSource>> PrepareTriangleSourcesAsync(PenumbraModState state)
        {
            try
            {
                return await _xivDataAnalyzer.PrepareModelSourcesAsync(state.ModelHashes, _disposeCancellationTokenSource.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the handler no longer needs the original metadata
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Could not prepare original model triangle metadata for {Handler}", GetLogIdentifier());
            }

            return ImmutableDictionary<string, ModelTriangleSource>.Empty;
        }

        internal void InvalidateTriangles(bool discardLastMeasurement = false)
        {
            lock (_realizationTargetGate)
            {
                Volatile.Write(ref _trianglesInvalidated, 1);
                PublishTriangles(null, discardLastMeasurement);
            }
        }

        internal void RequestTriangleRefresh()
            => Interlocked.Exchange(ref _nextTriangleSample, 0);

        private void PublishTriangles(PairTriangleMetrics? counts, bool discardLastMeasurement = false)
        {
            PairTriangleMetrics? last = counts ?? (discardLastMeasurement ? null : _lastMeasuredTriangles);
            if (_triangles == counts && _lastMeasuredTriangles == last)
                return;

            Volatile.Write(ref _lastMeasuredTriangles, last);
            Volatile.Write(ref _triangles, counts);
            NotifyPerformanceMetricsChanged();
        }
    }
}
