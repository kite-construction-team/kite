using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Kite.Core.Models;
using Wasmtime;

namespace Kite.Grid;

public sealed record GridSandboxLimits(
    int MaxMemoryMb = 16,
    ulong MaxFuel = 10_000_000,
    int MaxExecutionMs = 250,
    int MaxResponseBytes = 1_048_576,
    int MaxModuleCacheMb = 128);

/// <summary>
/// Hardened WebAssembly HTTP edge worker runtime backed by <c>Wasmtime</c>:
/// <list type="bullet">
/// <item><description>CPU instruction metering (<c>Fuel</c>) + wall-clock epoch interruption (<c>EpochDeadline</c>).</description></item>
/// <item><description>Hard linear memory cap (<c>Store.SetLimits</c>) and bounded response size.</description></item>
/// <item><description>Zero ambient host capabilities (no preopened directories, no host env vars, no network sockets).</description></item>
/// <item><description>Auto-detected dual ABI: Direct Export (<c>kite_alloc</c> + <c>kite_handle</c>) or WASI stdio JSON (<c>_start</c>).</description></item>
/// </list>
/// </summary>
public sealed class GridWasmRuntime : IDisposable
{
    private const int EpochTickMs = 10;

    private readonly Engine _engine;
    private readonly CancellationTokenSource _epochCts = new();
    private readonly Task _epochTask;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, CachedModuleEntry> _moduleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte[]>> _ephemeralKv = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _fetchClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private long _cachedBytes;
    private long _maxCacheBytes;
    private bool _disposed;

    private sealed class CachedModuleEntry(Module module, long rawSizeBytes, LinkedListNode<string> lruNode, bool usesDirectAbi)
    {
        public Module Module { get; } = module;
        public long RawSizeBytes { get; } = rawSizeBytes;
        public LinkedListNode<string> LruNode { get; } = lruNode;
        public bool UsesDirectAbi { get; } = usesDirectAbi;
    }

    public GridWasmRuntime(int maxModuleCacheMb = 128)
    {
        _maxCacheBytes = Math.Max(4, maxModuleCacheMb) * 1024L * 1024L;
        var cfg = new Config()
            .WithFuelConsumption(true)
            .WithEpochInterruption(true)
            .WithWasmThreads(false)
            .WithMaximumStackSize(512 * 1024);

        _engine = new Engine(cfg);
        _epochTask = Task.Run(() => RunEpochTickerAsync(_epochCts.Token));
    }

    public int CachedModuleCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _moduleCache.Count;
            }
        }
    }

    public IReadOnlyList<string> GetCachedModuleHashes()
    {
        lock (_cacheLock)
        {
            return _moduleCache.Keys.ToList();
        }
    }

    public bool HasCachedModule(string sha256)
    {
        lock (_cacheLock)
        {
            return _moduleCache.ContainsKey(sha256);
        }
    }

    public void UpdateMaxCacheMb(int maxModuleCacheMb)
    {
        lock (_cacheLock)
        {
            _maxCacheBytes = Math.Max(4, maxModuleCacheMb) * 1024L * 1024L;
            EvictIfOverBudgetLocked();
        }
    }

    /// <summary>
    /// Compiles and caches a <c>.wasm</c> module keyed by its SHA-256 hex digest.
    /// Verifies content hash and optional hybrid ECDSA P-384 + ML-DSA-87 post-quantum signature before compiling.
    /// </summary>
    public string LoadAndCacheModule(
        ReadOnlySpan<byte> wasmBytes,
        string? expectedSha256 = null,
        bool requireSignature = false,
        string? signatureBase64 = null,
        string? publicKeyBase64 = null,
        IReadOnlyCollection<string>? trustedPublicKeys = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (wasmBytes.IsEmpty)
        {
            throw new ArgumentException("Wasm module payload is empty.", nameof(wasmBytes));
        }

        string actualSha = GridCrypto.ComputeSha256Hex(wasmBytes);
        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Wasm module SHA-256 mismatch: expected '{expectedSha256}', computed '{actualSha}'.");
        }

        if (requireSignature && !GridCrypto.VerifyModuleSignature(wasmBytes, signatureBase64, publicKeyBase64, trustedPublicKeys))
        {
            throw new UnauthorizedAccessException($"Wasm module '{actualSha}' failed cryptographic signature verification.");
        }

        lock (_cacheLock)
        {
            if (_moduleCache.TryGetValue(actualSha, out CachedModuleEntry? existing))
            {
                _lruOrder.Remove(existing.LruNode);
                _lruOrder.AddFirst(existing.LruNode);
                return actualSha;
            }
        }

        Module compiled = Module.FromBytes(_engine, actualSha, wasmBytes);
        bool hasDirectAlloc = compiled.Exports.Any(static e => e.Name == "kite_alloc");
        bool hasDirectHandle = compiled.Exports.Any(static e => e.Name == "kite_handle");
        bool hasMemory = compiled.Exports.Any(static e => e.Name == "memory");
        bool usesDirectAbi = hasDirectAlloc && hasDirectHandle && hasMemory;

        lock (_cacheLock)
        {
            if (_moduleCache.TryGetValue(actualSha, out CachedModuleEntry? existing))
            {
                compiled.Dispose();
                _lruOrder.Remove(existing.LruNode);
                _lruOrder.AddFirst(existing.LruNode);
                return actualSha;
            }

            LinkedListNode<string> node = _lruOrder.AddFirst(actualSha);
            _moduleCache[actualSha] = new CachedModuleEntry(compiled, wasmBytes.Length, node, usesDirectAbi);
            _cachedBytes += wasmBytes.Length;
            EvictIfOverBudgetLocked();
        }

        return actualSha;
    }

    /// <summary>
    /// Executes a cached WebAssembly HTTP edge worker against a single stateless <see cref="GridHttpRequest"/>
    /// inside an isolated per-request <see cref="Store"/> with strict fuel, timeout, and memory caps.
    /// </summary>
    public GridExecutionResult ExecuteHttp(
        string moduleSha256,
        GridHttpRequest request,
        GridSandboxLimits? limits = null,
        GridCapabilityPolicy? capabilities = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        GridSandboxLimits effLimits = limits ?? new GridSandboxLimits();

        CachedModuleEntry? entry;
        lock (_cacheLock)
        {
            if (!_moduleCache.TryGetValue(moduleSha256, out entry))
            {
                return new GridExecutionResult
                {
                    Response = new GridHttpResponse { Status = 404, BodyText = $"Wasm module '{moduleSha256}' not cached on node." },
                    FuelConsumed = 0,
                    DurationMs = 0,
                    AbiUsed = "none",
                    Error = $"Module '{moduleSha256}' is not cached."
                };
            }

            _lruOrder.Remove(entry.LruNode);
            _lruOrder.AddFirst(entry.LruNode);
        }

        long startTs = Stopwatch.GetTimestamp();
        ulong initialFuel = Math.Max(10_000UL, effLimits.MaxFuel);
        long maxMemoryBytes = Math.Clamp(effLimits.MaxMemoryMb, 1, 256) * 1024L * 1024L;
        int maxResponseBytes = Math.Clamp(effLimits.MaxResponseBytes, 4096, 16 * 1024 * 1024);
        ulong epochTicks = (ulong)Math.Max(2, (int)Math.Ceiling(Math.Clamp(effLimits.MaxExecutionMs, 20, 300_000) / (double)EpochTickMs));

        using var store = new Store(_engine);
        store.Fuel = initialFuel;
        store.SetEpochDeadline(epochTicks);
        store.SetLimits(
            memorySize: maxMemoryBytes,
            tableElements: 10_000,
            instances: 1,
            tables: 4,
            memories: 1);

        try
        {
            GridHttpResponse response = entry.UsesDirectAbi
                ? ExecuteDirectAbi(store, entry.Module, moduleSha256, request, maxResponseBytes, capabilities)
                : ExecuteWasiStdioAbi(store, entry.Module, moduleSha256, request, maxResponseBytes, capabilities);

            ulong fuelUsed = initialFuel >= store.Fuel ? initialFuel - store.Fuel : initialFuel;
            double ms = Math.Round(Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, 3);
            return new GridExecutionResult
            {
                Response = response,
                FuelConsumed = fuelUsed,
                DurationMs = ms,
                AbiUsed = entry.UsesDirectAbi ? "kite-direct-v1" : "wasi-stdio-json-v1"
            };
        }
        catch (TrapException trap)
        {
            ulong fuelUsed = initialFuel >= store.Fuel ? initialFuel - store.Fuel : initialFuel;
            double ms = Math.Round(Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, 3);
            string reason = trap.Type switch
            {
                TrapCode.OutOfFuel => $"CPU fuel limit exceeded ({initialFuel:N0} fuel).",
                TrapCode.Interrupt => $"Execution timeout exceeded ({effLimits.MaxExecutionMs} ms).",
                TrapCode.MemoryOutOfBounds => "Sandbox memory bounds violation.",
                _ => $"Wasm trap ({trap.Type}): {trap.Message}"
            };

            return new GridExecutionResult
            {
                Response = new GridHttpResponse { Status = 504, BodyText = reason },
                FuelConsumed = fuelUsed,
                DurationMs = ms,
                AbiUsed = entry.UsesDirectAbi ? "kite-direct-v1" : "wasi-stdio-json-v1",
                Error = reason
            };
        }
        catch (Exception ex)
        {
            ulong fuelUsed = initialFuel >= store.Fuel ? initialFuel - store.Fuel : initialFuel;
            double ms = Math.Round(Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, 3);
            return new GridExecutionResult
            {
                Response = new GridHttpResponse { Status = 502, BodyText = $"Wasm execution error: {ex.Message}" },
                FuelConsumed = fuelUsed,
                DurationMs = ms,
                AbiUsed = entry.UsesDirectAbi ? "kite-direct-v1" : "wasi-stdio-json-v1",
                Error = ex.Message
            };
        }
    }

    private GridHttpResponse ExecuteDirectAbi(
        Store store,
        Module module,
        string moduleSha256,
        GridHttpRequest request,
        int maxResponseBytes,
        GridCapabilityPolicy? capabilities)
    {
        using var linker = new Linker(_engine);
        DefineOptInHostCapabilities(linker, moduleSha256, capabilities);
        Instance instance = linker.Instantiate(store, module);

        Memory memory = instance.GetMemory("memory")
            ?? throw new InvalidOperationException("Wasm module missing exported 'memory'.");
        Func<int, int> alloc = instance.GetFunction<int, int>("kite_alloc")
            ?? throw new InvalidOperationException("Wasm module missing exported 'kite_alloc(i32) -> i32'.");
        Func<int, int, long> handle = instance.GetFunction<int, int, long>("kite_handle")
            ?? throw new InvalidOperationException("Wasm module missing exported 'kite_handle(i32, i32) -> i64'.");

        byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request, GridJsonContext.Default.GridHttpRequest);
        int reqPtr = alloc(reqBytes.Length);
        if (reqPtr < 0 || reqPtr + reqBytes.Length > memory.GetLength())
        {
            throw new InvalidOperationException($"kite_alloc returned invalid pointer {reqPtr} for {reqBytes.Length} bytes.");
        }

        Span<byte> reqDest = memory.GetSpan(reqPtr, reqBytes.Length);
        reqBytes.CopyTo(reqDest);

        long packed = handle(reqPtr, reqBytes.Length);
        int respPtr = (int)((ulong)packed >> 32);
        int respLen = (int)(packed & 0xFFFF_FFFF);

        if (respLen < 0 || respLen > maxResponseBytes)
        {
            throw new InvalidOperationException($"Wasm worker response length ({respLen} B) exceeds sandbox limit ({maxResponseBytes} B).");
        }
        if (respPtr < 0 || respPtr + respLen > memory.GetLength())
        {
            throw new InvalidOperationException($"Wasm worker returned out-of-bounds response slice ({respPtr}..{respPtr + respLen}).");
        }

        ReadOnlySpan<byte> respSpan = memory.GetSpan(respPtr, respLen);
        return ParseWorkerResponseBytes(respSpan);
    }

    private GridHttpResponse ExecuteWasiStdioAbi(
        Store store,
        Module module,
        string moduleSha256,
        GridHttpRequest request,
        int maxResponseBytes,
        GridCapabilityPolicy? capabilities)
    {
        byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request, GridJsonContext.Default.GridHttpRequest);
        string stdinFile = Path.Combine(Path.GetTempPath(), $"kite-grid-in-{Guid.NewGuid():N}.json");
        var stdoutBuf = new MemoryStream(4096);
        bool overflowed = false;

        try
        {
            File.WriteAllBytes(stdinFile, reqBytes);

            var wasi = new WasiConfiguration()
                .WithStandardInput(stdinFile)
                .WithStandardOutputCallback(chunk =>
                {
                    if (stdoutBuf.Length + chunk.Length > maxResponseBytes)
                    {
                        overflowed = true;
                        return;
                    }
                    stdoutBuf.Write(chunk);
                })
                .WithStandardErrorCallback(_ => { });

            store.SetWasiConfiguration(wasi);

            using var linker = new Linker(_engine);
            linker.DefineWasi();
            DefineOptInHostCapabilities(linker, moduleSha256, capabilities);
            Instance instance = linker.Instantiate(store, module);
            Action? start = instance.GetAction("_start");
            if (start is null)
            {
                throw new InvalidOperationException("WASI Wasm worker must export '_start' (or export direct ABI 'kite_alloc' + 'kite_handle').");
            }
            start();

            if (overflowed)
            {
                throw new InvalidOperationException($"Wasm worker stdout exceeded sandbox limit ({maxResponseBytes} B).");
            }

            return ParseWorkerResponseBytes(stdoutBuf.ToArray());
        }
        finally
        {
            try { if (File.Exists(stdinFile)) File.Delete(stdinFile); } catch { }
        }
    }

    private void DefineOptInHostCapabilities(Linker linker, string moduleSha256, GridCapabilityPolicy? policy)
    {
        if (policy is null)
        {
            return;
        }

        if (policy.AllowEphemeralKv)
        {
            ConcurrentDictionary<string, byte[]> bucket = _ephemeralKv.GetOrAdd(
                moduleSha256,
                static _ => new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal));
            int maxKeys = Math.Clamp(policy.MaxKvKeysPerWorker, 1, 10_000);
            int maxValBytes = Math.Clamp(policy.MaxKvValueBytes, 64, 1_048_576);

            linker.DefineFunction("kite_host", "kv_set", (Caller caller, int keyPtr, int keyLen, int valPtr, int valLen) =>
            {
                Memory? mem = caller.GetMemory("memory");
                if (mem is null || keyLen <= 0 || keyLen > 256 || valLen < 0 || valLen > maxValBytes)
                {
                    return -1;
                }
                if (keyPtr < 0 || keyPtr + keyLen > mem.GetLength() || valPtr < 0 || valPtr + valLen > mem.GetLength())
                {
                    return -1;
                }

                string key = Encoding.UTF8.GetString(mem.GetSpan(keyPtr, keyLen));
                if (!bucket.ContainsKey(key) && bucket.Count >= maxKeys)
                {
                    return -2;
                }

                bucket[key] = mem.GetSpan(valPtr, valLen).ToArray();
                return 0;
            });

            linker.DefineFunction("kite_host", "kv_get", (Caller caller, int keyPtr, int keyLen, int outPtr, int outCap) =>
            {
                Memory? mem = caller.GetMemory("memory");
                if (mem is null || keyLen <= 0 || keyLen > 256 || outCap < 0)
                {
                    return -1;
                }
                if (keyPtr < 0 || keyPtr + keyLen > mem.GetLength() || outPtr < 0 || outPtr + outCap > mem.GetLength())
                {
                    return -1;
                }

                string key = Encoding.UTF8.GetString(mem.GetSpan(keyPtr, keyLen));
                if (!bucket.TryGetValue(key, out byte[]? val))
                {
                    return -1;
                }
                if (val.Length > outCap)
                {
                    return -2;
                }

                val.CopyTo(mem.GetSpan(outPtr, val.Length));
                return val.Length;
            });
        }

        if (policy.AllowedFetchHosts is { Count: > 0 })
        {
            int fetchCount = 0;
            int maxCalls = Math.Clamp(policy.MaxFetchCallsPerJob, 1, 32);
            int maxResp = Math.Clamp(policy.MaxFetchResponseBytes, 1024, 2 * 1024 * 1024);

            linker.DefineFunction("kite_host", "http_fetch", (Caller caller, int urlPtr, int urlLen, int outPtr, int outCap) =>
            {
                if (Interlocked.Increment(ref fetchCount) > maxCalls)
                {
                    return -3;
                }

                Memory? mem = caller.GetMemory("memory");
                if (mem is null || urlLen <= 0 || urlLen > 2048 || outCap <= 0)
                {
                    return -1;
                }
                if (urlPtr < 0 || urlPtr + urlLen > mem.GetLength() || outPtr < 0 || outPtr + outCap > mem.GetLength())
                {
                    return -1;
                }

                string urlText = Encoding.UTF8.GetString(mem.GetSpan(urlPtr, urlLen));
                if (!Uri.TryCreate(urlText, UriKind.Absolute, out Uri? uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return -1;
                }

                bool hostAllowed = policy.AllowedFetchHosts.Any(h =>
                    string.Equals(h.Trim(), uri.Host, StringComparison.OrdinalIgnoreCase) ||
                    (h.StartsWith("*.", StringComparison.Ordinal) && uri.Host.EndsWith(h[1..], StringComparison.OrdinalIgnoreCase)));
                if (!hostAllowed)
                {
                    return -4;
                }

                if (!policy.AllowPrivateNetworkFetch && IsPrivateOrLoopbackHost(uri.Host))
                {
                    return -5;
                }

                try
                {
                    using HttpResponseMessage resp = _fetchClient.GetAsync(uri).GetAwaiter().GetResult();
                    byte[] body = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    int copyLen = Math.Min(body.Length, Math.Min(maxResp, outCap));
                    body.AsSpan(0, copyLen).CopyTo(mem.GetSpan(outPtr, copyLen));
                    return copyLen;
                }
                catch
                {
                    return -6;
                }
            });
        }
    }

    private static bool IsPrivateOrLoopbackHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            byte[] b = ip.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 10) return true;
                if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 169 && b[1] == 254) return true;
            }
        }
        return false;
    }

    private static GridHttpResponse ParseWorkerResponseBytes(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return new GridHttpResponse { Status = 200, BodyText = "" };
        }

        // If payload starts with '{', deserialize structured GridHttpResponse JSON envelope;
        // otherwise return raw UTF-8 text/plain with HTTP 200.
        ReadOnlySpan<byte> trimmed = payload;
        while (!trimmed.IsEmpty && trimmed[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            trimmed = trimmed[1..];
        }

        if (!trimmed.IsEmpty && trimmed[0] == (byte)'{')
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed.ToArray());
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("status", out JsonElement statusEl) &&
                    statusEl.ValueKind == JsonValueKind.Number)
                {
                    GridHttpResponse? parsed = JsonSerializer.Deserialize(trimmed, GridJsonContext.Default.GridHttpResponse);
                    if (parsed is not null)
                    {
                        if (parsed.Status < 100 || parsed.Status > 599)
                        {
                            parsed.Status = 200;
                        }
                        return parsed;
                    }
                }
            }
            catch
            {
            }

            return new GridHttpResponse
            {
                Status = 200,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Content-Type"] = "application/json; charset=utf-8"
                },
                BodyBase64 = Convert.ToBase64String(payload)
            };
        }

        return new GridHttpResponse
        {
            Status = 200,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "text/plain; charset=utf-8"
            },
            BodyBase64 = Convert.ToBase64String(payload)
        };
    }

    private void EvictIfOverBudgetLocked()
    {
        while (_cachedBytes > _maxCacheBytes && _lruOrder.Last is { } oldest)
        {
            string sha = oldest.Value;
            _lruOrder.RemoveLast();
            if (_moduleCache.Remove(sha, out CachedModuleEntry? entry))
            {
                _cachedBytes -= entry.RawSizeBytes;
                entry.Module.Dispose();
            }
        }
    }

    private async Task RunEpochTickerAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(EpochTickMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                _engine.IncrementEpoch();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _epochCts.Cancel();
        try { _epochTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _epochCts.Dispose();

        lock (_cacheLock)
        {
            foreach (CachedModuleEntry entry in _moduleCache.Values)
            {
                entry.Module.Dispose();
            }
            _moduleCache.Clear();
            _lruOrder.Clear();
            _cachedBytes = 0;
        }

        _fetchClient.Dispose();
        _engine.Dispose();
    }
}

/// <summary>
/// Compiles tiny WebAssembly Text (WAT) modules into valid binary <c>.wasm</c> bytes
/// for local testing, demos, and sandbox security verification.
/// </summary>
public static class GridWasmTemplates
{
    /// <summary>
    /// Creates a valid direct-ABI Wasm HTTP edge worker that returns a JSON <see cref="GridHttpResponse"/>
    /// with the specified HTTP status and message body.
    /// </summary>
    public static byte[] BuildStaticHttpWorker(string bodyText, int status = 200, string contentType = "text/plain; charset=utf-8")
    {
        var resp = new GridHttpResponse
        {
            Status = status,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = contentType,
                ["X-Kite-Wasm"] = "direct-v1"
            },
            BodyText = bodyText
        };
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(resp, GridJsonContext.Default.GridHttpResponse);
        string escapedData = FormatWatDataString(jsonBytes);
        int respPtr = 1024;
        int respLen = jsonBytes.Length;
        long packed = ((long)respPtr << 32) | (uint)respLen;

        string wat = $$"""
            (module
              (memory (export "memory") 1 4)
              (data (i32.const {{respPtr}}) "{{escapedData}}")
              (func (export "kite_alloc") (param $len i32) (result i32)
                (i32.const 4096))
              (func (export "kite_handle") (param $ptr i32) (param $len i32) (result i64)
                (i64.const {{packed}}))
            )
            """;
        return Module.ConvertText(wat);
    }

    /// <summary>
    /// Creates a direct-ABI Wasm HTTP edge worker that echoes the incoming <see cref="GridHttpRequest"/> JSON back to the caller.
    /// </summary>
    public static byte[] BuildEchoHttpWorker()
    {
        const string wat = """
            (module
              (memory (export "memory") 1 4)
              (func (export "kite_alloc") (param $len i32) (result i32)
                (i32.const 1024))
              (func (export "kite_handle") (param $ptr i32) (param $len i32) (result i64)
                ;; Return the incoming request buffer slice directly as raw UTF-8 response
                (i64.or
                  (i64.shl (i64.extend_i32_u (local.get $ptr)) (i64.const 32))
                  (i64.extend_i32_u (local.get $len))))
            )
            """;
        return Module.ConvertText(wat);
    }

    /// <summary>
    /// Creates a hostile infinite-loop Wasm module for verifying fuel and timeout enforcement.
    /// </summary>
    public static byte[] BuildInfiniteLoopWorker()
    {
        const string wat = """
            (module
              (memory (export "memory") 1 2)
              (func (export "kite_alloc") (param $len i32) (result i32)
                (i32.const 1024))
              (func (export "kite_handle") (param $ptr i32) (param $len i32) (result i64)
                (loop $spin
                  (br $spin))
                (i64.const 0))
            )
            """;
        return Module.ConvertText(wat);
    }

    /// <summary>
    /// Creates a hostile memory-bomb Wasm module attempting to grow linear memory beyond sandbox limits.
    /// </summary>
    public static byte[] BuildMemoryBombWorker(int pagesToGrow = 1024)
    {
        string wat = $$"""
            (module
              (memory (export "memory") 1)
              (func (export "kite_alloc") (param $len i32) (result i32)
                (i32.const 1024))
              (func (export "kite_handle") (param $ptr i32) (param $len i32) (result i64)
                ;; Try to grow by {{pagesToGrow}} pages (64 MiB+); trap if denied (-1)
                (if (i32.eq (memory.grow (i32.const {{pagesToGrow}})) (i32.const -1))
                  (then (unreachable)))
                (i64.const 0))
            )
            """;
        return Module.ConvertText(wat);
    }

    /// <summary>
    /// Creates a minimal Wasm worker using opt-in <c>kite_host::kv_get</c> / <c>kite_host::kv_set</c>
    /// to store and return a persisted value in the worker's scoped ephemeral KV bucket.
    /// </summary>
    public static byte[] BuildKvEchoWorker()
    {
        const string wat = """
            (module
              (import "kite_host" "kv_set" (func $kv_set (param i32 i32 i32 i32) (result i32)))
              (import "kite_host" "kv_get" (func $kv_get (param i32 i32 i32 i32) (result i32)))
              (memory (export "memory") 1 2)
              (data (i32.const 16) "k")
              (func (export "kite_alloc") (param $len i32) (result i32)
                (i32.const 1024))
              (func (export "kite_handle") (param $ptr i32) (param $len i32) (result i64)
                (local $got i32)
                (local.set $got (call $kv_get (i32.const 16) (i32.const 1) (i32.const 4096) (i32.const 2048)))
                (if (i32.lt_s (local.get $got) (i32.const 0))
                  (then
                    (drop (call $kv_set (i32.const 16) (i32.const 1) (local.get $ptr) (local.get $len)))
                    (return
                      (i64.or
                        (i64.shl (i64.extend_i32_u (local.get $ptr)) (i64.const 32))
                        (i64.extend_i32_u (local.get $len))))))
                (i64.or
                  (i64.shl (i64.const 4096) (i64.const 32))
                  (i64.extend_i32_u (local.get $got))))
            )
            """;
        return Module.ConvertText(wat);
    }

    private static string FormatWatDataString(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            sb.Append('\\');
            sb.Append(b.ToString("x2"));
        }
        return sb.ToString();
    }
}
