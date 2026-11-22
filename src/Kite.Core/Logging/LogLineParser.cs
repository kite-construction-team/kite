using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kite.Core.Logging;

/// <summary>
/// High-speed zero-DOM parsers for:
/// 1. Hosted worker stdout/stderr lines (structured JSON lines + plain-text severity/trace heuristics)
/// 2. Push ingestion endpoints (<c>POST /v1/ingest</c> NDJSON/JSON and <c>POST /v1/logs</c> OTLP/HTTP JSON)
/// </summary>
public static class LogLineParser
{
    public static KiteLogLevel ParseLevel(ReadOnlySpan<char> value, KiteLogLevel fallback = KiteLogLevel.Info)
    {
        ReadOnlySpan<char> trimmed = value.Trim();
        if (trimmed.IsEmpty)
        {
            return fallback;
        }

        // Numeric Pino/Bunyan levels: 10=trace, 20=debug, 30=info, 40=warn, 50=error, 60=fatal
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            return num switch
            {
                <= 10 => KiteLogLevel.Trace,
                <= 20 => KiteLogLevel.Debug,
                <= 30 => KiteLogLevel.Info,
                <= 40 => KiteLogLevel.Warning,
                <= 50 => KiteLogLevel.Error,
                _ => KiteLogLevel.Fatal
            };
        }

        if (trimmed.Equals("trace", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("trc", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("verbose", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("vrb", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Trace;

        if (trimmed.Equals("debug", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("dbg", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("dbug", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Debug;

        if (trimmed.Equals("info", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("inf", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("information", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("notice", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Info;

        if (trimmed.Equals("warn", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("wrn", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("warning", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Warning;

        if (trimmed.Equals("error", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("err", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("fail", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("severe", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Error;

        if (trimmed.Equals("fatal", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("ftl", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("crit", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("critical", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("panic", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("emerg", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Fatal;

        return fallback;
    }

    public static LogIngestItem ParseWorkerStdioLine(
        string rawLine,
        bool isStdErr,
        bool parseJsonLines,
        string app,
        string pool,
        string worker,
        int pid,
        long nowUtcTicks)
    {
        KiteLogStreamKind stream = isStdErr ? KiteLogStreamKind.Stderr : KiteLogStreamKind.Stdout;
        KiteLogLevel defaultLevel = isStdErr ? KiteLogLevel.Error : KiteLogLevel.Info;

        ReadOnlySpan<char> trimmed = rawLine.AsSpan().Trim();
        if (parseJsonLines && trimmed.Length >= 2 && trimmed[0] == '{' && trimmed[^1] == '}')
        {
            if (TryParseJsonObject(
                Encoding.UTF8.GetBytes(trimmed.ToString()),
                defaultLevel,
                stream,
                app,
                pool,
                worker,
                pid,
                nowUtcTicks,
                out LogIngestItem parsed))
            {
                return parsed;
            }
        }

        // Plain-text classification
        KiteLogLevel inferredLevel = InferPlainTextLevel(trimmed, defaultLevel);
        string? traceId = ExtractInlineTraceId(trimmed);

        return new LogIngestItem(
            nowUtcTicks,
            inferredLevel,
            stream,
            app,
            pool,
            worker,
            pid,
            traceId,
            null,
            rawLine,
            null);
    }

    public static bool TryParseJsonObject(
        ReadOnlySpan<byte> utf8Json,
        KiteLogLevel defaultLevel,
        KiteLogStreamKind defaultStream,
        string defaultApp,
        string defaultPool,
        string defaultWorker,
        int defaultPid,
        long nowUtcTicks,
        out LogIngestItem item)
    {
        item = default;
        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            long tsTicks = nowUtcTicks;
            KiteLogLevel level = defaultLevel;
            KiteLogStreamKind stream = defaultStream;
            string app = defaultApp;
            string pool = defaultPool;
            string worker = defaultWorker;
            int pid = defaultPid;
            string? traceId = null;
            string? spanId = null;
            string? message = null;
            Dictionary<string, string>? attrs = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                string propName = reader.GetString() ?? "";
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    if (propName.Equals("attributes", StringComparison.OrdinalIgnoreCase) &&
                        reader.TokenType == JsonTokenType.StartObject)
                    {
                        attrs ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.TokenType != JsonTokenType.PropertyName) continue;
                            string ak = reader.GetString() ?? "";
                            if (!reader.Read()) break;
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                            {
                                reader.Skip();
                            }
                            else
                            {
                                string? av = ReadScalarAsString(ref reader);
                                if (av is not null) attrs[ak] = av;
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                    continue;
                }

                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (propName.Equals("level", StringComparison.OrdinalIgnoreCase) ||
                    propName.Equals("lvl", StringComparison.OrdinalIgnoreCase) ||
                    propName.Equals("severity", StringComparison.OrdinalIgnoreCase) ||
                    propName.Equals("severityText", StringComparison.OrdinalIgnoreCase) ||
                    propName.Equals("logLevel", StringComparison.OrdinalIgnoreCase) ||
                    propName.Equals("@l", StringComparison.OrdinalIgnoreCase))
                {
                    string? raw = ReadScalarAsString(ref reader);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        level = ParseLevel(raw, defaultLevel);
                    }
                }
                else if (propName.Equals("message", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("msg", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("@m", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("renderedMessage", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("body", StringComparison.OrdinalIgnoreCase))
                {
                    message = ReadScalarAsString(ref reader) ?? "";
                }
                else if (propName.Equals("timestamp", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("timestampUtc", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("ts", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("time", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("@t", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long epoch))
                    {
                        tsTicks = epoch > 10_000_000_000_000L
                            ? DateTimeOffset.UnixEpoch.Ticks + epoch / 100 // microseconds -> ticks
                            : (epoch > 100_000_000_000L
                                ? DateTimeOffset.FromUnixTimeMilliseconds(epoch).UtcTicks
                                : DateTimeOffset.FromUnixTimeSeconds(epoch).UtcTicks);
                    }
                    else if (reader.TokenType == JsonTokenType.String &&
                             DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
                    {
                        tsTicks = dto.UtcTicks;
                    }
                }
                else if (propName.Equals("app", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("site", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("service", StringComparison.OrdinalIgnoreCase))
                {
                    string? s = ReadScalarAsString(ref reader);
                    if (!string.IsNullOrWhiteSpace(s)) app = s;
                }
                else if (propName.Equals("pool", StringComparison.OrdinalIgnoreCase))
                {
                    string? s = ReadScalarAsString(ref reader);
                    if (!string.IsNullOrWhiteSpace(s)) pool = s;
                }
                else if (propName.Equals("worker", StringComparison.OrdinalIgnoreCase))
                {
                    string? s = ReadScalarAsString(ref reader);
                    if (!string.IsNullOrWhiteSpace(s)) worker = s;
                }
                else if (propName.Equals("stream", StringComparison.OrdinalIgnoreCase))
                {
                    string? s = ReadScalarAsString(ref reader);
                    if (Enum.TryParse<KiteLogStreamKind>(s, ignoreCase: true, out KiteLogStreamKind sk))
                    {
                        stream = sk;
                    }
                }
                else if (propName.Equals("pid", StringComparison.OrdinalIgnoreCase) && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int parsedPid))
                {
                    pid = parsedPid;
                }
                else if (propName.Equals("traceId", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("trace_id", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("correlationId", StringComparison.OrdinalIgnoreCase))
                {
                    traceId = ReadScalarAsString(ref reader);
                }
                else if (propName.Equals("spanId", StringComparison.OrdinalIgnoreCase) ||
                         propName.Equals("span_id", StringComparison.OrdinalIgnoreCase))
                {
                    spanId = ReadScalarAsString(ref reader);
                }
                else
                {
                    string? val = ReadScalarAsString(ref reader);
                    if (val is not null)
                    {
                        attrs ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        attrs[propName] = val;
                    }
                }
            }

            if (message is null && attrs is not null && attrs.Count > 0)
            {
                message = Encoding.UTF8.GetString(utf8Json);
            }

            if (message is null)
            {
                return false;
            }

            item = new LogIngestItem(
                tsTicks,
                level,
                stream,
                app,
                pool,
                worker,
                pid,
                traceId,
                spanId,
                message,
                attrs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static List<LogIngestItem> ParseIngestBatch(
        ReadOnlySpan<byte> payload,
        string defaultApp,
        string defaultPool,
        string defaultWorker,
        int defaultPid,
        long nowUtcTicks)
    {
        var results = new List<LogIngestItem>();
        ReadOnlySpan<byte> trimmed = TrimUtf8Whitespace(payload);
        if (trimmed.IsEmpty)
        {
            return results;
        }

        // JSON array: [ {...}, {...} ]
        if (trimmed[0] == (byte)'[')
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(trimmed.ToArray());
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement elem in doc.RootElement.EnumerateArray())
                    {
                        if (elem.ValueKind == JsonValueKind.Object)
                        {
                            byte[] rawObj = Encoding.UTF8.GetBytes(elem.GetRawText());
                            if (TryParseJsonObject(rawObj, KiteLogLevel.Info, KiteLogStreamKind.App, defaultApp, defaultPool, defaultWorker, defaultPid, nowUtcTicks, out LogIngestItem item))
                            {
                                results.Add(item);
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return results;
        }

        // Single JSON object or NDJSON lines
        int start = 0;
        while (start < trimmed.Length)
        {
            int nl = trimmed.Slice(start).IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = nl < 0 ? trimmed.Slice(start) : trimmed.Slice(start, nl);
            start = nl < 0 ? trimmed.Length : start + nl + 1;

            line = TrimUtf8Whitespace(line);
            if (line.IsEmpty) continue;

            if (line[0] == (byte)'{' && TryParseJsonObject(line, KiteLogLevel.Info, KiteLogStreamKind.App, defaultApp, defaultPool, defaultWorker, defaultPid, nowUtcTicks, out LogIngestItem parsed))
            {
                results.Add(parsed);
            }
            else if (trimmed[0] != (byte)'{')
            {
                string text = Encoding.UTF8.GetString(line);
                results.Add(new LogIngestItem(
                    nowUtcTicks,
                    InferPlainTextLevel(text.AsSpan(), KiteLogLevel.Info),
                    KiteLogStreamKind.App,
                    defaultApp,
                    defaultPool,
                    defaultWorker,
                    defaultPid,
                    ExtractInlineTraceId(text.AsSpan()),
                    null,
                    text,
                    null));
            }
        }

        // Handle multi-line pretty JSON single object fallback
        if (results.Count == 0 && trimmed[0] == (byte)'{' &&
            TryParseJsonObject(trimmed, KiteLogLevel.Info, KiteLogStreamKind.App, defaultApp, defaultPool, defaultWorker, defaultPid, nowUtcTicks, out LogIngestItem single))
        {
            results.Add(single);
        }

        return results;
    }

    public static List<LogIngestItem> ParseOtlpLogsJson(
        ReadOnlySpan<byte> utf8Json,
        string fallbackApp,
        string fallbackPool,
        long nowUtcTicks)
    {
        var results = new List<LogIngestItem>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json.ToArray());
            if (!doc.RootElement.TryGetProperty("resourceLogs", out JsonElement resourceLogs) ||
                resourceLogs.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (JsonElement rl in resourceLogs.EnumerateArray())
            {
                string serviceApp = fallbackApp;
                string pool = fallbackPool;
                var resourceAttrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (rl.TryGetProperty("resource", out JsonElement resEl) &&
                    resEl.TryGetProperty("attributes", out JsonElement rAttrs) &&
                    rAttrs.ValueKind == JsonValueKind.Array)
                {
                    ReadOtlpKeyValues(rAttrs, resourceAttrs);
                    if (resourceAttrs.TryGetValue("kite.app", out string? ka) && !string.IsNullOrWhiteSpace(ka))
                        serviceApp = ka;
                    else if (resourceAttrs.TryGetValue("service.name", out string? sn) && !string.IsNullOrWhiteSpace(sn))
                        serviceApp = sn;
                    if (resourceAttrs.TryGetValue("kite.pool", out string? kp) && !string.IsNullOrWhiteSpace(kp))
                        pool = kp;
                }

                if (!rl.TryGetProperty("scopeLogs", out JsonElement scopeLogs) || scopeLogs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement sl in scopeLogs.EnumerateArray())
                {
                    if (!sl.TryGetProperty("logRecords", out JsonElement logRecords) || logRecords.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (JsonElement lr in logRecords.EnumerateArray())
                    {
                        long tsTicks = nowUtcTicks;
                        if (lr.TryGetProperty("timeUnixNano", out JsonElement tNano))
                        {
                            string? rawNano = tNano.ValueKind == JsonValueKind.String ? tNano.GetString() : tNano.GetRawText();
                            if (long.TryParse(rawNano, NumberStyles.Integer, CultureInfo.InvariantCulture, out long nanos) && nanos > 0)
                            {
                                tsTicks = DateTimeOffset.UnixEpoch.Ticks + (nanos / 100);
                            }
                        }

                        KiteLogLevel level = KiteLogLevel.Info;
                        if (lr.TryGetProperty("severityNumber", out JsonElement sevNum) && sevNum.TryGetInt32(out int snInt))
                        {
                            level = snInt switch
                            {
                                <= 4 => KiteLogLevel.Trace,
                                <= 8 => KiteLogLevel.Debug,
                                <= 12 => KiteLogLevel.Info,
                                <= 16 => KiteLogLevel.Warning,
                                <= 20 => KiteLogLevel.Error,
                                _ => KiteLogLevel.Fatal
                            };
                        }
                        if (lr.TryGetProperty("severityText", out JsonElement sevTxt) && sevTxt.ValueKind == JsonValueKind.String)
                        {
                            level = ParseLevel(sevTxt.GetString(), level);
                        }

                        string message = "";
                        if (lr.TryGetProperty("body", out JsonElement bodyEl))
                        {
                            message = bodyEl.ValueKind == JsonValueKind.String
                                ? (bodyEl.GetString() ?? "")
                                : (bodyEl.TryGetProperty("stringValue", out JsonElement sv) ? (sv.GetString() ?? "") : bodyEl.GetRawText());
                        }

                        string? traceId = lr.TryGetProperty("traceId", out JsonElement tidEl) && tidEl.ValueKind == JsonValueKind.String ? tidEl.GetString() : null;
                        string? spanId = lr.TryGetProperty("spanId", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String ? sidEl.GetString() : null;

                        Dictionary<string, string>? attrs = resourceAttrs.Count > 0
                            ? new Dictionary<string, string>(resourceAttrs, StringComparer.OrdinalIgnoreCase)
                            : null;
                        if (lr.TryGetProperty("attributes", out JsonElement lrAttrs) && lrAttrs.ValueKind == JsonValueKind.Array)
                        {
                            attrs ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            ReadOtlpKeyValues(lrAttrs, attrs);
                        }

                        results.Add(new LogIngestItem(
                            tsTicks,
                            level,
                            KiteLogStreamKind.App,
                            serviceApp,
                            pool,
                            "otlp",
                            0,
                            string.IsNullOrWhiteSpace(traceId) ? null : traceId,
                            string.IsNullOrWhiteSpace(spanId) ? null : spanId,
                            message,
                            attrs));
                    }
                }
            }
        }
        catch
        {
        }
        return results;
    }

    private static void ReadOtlpKeyValues(JsonElement arr, Dictionary<string, string> target)
    {
        foreach (JsonElement kv in arr.EnumerateArray())
        {
            if (!kv.TryGetProperty("key", out JsonElement kEl) || kEl.ValueKind != JsonValueKind.String) continue;
            string key = kEl.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(key) || !kv.TryGetProperty("value", out JsonElement vEl)) continue;

            string? val = vEl.ValueKind switch
            {
                JsonValueKind.String => vEl.GetString(),
                JsonValueKind.Object when vEl.TryGetProperty("stringValue", out JsonElement sv) => sv.GetString(),
                JsonValueKind.Object when vEl.TryGetProperty("intValue", out JsonElement iv) => iv.ToString(),
                JsonValueKind.Object when vEl.TryGetProperty("doubleValue", out JsonElement dv) => dv.ToString(),
                JsonValueKind.Object when vEl.TryGetProperty("boolValue", out JsonElement bv) => bv.ToString(),
                _ => vEl.GetRawText()
            };
            if (val is not null)
            {
                target[key] = val;
            }
        }
    }

    private static KiteLogLevel InferPlainTextLevel(ReadOnlySpan<char> line, KiteLogLevel fallback)
    {
        if (line.Contains("FATAL", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("CRITICAL", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("PANIC:", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Fatal;

        if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Traceback (most recent", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[ERR]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("fail:", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Error;

        if (line.Contains("WARN", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[WRN]", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Warning;

        if (line.Contains("[DBG]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("DEBUG", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Debug;

        if (line.Contains("[TRC]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("TRACE:", StringComparison.OrdinalIgnoreCase))
            return KiteLogLevel.Trace;

        return fallback;
    }

    private static readonly SearchValues<char> TraceIdDelimiters = SearchValues.Create(" ,;])\"'");

    private static string? ExtractInlineTraceId(ReadOnlySpan<char> line)
    {
        int idx = line.IndexOf("traceId=", StringComparison.OrdinalIgnoreCase);
        int offset = 8;
        if (idx < 0)
        {
            idx = line.IndexOf("trace_id=", StringComparison.OrdinalIgnoreCase);
            offset = 9;
        }
        if (idx < 0)
        {
            return null;
        }

        ReadOnlySpan<char> rest = line.Slice(idx + offset);
        int end = rest.IndexOfAny(TraceIdDelimiters);
        ReadOnlySpan<char> token = end >= 0 ? rest.Slice(0, end) : rest;
        return token.IsEmpty ? null : token.ToString();
    }

    private static string? ReadScalarAsString(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Number => reader.TryGetInt64(out long l)
            ? l.ToString(CultureInfo.InvariantCulture)
            : (reader.TryGetDouble(out double d) ? d.ToString(CultureInfo.InvariantCulture) : null),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => null
    };

    private static ReadOnlySpan<byte> TrimUtf8Whitespace(ReadOnlySpan<byte> s)
    {
        int start = 0;
        while (start < s.Length && s[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            start++;
        }
        int end = s.Length - 1;
        while (end >= start && s[end] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            end--;
        }
        return start > end ? ReadOnlySpan<byte>.Empty : s.Slice(start, end - start + 1);
    }
}
