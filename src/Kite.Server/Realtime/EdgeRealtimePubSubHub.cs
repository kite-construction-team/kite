using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kite.Core.Models;
using Microsoft.AspNetCore.Http;

namespace Kite.Server.Realtime;

public sealed record RealtimeEvent(long Id, string Topic, string EventType, string Data, DateTimeOffset PublishedAtUtc);

/// <summary>
/// Built-in Mercure/Centrifugo-style edge Pub-Sub hub handling massive SSE (<c>/subscribe</c>) and
/// WebSocket (<c>/ws</c>) fan-out with wildcard topic filters, <c>Last-Event-ID</c> replay buffers,
/// and Bearer-authenticated HTTP publishing (<c>POST /publish</c>).
/// </summary>
public sealed class EdgeRealtimePubSubHub
{
    private sealed class Subscriber(string id, string pattern, Channel<RealtimeEvent> channel)
    {
        public string Id { get; } = id;
        public string Pattern { get; } = pattern;
        public Channel<RealtimeEvent> Channel { get; } = channel;
    }

    private sealed class TopicHistory
    {
        public readonly object Sync = new();
        public readonly Queue<RealtimeEvent> Events = new();
    }

    private readonly ConcurrentDictionary<string, Subscriber> _subscribers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TopicHistory> _history = new(StringComparer.OrdinalIgnoreCase);
    private long _eventSeq;
    private long _totalPublished;

    public int ActiveSubscriberCount => _subscribers.Count;
    public long TotalPublishedEvents => Interlocked.Read(ref _totalPublished);

    public RealtimeEvent Publish(string topic, string data, string eventType = "message", int replayCapacity = 64)
    {
        string normTopic = string.IsNullOrWhiteSpace(topic) ? "default" : topic.Trim();
        long id = Interlocked.Increment(ref _eventSeq);
        Interlocked.Increment(ref _totalPublished);
        var evt = new RealtimeEvent(id, normTopic, string.IsNullOrWhiteSpace(eventType) ? "message" : eventType.Trim(), data, DateTimeOffset.UtcNow);

        if (replayCapacity > 0)
        {
            TopicHistory hist = _history.GetOrAdd(normTopic, static _ => new TopicHistory());
            lock (hist.Sync)
            {
                hist.Events.Enqueue(evt);
                while (hist.Events.Count > replayCapacity)
                {
                    hist.Events.Dequeue();
                }
            }
        }

        foreach (Subscriber sub in _subscribers.Values)
        {
            if (TopicMatches(sub.Pattern, normTopic))
            {
                sub.Channel.Writer.TryWrite(evt);
            }
        }

        return evt;
    }

    public List<RealtimeEvent> GetReplayEvents(string topicPattern, long afterEventId)
    {
        var matches = new List<RealtimeEvent>();
        foreach (KeyValuePair<string, TopicHistory> kv in _history)
        {
            if (!TopicMatches(topicPattern, kv.Key)) continue;
            lock (kv.Value.Sync)
            {
                foreach (RealtimeEvent e in kv.Value.Events)
                {
                    if (e.Id > afterEventId)
                    {
                        matches.Add(e);
                    }
                }
            }
        }
        matches.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return matches;
    }

    public async ValueTask<bool> TryHandleRequestAsync(HttpContext context, RealtimeHubConfig config)
    {
        if (!config.Enabled)
        {
            return false;
        }

        string prefix = string.IsNullOrWhiteSpace(config.PathPrefix) ? "/__kite/realtime" : config.PathPrefix.TrimEnd('/');
        string path = context.Request.Path.Value ?? "/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string subPath = path[prefix.Length..];
        if (subPath.Equals("/publish", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePublishAsync(context, config).ConfigureAwait(false);
            return true;
        }

        if (subPath.Equals("/subscribe", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(context.Request.Method))
        {
            await HandleSseSubscribeAsync(context, config).ConfigureAwait(false);
            return true;
        }

        if (subPath.Equals("/ws", StringComparison.OrdinalIgnoreCase) && context.WebSockets.IsWebSocketRequest)
        {
            await HandleWebSocketSubscribeAsync(context, config).ConfigureAwait(false);
            return true;
        }

        if (subPath.Equals("/stats", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            string json = $$"""{"activeSubscribers":{{_subscribers.Count}},"totalPublished":{{TotalPublishedEvents}},"topics":{{_history.Count}}}""";
            await context.Response.WriteAsync(json, context.RequestAborted).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private async Task HandlePublishAsync(HttpContext context, RealtimeHubConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.PublishBearerToken))
        {
            string? auth = context.Request.Headers.Authorization.FirstOrDefault();
            string? presented = auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth["Bearer ".Length..].Trim()
                : context.Request.Headers["X-Kite-Realtime-Token"].FirstOrDefault();

            if (!FixedTimeEquals(presented, config.PublishBearerToken))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        string topic = context.Request.Query["topic"].FirstOrDefault() ?? "default";
        string eventType = context.Request.Query["event"].FirstOrDefault() ?? "message";
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);

        RealtimeEvent evt = Publish(topic, body, eventType, Math.Clamp(config.ReplayBufferPerTopic, 0, 4096));
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        context.Response.ContentType = "application/json; charset=utf-8";
        string respJson = $$"""{"id":{{evt.Id}},"topic":{{JsonSerializer.Serialize(evt.Topic)}},"subscribers":{{_subscribers.Count}}}""";
        await context.Response.WriteAsync(respJson, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleSseSubscribeAsync(HttpContext context, RealtimeHubConfig config)
    {
        if (_subscribers.Count >= Math.Max(1, config.MaxSubscribersPerTopic))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        string topicPattern = context.Request.Query["topic"].FirstOrDefault() ?? "*";
        long lastEventId = 0;
        string? lastIdRaw = context.Request.Headers["Last-Event-ID"].FirstOrDefault()
                            ?? context.Request.Query["lastEventId"].FirstOrDefault();
        long.TryParse(lastIdRaw, out lastEventId);

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        string subId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateBounded<RealtimeEvent>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        var sub = new Subscriber(subId, topicPattern, channel);
        _subscribers[subId] = sub;

        try
        {
            // Flush initial SSE comment + replay missed events
            await context.Response.WriteAsync(": connected\n\n", context.RequestAborted).ConfigureAwait(false);
            if (lastEventId > 0)
            {
                foreach (RealtimeEvent missed in GetReplayEvents(topicPattern, lastEventId))
                {
                    await WriteSseEventAsync(context.Response, missed, context.RequestAborted).ConfigureAwait(false);
                }
            }
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);

            await foreach (RealtimeEvent evt in channel.Reader.ReadAllAsync(context.RequestAborted).ConfigureAwait(false))
            {
                await WriteSseEventAsync(context.Response, evt, context.RequestAborted).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _subscribers.TryRemove(subId, out _);
            channel.Writer.TryComplete();
        }
    }

    private async Task HandleWebSocketSubscribeAsync(HttpContext context, RealtimeHubConfig config)
    {
        string topicPattern = context.Request.Query["topic"].FirstOrDefault() ?? "*";
        long lastEventId = 0;
        long.TryParse(context.Request.Query["lastEventId"].FirstOrDefault(), out lastEventId);

        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        string subId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateBounded<RealtimeEvent>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        _subscribers[subId] = new Subscriber(subId, topicPattern, channel);

        try
        {
            if (lastEventId > 0)
            {
                foreach (RealtimeEvent missed in GetReplayEvents(topicPattern, lastEventId))
                {
                    await SendWsEventAsync(ws, missed, context.RequestAborted).ConfigureAwait(false);
                }
            }

            await foreach (RealtimeEvent evt in channel.Reader.ReadAllAsync(context.RequestAborted).ConfigureAwait(false))
            {
                if (ws.State != WebSocketState.Open) break;
                await SendWsEventAsync(ws, evt, context.RequestAborted).ConfigureAwait(false);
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
            _subscribers.TryRemove(subId, out _);
            channel.Writer.TryComplete();
        }
    }

    private static async Task WriteSseEventAsync(HttpResponse response, RealtimeEvent evt, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("id: ").Append(evt.Id).Append('\n');
        sb.Append("event: ").Append(evt.EventType).Append('\n');
        foreach (string line in evt.Data.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            sb.Append("data: ").Append(line).Append('\n');
        }
        sb.Append('\n');
        await response.WriteAsync(sb.ToString(), ct).ConfigureAwait(false);
    }

    private static async Task SendWsEventAsync(WebSocket ws, RealtimeEvent evt, CancellationToken ct)
    {
        string json = $$"""{"id":{{evt.Id}},"topic":{{JsonSerializer.Serialize(evt.Topic)}},"event":{{JsonSerializer.Serialize(evt.EventType)}},"data":{{JsonSerializer.Serialize(evt.Data)}}}""";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    public static bool TopicMatches(string pattern, string topic)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*") return true;
        if (pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            string prefix = pattern[..^1];
            return topic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        if (pattern.EndsWith('*'))
        {
            string prefix = pattern[..^1];
            return topic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(pattern, topic, StringComparison.OrdinalIgnoreCase);
    }

    private static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
