using System.Collections.Concurrent;

namespace Kite.Server.HttpModules;

public sealed record CoalescedHttpResponse(
    int StatusCode,
    string ContentType,
    byte[] Body,
    Dictionary<string, string> Headers);

/// <summary>
/// Singleflight request coalescer (thundering-herd protection): when multiple concurrent requests
/// miss the cache for the same key simultaneously, exactly one leader executes the factory while
/// all concurrent followers await and share its result.
/// </summary>
public sealed class RequestCoalescer
{
    private readonly ConcurrentDictionary<string, Lazy<Task<CoalescedHttpResponse>>> _inFlight = new(StringComparer.Ordinal);
    private long _totalCoalescedHits;
    private long _totalLeaderExecutions;

    public long TotalCoalescedHits => Interlocked.Read(ref _totalCoalescedHits);
    public long TotalLeaderExecutions => Interlocked.Read(ref _totalLeaderExecutions);

    public async Task<(CoalescedHttpResponse Response, bool WasCoalesced)> ExecuteAsync(
        string key,
        Func<CancellationToken, Task<CoalescedHttpResponse>> factory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        bool isLeader = false;
        var lazy = new Lazy<Task<CoalescedHttpResponse>>(() =>
        {
            isLeader = true;
            Interlocked.Increment(ref _totalLeaderExecutions);
            return RunAndRemoveAsync(key, factory);
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        Lazy<Task<CoalescedHttpResponse>> winner = _inFlight.GetOrAdd(key, lazy);
        bool coalesced = !ReferenceEquals(winner, lazy);
        if (coalesced)
        {
            Interlocked.Increment(ref _totalCoalescedHits);
        }

        Task<CoalescedHttpResponse> task = winner.Value;
        CoalescedHttpResponse result = ct.CanBeCanceled
            ? await task.WaitAsync(ct).ConfigureAwait(false)
            : await task.ConfigureAwait(false);
        return (result, coalesced && !isLeader);
    }

    private async Task<CoalescedHttpResponse> RunAndRemoveAsync(
        string key,
        Func<CancellationToken, Task<CoalescedHttpResponse>> factory)
    {
        try
        {
            return await factory(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }
}
