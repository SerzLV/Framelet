using System.Diagnostics;

namespace Framelet.Recording;

/// <summary>
/// Turns moments in time (in 100 ns units of the performance counter, as WASAPI reports them) into positions in the
/// recording. Paused stretches are left out, so the recording continues where it stopped.
/// </summary>
internal sealed class RecordingClock
{
    private readonly Func<long> _now;
    private readonly List<(long Start, long End)> _pauses = [];
    private long _start = -1;
    private long _pausedAt = -1;
    private long _stoppedAt = -1;

    internal RecordingClock(Func<long>? now = null) => _now = now ?? Now;

    internal static long Now() => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));

    internal bool IsRunning => _start >= 0 && _stoppedAt < 0;
    internal bool IsPaused => _pausedAt >= 0;

    /// <summary>The length of the recording so far.</summary>
    internal long Elapsed
    {
        get
        {
            lock (_pauses)
                return _start < 0 ? 0 : Position(_stoppedAt >= 0 ? _stoppedAt : _pausedAt >= 0 ? _pausedAt : _now()) ?? 0;
        }
    }

    internal void Start()
    {
        lock (_pauses)
            _start = _now();
    }

    internal void Pause()
    {
        lock (_pauses)
        {
            if (IsRunning && _pausedAt < 0)
                _pausedAt = _now();
        }
    }

    internal void Resume()
    {
        lock (_pauses)
        {
            if (_pausedAt < 0)
                return;
            _pauses.Add((_pausedAt, _now()));
            _pausedAt = -1;
        }
    }

    internal void Stop()
    {
        lock (_pauses)
        {
            if (_stoppedAt >= 0)
                return;
            _stoppedAt = _pausedAt >= 0 ? _pausedAt : _now();
            if (_pausedAt >= 0)
            {
                _pauses.Add((_pausedAt, _stoppedAt));
                _pausedAt = -1;
            }
        }
    }

    /// <summary>The position of <paramref name="instant"/> in the recording, or null before the start, after the end or during a pause.</summary>
    internal long? Position(long instant)
    {
        lock (_pauses)
        {
            if (_start < 0 || instant < _start || (_stoppedAt >= 0 && instant > _stoppedAt) || (_pausedAt >= 0 && instant > _pausedAt))
                return null;

            var paused = 0L;
            foreach (var (start, end) in _pauses)
            {
                if (instant >= end)
                    paused += end - start;
                else if (instant >= start)
                    return null;
            }
            return instant - _start - paused;
        }
    }
}
