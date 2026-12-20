namespace RacingHub.App.Center;

public enum CenterTelemetryUpdateKind
{
    First,
    GapReset,
    GenerationReset,
    SignificantChange,
    WithinTolerance,
}

public enum CenterTelemetryFailure
{
    None,
    NoTelemetry,
    StaleTelemetry,
    GenerationChanged,
    StationarityNotReached,
}

/// <summary>
/// O(1) wheel-centering telemetry state. Keeps the current reference position,
/// the time of the last significant change, the last telemetry receipt and the
/// connection generation. No sample history is retained.
///
/// A significant change is a deviation from the current reference greater than
/// maxDeviation. This makes sequential 1-unit moves cumulative: once the total
/// deviation exceeds maxDeviation the reference and the last-change time move,
/// so a slow/driven sequence of 1-unit steps cannot be mistaken for a
/// stationary wheel. A total deviation of exactly maxDeviation is within the
/// accepted tolerance.
/// </summary>
public sealed class CenterTelemetryState
{
    private readonly long _maxGapMs;
    private readonly short _maxDeviation;
    private readonly object _lock = new();

    private short _referencePositionRaw;
    private long _lastSignificantChangeMs;
    private long _lastTelemetryMs;
    private Guid _generation;
    private bool _hasTelemetry;

    public CenterTelemetryState(TimeSpan maxGap, short maxDeviation)
    {
        _maxGapMs = (long)maxGap.TotalMilliseconds;
        _maxDeviation = maxDeviation;
    }

    public bool HasTelemetry
    {
        get { lock (_lock) { return _hasTelemetry; } }
    }

    public Guid Generation
    {
        get { lock (_lock) { return _generation; } }
    }

    public long LastTelemetryMs
    {
        get { lock (_lock) { return _lastTelemetryMs; } }
    }

    public long LastSignificantChangeMs
    {
        get { lock (_lock) { return _lastSignificantChangeMs; } }
    }

    public CenterTelemetryUpdateKind Update(short positionRaw, Guid generation, long nowMs)
    {
        lock (_lock)
        {
            if (!_hasTelemetry)
            {
                ResetLocked(positionRaw, generation, nowMs);
                return CenterTelemetryUpdateKind.First;
            }

            if (generation != _generation)
            {
                ResetLocked(positionRaw, generation, nowMs);
                return CenterTelemetryUpdateKind.GenerationReset;
            }

            if (nowMs - _lastTelemetryMs > _maxGapMs)
            {
                ResetLocked(positionRaw, generation, nowMs);
                return CenterTelemetryUpdateKind.GapReset;
            }

            _lastTelemetryMs = nowMs;

            if (Math.Abs((int)positionRaw - _referencePositionRaw) > _maxDeviation)
            {
                _referencePositionRaw = positionRaw;
                _lastSignificantChangeMs = nowMs;
                return CenterTelemetryUpdateKind.SignificantChange;
            }

            return CenterTelemetryUpdateKind.WithinTolerance;
        }
    }

    public bool TryEvaluate(
        Guid currentGeneration,
        long nowMs,
        TimeSpan freshness,
        TimeSpan stationarity,
        out CenterTelemetryFailure failure)
    {
        lock (_lock)
        {
            if (!_hasTelemetry)
            {
                failure = CenterTelemetryFailure.NoTelemetry;
                return false;
            }

            if (_generation != currentGeneration)
            {
                failure = CenterTelemetryFailure.GenerationChanged;
                return false;
            }

            if (nowMs - _lastTelemetryMs > (long)freshness.TotalMilliseconds)
            {
                failure = CenterTelemetryFailure.StaleTelemetry;
                return false;
            }

            if (nowMs - _lastSignificantChangeMs < (long)stationarity.TotalMilliseconds)
            {
                failure = CenterTelemetryFailure.StationarityNotReached;
                return false;
            }

            failure = CenterTelemetryFailure.None;
            return true;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _hasTelemetry = false;
            _generation = Guid.Empty;
            _referencePositionRaw = 0;
            _lastSignificantChangeMs = 0;
            _lastTelemetryMs = 0;
        }
    }

    private void ResetLocked(short positionRaw, Guid generation, long nowMs)
    {
        _referencePositionRaw = positionRaw;
        _lastSignificantChangeMs = nowMs;
        _lastTelemetryMs = nowMs;
        _generation = generation;
        _hasTelemetry = true;
    }
}