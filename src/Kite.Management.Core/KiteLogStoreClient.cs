using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Kite.Core.Logging;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;

namespace Kite.Management.Core;

/// <summary>
/// Dual-mode query, stats, and tail client for Kite Log Store:
/// - Queries live loopback HTTP / Unix domain socket <c>/v1/query</c>, <c>/v1/tail</c>, <c>/v1/stats</c> when active
/// - Falls back seamlessly to direct <see cref="KiteLogStoreReader"/> disk queries when offline
/// </summary>
public sealed class KiteLogStoreClient : IDisposable
{
    private readonly KiteHomeLayout _layout;
    private readonly HttpClient? _injectedHttp;
    private Lazy<HttpClient>? _lazyHttp;

    public KiteLogStoreClient(KiteHomeLayout layout, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _injectedHttp = httpClient;
        if (httpClient is null)
        {
            _lazyHttp = new Lazy<HttpClient>(static () => new HttpClient { Timeout = TimeSpan.FromSeconds(10) });
        }
    }

    private HttpClient Http => _injectedHttp ?? _lazyHttp!.Value;

    public async ValueTask<LogStoreEndpointDescriptor?> TryResolveLiveEndpointAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_layout.LogStoreStatusPath))
        {
            return null;
        }

        try
        {
            var (desc, _) = await AtomicJsonStore.ReadWithHashAsync(
                _layout.LogStoreStatusPath,
                LogStoreJsonContext.Default.LogStoreEndpointDescriptor,
                ct).ConfigureAwait(false);

            if (desc is null || string.IsNullOrWhiteSpace(desc.HttpUrl))
            {
                return null;
            }

            if (desc.Pid > 0)
            {
                try
                {
                    using Process proc = Process.GetProcessById(desc.Pid);
                    if (proc.HasExited)
                    {
                        return null;
                    }
                }
                catch
                {
                    return null;
                }
            }

            return desc;
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask<LogQueryResponse> QueryAsync(LogQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        LogStoreEndpointDescriptor? endpoint = await TryResolveLiveEndpointAsync(ct).ConfigureAwait(false);
        if (endpoint is not null)
        {
            try
            {
                string qs = LogQueryUrlParser.ToQueryString(request);
                string url = $"{endpoint.HttpUrl.TrimEnd('/')}/v1/query{qs}";
                using var msg = new HttpRequestMessage(HttpMethod.Get, url);
                await AttachBearerIfRequiredAsync(msg, endpoint, ct).ConfigureAwait(false);

                using HttpResponseMessage resp = await Http.SendAsync(msg, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    LogQueryResponse? parsed = JsonSerializer.Deserialize(json, LogStoreJsonContext.Default.LogQueryResponse);
                    if (parsed is not null)
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
                // Fall back to direct disk reader if loopback HTTP endpoint raced with shutdown
            }
        }

        LogQueryResponse diskResp = KiteLogStoreReader.QueryDisk(_layout.LogStoreDirectory, request, ct);
        if (diskResp.Stats is not null && endpoint is not null)
        {
            diskResp.Stats.EndpointHttpUrl = endpoint.HttpUrl;
            diskResp.Stats.EndpointUnixSocket = endpoint.UnixSocketPath;
        }
        return diskResp;
    }

    public async ValueTask<LogStoreStats> GetStatsAsync(CancellationToken ct = default)
    {
        LogStoreEndpointDescriptor? endpoint = await TryResolveLiveEndpointAsync(ct).ConfigureAwait(false);
        if (endpoint is not null)
        {
            try
            {
                string url = $"{endpoint.HttpUrl.TrimEnd('/')}/v1/stats";
                using var msg = new HttpRequestMessage(HttpMethod.Get, url);
                await AttachBearerIfRequiredAsync(msg, endpoint, ct).ConfigureAwait(false);

                using HttpResponseMessage resp = await Http.SendAsync(msg, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    LogStoreStats? parsed = JsonSerializer.Deserialize(json, LogStoreJsonContext.Default.LogStoreStats);
                    if (parsed is not null)
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
            }
        }

        return KiteLogStoreReader.GetDiskStats(_layout.LogStoreDirectory);
    }

    public async Task StreamTailAsync(
        LogQueryRequest filter,
        int backlog,
        Func<LogRecordView, ValueTask> onRecord,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(onRecord);

        LogStoreEndpointDescriptor? endpoint = await TryResolveLiveEndpointAsync(ct).ConfigureAwait(false);
        if (endpoint is not null)
        {
            try
            {
                string qs = LogQueryUrlParser.ToQueryString(filter);
                string sep = string.IsNullOrEmpty(qs) ? "?" : "&";
                string url = $"{endpoint.HttpUrl.TrimEnd('/')}/v1/tail{qs}{sep}backlog={Math.Clamp(backlog, 0, 1000)}";

                using var tailClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                using var msg = new HttpRequestMessage(HttpMethod.Get, url);
                await AttachBearerIfRequiredAsync(msg, endpoint, ct).ConfigureAwait(false);

                using HttpResponseMessage resp = await tailClient.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(stream);
                    while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct).ConfigureAwait(false) is string line)
                    {
                        if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            string json = line["data:".Length..].Trim();
                            if (!string.IsNullOrEmpty(json))
                            {
                                LogRecordView? rec = JsonSerializer.Deserialize(json, LogStoreJsonContext.Default.LogRecordView);
                                if (rec is not null)
                                {
                                    await onRecord(rec).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Fall back to disk polling below if daemon restarted or stopped
            }
        }

        // Offline / disk-tail fallback using monotonic AfterSeq cursor
        var initialReq = new LogQueryRequest
        {
            App = filter.App,
            Pool = filter.Pool,
            Worker = filter.Worker,
            Stream = filter.Stream,
            MinLevel = filter.MinLevel,
            Query = filter.Query,
            TraceId = filter.TraceId,
            FromUtc = filter.FromUtc,
            Limit = Math.Max(1, backlog),
            Descending = true
        };

        LogQueryResponse initial = KiteLogStoreReader.QueryDisk(_layout.LogStoreDirectory, initialReq, ct);
        long cursorSeq = initial.NextAfterSeq;
        for (int i = initial.Records.Count - 1; i >= 0; i--)
        {
            await onRecord(initial.Records[i]).ConfigureAwait(false);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var pollReq = new LogQueryRequest
            {
                App = filter.App,
                Pool = filter.Pool,
                Worker = filter.Worker,
                Stream = filter.Stream,
                MinLevel = filter.MinLevel,
                Query = filter.Query,
                TraceId = filter.TraceId,
                AfterSeq = cursorSeq,
                Limit = 500,
                Descending = false
            };

            LogQueryResponse delta = KiteLogStoreReader.QueryDisk(_layout.LogStoreDirectory, pollReq, ct);
            for (int i = 0; i < delta.Records.Count; i++)
            {
                LogRecordView rec = delta.Records[i];
                if (rec.Seq > cursorSeq) cursorSeq = rec.Seq;
                await onRecord(rec).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask AttachBearerIfRequiredAsync(
        HttpRequestMessage msg,
        LogStoreEndpointDescriptor endpoint,
        CancellationToken ct)
    {
        if (!endpoint.RequiresAuth || !File.Exists(_layout.ServerConfigPath))
        {
            return;
        }

        try
        {
            var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(
                _layout.ServerConfigPath,
                KiteJsonContext.Default.ServerConfig,
                ct).ConfigureAwait(false);
            string? token = srv?.Observability.LogStore.BearerToken;
            if (!string.IsNullOrWhiteSpace(token))
            {
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_lazyHttp is { IsValueCreated: true })
        {
            _lazyHttp.Value.Dispose();
        }
    }
}
