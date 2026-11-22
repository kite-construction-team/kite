using System.Text.Json.Serialization;
using Kite.Core.Logging;

namespace Kite.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LogIngestRequestRecord))]
[JsonSerializable(typeof(List<LogIngestRequestRecord>))]
[JsonSerializable(typeof(LogIngestAck))]
[JsonSerializable(typeof(LogRecordView))]
[JsonSerializable(typeof(List<LogRecordView>))]
[JsonSerializable(typeof(LogQueryRequest))]
[JsonSerializable(typeof(LogQueryResponse))]
[JsonSerializable(typeof(LogStoreStats))]
[JsonSerializable(typeof(AppLogCount))]
[JsonSerializable(typeof(LogStoreEndpointDescriptor))]
public partial class LogStoreJsonContext : JsonSerializerContext
{
}
