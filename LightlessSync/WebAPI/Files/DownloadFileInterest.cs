using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace LightlessSync.WebAPI.Files;

internal sealed class DownloadFileInterest
{
    private enum Phase : byte { Collecting, Streaming, Released, Finished }
    private struct Viewer(CancellationToken token)
    {
        public readonly CancellationToken Token = token;
        public CancellationTokenRegistration Registration;
    }

    private sealed class PendingRelease(ChannelWriter<string> writer, string hash)
    {
        public void Enqueue() => writer.TryWrite(hash);
    }

    private const int InlineCapacity = 2;

    [InlineArray(InlineCapacity)]
    private struct InlineViewers
    {
        [SuppressMessage("CodeQuality", "S1144", Justification = "required InlineArray backing field")]
        private Viewer _first;
    }

    private readonly Lock _sync = new();
    private InlineViewers _inline;
    private Viewer[]? _overflow;
    private int _viewerCount;
    private PendingRelease? _release;
    private Phase _phase;
    private bool _hasUncancellableViewer;
    private Span<Viewer> Viewers => _overflow is { } overflow ? overflow.AsSpan(0, _viewerCount) : _inline[.._viewerCount];

    public bool CanReuse
    {
        get
        {
            lock (_sync)
                return _phase != Phase.Released;
        }
    }

    public bool TryObserve(CancellationToken token)
    {
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (_phase == Phase.Released) return false;
            if (_phase == Phase.Finished || _hasUncancellableViewer) return true;
            if (!token.CanBeCanceled)
            {
                _hasUncancellableViewer = true;
                ClearViewers();
                return true;
            }
            if (FindViewer(token) >= 0) return true;

            var viewer = new Viewer(token);
            if (_phase == Phase.Collecting || TryRegisterViewer(ref viewer))
                AddViewer(viewer);
            return true;
        }
    }

    private bool TryRegisterViewer(ref Viewer viewer)
    {
        var token = viewer.Token;
        var registration = token.UnsafeRegister(static (state, canceled) => ((DownloadFileInterest)state!).Forget(canceled), this);
        if (token.IsCancellationRequested)
        {
            registration.Unregister();
            return false;
        }
        viewer.Registration = registration;
        return true;
    }

    private void AddViewer(Viewer viewer)
    {
        if (_overflow is null && _viewerCount < InlineCapacity)
        {
            _inline[_viewerCount++] = viewer;
            return;
        }

        if (_phase == Phase.Collecting)
        {
            foreach (ref var slot in Viewers)
            {
                if (!slot.Token.IsCancellationRequested) continue;
                slot = viewer;
                return;
            }
        }

        if (_overflow is null)
        {
            _overflow = new Viewer[InlineCapacity * 2];
            ((Span<Viewer>)_inline).CopyTo(_overflow);
            _inline = default;
        }
        else if (_viewerCount == _overflow.Length)
        {
            Array.Resize(ref _overflow, _viewerCount * 2);
        }

        _overflow[_viewerCount++] = viewer;
    }

    private int FindViewer(CancellationToken token)
    {
        var viewers = Viewers;
        for (int index = 0; index < viewers.Length; index++)
            if (viewers[index].Token == token)
                return index;
        return -1;
    }

    public void Attach(ChannelWriter<string> releases, string hash)
    {
        lock (_sync)
        {
            if (_phase != Phase.Collecting) return;
            RegisterCollectedViewers();
            _phase = Phase.Streaming;
            if (_hasUncancellableViewer) return;
            if (_viewerCount != 0)
            {
                _release = new(releases, hash);
                return;
            }
            _overflow = null;
            _phase = Phase.Released;
        }
        releases.TryWrite(hash);
    }

    private void RegisterCollectedViewers()
    {
        var viewers = Viewers;
        for (int index = viewers.Length - 1; index >= 0; index--)
        {
            ref var viewer = ref viewers[index];
            if (viewer.Token.IsCancellationRequested || !TryRegisterViewer(ref viewer))
                RemoveViewerAt(index);
        }
    }

    public void Finish(bool unboundOnly = false)
    {
        lock (_sync)
        {
            if (unboundOnly && _phase == Phase.Streaming) return;
            ClearViewers();
            if (_phase != Phase.Released) _phase = Phase.Finished;
        }
    }

    private void ClearViewers()
    {
        if (_phase == Phase.Streaming)
            foreach (var viewer in Viewers)
                viewer.Registration.Unregister();
        _inline = default;
        _overflow = null;
        _viewerCount = 0;
        _release = null;
    }

    private void Forget(CancellationToken token)
    {
        PendingRelease? release;
        lock (_sync)
        {
            if (_phase != Phase.Streaming) return;
            int index = FindViewer(token);
            if (index < 0) return;
            RemoveViewerAt(index);
            if (_viewerCount != 0) return;
            _overflow = null;
            _phase = Phase.Released;
            release = _release;
            _release = null;
        }
        release?.Enqueue();
    }

    private void RemoveViewerAt(int index)
    {
        var viewers = Viewers;
        viewers[index] = viewers[--_viewerCount];
        viewers[_viewerCount] = default;
    }
}
