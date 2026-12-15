using System.Collections.Concurrent;
using Kite.Core.Models;
using Kite.Server.State;

namespace Kite.Server.HttpModules;

/// <summary>
/// Dynamic Fail2Ban-style IP auto-ban engine integrated with WAF blocks, repeated 401/403 auth failures,
/// and rate-limit bursts, with optional cross-node Redis ban propagation via <see cref="IDistributedEdgeState"/>.
/// </summary>
public sealed class EdgeAutoBanEngine
{
    private sealed class IpStrikeState
    {
        public readonly object Sync = new();
        public readonly Queue<long> StrikeTicksMs = new();
    }

    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, IpStrikeState> _strikes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _localBans = new(StringComparer.OrdinalIgnoreCase);

    public EdgeAutoBanEngine(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask<(bool IsBanned, int RetryAfterSeconds)> CheckBanAsync(
        string clientIp,
        AutoBanConfig config,
        IDistributedEdgeState? distributedState = null,
        CancellationToken ct = default)
    {
        if (!config.Enabled || string.IsNullOrWhiteSpace(clientIp) || IsExempt(clientIp, config))
        {
            return (false, 0);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_localBans.TryGetValue(clientIp, out DateTimeOffset until))
        {
            if (until > now)
            {
                return (true, Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds)));
            }
            _localBans.TryRemove(clientIp, out _);
        }

        if (distributedState is not null)
        {
            try
            {
                string? val = await distributedState.GetStringAsync($"autoban:{clientIp}", ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(val))
                {
                    return (true, Math.Max(1, config.BanDurationSeconds));
                }
            }
            catch
            {
            }
        }

        return (false, 0);
    }

    public async ValueTask<bool> RecordStrikeAsync(
        string clientIp,
        string reason,
        AutoBanConfig config,
        IDistributedEdgeState? distributedState = null,
        CancellationToken ct = default)
    {
        if (!config.Enabled || string.IsNullOrWhiteSpace(clientIp) || IsExempt(clientIp, config))
        {
            return false;
        }

        int threshold = Math.Max(1, config.StrikeThreshold);
        int windowSec = Math.Max(1, config.StrikeWindowSeconds);
        int banSec = Math.Max(1, config.BanDurationSeconds);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        long nowMs = now.ToUnixTimeMilliseconds();
        long cutoffMs = nowMs - (windowSec * 1000L);

        IpStrikeState state = _strikes.GetOrAdd(clientIp, static _ => new IpStrikeState());
        bool shouldBan = false;
        lock (state.Sync)
        {
            while (state.StrikeTicksMs.Count > 0 && state.StrikeTicksMs.Peek() <= cutoffMs)
            {
                state.StrikeTicksMs.Dequeue();
            }

            state.StrikeTicksMs.Enqueue(nowMs);
            if (state.StrikeTicksMs.Count >= threshold)
            {
                state.StrikeTicksMs.Clear();
                shouldBan = true;
            }
        }

        if (shouldBan)
        {
            _localBans[clientIp] = now.AddSeconds(banSec);
            if (distributedState is not null)
            {
                try
                {
                    await distributedState.SetStringAsync(
                        $"autoban:{clientIp}",
                        reason,
                        banSec,
                        ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        return shouldBan;
    }

    public void Unban(string clientIp) => _localBans.TryRemove(clientIp, out _);

    private static bool IsExempt(string clientIp, AutoBanConfig config) =>
        config.ExemptIps is { Count: > 0 } &&
        config.ExemptIps.Any(ip => string.Equals(ip.Trim(), clientIp.Trim(), StringComparison.OrdinalIgnoreCase));
}
