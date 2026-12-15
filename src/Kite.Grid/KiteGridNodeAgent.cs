using System.Net.WebSockets;
using System.Text.Json;
using Kite.Core.Models;
using Kite.Core.Storage;

namespace Kite.Grid;

/// <summary>
/// Opt-in Kite Grid contributor agent running inside <c>Kite.Server</c>.
/// Opens an outbound WebSocket to the configured Coordinator (working cleanly behind NAT/firewalls),
/// yields automatically when local site RPS exceeds <see cref="GridConfig.PauseAboveLocalRps"/>,
/// and executes stateless HTTP edge workers inside <see cref="GridWasmRuntime"/>.
/// </summary>
public sealed class KiteGridNodeAgent : IAsyncDisposable
{
    private readonly KiteHomeLayout _layout;
    private readonly Func<double> _localRpsProvider;
    private readonly GridWasmRuntime _runtime;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);

    private GridConfig _config = new();
    private SemaphoreSlim _jobGate = new(4, 4);
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private volatile bool _connected;
    private volatile bool _pausedForLocalLoad;
    private volatile string? _activeCoordinatorUrl;
    private int _activeJobs;
    private long _totalJobsServed;
    private long _totalJobsFailed;
    private long _totalFuelConsumed;
    private string? _lastError;
    private string _nodeId;
    private bool _disposed;

    public KiteGridNodeAgent(
        KiteHomeLayout layout,
        Func<double>? localRpsProvider = null,
        string? defaultNodeId = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _localRpsProvider = localRpsProvider ?? (static () => 0.0);
        _nodeId = string.IsNullOrWhiteSpace(defaultNodeId)
            ? $"kite-{Environment.MachineName.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}"
            : defaultNodeId.Trim();
        _runtime = new GridWasmRuntime(128);
    }

    public bool IsConnected => _connected;
    public string NodeId => _nodeId;

    public GridNodeLocalStatus GetLocalStatus() => new()
    {
        Enabled = _config.Enabled,
        Connected = _connected,
        PausedForLocalLoad = _pausedForLocalLoad,
        NodeId = _nodeId,
        Region = string.IsNullOrWhiteSpace(_config.Region) ? "default" : _config.Region,
        CoordinatorUrl = _config.CoordinatorUrl,
        ActiveCoordinatorUrl = _activeCoordinatorUrl ?? _config.CoordinatorUrl,
        ActiveJobs = Volatile.Read(ref _activeJobs),
        MaxConcurrentJobs = Math.Clamp(_config.MaxConcurrentJobs, 1, 64),
        TotalJobsServed = Interlocked.Read(ref _totalJobsServed),
        TotalJobsFailed = Interlocked.Read(ref _totalJobsFailed),
        TotalFuelConsumed = (ulong)Math.Max(0, Interlocked.Read(ref _totalFuelConsumed)),
        CachedModuleCount = _runtime.CachedModuleCount,
        LastError = _lastError,
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    public async ValueTask ReconcileConfigAsync(GridConfig nextConfig, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _reconcileLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (_disposed)
            {
                return;
            }
            bool needsRestart =
                _config.Enabled != nextConfig.Enabled ||
                !string.Equals(_config.CoordinatorUrl, nextConfig.CoordinatorUrl, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_config.JoinToken, nextConfig.JoinToken, StringComparison.Ordinal) ||
                _config.MaxConcurrentJobs != nextConfig.MaxConcurrentJobs;

            _config = nextConfig;
            if (!string.IsNullOrWhiteSpace(nextConfig.NodeId))
            {
                _nodeId = nextConfig.NodeId.Trim();
            }
            _runtime.UpdateMaxCacheMb(nextConfig.MaxModuleCacheMb);

            if (!nextConfig.Enabled || string.IsNullOrWhiteSpace(nextConfig.CoordinatorUrl))
            {
                await StopLoopInternalAsync().ConfigureAwait(false);
                await WriteStatusFileAsync(ct).ConfigureAwait(false);
                return;
            }

            if (needsRestart || _loopTask is null || _loopTask.IsCompleted)
            {
                await StopLoopInternalAsync().ConfigureAwait(false);
                int maxJobs = Math.Clamp(nextConfig.MaxConcurrentJobs, 1, 64);
                _jobGate = new SemaphoreSlim(maxJobs, maxJobs);
                _loopCts = new CancellationTokenSource();
                _loopTask = Task.Run(() => RunConnectionLoopAsync(_loopCts.Token));
            }

            await WriteStatusFileAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    public async ValueTask WriteStatusFileAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await AtomicJsonStore.WriteAtomicAsync(
                _layout.GridStatusPath,
                GetLocalStatus(),
                GridJsonContext.Default.GridNodeLocalStatus,
                ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task RunConnectionLoopAsync(CancellationToken ct)
    {
        int backoffMs = 500;
        int coordinatorIndex = 0;
        while (!ct.IsCancellationRequested)
        {
            List<string> candidates = GetCoordinatorCandidates(_config);
            if (candidates.Count == 0)
            {
                break;
            }

            string targetUrl = candidates[coordinatorIndex % candidates.Count];
            try
            {
                await ConnectAndServeOnceAsync(targetUrl, ct).ConfigureAwait(false);
                backoffMs = 500;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _lastError = $"{targetUrl}: {ex.Message}";
                _connected = false;
                _activeCoordinatorUrl = null;
                await WriteStatusFileAsync(CancellationToken.None).ConfigureAwait(false);

                coordinatorIndex++;
                int delayMs = candidates.Count > 1 && (coordinatorIndex % candidates.Count) != 0
                    ? 150
                    : backoffMs;
                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (coordinatorIndex % candidates.Count == 0)
                {
                    backoffMs = Math.Min(backoffMs * 2, 15_000);
                }
            }
        }

        _connected = false;
        _activeCoordinatorUrl = null;
    }

    private static List<string> GetCoordinatorCandidates(GridConfig cfg)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(cfg.CoordinatorUrl))
        {
            list.Add(cfg.CoordinatorUrl.Trim());
        }
        if (cfg.FallbackCoordinatorUrls is { Count: > 0 })
        {
            foreach (string fb in cfg.FallbackCoordinatorUrls)
            {
                if (!string.IsNullOrWhiteSpace(fb) &&
                    !list.Any(u => u.Equals(fb.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(fb.Trim());
                }
            }
        }
        return list;
    }

    private async Task ConnectAndServeOnceAsync(string coordinatorUrl, CancellationToken ct)
    {
        GridConfig cfg = _config;
        if (string.IsNullOrWhiteSpace(coordinatorUrl))
        {
            return;
        }

        Uri wsUri = NormalizeWebSocketUri(coordinatorUrl);
        using var ws = new ClientWebSocket();
        if (!string.IsNullOrWhiteSpace(cfg.JoinToken))
        {
            ws.Options.SetRequestHeader("X-Kite-Grid-Token", cfg.JoinToken);
        }

        await ws.ConnectAsync(wsUri, ct).ConfigureAwait(false);

        using var sendLock = new SemaphoreSlim(1, 1);

        double localRps = _localRpsProvider();
        _pausedForLocalLoad = cfg.PauseAboveLocalRps > 0 && localRps > cfg.PauseAboveLocalRps;

        using GridKemClientHandshake handshake = GridCrypto.BeginClientHandshake();
        string? nodeIdentitySig = null;
        string? nodeIdentityPub = null;
        if (!string.IsNullOrWhiteSpace(cfg.NodeIdentityPrivateKeyPem))
        {
            (nodeIdentitySig, nodeIdentityPub) = GridCrypto.SignNodeIdentity(_nodeId, handshake.ClientNonceBase64, cfg.NodeIdentityPrivateKeyPem);
        }

        await KiteGridCoordinator.SendWireMessageAsync(ws, new GridWireMessage
        {
            Type = "hello",
            NodeId = _nodeId,
            Region = string.IsNullOrWhiteSpace(cfg.Region) ? "default" : cfg.Region.Trim(),
            JoinToken = cfg.JoinToken,
            MaxConcurrentJobs = Math.Clamp(cfg.MaxConcurrentJobs, 1, 64),
            PausedForLocalLoad = _pausedForLocalLoad,
            LocalServerRps = localRps,
            CachedModules = _runtime.GetCachedModuleHashes().ToList(),
            KemSuite = handshake.Suite,
            KemEcdhPublicKeyBase64 = handshake.EcdhPublicKeyBase64,
            KemMlKemPublicKeyBase64 = handshake.MlKemPublicKeyBase64,
            KemNonceBase64 = handshake.ClientNonceBase64,
            NodeIdentityPublicKeyBase64 = nodeIdentityPub,
            NodeIdentitySignatureBase64 = nodeIdentitySig
        }, ct).ConfigureAwait(false);

        GridWireMessage? helloAck = await KiteGridCoordinator.ReceiveWireMessageAsync(ws, ct).ConfigureAwait(false);
        if (helloAck is null)
        {
            throw new IOException("Coordinator closed connection before completing post-quantum handshake.");
        }
        if (string.Equals(helloAck.Type, "error", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(helloAck.Error ?? "Coordinator rejected contributor node.");
        }

        using GridHybridSession session = handshake.Complete(_nodeId, helloAck);
        _activeCoordinatorUrl = coordinatorUrl;

        async Task SendSealedAsync(GridWireMessage msg, CancellationToken token)
        {
            await sendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                GridWireMessage sealedFrame = session.SealMessage(msg);
                await KiteGridCoordinator.SendWireMessageAsync(ws, sealedFrame, token).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }

        _connected = true;
        _lastError = null;
        await WriteStatusFileAsync(ct).ConfigureAwait(false);

        using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task hbTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try
            {
                while (await timer.WaitForNextTickAsync(hbCts.Token).ConfigureAwait(false))
                {
                    if (ws.State != WebSocketState.Open) break;
                    double rps = _localRpsProvider();
                    _pausedForLocalLoad = _config.PauseAboveLocalRps > 0 && rps > _config.PauseAboveLocalRps;
                    await SendSealedAsync(new GridWireMessage
                    {
                        Type = "heartbeat",
                        NodeId = _nodeId,
                        ActiveJobs = Volatile.Read(ref _activeJobs),
                        TotalJobsServed = Interlocked.Read(ref _totalJobsServed),
                        TotalJobsFailed = Interlocked.Read(ref _totalJobsFailed),
                        PausedForLocalLoad = _pausedForLocalLoad,
                        LocalServerRps = rps,
                        CachedModules = _runtime.GetCachedModuleHashes().ToList()
                    }, hbCts.Token).ConfigureAwait(false);
                    await WriteStatusFileAsync(hbCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }, hbCts.Token);

        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                GridWireMessage? rawMsg = await KiteGridCoordinator.ReceiveWireMessageAsync(ws, ct).ConfigureAwait(false);
                if (rawMsg is null)
                {
                    break;
                }

                GridWireMessage msg = session.UnsealMessage(rawMsg);
                if (msg.Type == "job" && !string.IsNullOrWhiteSpace(msg.JobId) && !string.IsNullOrWhiteSpace(msg.ModuleSha256))
                {
                    _ = Task.Run(() => ExecuteJobAsync(msg, wsUri, SendSealedAsync, ct), ct);
                }
            }
        }
        finally
        {
            hbCts.Cancel();
            try { await hbTask.ConfigureAwait(false); } catch { }
            _connected = false;
            await WriteStatusFileAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ExecuteJobAsync(
        GridWireMessage job,
        Uri wsUri,
        Func<GridWireMessage, CancellationToken, Task> sendAsync,
        CancellationToken ct)
    {
        await _jobGate.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _activeJobs);
        try
        {
            GridConfig cfg = _config;
            string sha = job.ModuleSha256!;

            if (!_runtime.HasCachedModule(sha))
            {
                Uri moduleUri = BuildModuleFetchUri(wsUri, sha);
                using var req = new HttpRequestMessage(HttpMethod.Get, moduleUri);
                if (!string.IsNullOrWhiteSpace(cfg.JoinToken))
                {
                    req.Headers.Add("X-Kite-Grid-Token", cfg.JoinToken);
                }

                using HttpResponseMessage resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                byte[] wasmBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

                string? sig = job.SignatureBase64 ?? (resp.Headers.TryGetValues("X-Kite-Grid-Signature", out var sv) ? sv.FirstOrDefault() : null);
                string? pub = job.PublicKeyBase64 ?? (resp.Headers.TryGetValues("X-Kite-Grid-PublicKey", out var pv) ? pv.FirstOrDefault() : null);

                _runtime.LoadAndCacheModule(
                    wasmBytes,
                    expectedSha256: sha,
                    requireSignature: cfg.RequireSignedModules,
                    signatureBase64: sig,
                    publicKeyBase64: pub,
                    trustedPublicKeys: cfg.TrustedSigningPublicKeys);
            }

            var limits = new GridSandboxLimits(
                MaxMemoryMb: cfg.MaxMemoryMbPerJob,
                MaxFuel: cfg.MaxFuelPerJob,
                MaxExecutionMs: cfg.MaxExecutionMs,
                MaxResponseBytes: cfg.MaxResponseBytes,
                MaxModuleCacheMb: cfg.MaxModuleCacheMb);

            GridExecutionResult exec = _runtime.ExecuteHttp(sha, job.Request ?? new GridHttpRequest(), limits, cfg.Capabilities);
            Interlocked.Add(ref _totalFuelConsumed, (long)Math.Min(exec.FuelConsumed, (ulong)long.MaxValue));
            if (exec.Succeeded)
            {
                Interlocked.Increment(ref _totalJobsServed);
            }
            else
            {
                Interlocked.Increment(ref _totalJobsFailed);
            }

            await sendAsync(new GridWireMessage
            {
                Type = "job_result",
                JobId = job.JobId,
                NodeId = _nodeId,
                ModuleSha256 = sha,
                Response = exec.Response,
                FuelConsumed = exec.FuelConsumed,
                DurationMs = exec.DurationMs,
                Error = exec.Error
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _totalJobsFailed);
            _lastError = ex.Message;
            try
            {
                await sendAsync(new GridWireMessage
                {
                    Type = "job_result",
                    JobId = job.JobId,
                    NodeId = _nodeId,
                    ModuleSha256 = job.ModuleSha256,
                    Error = ex.Message
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeJobs);
            _jobGate.Release();
        }
    }

    public static Uri NormalizeWebSocketUri(string coordinatorUrl)
    {
        string trimmed = coordinatorUrl.Trim().TrimEnd('/');
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "ws://" + trimmed["http://".Length..];
        }
        else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "wss://" + trimmed["https://".Length..];
        }

        if (!trimmed.EndsWith("/__kite/grid/ws", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += "/__kite/grid/ws";
        }

        return new Uri(trimmed, UriKind.Absolute);
    }

    public static Uri BuildModuleFetchUri(Uri wsUri, string sha256)
    {
        string scheme = wsUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        string portPart = wsUri.IsDefaultPort ? "" : $":{wsUri.Port}";
        return new Uri($"{scheme}://{wsUri.Host}{portPart}/__kite/grid/modules/{Uri.EscapeDataString(sha256)}", UriKind.Absolute);
    }

    private async Task StopLoopInternalAsync()
    {
        CancellationTokenSource? cts = _loopCts;
        Task? loopTask = _loopTask;
        _loopCts = null;
        _loopTask = null;

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            if (loopTask is not null)
            {
                try { await loopTask.ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
        _connected = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _reconcileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            await StopLoopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _reconcileLock.Release();
        }

        _runtime.Dispose();
        _httpClient.Dispose();
        _reconcileLock.Dispose();
        _jobGate.Dispose();
    }
}
