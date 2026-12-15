using System.Collections.Concurrent;
using Kite.Core.Models;
using Kite.Grid;
using Microsoft.AspNetCore.Http;

namespace Kite.Server.Plugins;

/// <summary>
/// Runs Kite's hardened <see cref="GridWasmRuntime"/> directly inline inside the HTTP request pipeline
/// per site (no Grid Coordinator required). Supports hot-reload by file timestamp, request/response
/// header mutation (<c>X-Kite-Middleware-Action: continue</c>), path rewriting, and full response short-circuiting.
/// </summary>
public sealed class InlineWasmMiddlewareHost : IDisposable
{
    private readonly Lazy<GridWasmRuntime> _runtime = new(() => new GridWasmRuntime(64), LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly ConcurrentDictionary<string, (DateTime WriteUtc, string Sha256)> _fileIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public async ValueTask<bool> TryExecuteAsync(
        HttpContext context,
        WasmMiddlewareConfig config,
        CancellationToken ct = default)
    {
        if (_disposed || !config.Enabled || string.IsNullOrWhiteSpace(config.ModulePath))
        {
            return false;
        }

        string reqPath = context.Request.Path.Value ?? "/";
        if (config.PathPrefixes is { Count: > 0 } &&
            !config.PathPrefixes.Any(p => !string.IsNullOrWhiteSpace(p) && reqPath.StartsWith(p.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string fullPath = Path.GetFullPath(config.ModulePath);
        if (!File.Exists(fullPath))
        {
            return false;
        }

        string sha = EnsureModuleLoaded(fullPath);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in context.Request.Headers)
        {
            headers[h.Key] = h.Value.ToString();
        }

        var gridReq = new GridHttpRequest
        {
            Method = context.Request.Method,
            Path = reqPath,
            Query = context.Request.QueryString.Value ?? "",
            Headers = headers
        };

        var limits = new GridSandboxLimits(
            MaxMemoryMb: Math.Clamp(config.MaxMemoryMb, 1, 256),
            MaxFuel: Math.Max(10_000UL, config.MaxFuel),
            MaxExecutionMs: Math.Clamp(config.MaxExecutionMs, 20, 30_000));

        GridExecutionResult result = _runtime.Value.ExecuteHttp(sha, gridReq, limits, config.Capabilities);
        if (!result.Succeeded)
        {
            context.Response.StatusCode = result.Response.Status;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync($"Inline Wasm middleware error: {result.Error}", ct).ConfigureAwait(false);
            return true;
        }

        GridHttpResponse wasmResp = result.Response;
        if (wasmResp.Headers.TryGetValue("X-Kite-Middleware-Action", out string? action) &&
            string.Equals(action, "continue", StringComparison.OrdinalIgnoreCase))
        {
            const string reqPrefix = "X-Kite-Set-Req-Header-";
            const string respPrefix = "X-Kite-Set-Resp-Header-";

            foreach (var kv in wasmResp.Headers)
            {
                if (kv.Key.StartsWith(reqPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string targetHeader = kv.Key[reqPrefix.Length..];
                    if (!string.IsNullOrWhiteSpace(targetHeader))
                    {
                        context.Request.Headers[targetHeader] = kv.Value;
                    }
                }
                else if (kv.Key.StartsWith(respPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string targetHeader = kv.Key[respPrefix.Length..];
                    if (!string.IsNullOrWhiteSpace(targetHeader))
                    {
                        context.Response.Headers[targetHeader] = kv.Value;
                    }
                }
                else if (kv.Key.Equals("X-Kite-Rewrite-Path", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(kv.Value))
                {
                    context.Request.Path = kv.Value.StartsWith('/') ? kv.Value : "/" + kv.Value;
                }
            }

            context.Response.Headers["X-Kite-Wasm-Fuel"] = result.FuelConsumed.ToString();
            return false; // Continue normal Kite pipeline
        }

        // Short-circuit and serve Wasm response directly
        context.Response.StatusCode = Math.Clamp(wasmResp.Status, 100, 599);
        foreach (var kv in wasmResp.Headers)
        {
            if (!kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                !kv.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers[kv.Key] = kv.Value;
            }
        }
        context.Response.Headers["X-Kite-Wasm-Fuel"] = result.FuelConsumed.ToString();
        byte[] body = wasmResp.GetBodyBytes();
        context.Response.ContentLength = body.Length;
        if (body.Length > 0)
        {
            await context.Response.Body.WriteAsync(body, ct).ConfigureAwait(false);
        }
        return true;
    }

    private string EnsureModuleLoaded(string fullPath)
    {
        DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
        if (_fileIndex.TryGetValue(fullPath, out var cached) &&
            cached.WriteUtc == writeUtc &&
            _runtime.Value.HasCachedModule(cached.Sha256))
        {
            return cached.Sha256;
        }

        byte[] wasmBytes = File.ReadAllBytes(fullPath);
        string sha = _runtime.Value.LoadAndCacheModule(wasmBytes);
        _fileIndex[fullPath] = (writeUtc, sha);
        return sha;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_runtime.IsValueCreated)
        {
            _runtime.Value.Dispose();
        }
    }
}
