using System.Text.Json.Serialization;

namespace Kite.Core.Logging;

[JsonConverter(typeof(JsonStringEnumConverter<KiteLogLevel>))]
public enum KiteLogLevel : byte
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4,
    Fatal = 5
}

[JsonConverter(typeof(JsonStringEnumConverter<KiteLogStreamKind>))]
public enum KiteLogStreamKind : byte
{
    Stdout = 0,
    Stderr = 1,
    App = 2,
    Access = 3,
    System = 4
}

public interface IKiteLogSink
{
    bool TryIngest(in LogIngestItem item);
}

public readonly record struct LogIngestItem(
    long TimestampUtcTicks,
    KiteLogLevel Level,
    KiteLogStreamKind Stream,
    string App,
    string Pool,
    string Worker,
    int Pid,
    string? TraceId,
    string? SpanId,
    string Message,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed class LogIngestRequestRecord
{
    public DateTimeOffset? TimestampUtc { get; set; }
    public string? Level { get; set; }
    public string? Stream { get; set; }
    public string? App { get; set; }
    public string? Pool { get; set; }
    public string? Worker { get; set; }
    public int? Pid { get; set; }
    public string? TraceId { get; set; }
    public string? SpanId { get; set; }
    public string Message { get; set; } = "";
    public Dictionary<string, string>? Attributes { get; set; }
}

public sealed class LogIngestAck
{
    public int Accepted { get; set; }
    public int Dropped { get; set; }
}

public sealed class LogRecordView
{
    public long Seq { get; set; }
    public DateTimeOffset TimestampUtc { get; set; }
    public KiteLogLevel Level { get; set; } = KiteLogLevel.Info;
    public KiteLogStreamKind Stream { get; set; } = KiteLogStreamKind.Stdout;
    public string App { get; set; } = "";
    public string Pool { get; set; } = "";
    public string Worker { get; set; } = "";
    public int Pid { get; set; }
    public string? TraceId { get; set; }
    public string? SpanId { get; set; }
    public string Message { get; set; } = "";
    public Dictionary<string, string>? Attributes { get; set; }
}

public sealed class LogQueryRequest
{
    public string? App { get; set; }
    public string? Pool { get; set; }
    public string? Worker { get; set; }
    public KiteLogStreamKind? Stream { get; set; }
    public KiteLogLevel? MinLevel { get; set; }
    public string? Query { get; set; }
    public string? TraceId { get; set; }
    public DateTimeOffset? FromUtc { get; set; }
    public DateTimeOffset? ToUtc { get; set; }
    public long? AfterSeq { get; set; }
    public int Limit { get; set; } = 200;
    public bool Descending { get; set; } = true;
}

public sealed class LogQueryResponse
{
    public List<LogRecordView> Records { get; set; } = [];
    public int TotalMatched { get; set; }
    public int ScannedBlocks { get; set; }
    public int SkippedBlocks { get; set; }
    public int ScannedSegments { get; set; }
    public double QueryDurationMs { get; set; }
    public long NextAfterSeq { get; set; }
    public bool Truncated { get; set; }
    public LogStoreStats? Stats { get; set; }
}

public sealed class LogStoreStats
{
    public long TotalRecords { get; set; }
    public long DroppedRecords { get; set; }
    public long RawBytes { get; set; }
    public long CompressedBytes { get; set; }
    public double CompressionRatio { get; set; }
    public int SegmentCount { get; set; }
    public int SealedSegmentCount { get; set; }
    public int BlockCount { get; set; }
    public int ActiveHotRecords { get; set; }
    public int QueueDepth { get; set; }
    public long LatestSeq { get; set; }
    public DateTimeOffset? OldestTimestampUtc { get; set; }
    public DateTimeOffset? NewestTimestampUtc { get; set; }
    public List<AppLogCount> PerAppCounts { get; set; } = [];
    public string? EndpointHttpUrl { get; set; }
    public string? EndpointUnixSocket { get; set; }
}

public sealed class AppLogCount
{
    public string App { get; set; } = "";
    public long TotalCount { get; set; }
    public long ErrorCount { get; set; }
}

public sealed class LogStoreEndpointDescriptor
{
    public int Pid { get; set; }
    public string HttpUrl { get; set; } = "";
    public string IngestUrl { get; set; } = "";
    public string OtlpLogsUrl { get; set; } = "";
    public string QueryUrl { get; set; } = "";
    public string TailUrl { get; set; } = "";
    public string? UnixSocketPath { get; set; }
    public bool RequiresAuth { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
