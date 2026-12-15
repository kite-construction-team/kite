using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Kite.Grid;

/// <summary>
/// Fluent builder for constructing HTTP requests to dispatch to Kite Grid WebAssembly workers
/// (either locally via <see cref="GridWasmRuntime"/> or remotely via <see cref="KiteGridClient"/>).
/// </summary>
public sealed class GridRequestBuilder
{
    private readonly string _method;
    private readonly string _path;
    private readonly List<KeyValuePair<string, string>> _queryParams = [];
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? _body;

    internal GridRequestBuilder(string method, string path)
    {
        _method = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        string p = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        _path = p.StartsWith('/') ? p : "/" + p;
    }

    public GridRequestBuilder Query(string name, string value)
    {
        _queryParams.Add(new KeyValuePair<string, string>(name, value));
        return this;
    }

    public GridRequestBuilder Header(string name, string value)
    {
        _headers[name] = value;
        return this;
    }

    public GridRequestBuilder TextBody(string text, string contentType = "text/plain; charset=utf-8")
    {
        _body = Encoding.UTF8.GetBytes(text);
        _headers["Content-Type"] = contentType;
        return this;
    }

    public GridRequestBuilder JsonBody(string rawJson)
    {
        _body = Encoding.UTF8.GetBytes(rawJson);
        _headers["Content-Type"] = "application/json; charset=utf-8";
        return this;
    }

    public GridRequestBuilder JsonBody<T>(T payload, JsonTypeInfo<T> typeInfo)
    {
        _body = JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
        _headers["Content-Type"] = "application/json; charset=utf-8";
        return this;
    }

    public GridRequestBuilder BytesBody(ReadOnlySpan<byte> bytes, string contentType = "application/octet-stream")
    {
        _body = bytes.ToArray();
        _headers["Content-Type"] = contentType;
        return this;
    }

    public GridHttpRequest Build()
    {
        string query = "";
        if (_queryParams.Count > 0)
        {
            var sb = new StringBuilder("?");
            for (int i = 0; i < _queryParams.Count; i++)
            {
                if (i > 0) sb.Append('&');
                sb.Append(Uri.EscapeDataString(_queryParams[i].Key));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(_queryParams[i].Value));
            }
            query = sb.ToString();
        }

        return new GridHttpRequest
        {
            Method = _method,
            Path = _path,
            Query = query,
            Headers = new Dictionary<string, string>(_headers, StringComparer.OrdinalIgnoreCase),
            BodyBase64 = _body is { Length: > 0 } ? Convert.ToBase64String(_body) : null
        };
    }

    public static implicit operator GridHttpRequest(GridRequestBuilder builder) => builder.Build();
}

/// <summary>
/// Convenience factory for <see cref="GridRequestBuilder"/>.
/// </summary>
public static class GridRequest
{
    public static GridRequestBuilder Get(string path = "/") => new("GET", path);
    public static GridRequestBuilder Post(string path = "/") => new("POST", path);
    public static GridRequestBuilder Put(string path = "/") => new("PUT", path);
    public static GridRequestBuilder Delete(string path = "/") => new("DELETE", path);
    public static GridRequestBuilder Method(string method, string path = "/") => new(method, path);
}

/// <summary>
/// Result returned by <see cref="KiteGridClient.InvokeAsync"/> including HTTP payload and execution telemetry headers.
/// </summary>
public sealed class GridInvokeResult
{
    public required int StatusCode { get; init; }
    public required byte[] Body { get; init; }
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    public string? NodeId { get; init; }
    public string? Region { get; init; }
    public string? CryptoSuite { get; init; }
    public double? DurationMs { get; init; }
    public ulong? FuelConsumed { get; init; }

    public bool IsSuccessStatusCode => StatusCode is >= 200 and <= 299;
    public string BodyText => Encoding.UTF8.GetString(Body);

    public T? ReadJson<T>(JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(Body, typeInfo);
}

/// <summary>
/// Typed .NET client for deploying signed Wasm workers, querying live nodes, and invoking
/// distributed HTTP edge compute requests against a Kite Grid Coordinator.
/// </summary>
public sealed class KiteGridClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string? _joinToken;

    public KiteGridClient(string coordinatorUrl, string? joinToken = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(coordinatorUrl))
        {
            throw new ArgumentException("Coordinator URL is required.", nameof(coordinatorUrl));
        }

        _baseUrl = NormalizeHttpBaseUrl(coordinatorUrl);
        _joinToken = string.IsNullOrWhiteSpace(joinToken) ? null : joinToken.Trim();
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public Task<GridInvokeResult> InvokeAsync(
        string workerSlug,
        GridRequestBuilder requestBuilder,
        string? preferredRegion = null,
        CancellationToken ct = default) =>
        InvokeAsync(workerSlug, requestBuilder.Build(), preferredRegion, ct);

    public async Task<GridInvokeResult> InvokeAsync(
        string workerSlug,
        GridHttpRequest request,
        string? preferredRegion = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerSlug);
        ArgumentNullException.ThrowIfNull(request);

        string slug = workerSlug.Trim().Trim('/');
        string subPath = string.IsNullOrWhiteSpace(request.Path) || request.Path == "/"
            ? ""
            : (request.Path.StartsWith('/') ? request.Path : "/" + request.Path);
        string query = string.IsNullOrEmpty(request.Query)
            ? ""
            : (request.Query.StartsWith('?') ? request.Query : "?" + request.Query);

        string targetUrl = $"{_baseUrl}/{Uri.EscapeDataString(slug)}{subPath}{query}";
        using var httpReq = new HttpRequestMessage(new HttpMethod(request.Method), targetUrl);

        if (!string.IsNullOrWhiteSpace(preferredRegion))
        {
            httpReq.Headers.TryAddWithoutValidation("X-Kite-Grid-Region", preferredRegion.Trim());
        }

        byte[] bodyBytes = request.GetBodyBytes();
        string? contentType = null;
        foreach (var kv in request.Headers)
        {
            if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = kv.Value;
            }
            else
            {
                httpReq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        if (bodyBytes.Length > 0)
        {
            httpReq.Content = new ByteArrayContent(bodyBytes);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                httpReq.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
        }

        using HttpResponseMessage resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
        byte[] respBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in resp.Headers)
        {
            respHeaders[h.Key] = string.Join(", ", h.Value);
        }
        foreach (var h in resp.Content.Headers)
        {
            respHeaders[h.Key] = string.Join(", ", h.Value);
        }

        respHeaders.TryGetValue("X-Kite-Grid-Node", out string? nodeId);
        respHeaders.TryGetValue("X-Kite-Grid-Region", out string? region);
        respHeaders.TryGetValue("X-Kite-Grid-Crypto", out string? cryptoSuite);
        double? durationMs = respHeaders.TryGetValue("X-Kite-Grid-Duration-Ms", out string? durStr) &&
            double.TryParse(durStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
            ? d
            : null;
        ulong? fuel = respHeaders.TryGetValue("X-Kite-Grid-Fuel", out string? fuelStr) &&
            ulong.TryParse(fuelStr, out ulong f)
            ? f
            : null;

        return new GridInvokeResult
        {
            StatusCode = (int)resp.StatusCode,
            Body = respBytes,
            Headers = respHeaders,
            NodeId = nodeId,
            Region = region,
            CryptoSuite = cryptoSuite,
            DurationMs = durationMs,
            FuelConsumed = fuel
        };
    }

    public async Task<GridModuleInfo> DeployModuleAsync(
        string workerSlug,
        byte[] wasmBytes,
        string? signingPrivateKeyPem = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerSlug);
        ArgumentNullException.ThrowIfNull(wasmBytes);

        string uploadUrl = $"{_baseUrl}/__kite/grid/modules?name={Uri.EscapeDataString(workerSlug.Trim())}";
        using var req = new HttpRequestMessage(HttpMethod.Post, uploadUrl)
        {
            Content = new ByteArrayContent(wasmBytes)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/wasm");
        if (_joinToken is not null)
        {
            req.Headers.Add("X-Kite-Grid-Token", _joinToken);
        }

        if (!string.IsNullOrWhiteSpace(signingPrivateKeyPem))
        {
            (string sigB64, string pubB64) = GridCrypto.SignModule(wasmBytes, signingPrivateKeyPem);
            req.Headers.Add("X-Kite-Grid-Signature", sigB64);
            req.Headers.Add("X-Kite-Grid-PublicKey", pubB64);
        }

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Kite Grid deploy failed ({(int)resp.StatusCode}): {body}");
        }

        return JsonSerializer.Deserialize(body, GridJsonContext.Default.GridModuleInfo)
            ?? throw new InvalidOperationException("Coordinator returned an empty module metadata response.");
    }

    public async Task<GridMapResponse> MapAsync(
        string workerSlug,
        IEnumerable<GridHttpRequest> items,
        string? preferredRegion = null,
        int maxParallelism = 16,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerSlug);
        ArgumentNullException.ThrowIfNull(items);

        var payload = new GridMapRequest
        {
            Items = items.ToList(),
            PreferredRegion = preferredRegion,
            MaxParallelism = maxParallelism
        };

        string url = $"{_baseUrl}/__kite/grid/map/{Uri.EscapeDataString(workerSlug.Trim().Trim('/'))}";
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, GridJsonContext.Default.GridMapRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(jsonBytes)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (_joinToken is not null)
        {
            req.Headers.Add("X-Kite-Grid-Token", _joinToken);
        }

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Kite Grid map failed ({(int)resp.StatusCode}): {body}");
        }

        return JsonSerializer.Deserialize(body, GridJsonContext.Default.GridMapResponse)
            ?? throw new InvalidOperationException("Coordinator returned an empty map response.");
    }

    public async Task<GridCoordinatorStatus> GetStatusAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/__kite/grid/status");
        if (_joinToken is not null)
        {
            req.Headers.Add("X-Kite-Grid-Token", _joinToken);
        }

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, GridJsonContext.Default.GridCoordinatorStatus)
            ?? new GridCoordinatorStatus();
    }

    public async Task<IReadOnlyList<GridNodeInfo>> GetNodesAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/__kite/grid/nodes");
        if (_joinToken is not null)
        {
            req.Headers.Add("X-Kite-Grid-Token", _joinToken);
        }

        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, GridJsonContext.Default.ListGridNodeInfo) ?? [];
    }

    private static string NormalizeHttpBaseUrl(string url)
    {
        string trimmed = url.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/__kite/grid/ws", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/__kite/grid/ws".Length];
        }
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed["ws://".Length..];
        }
        else if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed["wss://".Length..];
        }
        return trimmed;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
