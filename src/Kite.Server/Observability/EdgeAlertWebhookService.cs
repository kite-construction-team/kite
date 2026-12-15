using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kite.Core.Models;

namespace Kite.Server.Observability;

/// <summary>
/// Built-in operational alerting evaluator monitoring 5xx spikes, TLS certificate expiration,
/// pool rapid-fail trips, and open upstream circuit breakers, firing <b>HMAC-SHA384</b> signed JSON
/// webhooks to Slack, Discord, PagerDuty, or custom receivers with cooldown deduplication.
/// </summary>
public sealed class EdgeAlertWebhookService : IDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFiredUtc = new(StringComparer.OrdinalIgnoreCase);

    public EdgeAlertWebhookService(TimeProvider? timeProvider = null, HttpClient? httpClient = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<int> EvaluateAndNotifyAsync(
        AlertingConfig config,
        string serverName,
        TelemetrySampleBucket? latestBucket,
        IReadOnlyList<ApplicationPoolStatus> pools,
        IReadOnlyList<SiteStatus> sites,
        IReadOnlyList<UpstreamClusterStatus> upstreams,
        CancellationToken ct = default)
    {
        if (!config.Enabled || config.Rules.Count == 0)
        {
            return 0;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        int fired = 0;

        foreach (AlertRuleConfig rule in config.Rules)
        {
            if (!rule.Enabled || string.IsNullOrWhiteSpace(rule.WebhookUrl)) continue;
            if (_lastFiredUtc.TryGetValue(rule.Id, out DateTimeOffset prev) &&
                (now - prev).TotalSeconds < Math.Max(5, rule.CooldownSeconds))
            {
                continue;
            }

            string? alertDetail = EvaluateRule(rule, now, latestBucket, pools, sites, upstreams);
            if (alertDetail is null) continue;

            _lastFiredUtc[rule.Id] = now;
            await SendSignedWebhookAsync(rule, config.WebhookSecret, serverName, alertDetail, now, ct).ConfigureAwait(false);
            fired++;
        }

        return fired;
    }

    private static string? EvaluateRule(
        AlertRuleConfig rule,
        DateTimeOffset now,
        TelemetrySampleBucket? latestBucket,
        IReadOnlyList<ApplicationPoolStatus> pools,
        IReadOnlyList<SiteStatus> sites,
        IReadOnlyList<UpstreamClusterStatus> upstreams)
    {
        switch (rule.Trigger.Trim().ToLowerInvariant())
        {
            case "5xx_spike":
            {
                if (latestBucket is not null && latestBucket.Status5xxCount >= Math.Max(1, rule.Threshold))
                {
                    return $"5xx spike detected: {latestBucket.Status5xxCount} server errors in latest telemetry window (threshold >= {rule.Threshold}).";
                }
                return null;
            }
            case "cert_expiry":
            {
                double minDays = Math.Max(1, rule.Threshold);
                foreach (SiteStatus s in sites)
                {
                    foreach (TlsCertificateChainStatus cert in s.Certificates)
                    {
                        double daysLeft = (cert.NotAfterUtc - now).TotalDays;
                        if (daysLeft <= minDays)
                        {
                            return $"Certificate '{cert.Subject}' on site '{s.Id}' expires in {daysLeft:F1} days (threshold <= {minDays}d).";
                        }
                    }
                }
                return null;
            }
            case "pool_rapid_fail":
            {
                ApplicationPoolStatus? tripped = pools.FirstOrDefault(static p => p.ActualState == RuntimeResourceState.RapidFailTripped);
                return tripped is not null
                    ? $"Application pool '{tripped.Id}' tripped Rapid-Fail Protection ({tripped.RecentCrashCount} crashes)."
                    : null;
            }
            case "upstream_circuit_open":
            {
                foreach (UpstreamClusterStatus c in upstreams)
                {
                    UpstreamDestinationStatus? open = c.Destinations.FirstOrDefault(static d => d.CircuitOpen || !d.IsHealthy);
                    if (open is not null)
                    {
                        return $"Upstream cluster '{c.ClusterId}' destination '{open.Id}' ({open.Address}) is unhealthy / circuit open: {open.LastError ?? "health check failed"}.";
                    }
                }
                return null;
            }
            default:
                return null;
        }
    }

    public static string ComputeHmacSha384Signature(string payloadJson, string secret)
    {
        byte[] mac = HMACSHA384.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payloadJson));
        return "sha384=" + Convert.ToHexString(mac).ToLowerInvariant();
    }

    private async Task SendSignedWebhookAsync(
        AlertRuleConfig rule,
        string? secret,
        string serverName,
        string message,
        DateTimeOffset timestampUtc,
        CancellationToken ct)
    {
        string payload = $$"""{"event":"kite.alert","ruleId":{{JsonSerializer.Serialize(rule.Id)}},"trigger":{{JsonSerializer.Serialize(rule.Trigger)}},"server":{{JsonSerializer.Serialize(serverName)}},"timestampUtc":{{JsonSerializer.Serialize(timestampUtc.ToString("O"))}},"text":{{JsonSerializer.Serialize($"[Kite Alert: {rule.Trigger}] {serverName}: {message}")}}}""";
        using var req = new HttpRequestMessage(HttpMethod.Post, rule.WebhookUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(secret))
        {
            req.Headers.TryAddWithoutValidation("X-Kite-Alert-Signature", ComputeHmacSha384Signature(payload, secret));
        }

        try
        {
            using HttpResponseMessage _ = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_ownsClient) _httpClient.Dispose();
    }
}
