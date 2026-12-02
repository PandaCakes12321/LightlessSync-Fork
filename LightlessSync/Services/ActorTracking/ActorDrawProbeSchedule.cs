namespace LightlessSync.Services.ActorTracking;

internal struct ActorDrawProbeSchedule(long now, int pollIntervalMs)
{
    private const int FastProbeCount = 4;
    private const int FastProbeIntervalMs = 16;

    private long _nextPollAt = now + pollIntervalMs;
    private long? _burstStartedAt;
    private int _fastProbes;
    private DateTime _signalFrame;
    private DateTime _lastProbeFrame;
    private bool _wakePending;
    private bool _wakeUsed;
    private int _nativeWakePending;

    public void StartBurst(DateTime frame, long now)
    {
        if (_burstStartedAt.HasValue)
            return;

        _burstStartedAt = now;
        _signalFrame = frame;
    }

    public void Wake(DateTime frame)
    {
        if (_wakeUsed || _wakePending)
            return;

        _signalFrame = frame;
        _wakePending = true;
    }

    public void WakeFromNative()
        => Volatile.Write(ref _nativeWakePending, 1);

    public bool TryBegin(DateTime frame, long now)
    {
        if (_signalFrame == frame || _lastProbeFrame == frame)
            return false;

        bool fast = _burstStartedAt is { } startedAt && _fastProbes < FastProbeCount
            && (_fastProbes == 0 || now - startedAt >= (FastProbeIntervalMs << _fastProbes));
        bool periodic = now >= _nextPollAt;
        bool scheduled = fast || periodic || _wakePending;
        var nativeWakePending = Volatile.Read(ref _nativeWakePending) != 0;
        if (!scheduled && !nativeWakePending)
            return false;

        if (nativeWakePending)
            Interlocked.Exchange(ref _nativeWakePending, 0);
        if (fast)
            _fastProbes++;
        _lastProbeFrame = frame;
        _wakeUsed |= _wakePending;
        _wakePending = false;
        if (periodic)
            _nextPollAt = now + pollIntervalMs;
        return true;
    }
}
