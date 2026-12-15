using System.Collections.Concurrent;
using System.Diagnostics;
using Kite.Core.Models;

namespace Kite.Server.HttpModules;

/// <summary>
/// Adaptive AIMD / Vegas concurrency limiter inspired by Netflix Concurrency Limits &amp; Little's Law.
/// Tracks baseline minimum RTT and live EWMA latency per site/upstream, growing concurrency additively
/// when healthy and backing off multiplicatively when backend queuing latency rises.
/// </summary>
public sealed class AdaptiveConcurrencyLimiter
{
    private sealed class SiteConcurrencyState
    {
        public readonly object Sync = new();
        public double CurrentLimit;
        public int InFlight;
        public double MinRttMs = double.MaxValue;
        public double EwmaRttMs;
        public long TotalShed;
        public long TotalCompleted;

        public SiteConcurrencyState(int initialLimit) => CurrentLimit = Math.Max(1, initialLimit);
    }

    public readonly struct Lease(AdaptiveConcurrencyLimiter owner, string scopeKey, AdaptiveConcurrencyConfig config, long startTs, int limitSnapshot) : IDisposable
    {
        private readonly AdaptiveConcurrencyLimiter? _owner = owner;
        private readonly string? _scopeKey = scopeKey;
        private readonly AdaptiveConcurrencyConfig? _config = config;
        private readonly long _startTs = startTs;

        public int LimitSnapshot { get; } = limitSnapshot;

        public void Complete(bool backendError = false, double? explicitLatencyMs = null)
        {
            if (_owner is null || _scopeKey is null || _config is null) return;
            double rttMs = explicitLatencyMs ?? Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds;
            _owner.Release(_scopeKey, _config, rttMs, backendError);
        }

        public void Dispose() => Complete(backendError: false);
    }

    private readonly ConcurrentDictionary<string, SiteConcurrencyState> _states = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAcquire(
        string scopeKey,
        AdaptiveConcurrencyConfig config,
        out Lease lease,
        out int currentLimit)
    {
        int minLim = Math.Max(1, config.MinLimit);
        int maxLim = Math.Max(minLim, config.MaxLimit);
        int initLim = Math.Clamp(config.InitialLimit, minLim, maxLim);

        SiteConcurrencyState st = _states.GetOrAdd(scopeKey, _ => new SiteConcurrencyState(initLim));
        lock (st.Sync)
        {
            int limit = Math.Clamp((int)Math.Floor(st.CurrentLimit), minLim, maxLim);
            currentLimit = limit;
            if (st.InFlight >= limit)
            {
                st.TotalShed++;
                lease = default;
                return false;
            }

            st.InFlight++;
            lease = new Lease(this, scopeKey, config, Stopwatch.GetTimestamp(), limit);
            return true;
        }
    }

    public (int CurrentLimit, int InFlight, double MinRttMs, double EwmaRttMs, long TotalShed) GetSnapshot(string scopeKey)
    {
        if (!_states.TryGetValue(scopeKey, out SiteConcurrencyState? st))
        {
            return (0, 0, 0, 0, 0);
        }
        lock (st.Sync)
        {
            return (
                (int)Math.Floor(st.CurrentLimit),
                st.InFlight,
                st.MinRttMs == double.MaxValue ? 0 : Math.Round(st.MinRttMs, 2),
                Math.Round(st.EwmaRttMs, 2),
                st.TotalShed);
        }
    }

    private void Release(string scopeKey, AdaptiveConcurrencyConfig config, double rttMs, bool backendError)
    {
        if (!_states.TryGetValue(scopeKey, out SiteConcurrencyState? st))
        {
            return;
        }

        int minLim = Math.Max(1, config.MinLimit);
        int maxLim = Math.Max(minLim, config.MaxLimit);
        double targetMs = Math.Max(1.0, config.TargetLatencyMs);
        double backoff = Math.Clamp(config.BackoffRatio, 0.3, 0.95);

        lock (st.Sync)
        {
            st.InFlight = Math.Max(0, st.InFlight - 1);
            st.TotalCompleted++;

            double safeRtt = Math.Max(0.1, rttMs);
            if (safeRtt < st.MinRttMs)
            {
                st.MinRttMs = safeRtt;
            }
            else
            {
                // Slowly decay minRtt upward over time to adapt to topology shifts
                st.MinRttMs = (st.MinRttMs * 0.999) + (safeRtt * 0.001);
            }

            st.EwmaRttMs = st.EwmaRttMs <= 0 ? safeRtt : (st.EwmaRttMs * 0.8) + (safeRtt * 0.2);

            // Vegas queue estimate + absolute target latency check
            double queueRatio = st.MinRttMs > 0 ? safeRtt / st.MinRttMs : 1.0;
            bool congested = backendError || safeRtt > targetMs || (queueRatio > 2.5 && safeRtt > targetMs * 0.5);

            if (congested)
            {
                st.CurrentLimit = Math.Max(minLim, st.CurrentLimit * backoff);
            }
            else
            {
                st.CurrentLimit = Math.Min(maxLim, st.CurrentLimit + 1.0);
            }
        }
    }
}
