using System.Collections.Concurrent;
using System.Text;
using Kite.Core.Models;
using Kite.Grid;

namespace Kite.Server.Hosting;

/// <summary>
/// Built-in 5-field Cron scheduler (<c>minute hour dom month dow</c>) inside <c>Kite.Server</c>
/// firing local HTTP webhooks or sandboxed Wasm jobs without relying on external OS cron daemons.
/// </summary>
public sealed class EdgeCronScheduler : IAsyncDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly ConcurrentDictionary<string, long> _lastFiredMinute = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ScheduledJobConfig> _schedules = [];
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public EdgeCronScheduler(TimeProvider? timeProvider = null, HttpClient? httpClient = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public void UpdateSchedules(IReadOnlyList<ScheduledJobConfig> schedules)
    {
        _schedules = schedules.Where(static s => s.Enabled && !string.IsNullOrWhiteSpace(s.Target)).ToList();
        if (_schedules.Count > 0 && _loopTask is null)
        {
            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }
    }

    public async Task<int> EvaluateDueJobsOnceAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        long currentMinuteBucket = nowUtc.ToUnixTimeSeconds() / 60;
        int fired = 0;
        foreach (ScheduledJobConfig job in _schedules)
        {
            if (!CronMatches(job.Cron, nowUtc)) continue;
            if (_lastFiredMinute.TryGetValue(job.Id, out long lastMin) && lastMin == currentMinuteBucket) continue;
            _lastFiredMinute[job.Id] = currentMinuteBucket;
            await ExecuteJobAsync(job, ct).ConfigureAwait(false);
            fired++;
        }
        return fired;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await EvaluateDueJobsOnceAsync(_timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ExecuteJobAsync(ScheduledJobConfig job, CancellationToken ct)
    {
        try
        {
            if (string.Equals(job.ActionType, "wasm", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(job.Target)) return;
                byte[] wasm = await File.ReadAllBytesAsync(job.Target, ct).ConfigureAwait(false);
                using var runtime = new GridWasmRuntime(16);
                string sha = runtime.LoadAndCacheModule(wasm);
                runtime.ExecuteHttp(sha, GridRequest.Post($"/cron/{job.Id}").JsonBody(job.PayloadJson ?? "{}"));
                return;
            }

            using var req = new HttpRequestMessage(new HttpMethod(string.IsNullOrWhiteSpace(job.HttpMethod) ? "POST" : job.HttpMethod), job.Target);
            foreach (var kv in job.Headers)
            {
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            if (!string.IsNullOrEmpty(job.PayloadJson))
            {
                req.Content = new StringContent(job.PayloadJson, Encoding.UTF8, "application/json");
            }
            using HttpResponseMessage _ = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    /// <summary>Evaluates a standard 5-field cron expression (<c>min hour dom month dow</c>) against <paramref name="utcTime"/>.</summary>
    public static bool CronMatches(string expression, DateTimeOffset utcTime)
    {
        if (string.IsNullOrWhiteSpace(expression)) return false;
        string[] parts = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return false;

        return FieldMatches(parts[0], utcTime.Minute, 0, 59) &&
               FieldMatches(parts[1], utcTime.Hour, 0, 23) &&
               FieldMatches(parts[2], utcTime.Day, 1, 31) &&
               FieldMatches(parts[3], utcTime.Month, 1, 12) &&
               FieldMatches(parts[4], (int)utcTime.DayOfWeek, 0, 6);
    }

    private static bool FieldMatches(string expr, int value, int min, int max)
    {
        foreach (string item in expr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int step = 1;
            string rangePart = item;
            int slashIdx = item.IndexOf('/');
            if (slashIdx >= 0)
            {
                rangePart = item[..slashIdx];
                if (!int.TryParse(item[(slashIdx + 1)..], out step) || step <= 0) continue;
            }

            if (rangePart == "*")
            {
                if ((value - min) % step == 0) return true;
                continue;
            }

            int dashIdx = rangePart.IndexOf('-');
            if (dashIdx >= 0)
            {
                if (int.TryParse(rangePart[..dashIdx], out int start) &&
                    int.TryParse(rangePart[(dashIdx + 1)..], out int end) &&
                    value >= start && value <= end && ((value - start) % step == 0))
                {
                    return true;
                }
            }
            else if (int.TryParse(rangePart, out int exact) && value == exact)
            {
                return true;
            }
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
        }
        if (_ownsClient) _httpClient.Dispose();
    }
}
