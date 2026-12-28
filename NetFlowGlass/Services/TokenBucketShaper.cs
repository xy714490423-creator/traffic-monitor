using System.Diagnostics;

namespace NetFlowGlass.Services;

public enum ShaperAction : byte
{
    SendNow = 0,
    Delay = 1,
    Drop = 2,
}

public readonly record struct ShaperDecision(ShaperAction Action, long ReleaseTimestampTicks);

/// <summary>
/// Thread-safe LSOv2-safe Token Bucket + Bounded Pacing Delay + Tail-Drop rate shaper.
/// Smoothly paces even very low rates (e.g., 10 KB/s) without deadlocking 16KB–64KB LSOv2/jumbo frames,
/// while bounding backlog delay so TCP cwnd and UDP PCDN senders back off cleanly.
/// </summary>
public sealed class TokenBucketShaper
{
    private readonly object _gate = new();
    private readonly long _clockFrequency;
    private long _limitBytesPerSec;
    private double _tokens;
    private double _burstCapacity;
    private long _lastRefillTicks;

    public TokenBucketShaper(long limitBytesPerSec, long clockFrequency = 0)
    {
        _clockFrequency = clockFrequency > 0 ? clockFrequency : Stopwatch.Frequency;
        _lastRefillTicks = Stopwatch.GetTimestamp();

        long clamped = Math.Max(0, limitBytesPerSec);
        _limitBytesPerSec = clamped;
        if (clamped > 0)
        {
            _burstCapacity = ComputeBurstCapacity(clamped);
            _tokens = Math.Min(3200.0, _burstCapacity);
        }
    }

    public long LimitBytesPerSec
    {
        get { lock (_gate) return _limitBytesPerSec; }
    }

    private static double ComputeBurstCapacity(long limitBytesPerSec)
        => Math.Max(3200.0, limitBytesPerSec * 0.20);

    private static double ComputeMaxQueueSeconds(long limitBytesPerSec)
        => limitBytesPerSec <= 0 ? 0.25 : Math.Max(0.25, Math.Min(0.55, 4800.0 / limitBytesPerSec));

    public void UpdateLimit(long newLimitBytesPerSec)
        => UpdateLimit(newLimitBytesPerSec, Stopwatch.GetTimestamp());

    public void UpdateLimit(long newLimitBytesPerSec, long nowTicks)
    {
        long clamped = Math.Max(0, newLimitBytesPerSec);
        lock (_gate)
        {
            long prevLimit = _limitBytesPerSec;
            if (prevLimit == clamped)
            {
                // Preserve synthetic clock rebasing in unit tests without injecting tokens
                if (nowTicks < _lastRefillTicks)
                    _lastRefillTicks = nowTicks;
                return;
            }

            if (prevLimit > 0 && nowTicks > _lastRefillTicks)
            {
                double elapsedSec = (double)(nowTicks - _lastRefillTicks) / _clockFrequency;
                _tokens = Math.Min(_burstCapacity, _tokens + (elapsedSec * prevLimit));
            }
            _lastRefillTicks = nowTicks;

            _limitBytesPerSec = clamped;
            if (clamped <= 0)
            {
                _burstCapacity = 0;
                _tokens = 0;
                return;
            }

            // Allow at least 2 full 1500B MTU packets (3200B), or 200ms of burst
            _burstCapacity = ComputeBurstCapacity(clamped);

            if (prevLimit <= 0)
            {
                _tokens = Math.Min(3200.0, _burstCapacity);
            }
            else if (_tokens > _burstCapacity)
            {
                _tokens = _burstCapacity;
            }
            else if (clamped < prevLimit && _tokens < 0.0)
            {
                // Proportionally scale pre-existing negative debt when lowering the limit so remaining
                // backlog duration stays identical instead of multiplying by prevLimit / clamped
                // (prevents multi-minute blackouts when dropping e.g. 10 MB/s -> 10 KB/s),
                // while preserving _tokens < 0 with zero burst injection.
                double scaledDebt = _tokens * ((double)clamped / prevLimit);
                if (scaledDebt >= 0.0)
                    scaledDebt = -double.Epsilon;

                double maxDebtFloor = -Math.Max(65_575.0, ComputeMaxQueueSeconds(clamped) * clamped);
                _tokens = Math.Max(maxDebtFloor, Math.Max(_tokens, scaledDebt));
            }
        }
    }

    public ShaperDecision EvaluatePacket(int packetBytes, long nowTicks)
    {
        if (packetBytes <= 0)
            return new ShaperDecision(ShaperAction.SendNow, nowTicks);

        lock (_gate)
        {
            if (_limitBytesPerSec <= 0)
                return new ShaperDecision(ShaperAction.SendNow, nowTicks);

            long deltaTicks = nowTicks - _lastRefillTicks;
            if (deltaTicks > 0)
            {
                double elapsedSec = (double)deltaTicks / _clockFrequency;
                _tokens = Math.Min(_burstCapacity, _tokens + (elapsedSec * _limitBytesPerSec));
                _lastRefillTicks = nowTicks;
            }

            if (_tokens >= packetBytes)
            {
                _tokens -= packetBytes;
                return new ShaperDecision(ShaperAction.SendNow, nowTicks);
            }

            double neededBytes = packetBytes - _tokens;
            double waitSec = neededBytes / _limitBytesPerSec;

            // Max pacing queue delay: 250ms normally, or enough for ~3 MTU packets (4800B) at ultra-low limits like 10KB/s
            double maxQueueSec = ComputeMaxQueueSeconds(_limitBytesPerSec);
            if (waitSec <= maxQueueSec)
            {
                // Reserve future tokens (allowing _tokens to go negative up to maxQueueSec * rate)
                _tokens -= packetBytes;
                long releaseTicks = nowTicks + (long)(waitSec * _clockFrequency);
                return new ShaperDecision(ShaperAction.Delay, releaseTicks);
            }

            // LSOv2 / jumbo packet anti-deadlock guarantee:
            // When the bucket has NO existing backlog debt (_tokens >= 0), always admit the packet
            // (even 16KB–64KB under a 10KB/s cap) and amortize its token debt cleanly over subsequent ticks.
            if (_tokens >= 0.0)
            {
                double maxAdmissibleBurst = _burstCapacity + (maxQueueSec * _limitBytesPerSec);
                _tokens -= packetBytes;
                if (packetBytes > maxAdmissibleBurst)
                {
                    return new ShaperDecision(ShaperAction.SendNow, nowTicks);
                }

                long cappedReleaseTicks = nowTicks + (long)(maxQueueSec * _clockFrequency);
                return new ShaperDecision(ShaperAction.Delay, cappedReleaseTicks);
            }

            // Tail-drop without consuming tokens so scheduled packets drain smoothly
            return new ShaperDecision(ShaperAction.Drop, nowTicks);
        }
    }

    /// <summary>
    /// Refunds tokens when an admitted packet cannot be enqueued (e.g., per-rule FIFO queue is full)
    /// and must be dropped prior to reinjection.
    /// </summary>
    public void RefundTokens(int packetBytes)
    {
        if (packetBytes <= 0)
            return;

        lock (_gate)
        {
            if (_limitBytesPerSec <= 0)
                return;

            _tokens = Math.Min(_burstCapacity, _tokens + packetBytes);
        }
    }
}
