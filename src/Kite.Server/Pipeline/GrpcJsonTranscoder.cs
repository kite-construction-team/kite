using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kite.Core.Models;
using Microsoft.AspNetCore.Http;

namespace Kite.Server.Pipeline;

/// <summary>
/// Pure-.NET HTTP/REST JSON to gRPC (HTTP/2 length-prefixed frame) transcoder:
/// matches declarative REST path templates (e.g. <c>/v1/users/{id}</c>), merges path/query parameters
/// into the JSON body, encodes a standard 5-byte gRPC frame (<c>[0x00][uint32 BE len][payload]</c>),
/// invokes the backend <c>/{service}/{method}</c> over HTTP/2, and maps <c>grpc-status</c> trailers to HTTP status codes.
/// </summary>
public static class GrpcJsonTranscoder
{
    private static readonly HttpClient GrpcHttp2Client = new(new SocketsHttpHandler
    {
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    });

    public static bool TryMatchRule(
        IReadOnlyList<GrpcTranscodeRuleConfig> rules,
        string method,
        string requestPath,
        out GrpcTranscodeRuleConfig? matchedRule,
        out Dictionary<string, string> pathParams)
    {
        matchedRule = null;
        pathParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (GrpcTranscodeRuleConfig rule in rules)
        {
            if (!rule.Enabled) continue;
            if (!string.IsNullOrWhiteSpace(rule.HttpMethod) &&
                !rule.HttpMethod.Equals("*", StringComparison.Ordinal) &&
                !rule.HttpMethod.Equals(method, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryMatchPathTemplate(rule.HttpPathPattern, requestPath, pathParams))
            {
                matchedRule = rule;
                return true;
            }
            pathParams.Clear();
        }

        return false;
    }

    public static bool TryMatchPathTemplate(string template, string actualPath, Dictionary<string, string> extracted)
    {
        string[] tplSegs = template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] actSegs = actualPath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (tplSegs.Length != actSegs.Length)
        {
            return false;
        }

        for (int i = 0; i < tplSegs.Length; i++)
        {
            string t = tplSegs[i];
            if (t.Length >= 3 && t[0] == '{' && t[^1] == '}')
            {
                extracted[t[1..^1]] = Uri.UnescapeDataString(actSegs[i]);
            }
            else if (!string.Equals(t, actSegs[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    public static byte[] EncodeGrpcFrame(ReadOnlySpan<byte> messagePayload)
    {
        byte[] frame = new byte[5 + messagePayload.Length];
        frame[0] = 0x00; // uncompressed
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)messagePayload.Length);
        messagePayload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    public static bool TryDecodeGrpcFrame(ReadOnlySpan<byte> frameBytes, out byte[] payload)
    {
        payload = [];
        if (frameBytes.Length < 5)
        {
            return false;
        }

        uint len = BinaryPrimitives.ReadUInt32BigEndian(frameBytes.Slice(1, 4));
        if (5 + (long)len > frameBytes.Length)
        {
            return false;
        }

        payload = frameBytes.Slice(5, (int)len).ToArray();
        return true;
    }

    public static int MapGrpcStatusToHttpStatus(int grpcStatus) => grpcStatus switch
    {
        0 => StatusCodes.Status200OK,                  // OK
        1 => 499,                                      // CANCELLED
        3 => StatusCodes.Status400BadRequest,          // INVALID_ARGUMENT
        4 => StatusCodes.Status504GatewayTimeout,      // DEADLINE_EXCEEDED
        5 => StatusCodes.Status404NotFound,            // NOT_FOUND
        6 => StatusCodes.Status409Conflict,            // ALREADY_EXISTS
        7 => StatusCodes.Status403Forbidden,           // PERMISSION_DENIED
        8 => StatusCodes.Status429TooManyRequests,     // RESOURCE_EXHAUSTED
        9 => StatusCodes.Status400BadRequest,          // FAILED_PRECONDITION
        11 => StatusCodes.Status400BadRequest,         // OUT_OF_RANGE
        12 => StatusCodes.Status501NotImplemented,     // UNIMPLEMENTED
        14 => StatusCodes.Status503ServiceUnavailable, // UNAVAILABLE
        16 => StatusCodes.Status401Unauthorized,       // UNAUTHENTICATED
        _ => StatusCodes.Status500InternalServerError
    };

    public static async ValueTask<bool> TryTranscodeAsync(
        HttpContext context,
        IReadOnlyList<GrpcTranscodeRuleConfig> rules,
        HttpClient? httpClientOverride = null,
        CancellationToken ct = default)
    {
        if (rules.Count == 0)
        {
            return false;
        }

        string path = context.Request.Path.Value ?? "/";
        if (!TryMatchRule(rules, context.Request.Method, path, out GrpcTranscodeRuleConfig? rule, out Dictionary<string, string> pathParams) ||
            rule is null)
        {
            return false;
        }

        using var ms = new MemoryStream();
        await context.Request.Body.CopyToAsync(ms, ct).ConfigureAwait(false);
        byte[] bodyBytes = ms.ToArray();
        byte[] mergedJson = MergePathParamsIntoJson(bodyBytes, pathParams);
        byte[] grpcFrame = EncodeGrpcFrame(mergedJson);

        string targetUrl = $"{rule.UpstreamAddress.TrimEnd('/')}/{rule.GrpcService.Trim('/')}/{rule.GrpcMethod.Trim('/')}";
        using var req = new HttpRequestMessage(HttpMethod.Post, targetUrl)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ByteArrayContent(grpcFrame)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+json");
        req.Headers.TryAddWithoutValidation("TE", "trailers");
        if (context.Request.Headers.TryGetValue("Authorization", out var auth))
        {
            req.Headers.TryAddWithoutValidation("Authorization", auth.ToArray());
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Clamp(rule.TimeoutMilliseconds, 250, 120_000));

        HttpClient client = httpClientOverride ?? GrpcHttp2Client;
        using HttpResponseMessage resp = await client.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
        byte[] respBytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);

        int grpcStatus = 0;
        if (resp.TrailingHeaders.TryGetValues("grpc-status", out var trailStatus) && int.TryParse(trailStatus.FirstOrDefault(), out int ts))
        {
            grpcStatus = ts;
        }
        else if (resp.Headers.TryGetValues("grpc-status", out var hdrStatus) && int.TryParse(hdrStatus.FirstOrDefault(), out int hs))
        {
            grpcStatus = hs;
        }

        string? grpcMessage = null;
        if (resp.TrailingHeaders.TryGetValues("grpc-message", out var trailMsg)) grpcMessage = trailMsg.FirstOrDefault();
        else if (resp.Headers.TryGetValues("grpc-message", out var hdrMsg)) grpcMessage = hdrMsg.FirstOrDefault();

        context.Response.StatusCode = MapGrpcStatusToHttpStatus(grpcStatus);
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["X-Kite-Grpc-Status"] = grpcStatus.ToString();

        if (grpcStatus != 0)
        {
            string errJson = $$"""{"grpcStatus":{{grpcStatus}},"message":{{JsonSerializer.Serialize(Uri.UnescapeDataString(grpcMessage ?? "gRPC error"))}}}""";
            await context.Response.WriteAsync(errJson, ct).ConfigureAwait(false);
            return true;
        }

        byte[] outJson = TryDecodeGrpcFrame(respBytes, out byte[] decoded) ? decoded : respBytes;
        context.Response.ContentLength = outJson.Length;
        if (outJson.Length > 0)
        {
            await context.Response.Body.WriteAsync(outJson, ct).ConfigureAwait(false);
        }
        return true;
    }

    public static byte[] MergePathParamsIntoJson(byte[] existingJsonBytes, Dictionary<string, string> pathParams)
    {
        if (pathParams.Count == 0)
        {
            return existingJsonBytes.Length > 0 ? existingJsonBytes : "{}"u8.ToArray();
        }

        var merged = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (existingJsonBytes.Length > 0)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(existingJsonBytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                    {
                        merged[p.Name] = p.Value.Clone();
                    }
                }
            }
            catch
            {
            }
        }

        using var outMs = new MemoryStream();
        using (var writer = new Utf8JsonWriter(outMs))
        {
            writer.WriteStartObject();
            foreach (var kv in merged)
            {
                if (!pathParams.ContainsKey(kv.Key))
                {
                    writer.WritePropertyName(kv.Key);
                    kv.Value.WriteTo(writer);
                }
            }
            foreach (var kv in pathParams)
            {
                writer.WriteString(kv.Key, kv.Value);
            }
            writer.WriteEndObject();
        }
        return outMs.ToArray();
    }
}
