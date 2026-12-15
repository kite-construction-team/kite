using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Kite.Grid;

public sealed record KiteGridCoordinatorOptions(
    int Port = 8480,
    string ListenHost = "127.0.0.1",
    string? JoinToken = null,
    string? StorageDirectory = null,
    int JobTimeoutMs = 5_000,
    int MaxModuleSizeBytes = 16 * 1024 * 1024,
    IReadOnlyCollection<string>? PinnedNodePublicKeys = null);

/// <summary>
/// Self-hostable Kite Grid Coordinator:
/// <list type="bullet">
/// <item><description>Accepts outbound WebSocket connections from opt-in Kite contributor nodes (<c>/__kite/grid/ws</c>).</description></item>
/// <item><description>Hosts content-addressed <c>.wasm</c> HTTP edge workers (<c>/__kite/grid/modules</c>).</description></item>
/// <item><description>Dispatches public HTTP requests (<c>/{slug}/...</c>) to healthy contributor nodes and returns sandboxed responses.</description></item>
/// </list>
/// </summary>
public sealed class KiteGridCoordinator : IAsyncDisposable
{
    private readonly KiteGridCoordinatorOptions _options;
    private readonly ConcurrentDictionary<string, ConnectedNode> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, StoredModule> _modulesBySha = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _slugToSha = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<GridWireMessage>> _pendingJobs = new(StringComparer.Ordinal);
    private WebApplication? _app;
    private long _totalDispatchedJobs;
    private long _totalFailedJobs;

    private sealed class StoredModule(GridModuleInfo info, byte[] bytes)
    {
        public GridModuleInfo Info { get; } = info;
        public byte[] Bytes { get; } = bytes;
    }

    private sealed class ConnectedNode(string nodeId, WebSocket socket, GridHybridSession session)
    {
        public string NodeId { get; } = nodeId;
        public WebSocket Socket { get; } = socket;
        public GridHybridSession Session { get; } = session;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public GridNodeInfo Info { get; } = new() { NodeId = nodeId, CryptoSuite = session.CryptoSuite };
        public HashSet<string> CachedModules { get; } = new(StringComparer.OrdinalIgnoreCase);
        public object Sync { get; } = new();
    }

    public KiteGridCoordinator(KiteGridCoordinatorOptions? options = null)
    {
        _options = options ?? new KiteGridCoordinatorOptions();
    }

    public int ListeningPort { get; private set; }
    public string ListeningUrl { get; private set; } = string.Empty;
    public string WebSocketUrl => string.IsNullOrEmpty(ListeningUrl)
        ? string.Empty
        : ListeningUrl.Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase) + "/__kite/grid/ws";

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(_options.StorageDirectory))
        {
            Directory.CreateDirectory(_options.StorageDirectory);
            await LoadPersistedModulesAsync(ct).ConfigureAwait(false);
        }

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
            int port = _options.Port >= 0 ? _options.Port : 0;
            if (string.IsNullOrWhiteSpace(_options.ListenHost) || _options.ListenHost == "*" || _options.ListenHost == "0.0.0.0")
            {
                kestrel.ListenAnyIP(port);
            }
            else if (IPAddress.TryParse(_options.ListenHost, out IPAddress? ip))
            {
                kestrel.Listen(ip, port);
            }
            else
            {
                kestrel.Listen(IPAddress.Loopback, port);
            }
        });

        WebApplication app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.Run(HandleHttpRequestAsync);

        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;

        string? addr = app.Urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                       ?? app.Urls.FirstOrDefault();
        if (addr is not null && Uri.TryCreate(addr, UriKind.Absolute, out Uri? uri))
        {
            ListeningPort = uri.Port;
            ListeningUrl = addr.TrimEnd('/');
        }
    }

    public GridCoordinatorStatus GetStatus()
    {
        var nodes = new List<GridNodeInfo>();
        int available = 0;
        foreach (ConnectedNode conn in _nodes.Values)
        {
            lock (conn.Sync)
            {
                if (!conn.Info.PausedForLocalLoad && conn.Info.ActiveJobs < conn.Info.MaxConcurrentJobs)
                {
                    available++;
                }

                nodes.Add(new GridNodeInfo
                {
                    NodeId = conn.Info.NodeId,
                    Region = conn.Info.Region,
                    CryptoSuite = conn.Info.CryptoSuite,
                    MaxConcurrentJobs = conn.Info.MaxConcurrentJobs,
                    ActiveJobs = conn.Info.ActiveJobs,
                    TotalJobsServed = conn.Info.TotalJobsServed,
                    TotalJobsFailed = conn.Info.TotalJobsFailed,
                    PausedForLocalLoad = conn.Info.PausedForLocalLoad,
                    LocalServerRps = conn.Info.LocalServerRps,
                    CachedModules = conn.CachedModules.ToList(),
                    ConnectedAtUtc = conn.Info.ConnectedAtUtc,
                    LastHeartbeatUtc = conn.Info.LastHeartbeatUtc
                });
            }
        }

        var modules = _slugToSha
            .Select(kvp => _modulesBySha.TryGetValue(kvp.Value, out StoredModule? m) ? m.Info : null)
            .Where(static m => m is not null)
            .Select(static m => m!)
            .OrderBy(static m => m.Slug, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new GridCoordinatorStatus
        {
            ListenUrl = ListeningUrl,
            ConnectedNodes = nodes.Count,
            AvailableNodes = available,
            DeployedModules = modules.Count,
            TotalDispatchedJobs = Interlocked.Read(ref _totalDispatchedJobs),
            TotalFailedJobs = Interlocked.Read(ref _totalFailedJobs),
            Nodes = nodes,
            Modules = modules
        };
    }

    private async Task HandleHttpRequestAsync(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? "/";

        if (path.Equals("/__kite/grid/ws", StringComparison.OrdinalIgnoreCase))
        {
            await HandleNodeWebSocketAsync(ctx).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/__kite/grid/status", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(ctx.Response.Body, GetStatus(), GridJsonContext.Default.GridCoordinatorStatus, ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/__kite/grid/nodes", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAuthorizedRequest(ctx))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(ctx.Response.Body, GetStatus().Nodes, GridJsonContext.Default.ListGridNodeInfo, ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/__kite/grid/modules", StringComparison.OrdinalIgnoreCase))
        {
            if (HttpMethods.IsPost(ctx.Request.Method))
            {
                await HandleUploadModuleAsync(ctx).ConfigureAwait(false);
                return;
            }

            ctx.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(ctx.Response.Body, GetStatus().Modules, GridJsonContext.Default.ListGridModuleInfo, ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/__kite/grid/modules/", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAuthorizedRequest(ctx))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            string sha = path["/__kite/grid/modules/".Length..].Trim('/');
            if (!_modulesBySha.TryGetValue(sha, out StoredModule? mod))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            ctx.Response.ContentType = "application/wasm";
            ctx.Response.Headers["X-Kite-Grid-Sha256"] = mod.Info.Sha256;
            if (!string.IsNullOrEmpty(mod.Info.SignatureBase64))
            {
                ctx.Response.Headers["X-Kite-Grid-Signature"] = mod.Info.SignatureBase64;
            }
            if (!string.IsNullOrEmpty(mod.Info.PublicKeyBase64))
            {
                ctx.Response.Headers["X-Kite-Grid-PublicKey"] = mod.Info.PublicKeyBase64;
            }
            ctx.Response.ContentLength = mod.Bytes.Length;
            await ctx.Response.Body.WriteAsync(mod.Bytes, ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/__kite/grid/map/", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsPost(ctx.Request.Method))
        {
            string mapSlug = path["/__kite/grid/map/".Length..].Trim('/').ToLowerInvariant();
            await HandleMapBatchAsync(ctx, mapSlug).ConfigureAwait(false);
            return;
        }

        if (path == "/" || path.Equals("/__kite/grid", StringComparison.OrdinalIgnoreCase))
        {
            await WriteStatusDashboardHtmlAsync(ctx).ConfigureAwait(false);
            return;
        }

        // Public Wasm HTTP edge worker ingress: /{slug} or /{slug}/{*subpath}
        await HandleWorkerIngressAsync(ctx, path).ConfigureAwait(false);
    }

    private async Task HandleUploadModuleAsync(HttpContext ctx)
    {
        if (!IsAuthorizedRequest(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsync("Unauthorized: invalid or missing X-Kite-Grid-Token.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        string slug = (ctx.Request.Query["name"].FirstOrDefault() ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(slug) || slug.Contains('/'))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("Query parameter 'name' (worker route slug) is required.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted).ConfigureAwait(false);
        byte[] bytes = ms.ToArray();
        if (bytes.Length < 8 || bytes.Length > _options.MaxModuleSizeBytes)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync($"Invalid module size ({bytes.Length} bytes).", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Verify Wasm binary magic bytes: 0x00 0x61 0x73 0x6D ("\0asm")
        if (bytes[0] != 0x00 || bytes[1] != 0x61 || bytes[2] != 0x73 || bytes[3] != 0x6D)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("Payload is not a valid WebAssembly binary (missing \\0asm magic header).", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        string sha = GridCrypto.ComputeSha256Hex(bytes);
        string? sig = ctx.Request.Query["signature"].FirstOrDefault() ?? ctx.Request.Headers["X-Kite-Grid-Signature"].FirstOrDefault();
        string? pub = ctx.Request.Query["publicKey"].FirstOrDefault() ?? ctx.Request.Headers["X-Kite-Grid-PublicKey"].FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(sig) && !GridCrypto.VerifyModuleSignature(bytes, sig, pub))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync($"Provided {GridCrypto.SigningAlgorithmSuite} hybrid module signature did not verify against payload.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var info = new GridModuleInfo
        {
            Slug = slug,
            Sha256 = sha,
            SizeBytes = bytes.Length,
            SignatureBase64 = string.IsNullOrWhiteSpace(sig) ? null : sig.Trim(),
            PublicKeyBase64 = string.IsNullOrWhiteSpace(pub) ? null : pub.Trim(),
            SignatureSuite = string.IsNullOrWhiteSpace(sig) ? null : GridCrypto.SigningAlgorithmSuite,
            UploadedAtUtc = DateTimeOffset.UtcNow
        };

        _modulesBySha[sha] = new StoredModule(info, bytes);
        _slugToSha[slug] = sha;

        if (!string.IsNullOrWhiteSpace(_options.StorageDirectory))
        {
            string wasmPath = Path.Combine(_options.StorageDirectory, $"{sha}.wasm");
            string metaPath = Path.Combine(_options.StorageDirectory, $"{slug}.module.json");
            await File.WriteAllBytesAsync(wasmPath, bytes, ctx.RequestAborted).ConfigureAwait(false);
            await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(info, GridJsonContext.Default.GridModuleInfo), ctx.RequestAborted).ConfigureAwait(false);
        }

        ctx.Response.StatusCode = StatusCodes.Status201Created;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, info, GridJsonContext.Default.GridModuleInfo, ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleNodeWebSocketAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("WebSocket connection required.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (!IsAuthorizedRequest(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        ConnectedNode? registered = null;
        try
        {
            while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
            {
                GridWireMessage? msg = await ReceiveWireMessageAsync(ws, ctx.RequestAborted).ConfigureAwait(false);
                if (msg is null)
                {
                    break;
                }

                if (registered is not null)
                {
                    // All post-handshake frames must be sealed under the negotiated P-384 + ML-KEM-1024 + AES-256-GCM session.
                    try
                    {
                        msg = registered.Session.UnsealMessage(msg);
                    }
                    catch (CryptographicException ex)
                    {
                        await SendWireMessageAsync(ws, new GridWireMessage { Type = "error", Error = ex.Message }, ctx.RequestAborted).ConfigureAwait(false);
                        await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Invalid PQC session frame", ctx.RequestAborted).ConfigureAwait(false);
                        return;
                    }
                }

                switch (msg.Type)
                {
                    case "hello":
                    {
                        if (!string.IsNullOrWhiteSpace(_options.JoinToken) &&
                            !FixedTimeEquals(msg.JoinToken, _options.JoinToken))
                        {
                            await SendWireMessageAsync(ws, new GridWireMessage { Type = "error", Error = "Invalid join token." }, ctx.RequestAborted).ConfigureAwait(false);
                            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Unauthorized", ctx.RequestAborted).ConfigureAwait(false);
                            return;
                        }

                        string nodeId = string.IsNullOrWhiteSpace(msg.NodeId)
                            ? $"node-{Guid.NewGuid():N}"[..13]
                            : msg.NodeId.Trim();

                        if (_options.PinnedNodePublicKeys is { Count: > 0 } &&
                            !GridCrypto.VerifyNodeIdentity(
                                nodeId,
                                msg.KemNonceBase64,
                                msg.NodeIdentitySignatureBase64,
                                msg.NodeIdentityPublicKeyBase64,
                                _options.PinnedNodePublicKeys))
                        {
                            await SendWireMessageAsync(ws, new GridWireMessage { Type = "error", Error = "Contributor node PQC identity signature failed pinned allowlist verification." }, ctx.RequestAborted).ConfigureAwait(false);
                            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Untrusted node identity", ctx.RequestAborted).ConfigureAwait(false);
                            return;
                        }

                        GridWireMessage helloAck;
                        GridHybridSession session;
                        try
                        {
                            (helloAck, session) = GridCrypto.AcceptServerHandshake(nodeId, msg);
                        }
                        catch (Exception ex)
                        {
                            await SendWireMessageAsync(ws, new GridWireMessage { Type = "error", Error = ex.Message }, ctx.RequestAborted).ConfigureAwait(false);
                            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Post-quantum handshake failed", ctx.RequestAborted).ConfigureAwait(false);
                            return;
                        }

                        registered = new ConnectedNode(nodeId, ws, session);
                        lock (registered.Sync)
                        {
                            registered.Info.Region = string.IsNullOrWhiteSpace(msg.Region) ? "default" : msg.Region.Trim();
                            registered.Info.CryptoSuite = session.CryptoSuite;
                            registered.Info.MaxConcurrentJobs = Math.Clamp(msg.MaxConcurrentJobs, 1, 128);
                            registered.Info.PausedForLocalLoad = msg.PausedForLocalLoad;
                            registered.Info.LocalServerRps = msg.LocalServerRps;
                            registered.Info.ConnectedAtUtc = DateTimeOffset.UtcNow;
                            registered.Info.LastHeartbeatUtc = DateTimeOffset.UtcNow;
                            if (msg.CachedModules is not null)
                            {
                                foreach (string hash in msg.CachedModules)
                                {
                                    registered.CachedModules.Add(hash);
                                }
                            }
                        }

                        _nodes[nodeId] = registered;
                        // hello_ack itself completes the ECDH P-384 + ML-KEM-1024 handshake before sealed frames begin
                        await registered.SendLock.WaitAsync(ctx.RequestAborted).ConfigureAwait(false);
                        try
                        {
                            await SendWireMessageAsync(ws, helloAck, ctx.RequestAborted).ConfigureAwait(false);
                        }
                        finally
                        {
                            registered.SendLock.Release();
                        }
                        break;
                    }

                    case "heartbeat":
                    {
                        if (registered is not null)
                        {
                            lock (registered.Sync)
                            {
                                registered.Info.ActiveJobs = msg.ActiveJobs;
                                registered.Info.TotalJobsServed = msg.TotalJobsServed;
                                registered.Info.TotalJobsFailed = msg.TotalJobsFailed;
                                registered.Info.PausedForLocalLoad = msg.PausedForLocalLoad;
                                registered.Info.LocalServerRps = msg.LocalServerRps;
                                registered.Info.LastHeartbeatUtc = DateTimeOffset.UtcNow;
                                if (msg.CachedModules is not null)
                                {
                                    registered.CachedModules.Clear();
                                    foreach (string hash in msg.CachedModules)
                                    {
                                        registered.CachedModules.Add(hash);
                                    }
                                }
                            }
                        }
                        break;
                    }

                    case "job_result":
                    {
                        if (registered is not null && !string.IsNullOrWhiteSpace(msg.ModuleSha256) && string.IsNullOrEmpty(msg.Error))
                        {
                            lock (registered.Sync)
                            {
                                registered.CachedModules.Add(msg.ModuleSha256);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(msg.JobId) &&
                            _pendingJobs.TryRemove(msg.JobId, out TaskCompletionSource<GridWireMessage>? tcs))
                        {
                            tcs.TrySetResult(msg);
                        }
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            if (registered is not null)
            {
                _nodes.TryRemove(new KeyValuePair<string, ConnectedNode>(registered.NodeId, registered));
                registered.Session.Dispose();
                registered.SendLock.Dispose();
            }
        }
    }

    private async Task HandleWorkerIngressAsync(HttpContext ctx, string path)
    {
        string trimmed = path.TrimStart('/');
        int slashIdx = trimmed.IndexOf('/');
        string slug = (slashIdx >= 0 ? trimmed[..slashIdx] : trimmed).ToLowerInvariant();
        string subPath = slashIdx >= 0 ? trimmed[slashIdx..] : "/";

        if (!_slugToSha.TryGetValue(slug, out string? sha) || !_modulesBySha.TryGetValue(sha, out StoredModule? mod))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync($"No Kite Grid Wasm worker deployed at '/{slug}'.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        string? preferredRegion = ctx.Request.Headers["X-Kite-Grid-Region"].FirstOrDefault();
        ConnectedNode? chosen = SelectBestNode(sha, preferredRegion);
        if (chosen is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("No available Kite Grid contributor nodes are currently connected.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in ctx.Request.Headers)
        {
            if (!h.Key.Equals("X-Kite-Grid-Token", StringComparison.OrdinalIgnoreCase))
            {
                headers[h.Key] = h.Value.ToString();
            }
        }

        string? bodyB64 = null;
        if (ctx.Request.ContentLength is > 0 || ctx.Request.Body.CanRead)
        {
            using var bodyMs = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(bodyMs, ctx.RequestAborted).ConfigureAwait(false);
            if (bodyMs.Length > 0)
            {
                bodyB64 = Convert.ToBase64String(bodyMs.ToArray());
            }
        }

        string jobId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<GridWireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingJobs[jobId] = tcs;

        Interlocked.Increment(ref _totalDispatchedJobs);
        lock (chosen.Sync)
        {
            chosen.Info.ActiveJobs++;
        }

        try
        {
            var jobMsg = new GridWireMessage
            {
                Type = "job",
                JobId = jobId,
                ModuleSlug = slug,
                ModuleSha256 = mod.Info.Sha256,
                SignatureBase64 = mod.Info.SignatureBase64,
                PublicKeyBase64 = mod.Info.PublicKeyBase64,
                Request = new GridHttpRequest
                {
                    Method = ctx.Request.Method,
                    Path = subPath,
                    Query = ctx.Request.QueryString.Value ?? "",
                    Headers = headers,
                    BodyBase64 = bodyB64
                }
            };

            await SendWireMessageAsync(chosen, jobMsg, ctx.RequestAborted).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(_options.JobTimeoutMs, 250, 600_000)));
            GridWireMessage result = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(result.Error) && result.Response is null)
            {
                Interlocked.Increment(ref _totalFailedJobs);
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync($"Grid worker error: {result.Error}", ctx.RequestAborted).ConfigureAwait(false);
                return;
            }

            GridHttpResponse workerResp = result.Response ?? new GridHttpResponse { Status = 200 };
            ctx.Response.StatusCode = Math.Clamp(workerResp.Status, 100, 599);
            foreach (var kv in workerResp.Headers)
            {
                if (!kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                    !kv.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.Headers[kv.Key] = kv.Value;
                }
            }

            ctx.Response.Headers["X-Kite-Grid-Node"] = chosen.NodeId;
            ctx.Response.Headers["X-Kite-Grid-Region"] = chosen.Info.Region;
            ctx.Response.Headers["X-Kite-Grid-Crypto"] = chosen.Session.CryptoSuite;
            ctx.Response.Headers["X-Kite-Grid-Duration-Ms"] = result.DurationMs.ToString("F2");
            ctx.Response.Headers["X-Kite-Grid-Fuel"] = result.FuelConsumed.ToString();

            byte[] respBody = workerResp.GetBodyBytes();
            ctx.Response.ContentLength = respBody.Length;
            if (respBody.Length > 0)
            {
                await ctx.Response.Body.WriteAsync(respBody, ctx.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _totalFailedJobs);
            ctx.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            await ctx.Response.WriteAsync("Grid job timed out waiting for contributor node.", CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _pendingJobs.TryRemove(jobId, out _);
            lock (chosen.Sync)
            {
                chosen.Info.ActiveJobs = Math.Max(0, chosen.Info.ActiveJobs - 1);
            }
        }
    }

    private async Task HandleMapBatchAsync(HttpContext ctx, string slug)
    {
        if (!IsAuthorizedRequest(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!_slugToSha.TryGetValue(slug, out string? sha) || !_modulesBySha.TryGetValue(sha, out StoredModule? mod))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsync($"No Kite Grid Wasm worker deployed at '/{slug}'.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        GridMapRequest? batchReq;
        try
        {
            batchReq = await JsonSerializer.DeserializeAsync(ctx.Request.Body, GridJsonContext.Default.GridMapRequest, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("Invalid GridMapRequest JSON payload.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (batchReq is null || batchReq.Items.Count == 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("GridMapRequest must contain at least one item.", ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        long batchStart = System.Diagnostics.Stopwatch.GetTimestamp();
        int maxParallel = Math.Clamp(batchReq.MaxParallelism, 1, 64);
        using var gate = new SemaphoreSlim(maxParallel, maxParallel);
        var results = new GridMapItemResult[batchReq.Items.Count];
        int rrCursor = 0;

        Task[] tasks = new Task[batchReq.Items.Count];
        for (int i = 0; i < batchReq.Items.Count; i++)
        {
            int idx = i;
            GridHttpRequest itemReq = batchReq.Items[idx];
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync(ctx.RequestAborted).ConfigureAwait(false);
                try
                {
                    int rr = Interlocked.Increment(ref rrCursor);
                    ConnectedNode? chosen = SelectBestNode(sha, batchReq.PreferredRegion, rr);
                    if (chosen is null)
                    {
                        results[idx] = new GridMapItemResult
                        {
                            Index = idx,
                            Error = "No available contributor nodes."
                        };
                        return;
                    }

                    string jobId = Guid.NewGuid().ToString("N");
                    var tcs = new TaskCompletionSource<GridWireMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingJobs[jobId] = tcs;
                    Interlocked.Increment(ref _totalDispatchedJobs);
                    lock (chosen.Sync) { chosen.Info.ActiveJobs++; }

                    try
                    {
                        await SendWireMessageAsync(chosen, new GridWireMessage
                        {
                            Type = "job",
                            JobId = jobId,
                            ModuleSlug = slug,
                            ModuleSha256 = mod.Info.Sha256,
                            SignatureBase64 = mod.Info.SignatureBase64,
                            PublicKeyBase64 = mod.Info.PublicKeyBase64,
                            Request = itemReq
                        }, ctx.RequestAborted).ConfigureAwait(false);

                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(_options.JobTimeoutMs, 250, 600_000)));
                        GridWireMessage res = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);

                        results[idx] = new GridMapItemResult
                        {
                            Index = idx,
                            NodeId = chosen.NodeId,
                            Region = chosen.Info.Region,
                            Response = res.Response,
                            FuelConsumed = res.FuelConsumed,
                            DurationMs = res.DurationMs,
                            Error = res.Error
                        };
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _totalFailedJobs);
                        results[idx] = new GridMapItemResult
                        {
                            Index = idx,
                            NodeId = chosen.NodeId,
                            Region = chosen.Info.Region,
                            Error = ex.Message
                        };
                    }
                    finally
                    {
                        _pendingJobs.TryRemove(jobId, out _);
                        lock (chosen.Sync) { chosen.Info.ActiveJobs = Math.Max(0, chosen.Info.ActiveJobs - 1); }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }, ctx.RequestAborted);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        ulong totalFuel = 0;
        int ok = 0;
        int fail = 0;
        foreach (GridMapItemResult r in results)
        {
            totalFuel += r.FuelConsumed;
            if (r.Succeeded) ok++;
            else fail++;
        }

        var mapResp = new GridMapResponse
        {
            Slug = slug,
            TotalItems = results.Length,
            SucceededCount = ok,
            FailedCount = fail,
            TotalFuelConsumed = totalFuel,
            TotalDurationMs = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(batchStart).TotalMilliseconds, 3),
            Results = [.. results]
        };

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, mapResp, GridJsonContext.Default.GridMapResponse, ctx.RequestAborted).ConfigureAwait(false);
    }

    private ConnectedNode? SelectBestNode(string moduleSha256, string? preferredRegion, int roundRobinSeed = 0)
    {
        List<ConnectedNode> candidates = [];
        int bestScore = int.MaxValue;

        foreach (ConnectedNode node in _nodes.Values)
        {
            if (node.Socket.State != WebSocketState.Open)
            {
                continue;
            }

            lock (node.Sync)
            {
                if (node.Info.PausedForLocalLoad || node.Info.ActiveJobs >= node.Info.MaxConcurrentJobs)
                {
                    continue;
                }

                // Lower score wins: prefer matching region (-1000), cached module (-500), and lowest active load
                int score = node.Info.ActiveJobs * 100;
                if (!string.IsNullOrWhiteSpace(preferredRegion) &&
                    string.Equals(node.Info.Region, preferredRegion, StringComparison.OrdinalIgnoreCase))
                {
                    score -= 1000;
                }
                if (node.CachedModules.Contains(moduleSha256))
                {
                    score -= 500;
                }

                if (score < bestScore)
                {
                    bestScore = score;
                    candidates.Clear();
                    candidates.Add(node);
                }
                else if (score == bestScore)
                {
                    candidates.Add(node);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }
        return candidates[Math.Abs(roundRobinSeed) % candidates.Count];
    }

    private async Task WriteStatusDashboardHtmlAsync(HttpContext ctx)
    {
        GridCoordinatorStatus status = GetStatus();
        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <title>Kite Grid Coordinator</title>
              <style>
                body { font-family: system-ui, -apple-system, sans-serif; background: #090d16; color: #e2e8f0; margin: 0; padding: 2rem; }
                .wrap { max-width: 960px; margin: 0 auto; }
                h1 { color: #38bdf8; margin-bottom: 0.25rem; }
                .sub { color: #94a3b8; margin-bottom: 1.5rem; }
                .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 1rem; margin-bottom: 1.5rem; }
                .card { background: #111827; border: 1px solid #1f2937; border-radius: 10px; padding: 1rem; }
                .val { font-size: 1.75rem; font-weight: 700; color: #34d399; }
                .lbl { font-size: 0.8rem; color: #94a3b8; text-transform: uppercase; letter-spacing: 0.05em; }
                table { width: 100%; border-collapse: collapse; background: #111827; border: 1px solid #1f2937; border-radius: 10px; overflow: hidden; margin-bottom: 1.5rem; }
                th, td { text-align: left; padding: 0.65rem 0.9rem; border-bottom: 1px solid #1f2937; font-size: 0.9rem; }
                th { color: #38bdf8; background: #0f172a; }
                code { background: #0f172a; color: #34d399; padding: 0.2rem 0.45rem; border-radius: 5px; }
              </style>
            </head>
            <body>
              <div class="wrap">
                <h1>Kite Grid Coordinator</h1>
                <div class="sub">Sandboxed Wasm HTTP Edge Compute • Transport: {{WebUtility.HtmlEncode(status.TransportCryptoSuite)}} • Signing: {{WebUtility.HtmlEncode(status.ModuleSigningSuite)}}</div>
                <div class="grid">
                  <div class="card"><div class="lbl">Connected Nodes</div><div class="val">{{status.ConnectedNodes}}</div></div>
                  <div class="card"><div class="lbl">Available Nodes</div><div class="val">{{status.AvailableNodes}}</div></div>
                  <div class="card"><div class="lbl">Deployed Workers</div><div class="val">{{status.DeployedModules}}</div></div>
                  <div class="card"><div class="lbl">Jobs Dispatched</div><div class="val">{{status.TotalDispatchedJobs}}</div></div>
                </div>
                <div class="card" style="margin-bottom:1.5rem;">
                  <div class="lbl" style="margin-bottom:0.5rem;">Join as an Opt-In Contributor Node</div>
                  <code>kite grid enable --coordinator {{WebUtility.HtmlEncode(WebSocketUrl)}}</code>
                </div>
                <table>
                  <thead><tr><th>Worker Slug</th><th>SHA-256</th><th>Size</th><th>Signed</th></tr></thead>
                  <tbody>
            """);
        foreach (GridModuleInfo m in status.Modules)
        {
            string shortSha = m.Sha256.Length > 12 ? m.Sha256[..12] : m.Sha256;
            sb.Append($"<tr><td><a style=\"color:#38bdf8\" href=\"/{WebUtility.HtmlEncode(m.Slug)}\">/{WebUtility.HtmlEncode(m.Slug)}</a></td><td><code>{shortSha}</code></td><td>{m.SizeBytes:N0} B</td><td>{(m.SignatureBase64 is not null ? $"Yes ({WebUtility.HtmlEncode(m.SignatureSuite ?? GridCrypto.SigningAlgorithmSuite)})" : "No")}</td></tr>");
        }
        sb.Append("""
                  </tbody>
                </table>
              </div>
            </body>
            </html>
            """);

        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(sb.ToString(), ctx.RequestAborted).ConfigureAwait(false);
    }

    private bool IsAuthorizedRequest(HttpContext ctx)
    {
        if (string.IsNullOrWhiteSpace(_options.JoinToken))
        {
            return true;
        }

        string? headerToken = ctx.Request.Headers["X-Kite-Grid-Token"].FirstOrDefault();
        if (FixedTimeEquals(headerToken, _options.JoinToken))
        {
            return true;
        }

        string? auth = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return FixedTimeEquals(auth["Bearer ".Length..].Trim(), _options.JoinToken);
        }

        return false;
    }

    private static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private async Task LoadPersistedModulesAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.StorageDirectory) || !Directory.Exists(_options.StorageDirectory))
        {
            return;
        }

        foreach (string metaFile in Directory.EnumerateFiles(_options.StorageDirectory, "*.module.json"))
        {
            try
            {
                string json = await File.ReadAllTextAsync(metaFile, ct).ConfigureAwait(false);
                GridModuleInfo? info = JsonSerializer.Deserialize(json, GridJsonContext.Default.GridModuleInfo);
                if (info is null || string.IsNullOrWhiteSpace(info.Slug) || string.IsNullOrWhiteSpace(info.Sha256))
                {
                    continue;
                }

                string wasmPath = Path.Combine(_options.StorageDirectory, $"{info.Sha256}.wasm");
                if (!File.Exists(wasmPath))
                {
                    continue;
                }

                byte[] bytes = await File.ReadAllBytesAsync(wasmPath, ct).ConfigureAwait(false);
                _modulesBySha[info.Sha256] = new StoredModule(info, bytes);
                _slugToSha[info.Slug] = info.Sha256;
            }
            catch
            {
            }
        }
    }

    private static async Task SendWireMessageAsync(ConnectedNode node, GridWireMessage msg, CancellationToken ct)
    {
        await node.SendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            GridWireMessage sealedFrame = node.Session.SealMessage(msg);
            await SendWireMessageAsync(node.Socket, sealedFrame, ct).ConfigureAwait(false);
        }
        finally
        {
            node.SendLock.Release();
        }
    }

    internal static async Task SendWireMessageAsync(WebSocket ws, GridWireMessage msg, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(msg, GridJsonContext.Default.GridWireMessage);
        await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    internal static async Task<GridWireMessage?> ReceiveWireMessageAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
            {
                break;
            }
        }

        if (ms.Length == 0)
        {
            return null;
        }

        return JsonSerializer.Deserialize(ms.ToArray(), GridJsonContext.Default.GridWireMessage);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kv in _pendingJobs)
        {
            kv.Value.TrySetCanceled();
        }
        _pendingJobs.Clear();

        if (_app is not null)
        {
            try { await _app.StopAsync().ConfigureAwait(false); } catch { }
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
    }
}
