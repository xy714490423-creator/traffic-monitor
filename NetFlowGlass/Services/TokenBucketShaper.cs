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
/// Thread-safe Token Bucket + Bounded Pacing Delay + Tail-Drop rate shaper.
/// Smoothly paces even very low rates (e.g., 10 KB/s) without stalling MTU packets,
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
        UpdateLimit(limitBytesPerSec, _lastRefillTicks);
    }

    public long LimitBytesPerSec
    {
        get { lock (_gate) return _limitBytesPerSec; }
    }

    public void UpdateLimit(long limitBytesPerSec, long nowTicks)
    {
        lock (_gate)
        {
            _limitBytesPerSec = Math.Max(0, limitBytesPerSec);
            if (_limitBytesPerSec <= 0)
            {
                _burstCapacity = 0;
                _tokens = 0;
                _lastRefillTicks = nowTicks;
                return;
            }

            // Allow at least 2 full 1500B MTU packets (3200B), or 200ms of burst
            _burstCapacity = Math.Max(3200.0, _limitBytesPerSec * 0.20);
            _tokens = Math.Min(_burstCapacity, Math.Max(_tokens, Math.Min(3200.0, _burstCapacity)));
            _lastRefillTicks = nowTicks;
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
            double maxQueueSec = Math.Max(0.25, Math.Min(0.55, 4800.0 / _limitBytesPerSec));
            if (waitSec > maxQueueSec)
            {
                // Tail-drop without consuming tokens so scheduled packets drain smoothly
                return new ShaperDecision(ShaperAction.Drop, nowTicks);
            }

            // Reserve future tokens (allowing _tokens to go negative up to maxQueueSec * rate)
            _tokens -= packetBytes;
            long releaseTicks = nowTicks + (long)(waitSec * _clockFrequency);
            return new ShaperDecision(ShaperAction.Delay, releaseTicks);
        }
    }
}
