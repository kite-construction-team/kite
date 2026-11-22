using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kite.Core.Logging;
using Kite.Core.Memory;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Kite.Server.LogStore;

/// <summary>
/// Loopback HTTP + Unix Domain Socket Log Store microservice running either embedded inside
/// <c>Kite.Server</c> or standalone via <c>kite logstore</c>.
/// Exposes:
/// - <c>POST /v1/ingest</c> (NDJSON / JSON batch / raw lines)
/// - <c>POST /v1/logs</c> (OTLP/HTTP JSON <c>ExportLogsServiceRequest</c>)
/// - <c>GET /v1/query</c> (indexed segmented search)
/// - <c>GET /v1/tail</c> (real-time SSE stream)
/// - <c>GET /v1/stats</c> (compression &amp; block index metrics)
/// - <c>POST /v1/flush</c> (flush buffered channel blocks to disk)
/// </summary>
public sealed class KiteLogStoreService : IAsyncDisposable
{
    private const int MaxIngestBodyBytes = 8 * 1024 * 1024;
    private readonly KiteHomeLayout _layout;
    private readonly KiteLogStoreEngine _engine;
    private readonly bool _ownsStatusFile;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private LogStoreConfig _config;
    private WebApplication? _app;
    private LogStoreEndpointDescriptor? _descriptor;
    private string? _boundUnixSocket;
    private bool _disposed;

    public KiteLogStoreService(
        KiteHomeLayout layout,
        LogStoreConfig? config = null,
        TimeProvider? timeProvider = null,
        bool writeStatusDescriptor = true)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _config = config ?? new LogStoreConfig();
        _ownsStatusFile = writeStatusDescriptor;
        _engine = new KiteLogStoreEngine(layout.LogStoreDirectory, _config, timeProvider);
    }

    public KiteLogStoreEngine Engine => _engine;
    public LogStoreEndpointDescriptor? EndpointDescriptor => _descriptor;
    public string? HttpUrl => _descriptor?.HttpUrl;
    public bool IsRunning => _app is not null;

    public async ValueTask StartAsync(CancellationToken ct = default, bool startHttpListener = true)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || !_config.Enabled)
            {
                return;
            }

            await _engine.StartAsync(ct).ConfigureAwait(false);

            if (!startHttpListener || _app is not null)
            {
                return;
            }

            await StartHttpListenerInternalAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask StartHttpListenerInternalAsync(CancellationToken ct)
    {
        _layout.EnsureDirectoriesCreated();
        Directory.CreateDirectory(_layout.LogStoreDirectory);
        Directory.CreateDirectory(_layout.LogStoreSegmentsDirectory);

        IPAddress listenIp = IPAddress.TryParse(_config.ListenHost, out IPAddress? parsedIp)
            ? parsedIp
            : IPAddress.Loopback;

        string? candidateSock = ResolveSafeUnixSocketPath();

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = MaxIngestBodyBytes;
            kestrel.Listen(listenIp, Math.Clamp(_config.HttpPort, 0, 65535));
            if (!string.IsNullOrEmpty(candidateSock))
            {
                try
                {
                    if (File.Exists(candidateSock))
                    {
                        File.Delete(candidateSock);
                    }
                    kestrel.ListenUnixSocket(candidateSock);
                    _boundUnixSocket = candidateSock;
                }
                catch
                {
                    _boundUnixSocket = null;
                }
            }
        });

        WebApplication app = builder.Build();
        app.Run(HandleHttpRequestAsync);
        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;

        string httpUrl = app.Urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            ?? $"http://{listenIp}:{_config.HttpPort}";

        _engine.EndpointHttpUrl = httpUrl.TrimEnd('/');
        _engine.EndpointUnixSocket = _boundUnixSocket;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        _descriptor = new LogStoreEndpointDescriptor
        {
            Pid = Environment.ProcessId,
            HttpUrl = _engine.EndpointHttpUrl,
            IngestUrl = $"{_engine.EndpointHttpUrl}/v1/ingest",
            OtlpLogsUrl = $"{_engine.EndpointHttpUrl}/v1/logs",
            QueryUrl = $"{_engine.EndpointHttpUrl}/v1/query",
            TailUrl = $"{_engine.EndpointHttpUrl}/v1/tail",
            UnixSocketPath = _boundUnixSocket,
            RequiresAuth = !string.IsNullOrWhiteSpace(_config.BearerToken),
            StartedAtUtc = now,
            UpdatedAtUtc = now
        };

        if (_ownsStatusFile)
        {
            await AtomicJsonStore.WriteAtomicAsync(
                _layout.LogStoreStatusPath,
                _descriptor,
                LogStoreJsonContext.Default.LogStoreEndpointDescriptor,
                ct).ConfigureAwait(false);
        }
    }

    public async ValueTask ReconcileConfigAsync(LogStoreConfig nextConfig, CancellationToken ct = default, bool allowHttpListener = true)
    {
        ArgumentNullException.ThrowIfNull(nextConfig);
        bool portChanged = nextConfig.HttpPort != _config.HttpPort ||
                           !string.Equals(nextConfig.ListenHost, _config.ListenHost, StringComparison.OrdinalIgnoreCase);

        _config = nextConfig;
        _engine.UpdateConfig(nextConfig);

        if (!nextConfig.Enabled && _app is not null)
        {
            await StopHttpHostAsync().ConfigureAwait(false);
        }
        else if (nextConfig.Enabled)
        {
            if (allowHttpListener && portChanged && _app is not null)
            {
                await StopHttpHostAsync().ConfigureAwait(false);
            }
            if (!_engine.IsStarted || (allowHttpListener && _app is null))
            {
                await StartAsync(ct, startHttpListener: allowHttpListener).ConfigureAwait(false);
            }
        }
    }

    private string? ResolveSafeUnixSocketPath()
    {
        string? configured = _config.UnixSocketPath;
        if (string.IsNullOrWhiteSpace(configured))
        {
            // Keep default Unix domain socket only when path fits sun_path limit comfortably (< 100 UTF-8 bytes)
            string defaultSock = Path.Combine(_layout.StateDirectory, "kite-logs.sock");
            return Encoding.UTF8.GetByteCount(defaultSock) <= 98 &&
                   (!OperatingSystem.IsWindows() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17063))
                ? defaultSock
                : null;
        }

        return Encoding.UTF8.GetByteCount(configured) <= 98 ? configured : null;
    }

    private async Task HandleHttpRequestAsync(HttpContext ctx)
    {
        if (!IsAuthorized(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.Headers.WWWAuthenticate = "Bearer realm=\"Kite Log Store\"";
            await ctx.Response.WriteAsync("Unauthorized", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        string path = ctx.Request.Path.Value ?? "/";

        if (HttpMethods.IsPost(ctx.Request.Method) && path.Equals("/v1/ingest", StringComparison.OrdinalIgnoreCase))
        {
            await HandleIngestAsync(ctx).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsPost(ctx.Request.Method) && path.Equals("/v1/logs", StringComparison.OrdinalIgnoreCase))
        {
            await HandleOtlpLogsAsync(ctx).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method) && path.Equals("/v1/query", StringComparison.OrdinalIgnoreCase))
        {
            await HandleQueryAsync(ctx).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method) && path.Equals("/v1/tail", StringComparison.OrdinalIgnoreCase))
        {
            await HandleTailSseAsync(ctx).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method) && path.Equals("/v1/stats", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            LogStoreStats stats = _engine.GetStats();
            await ctx.Response.WriteAsync(
                JsonSerializer.Serialize(stats, LogStoreJsonContext.Default.LogStoreStats),
                ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsPost(ctx.Request.Method) && path.Equals("/v1/flush", StringComparison.OrdinalIgnoreCase))
        {
            await _engine.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private async Task HandleIngestAsync(HttpContext ctx)
    {
        string defaultApp = FirstNonEmpty(ctx.Request.Query["app"], ctx.Request.Headers["X-Kite-App"], "app");
        string defaultPool = FirstNonEmpty(ctx.Request.Query["pool"], ctx.Request.Headers["X-Kite-Pool"], "default-pool");
        string defaultWorker = FirstNonEmpty(ctx.Request.Query["worker"], ctx.Request.Headers["X-Kite-Worker"], "http");
        int defaultPid = int.TryParse(ctx.Request.Query["pid"], out int p) ? p : 0;

        byte[] payload = await ReadBoundedBodyAsync(ctx.Request.Body, ctx.RequestAborted).ConfigureAwait(false);
        List<LogIngestItem> items = LogLineParser.ParseIngestBatch(
            payload,
            defaultApp,
            defaultPool,
            defaultWorker,
            defaultPid,
            DateTimeOffset.UtcNow.UtcTicks);

        int accepted = _engine.IngestBatch(items);
        int dropped = items.Count - accepted;

        ctx.Response.ContentType = "application/json; charset=utf-8";
        var ack = new LogIngestAck { Accepted = accepted, Dropped = dropped };
        await ctx.Response.WriteAsync(
            JsonSerializer.Serialize(ack, LogStoreJsonContext.Default.LogIngestAck),
            ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleOtlpLogsAsync(HttpContext ctx)
    {
        string defaultApp = FirstNonEmpty(ctx.Request.Query["app"], ctx.Request.Headers["X-Kite-App"], "otlp-app");
        string defaultPool = FirstNonEmpty(ctx.Request.Query["pool"], ctx.Request.Headers["X-Kite-Pool"], "default-pool");

        byte[] payload = await ReadBoundedBodyAsync(ctx.Request.Body, ctx.RequestAborted).ConfigureAwait(false);
        List<LogIngestItem> items = LogLineParser.ParseOtlpLogsJson(payload, defaultApp, defaultPool, DateTimeOffset.UtcNow.UtcTicks);
        _engine.IngestBatch(items);

        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync("{}", ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleQueryAsync(HttpContext ctx)
    {
        string rawQuery = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value![1..] : string.Empty;
        LogQueryRequest req = LogQueryUrlParser.ParseQueryString(rawQuery, DateTimeOffset.UtcNow);
        LogQueryResponse response = await _engine.QueryAsync(req, ctx.RequestAborted).ConfigureAwait(false);

        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync(
            JsonSerializer.Serialize(response, LogStoreJsonContext.Default.LogQueryResponse),
            ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleTailSseAsync(HttpContext ctx)
    {
        string rawQuery = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value![1..] : string.Empty;
        LogQueryRequest filter = LogQueryUrlParser.ParseQueryString(rawQuery, DateTimeOffset.UtcNow);
        int backlog = int.TryParse(ctx.Request.Query["backlog"], out int b) ? Math.Clamp(b, 0, 1000) : 25;

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers.Connection = "keep-alive";

        // Subscribe BEFORE reading backlog so nothing slips between initial snapshot and live stream
        filter.Limit = backlog;
        filter.Descending = true;
        (long subId, ChannelReader<LogRecordView> reader) = _engine.SubscribeTail(new LogQueryRequest
        {
            App = filter.App,
            Pool = filter.Pool,
            Worker = filter.Worker,
            Stream = filter.Stream,
            MinLevel = filter.MinLevel,
            Query = filter.Query,
            TraceId = filter.TraceId
        });

        try
        {
            long sentUpToSeq = 0;
            if (backlog > 0)
            {
                LogQueryResponse initial = await _engine.QueryAsync(filter, ctx.RequestAborted).ConfigureAwait(false);
                // Emit backlog oldest -> newest
                for (int i = initial.Records.Count - 1; i >= 0; i--)
                {
                    LogRecordView rec = initial.Records[i];
                    if (rec.Seq > sentUpToSeq) sentUpToSeq = rec.Seq;
                    await WriteSseEventAsync(ctx.Response, rec, ctx.RequestAborted).ConfigureAwait(false);
                }
            }

            await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);

            using var keepAliveTimer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                while (reader.TryRead(out LogRecordView? liveRec))
                {
                    if (liveRec.Seq <= sentUpToSeq) continue;
                    sentUpToSeq = liveRec.Seq;
                    await WriteSseEventAsync(ctx.Response, liveRec, ctx.RequestAborted).ConfigureAwait(false);
                }

                await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);

                Task<bool> waitRead = reader.WaitToReadAsync(ctx.RequestAborted).AsTask();
                Task<bool> waitKeepAlive = keepAliveTimer.WaitForNextTickAsync(ctx.RequestAborted).AsTask();
                Task finished = await Task.WhenAny(waitRead, waitKeepAlive).ConfigureAwait(false);

                if (finished == waitKeepAlive && !waitRead.IsCompleted)
                {
                    await ctx.Response.WriteAsync(":keepalive\n\n", ctx.RequestAborted).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _engine.UnsubscribeTail(subId);
        }
    }

    private static async ValueTask WriteSseEventAsync(HttpResponse response, LogRecordView rec, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(rec, LogStoreJsonContext.Default.LogRecordView);
        await response.WriteAsync($"id: {rec.Seq}\nevent: log\ndata: {json}\n\n", ct).ConfigureAwait(false);
    }

    private bool IsAuthorized(HttpRequest request)
    {
        string? token = _config.BearerToken;
        if (string.IsNullOrWhiteSpace(token))
        {
            return true;
        }

        string auth = request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[] a = Encoding.UTF8.GetBytes(auth["Bearer ".Length..].Trim());
        byte[] b = Encoding.UTF8.GetBytes(token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async ValueTask<byte[]> ReadBoundedBodyAsync(Stream body, CancellationToken ct)
    {
        using var seg = new SegmentedBufferStream(16 * 1024);
        byte[] rent = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int total = 0;
            int read;
            while ((read = await body.ReadAsync(rent, ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxIngestBodyBytes)
                {
                    throw new InvalidOperationException("Log ingest payload exceeds maximum limit.");
                }
                seg.Write(rent.AsSpan(0, read));
            }
            var result = new byte[seg.Length];
            seg.Position = 0;
            int pos = 0;
            while (pos < result.Length)
            {
                int r = seg.Read(result, pos, result.Length - pos);
                if (r == 0) break;
                pos += r;
            }
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rent);
        }
    }

    private static string FirstNonEmpty(string? a, string? b, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(a)) return a.Trim();
        if (!string.IsNullOrWhiteSpace(b)) return b.Trim();
        return fallback;
    }

    private async ValueTask StopHttpHostAsync()
    {
        if (_app is not null)
        {
            try { await _app.StopAsync().ConfigureAwait(false); } catch { }
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }

        if (!string.IsNullOrEmpty(_boundUnixSocket) && File.Exists(_boundUnixSocket))
        {
            try { File.Delete(_boundUnixSocket); } catch { }
        }
        _boundUnixSocket = null;
        _descriptor = null;

        if (_ownsStatusFile && File.Exists(_layout.LogStoreStatusPath))
        {
            try { File.Delete(_layout.LogStoreStatusPath); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        await StopHttpHostAsync().ConfigureAwait(false);
        await _engine.DisposeAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
