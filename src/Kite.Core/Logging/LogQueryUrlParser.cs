using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using System.Web;

namespace Kite.Core.Logging;

/// <summary>
/// Shared parser and serializer for Log Store filter parameters across HTTP endpoints, <c>KiteInMemoryHost</c>, and CLI.
/// </summary>
public static class LogQueryUrlParser
{
    public static DateTimeOffset? ParseRelativeOrAbsoluteTime(string? value, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string s = value.Trim();
        if (s.Length >= 2)
        {
            char unit = char.ToLowerInvariant(s[^1]);
            if (unit is 's' or 'm' or 'h' or 'd' &&
                double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) &&
                amount >= 0)
            {
                return unit switch
                {
                    's' => nowUtc.AddSeconds(-amount),
                    'm' => nowUtc.AddMinutes(-amount),
                    'h' => nowUtc.AddHours(-amount),
                    'd' => nowUtc.AddDays(-amount),
                    _ => null
                };
            }
        }

        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
    }

    public static LogQueryRequest ParseQueryString(string rawQuery, DateTimeOffset nowUtc)
    {
        NameValueCollection q = HttpUtility.ParseQueryString(rawQuery ?? string.Empty);

        string? app = q["app"];
        if (string.IsNullOrWhiteSpace(app)) app = q["site"];

        string? levelRaw = q["minLevel"];
        if (string.IsNullOrWhiteSpace(levelRaw)) levelRaw = q["level"];

        KiteLogLevel? minLevel = string.IsNullOrWhiteSpace(levelRaw) || levelRaw.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? null
            : LogLineParser.ParseLevel(levelRaw, KiteLogLevel.Trace);

        KiteLogStreamKind? stream = null;
        string? streamRaw = q["stream"];
        if (!string.IsNullOrWhiteSpace(streamRaw) &&
            !streamRaw.Equals("all", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<KiteLogStreamKind>(streamRaw, ignoreCase: true, out KiteLogStreamKind sk))
        {
            stream = sk;
        }

        DateTimeOffset? fromUtc = ParseRelativeOrAbsoluteTime(q["from"], nowUtc)
            ?? ParseRelativeOrAbsoluteTime(q["since"], nowUtc);
        DateTimeOffset? toUtc = ParseRelativeOrAbsoluteTime(q["to"], nowUtc);

        long? afterSeq = long.TryParse(q["afterSeq"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long seqVal)
            ? seqVal
            : null;
        int limit = int.TryParse(q["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int limVal)
            ? Math.Clamp(limVal, 1, 5000)
            : 200;

        string? order = q["order"];
        bool descending = string.IsNullOrWhiteSpace(order)
            ? afterSeq is null
            : !order.Equals("asc", StringComparison.OrdinalIgnoreCase);

        return new LogQueryRequest
        {
            App = string.IsNullOrWhiteSpace(app) ? null : app.Trim(),
            Pool = string.IsNullOrWhiteSpace(q["pool"]) ? null : q["pool"]!.Trim(),
            Worker = string.IsNullOrWhiteSpace(q["worker"]) ? null : q["worker"]!.Trim(),
            Stream = stream,
            MinLevel = minLevel,
            Query = string.IsNullOrWhiteSpace(q["q"]) ? null : q["q"]!.Trim(),
            TraceId = string.IsNullOrWhiteSpace(q["traceId"]) ? null : q["traceId"]!.Trim(),
            FromUtc = fromUtc,
            ToUtc = toUtc,
            AfterSeq = afterSeq,
            Limit = limit,
            Descending = descending
        };
    }

    public static string ToQueryString(LogQueryRequest req)
    {
        var sb = new StringBuilder(128);
        void Add(string k, string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            sb.Append(sb.Length == 0 ? '?' : '&');
            sb.Append(Uri.EscapeDataString(k));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(v));
        }

        Add("app", req.App);
        Add("pool", req.Pool);
        Add("worker", req.Worker);
        if (req.Stream.HasValue) Add("stream", req.Stream.Value.ToString());
        if (req.MinLevel.HasValue) Add("minLevel", req.MinLevel.Value.ToString());
        Add("q", req.Query);
        Add("traceId", req.TraceId);
        if (req.FromUtc.HasValue) Add("from", req.FromUtc.Value.ToString("O"));
        if (req.ToUtc.HasValue) Add("to", req.ToUtc.Value.ToString("O"));
        if (req.AfterSeq.HasValue) Add("afterSeq", req.AfterSeq.Value.ToString(CultureInfo.InvariantCulture));
        Add("limit", Math.Clamp(req.Limit <= 0 ? 200 : req.Limit, 1, 5000).ToString(CultureInfo.InvariantCulture));
        Add("order", req.Descending ? "desc" : "asc");
        return sb.ToString();
    }
}
