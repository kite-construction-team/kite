using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using Kite.Core.Models;

namespace Kite.Core.Logging;

internal sealed class SegmentDescriptor
{
    public required long SegmentId { get; init; }
    public required string KlogPath { get; init; }
    public required string KidxPath { get; init; }
    public required bool IsSealed { get; set; }
    public required List<BlockIndexEntry> Blocks { get; init; }
    public required Dictionary<string, (long Total, long Errors)> AppCounts { get; init; }
    public long RawBytes { get; set; }
    public long CompressedBytes { get; set; }
    public long TotalRecords { get; set; }
    public long MinSeq { get; set; } = long.MaxValue;
    public long MaxSeq { get; set; }
    public long MinTsTicks { get; set; } = long.MaxValue;
    public long MaxTsTicks { get; set; }
}

internal static class LogQueryMatcher
{
    public static bool MatchesRecord(
        in EncodedSegmentRecord rec,
        long minTsTicks,
        long maxTsTicks,
        long afterSeq,
        KiteLogLevel minLevel,
        KiteLogStreamKind? streamFilter,
        string? appFilter,
        string? poolFilter,
        string? workerFilter,
        string? traceIdFilter,
        string? textFilter)
    {
        if (rec.Seq <= afterSeq ||
            rec.TimestampUtcTicks < minTsTicks ||
            rec.TimestampUtcTicks > maxTsTicks ||
            rec.Level < minLevel)
        {
            return false;
        }

        if (streamFilter.HasValue && rec.Stream != streamFilter.Value)
        {
            return false;
        }
        if (!string.IsNullOrEmpty(appFilter) && !MatchesCsvOrExact(rec.App, appFilter))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(poolFilter) && !MatchesCsvOrExact(rec.Pool, poolFilter))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(workerFilter) && !MatchesCsvOrExact(rec.Worker, workerFilter))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(traceIdFilter) && !string.Equals(rec.TraceId, traceIdFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(textFilter))
        {
            int eqIdx = textFilter.IndexOf('=');
            if (eqIdx > 0 && eqIdx < textFilter.Length - 1 && !textFilter.Contains(' '))
            {
                string key = textFilter[..eqIdx].Trim();
                string expected = textFilter[(eqIdx + 1)..].Trim();
                bool kvMatch = false;
                if (rec.Attributes is not null)
                {
                    foreach (var kv in rec.Attributes)
                    {
                        if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) &&
                            kv.Value.Contains(expected, StringComparison.OrdinalIgnoreCase))
                        {
                            kvMatch = true;
                            break;
                        }
                    }
                }
                if (kvMatch)
                {
                    return true;
                }
            }

            if (rec.Message.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(rec.TraceId) && rec.TraceId.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (rec.Attributes is not null)
            {
                foreach (var kv in rec.Attributes)
                {
                    if (kv.Key.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ||
                        kv.Value.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        return true;
    }

    public static bool MatchesRecordView(LogRecordView view, LogQueryRequest req)
    {
        long minTs = req.FromUtc?.UtcTicks ?? long.MinValue;
        long maxTs = req.ToUtc?.UtcTicks ?? long.MaxValue;
        long afterSeq = req.AfterSeq ?? 0;
        KiteLogLevel minLevel = req.MinLevel ?? KiteLogLevel.Trace;

        if (view.Seq <= afterSeq ||
            view.TimestampUtc.UtcTicks < minTs ||
            view.TimestampUtc.UtcTicks > maxTs ||
            view.Level < minLevel)
        {
            return false;
        }
        if (req.Stream.HasValue && view.Stream != req.Stream.Value)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.App) && !MatchesCsvOrExact(view.App, req.App))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.Pool) && !MatchesCsvOrExact(view.Pool, req.Pool))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.Worker) && !MatchesCsvOrExact(view.Worker, req.Worker))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.TraceId) && !string.Equals(view.TraceId, req.TraceId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(req.Query))
        {
            string q = req.Query.Trim();
            if (view.Message.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(view.TraceId) && view.TraceId.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
            if (view.Attributes is not null)
            {
                foreach (var kv in view.Attributes)
                {
                    if (kv.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        kv.Value.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        return true;
    }

    public static byte BuildLevelMask(KiteLogLevel minLevel)
    {
        byte mask = 0;
        for (int i = (int)minLevel; i <= (int)KiteLogLevel.Fatal; i++)
        {
            mask |= (byte)(1 << i);
        }
        return mask;
    }

    private static bool MatchesCsvOrExact(string value, string filter)
    {
        if (!filter.Contains(','))
        {
            return string.Equals(value, filter, StringComparison.OrdinalIgnoreCase);
        }

        ReadOnlySpan<char> span = filter.AsSpan();
        while (!span.IsEmpty)
        {
            int comma = span.IndexOf(',');
            ReadOnlySpan<char> part = (comma >= 0 ? span.Slice(0, comma) : span).Trim();
            if (part.Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (comma < 0) break;
            span = span.Slice(comma + 1);
        }
        return false;
    }
}

/// <summary>
/// Brutally fast segmented binary log store with lock-free bounded channel ingestion,
/// per-block symbol interning, ZLib Fastest block compression, 128-bit entity Bloom + 512-bit trigram Bloom indexes,
/// hot in-memory tail visibility, live pub/sub tailing, crash recovery, and disk/TTL compaction.
/// </summary>
public sealed class KiteLogStoreEngine : IKiteLogSink, IAsyncDisposable
{
    private readonly string _segmentsDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _stateLock = new();
    private readonly List<SegmentDescriptor> _segments = [];
    private readonly List<EncodedSegmentRecord> _hotBuffer = new(256);
    private readonly List<EncodedSegmentRecord> _drainBuffer = [];
    private readonly List<EncodedSegmentRecord> _batchSliceBuffer = [];
    private readonly Dictionary<long, TailSubscriber> _subscribers = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);

    private LogStoreConfig _config;
    private Channel<EncodedSegmentRecord> _ingestChannel;
    private Task? _writerTask;
    private CancellationTokenSource? _shutdownCts;
    private SegmentDescriptor? _activeSegment;
    private FileStream? _activeKlogStream;
    private long _activeFileOffset;
    private long _nextSeq;
    private long _nextSegmentId = 1;
    private long _nextSubscriberId;
    private long _droppedRecords;
    private long _writerLoopIterations;
    private bool _started;
    private bool _disposed;

    public KiteLogStoreEngine(string storeDirectory, LogStoreConfig? config = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeDirectory);
        StoreDirectory = Path.GetFullPath(storeDirectory);
        _segmentsDirectory = Path.Combine(StoreDirectory, "segments");
        _config = config ?? new LogStoreConfig();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ingestChannel = CreateIngestChannel(_config.IngestQueueCapacity);
    }

    public string StoreDirectory { get; }
    public bool IsStarted => _started;
    public string? EndpointHttpUrl { get; set; }
    public string? EndpointUnixSocket { get; set; }
    internal long? SegmentMaxBytesOverride { get; set; }
    internal long? MaxDiskBytesOverride { get; set; }
    internal long WriterLoopIterations => Interlocked.Read(ref _writerLoopIterations);

    private static Channel<EncodedSegmentRecord> CreateIngestChannel(int capacity) =>
        Channel.CreateBounded<EncodedSegmentRecord>(new BoundedChannelOptions(Math.Clamp(capacity, 256, 2_000_000))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

    public void UpdateConfig(LogStoreConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    public ValueTask StartAsync(CancellationToken ct = default)
    {
        if (_started)
        {
            return ValueTask.CompletedTask;
        }

        if (Directory.Exists(_segmentsDirectory))
        {
            LoadAndRecoverExistingSegments();
        }

        _started = true;
        return ValueTask.CompletedTask;
    }

    private void EnsureWriterStarted()
    {
        if (_writerTask is not null || _disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_writerTask is null && !_disposed)
            {
                _started = true;
                _shutdownCts = new CancellationTokenSource();
                _writerTask = Task.Run(() => WriterLoopAsync(_shutdownCts.Token));
            }
        }
    }

    public bool TryIngest(in LogIngestItem item)
    {
        if (_disposed || !_config.Enabled)
        {
            return false;
        }

        EnsureWriterStarted();
        long ts = item.TimestampUtcTicks > 0 ? item.TimestampUtcTicks : _timeProvider.GetUtcNow().UtcTicks;
        KeyValuePair<string, string>[]? attrs = null;
        if (item.Attributes is { Count: > 0 })
        {
            attrs = item.Attributes.ToArray();
        }

        EncodedSegmentRecord record;
        lock (_stateLock)
        {
            long seq = Interlocked.Increment(ref _nextSeq);
            record = new EncodedSegmentRecord(
                seq,
                ts,
                item.Level,
                item.Stream,
                item.App ?? "",
                item.Pool ?? "",
                item.Worker ?? "",
                item.Pid,
                item.TraceId,
                item.SpanId,
                item.Message ?? "",
                attrs);

            _hotBuffer.Add(record);
            if (_hotBuffer.Count > 16_384)
            {
                _hotBuffer.RemoveRange(0, _hotBuffer.Count - 16_384);
            }

            if (!_ingestChannel.Writer.TryWrite(record))
            {
                Interlocked.Increment(ref _droppedRecords);
            }
        }

        BroadcastToSubscribers(record);
        return true;
    }

    public int IngestBatch(IReadOnlyList<LogIngestItem> items)
    {
        int accepted = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (TryIngest(items[i]))
            {
                accepted++;
            }
        }
        return accepted;
    }

    public async ValueTask FlushAsync(CancellationToken ct = default)
    {
        if (!_started || _disposed)
        {
            return;
        }

        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DrainChannelAndWriteBlocks();
        }
        finally
        {
            _flushLock.Release();
        }
    }

    public async ValueTask SealActiveSegmentAsync(CancellationToken ct = default)
    {
        await _flushLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DrainChannelAndWriteBlocks();
            SealActiveSegmentInternal();
            EnforceRetentionInternal();
        }
        finally
        {
            _flushLock.Release();
        }
    }

    public ValueTask<LogQueryResponse> QueryAsync(LogQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        long swStart = Stopwatch.GetTimestamp();

        List<EncodedSegmentRecord> hotSnapshot;
        List<SegmentDescriptor> segmentsSnapshot;
        lock (_stateLock)
        {
            hotSnapshot = new List<EncodedSegmentRecord>(_hotBuffer);
            segmentsSnapshot = new List<SegmentDescriptor>(_segments.Count);
            for (int i = 0; i < _segments.Count; i++)
            {
                SegmentDescriptor s = _segments[i];
                if (s.IsSealed)
                {
                    segmentsSnapshot.Add(s);
                }
                else
                {
                    segmentsSnapshot.Add(new SegmentDescriptor
                    {
                        SegmentId = s.SegmentId,
                        KlogPath = s.KlogPath,
                        KidxPath = s.KidxPath,
                        IsSealed = false,
                        Blocks = new List<BlockIndexEntry>(s.Blocks),
                        AppCounts = new Dictionary<string, (long Total, long Errors)>(s.AppCounts, StringComparer.OrdinalIgnoreCase),
                        RawBytes = s.RawBytes,
                        CompressedBytes = s.CompressedBytes,
                        TotalRecords = s.TotalRecords,
                        MinSeq = s.MinSeq,
                        MaxSeq = s.MaxSeq,
                        MinTsTicks = s.MinTsTicks,
                        MaxTsTicks = s.MaxTsTicks
                    });
                }
            }
        }

        LogQueryResponse response = ExecuteIndexedQuery(request, segmentsSnapshot, hotSnapshot, swStart, ct);
        response.Stats = GetStats();
        return ValueTask.FromResult(response);
    }

    public LogStoreStats GetStats()
    {
        lock (_stateLock)
        {
            return BuildStatsSnapshot(_segments, _hotBuffer.Count, _ingestChannel.Reader.CanCount ? _ingestChannel.Reader.Count : 0, Volatile.Read(ref _nextSeq), Volatile.Read(ref _droppedRecords), EndpointHttpUrl, EndpointUnixSocket);
        }
    }

    public (long SubscriptionId, ChannelReader<LogRecordView> Reader) SubscribeTail(LogQueryRequest filter)
    {
        long id = Interlocked.Increment(ref _nextSubscriberId);
        var channel = Channel.CreateBounded<LogRecordView>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        lock (_stateLock)
        {
            _subscribers[id] = new TailSubscriber(id, filter, channel);
        }
        return (id, channel.Reader);
    }

    public void UnsubscribeTail(long subscriptionId)
    {
        TailSubscriber? removed;
        lock (_stateLock)
        {
            _subscribers.Remove(subscriptionId, out removed);
        }
        removed?.Channel.Writer.TryComplete();
    }

    private void BroadcastToSubscribers(in EncodedSegmentRecord record)
    {
        TailSubscriber[]? subsSnapshot = null;
        lock (_stateLock)
        {
            if (_subscribers.Count == 0) return;
            subsSnapshot = _subscribers.Values.ToArray();
        }

        LogRecordView? lazyView = null;
        for (int i = 0; i < subsSnapshot.Length; i++)
        {
            TailSubscriber sub = subsSnapshot[i];
            lazyView ??= record.ToView();
            if (LogQueryMatcher.MatchesRecordView(lazyView, sub.Filter))
            {
                sub.Channel.Writer.TryWrite(lazyView);
            }
        }
    }

    private void LoadAndRecoverExistingSegments()
    {
        var klogFiles = Directory.EnumerateFiles(_segmentsDirectory, "seg-*.klog")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        long maxSeq = 0;
        long maxSegId = 0;

        foreach (string klogPath in klogFiles)
        {
            string name = Path.GetFileNameWithoutExtension(klogPath);
            if (!name.StartsWith("seg-", StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(name.AsSpan(4), out long segId))
            {
                continue;
            }

            if (segId > maxSegId) maxSegId = segId;
            string kidxPath = Path.ChangeExtension(klogPath, ".kidx");
            SegmentDescriptor? desc = LoadOrRecoverSingleSegment(segId, klogPath, kidxPath, recoverMissingIndex: true);
            if (desc is not null)
            {
                _segments.Add(desc);
                if (desc.MaxSeq > maxSeq) maxSeq = desc.MaxSeq;
            }
        }

        _nextSeq = maxSeq;
        _nextSegmentId = maxSegId + 1;
        EnforceRetentionInternal();
    }

    internal static SegmentDescriptor? LoadOrRecoverSingleSegment(
        long segId,
        string klogPath,
        string kidxPath,
        bool recoverMissingIndex)
    {
        if (File.Exists(kidxPath))
        {
            try
            {
                byte[] idxBytes = File.ReadAllBytes(kidxPath);
                if (LogSegmentCodec.TryDeserializeSegmentIndex(
                    idxBytes,
                    out List<BlockIndexEntry> blocks,
                    out Dictionary<string, (long Total, long Errors)> apps,
                    out long rawBytes,
                    out long compBytes))
                {
                    return CreateDescriptorFromBlocks(segId, klogPath, kidxPath, isSealed: true, blocks, apps, rawBytes, compBytes);
                }
            }
            catch
            {
            }
        }

        if (LogSegmentCodec.TryScanSegmentFrames(
            klogPath,
            out List<BlockIndexEntry> recBlocks,
            out Dictionary<string, (long Total, long Errors)> recApps,
            out long validLength,
            out long recRaw,
            out long recComp))
        {
            if (recoverMissingIndex)
            {
                try
                {
                    long diskLen = new FileInfo(klogPath).Length;
                    if (diskLen > validLength)
                    {
                        using var truncFs = new FileStream(klogPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        truncFs.SetLength(validLength);
                    }
                    byte[] idxBytes = LogSegmentCodec.SerializeSegmentIndex(recBlocks, recApps, recRaw, recComp);
                    File.WriteAllBytes(kidxPath, idxBytes);
                }
                catch
                {
                }
            }

            return CreateDescriptorFromBlocks(segId, klogPath, kidxPath, isSealed: File.Exists(kidxPath), recBlocks, recApps, recRaw, recComp);
        }

        return null;
    }

    private static SegmentDescriptor CreateDescriptorFromBlocks(
        long segId,
        string klogPath,
        string kidxPath,
        bool isSealed,
        List<BlockIndexEntry> blocks,
        Dictionary<string, (long Total, long Errors)> apps,
        long rawBytes,
        long compBytes)
    {
        long totalRecs = 0;
        long minSeq = long.MaxValue;
        long maxSeq = 0;
        long minTs = long.MaxValue;
        long maxTs = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            BlockIndexEntry b = blocks[i];
            totalRecs += b.RecordCount;
            if (b.FirstSeq < minSeq) minSeq = b.FirstSeq;
            if (b.LastSeq > maxSeq) maxSeq = b.LastSeq;
            if (b.MinTsTicks < minTs) minTs = b.MinTsTicks;
            if (b.MaxTsTicks > maxTs) maxTs = b.MaxTsTicks;
        }

        return new SegmentDescriptor
        {
            SegmentId = segId,
            KlogPath = klogPath,
            KidxPath = kidxPath,
            IsSealed = isSealed,
            Blocks = blocks,
            AppCounts = apps,
            RawBytes = rawBytes,
            CompressedBytes = compBytes,
            TotalRecords = totalRecs,
            MinSeq = blocks.Count > 0 ? minSeq : 0,
            MaxSeq = maxSeq,
            MinTsTicks = blocks.Count > 0 ? minTs : 0,
            MaxTsTicks = maxTs
        };
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _ingestChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _writerLoopIterations);
                await _flushLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    DrainChannelAndWriteBlocks();
                }
                finally
                {
                    _flushLock.Release();
                }

                // Coalesce bursty writes briefly only when new records are still actively arriving
                if (_ingestChannel.Reader.Count == 0)
                {
                    continue;
                }

                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void DrainChannelAndWriteBlocks()
    {
        if (!_ingestChannel.Reader.TryRead(out EncodedSegmentRecord first))
        {
            return;
        }

        _drainBuffer.Clear();
        _drainBuffer.Add(first);

        while (_ingestChannel.Reader.TryRead(out EncodedSegmentRecord rec))
        {
            _drainBuffer.Add(rec);
            if (_drainBuffer.Count >= 4096)
            {
                WriteBlocks(_drainBuffer);
                _drainBuffer.Clear();
            }
        }

        if (_drainBuffer.Count > 0)
        {
            WriteBlocks(_drainBuffer);
            _drainBuffer.Clear();
        }

        if (_drainBuffer.Capacity > 1024)
        {
            _drainBuffer.TrimExcess();
        }
    }

    private void WriteBlocks(List<EncodedSegmentRecord> records)
    {
        int blockMaxBytes = Math.Clamp(_config.BlockMaxBytes, 4 * 1024, 512 * 1024);
        long segmentMaxBytes = SegmentMaxBytesOverride ?? (Math.Clamp(_config.SegmentMaxMegabytes, 1, 512) * 1024L * 1024L);
        if (segmentMaxBytes < blockMaxBytes) segmentMaxBytes = blockMaxBytes;

        int cursor = 0;
        List<EncodedSegmentRecord> batchSlice = _batchSliceBuffer;
        batchSlice.Clear();

        while (cursor < records.Count)
        {
            batchSlice.Clear();
            int approxBytes = 0;
            while (cursor < records.Count)
            {
                EncodedSegmentRecord r = records[cursor++];
                batchSlice.Add(r);
                approxBytes += 48 + r.Message.Length;
                if (approxBytes >= blockMaxBytes || batchSlice.Count >= 1024)
                {
                    break;
                }
            }

            EnsureActiveSegmentOpened();
            byte[] frameBuf = LogSegmentCodec.EncodeFrame(
                batchSlice,
                _activeFileOffset,
                out int frameLen,
                out BlockIndexEntry blockEntry);
            try
            {
                _activeKlogStream!.Write(frameBuf, 0, frameLen);
                _activeKlogStream.Flush();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frameBuf);
            }

            _activeFileOffset += frameLen;

            lock (_stateLock)
            {
                SegmentDescriptor seg = _activeSegment!;
                seg.Blocks.Add(blockEntry);
                seg.RawBytes += blockEntry.UncompressedLength;
                seg.CompressedBytes += blockEntry.CompressedLength;
                seg.TotalRecords += blockEntry.RecordCount;
                if (seg.MinSeq == 0 || blockEntry.FirstSeq < seg.MinSeq) seg.MinSeq = blockEntry.FirstSeq;
                if (blockEntry.LastSeq > seg.MaxSeq) seg.MaxSeq = blockEntry.LastSeq;
                if (seg.MinTsTicks == 0 || blockEntry.MinTsTicks < seg.MinTsTicks) seg.MinTsTicks = blockEntry.MinTsTicks;
                if (blockEntry.MaxTsTicks > seg.MaxTsTicks) seg.MaxTsTicks = blockEntry.MaxTsTicks;

                for (int i = 0; i < batchSlice.Count; i++)
                {
                    EncodedSegmentRecord item = batchSlice[i];
                    seg.AppCounts.TryGetValue(item.App, out var prev);
                    seg.AppCounts[item.App] = (prev.Total + 1, prev.Errors + (item.Level >= KiteLogLevel.Error ? 1 : 0));
                }

                // Atomically retire flushed records from _hotBuffer in the same lock so queries never see duplicates or gaps
                _hotBuffer.RemoveAll(r => r.Seq <= blockEntry.LastSeq);
            }

            if (_activeFileOffset >= segmentMaxBytes)
            {
                SealActiveSegmentInternal();
                EnforceRetentionInternal();
            }
        }

        batchSlice.Clear();
        if (batchSlice.Capacity > 512)
        {
            batchSlice.TrimExcess();
        }
    }

    private void EnsureActiveSegmentOpened()
    {
        if (_activeSegment is not null && _activeKlogStream is not null)
        {
            return;
        }

        Directory.CreateDirectory(StoreDirectory);
        Directory.CreateDirectory(_segmentsDirectory);
        long segId = _nextSegmentId++;
        string klogPath = Path.Combine(_segmentsDirectory, $"seg-{segId:D8}.klog");
        string kidxPath = Path.Combine(_segmentsDirectory, $"seg-{segId:D8}.kidx");

        var seg = new SegmentDescriptor
        {
            SegmentId = segId,
            KlogPath = klogPath,
            KidxPath = kidxPath,
            IsSealed = false,
            Blocks = [],
            AppCounts = new Dictionary<string, (long Total, long Errors)>(StringComparer.OrdinalIgnoreCase),
            MinSeq = 0,
            MinTsTicks = 0
        };

        _activeKlogStream = new FileStream(
            klogPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16 * 1024);
        _activeFileOffset = 0;

        lock (_stateLock)
        {
            _activeSegment = seg;
            _segments.Add(seg);
        }
    }

    private void SealActiveSegmentInternal()
    {
        if (_activeSegment is null)
        {
            return;
        }

        SegmentDescriptor seg = _activeSegment;
        _activeSegment = null;
        _activeFileOffset = 0;

        if (_activeKlogStream is not null)
        {
            try
            {
                _activeKlogStream.Flush(flushToDisk: false);
                _activeKlogStream.Dispose();
            }
            catch
            {
            }
            _activeKlogStream = null;
        }

        if (seg.Blocks.Count > 0)
        {
            byte[] idxBytes = LogSegmentCodec.SerializeSegmentIndex(seg.Blocks, seg.AppCounts, seg.RawBytes, seg.CompressedBytes);
            string tmpPath = seg.KidxPath + ".tmp";
            File.WriteAllBytes(tmpPath, idxBytes);
            File.Move(tmpPath, seg.KidxPath, overwrite: true);
            lock (_stateLock)
            {
                seg.IsSealed = true;
            }
        }
        else
        {
            lock (_stateLock)
            {
                _segments.Remove(seg);
            }
            try { if (File.Exists(seg.KlogPath)) File.Delete(seg.KlogPath); } catch { }
        }
    }

    private void EnforceRetentionInternal()
    {
        long maxDiskBytes = MaxDiskBytesOverride ?? (Math.Max(1, _config.MaxDiskMegabytes) * 1024L * 1024L);
        long maxAgeTicks = Math.Max(1, _config.RetentionHours) * TimeSpan.TicksPerHour;
        long cutoffTs = _timeProvider.GetUtcNow().UtcTicks - maxAgeTicks;

        List<SegmentDescriptor> toDelete = [];
        lock (_stateLock)
        {
            long totalDiskBytes = 0;
            for (int i = 0; i < _segments.Count; i++)
            {
                totalDiskBytes += _segments[i].CompressedBytes + _segments[i].Blocks.Count * (long)BlockIndexEntry.SerializedByteSize;
            }

            for (int i = 0; i < _segments.Count; i++)
            {
                SegmentDescriptor seg = _segments[i];
                if (!seg.IsSealed || ReferenceEquals(seg, _activeSegment))
                {
                    continue;
                }

                bool expiredByAge = seg.MaxTsTicks > 0 && seg.MaxTsTicks < cutoffTs;
                bool overDiskBudget = totalDiskBytes > maxDiskBytes;
                if (expiredByAge || overDiskBudget)
                {
                    toDelete.Add(seg);
                    totalDiskBytes -= seg.CompressedBytes + seg.Blocks.Count * (long)BlockIndexEntry.SerializedByteSize;
                }
            }

            foreach (SegmentDescriptor del in toDelete)
            {
                _segments.Remove(del);
            }
        }

        foreach (SegmentDescriptor del in toDelete)
        {
            try { if (File.Exists(del.KlogPath)) File.Delete(del.KlogPath); } catch { }
            try { if (File.Exists(del.KidxPath)) File.Delete(del.KidxPath); } catch { }
        }
    }

    internal static LogQueryResponse ExecuteIndexedQuery(
        LogQueryRequest req,
        IReadOnlyList<SegmentDescriptor> segments,
        IReadOnlyList<EncodedSegmentRecord> hotBuffer,
        long swStartTicks,
        CancellationToken ct)
    {
        int limit = Math.Clamp(req.Limit <= 0 ? 200 : req.Limit, 1, 5000);
        long minTs = req.FromUtc?.UtcTicks ?? long.MinValue;
        long maxTs = req.ToUtc?.UtcTicks ?? long.MaxValue;
        long afterSeq = req.AfterSeq ?? 0;
        KiteLogLevel minLevel = req.MinLevel ?? KiteLogLevel.Trace;
        byte levelMaskReq = LogQueryMatcher.BuildLevelMask(minLevel);
        byte streamMaskReq = req.Stream.HasValue ? (byte)(1 << (int)req.Stream.Value) : (byte)0xFF;

        string? appFilter = string.IsNullOrWhiteSpace(req.App) ? null : req.App.Trim();
        string? poolFilter = string.IsNullOrWhiteSpace(req.Pool) ? null : req.Pool.Trim();
        string? workerFilter = string.IsNullOrWhiteSpace(req.Worker) ? null : req.Worker.Trim();
        string? traceFilter = string.IsNullOrWhiteSpace(req.TraceId) ? null : req.TraceId.Trim();
        string? queryText = string.IsNullOrWhiteSpace(req.Query) ? null : req.Query.Trim();

        // Only single-token exact/prefix app filters can push down to EntityBloom (CSV queries may match multiple apps)
        string? bloomApp = appFilter is not null && !appFilter.Contains(',') ? appFilter : null;
        string? bloomPool = poolFilter is not null && !poolFilter.Contains(',') ? poolFilter : null;
        string? bloomWorker = workerFilter is not null && !workerFilter.Contains(',') ? workerFilter : null;

        bool hasQueryTrigrams = false;
        TrigramBloom512 queryTrigrams = default;
        if (!string.IsNullOrEmpty(queryText) && queryText.Length >= 3)
        {
            // When user types "key=value", search trigrams on the value (or full token if >=3)
            int eqIdx = queryText.IndexOf('=');
            string trigramSource = eqIdx > 0 && eqIdx < queryText.Length - 1 && !queryText.Contains(' ') && queryText.Length - eqIdx - 1 >= 3
                ? queryText[(eqIdx + 1)..]
                : queryText;
            if (trigramSource.Length >= 3)
            {
                queryTrigrams = TrigramBloom512.FromQuery(trigramSource);
                hasQueryTrigrams = true;
            }
        }

        var matched = new List<LogRecordView>(Math.Min(limit, 256));
        int scannedBlocks = 0;
        int skippedBlocks = 0;
        int scannedSegments = 0;
        long highestMatchedSeq = afterSeq;
        bool truncated = false;

        if (req.Descending)
        {
            // 1. Check newest hot unflushed buffer first (reverse order)
            for (int i = hotBuffer.Count - 1; i >= 0; i--)
            {
                EncodedSegmentRecord rec = hotBuffer[i];
                if (LogQueryMatcher.MatchesRecord(in rec, minTs, maxTs, afterSeq, minLevel, req.Stream, appFilter, poolFilter, workerFilter, traceFilter, queryText))
                {
                    if (matched.Count < limit)
                    {
                        matched.Add(rec.ToView());
                        if (rec.Seq > highestMatchedSeq) highestMatchedSeq = rec.Seq;
                    }
                    else
                    {
                        truncated = true;
                        break;
                    }
                }
            }

            // 2. Scan segments newest -> oldest
            for (int sIdx = segments.Count - 1; sIdx >= 0 && (!truncated || matched.Count < limit); sIdx--)
            {
                ct.ThrowIfCancellationRequested();
                SegmentDescriptor seg = segments[sIdx];
                if (seg.Blocks.Count == 0 || seg.MaxSeq <= afterSeq || seg.MaxTsTicks < minTs || seg.MinTsTicks > maxTs)
                {
                    skippedBlocks += seg.Blocks.Count;
                    continue;
                }

                if (bloomApp is not null && !seg.AppCounts.ContainsKey(bloomApp))
                {
                    skippedBlocks += seg.Blocks.Count;
                    continue;
                }

                scannedSegments++;
                Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null;
                try
                {
                    for (int bIdx = seg.Blocks.Count - 1; bIdx >= 0; bIdx--)
                    {
                        BlockIndexEntry block = seg.Blocks[bIdx];
                        if (!block.MatchesFilter(minTs, maxTs, afterSeq, levelMaskReq, streamMaskReq, bloomApp, bloomPool, bloomWorker, traceFilter, hasQueryTrigrams, in queryTrigrams))
                        {
                            skippedBlocks++;
                            continue;
                        }

                        handle ??= File.OpenHandle(seg.KlogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        scannedBlocks++;
                        List<EncodedSegmentRecord> recs = ReadAndDecodeBlock(handle, in block);
                        for (int r = recs.Count - 1; r >= 0; r--)
                        {
                            EncodedSegmentRecord rec = recs[r];
                            if (LogQueryMatcher.MatchesRecord(in rec, minTs, maxTs, afterSeq, minLevel, req.Stream, appFilter, poolFilter, workerFilter, traceFilter, queryText))
                            {
                                if (matched.Count < limit)
                                {
                                    matched.Add(rec.ToView());
                                    if (rec.Seq > highestMatchedSeq) highestMatchedSeq = rec.Seq;
                                }
                                else
                                {
                                    truncated = true;
                                    break;
                                }
                            }
                        }

                        if (truncated) break;
                    }
                }
                catch (FileNotFoundException)
                {
                }
                finally
                {
                    handle?.Dispose();
                }
            }
        }
        else
        {
            // Ascending chronological order: oldest segment -> active hot buffer
            for (int sIdx = 0; sIdx < segments.Count && !truncated; sIdx++)
            {
                ct.ThrowIfCancellationRequested();
                SegmentDescriptor seg = segments[sIdx];
                if (seg.Blocks.Count == 0 || seg.MaxSeq <= afterSeq || seg.MaxTsTicks < minTs || seg.MinTsTicks > maxTs)
                {
                    skippedBlocks += seg.Blocks.Count;
                    continue;
                }

                if (bloomApp is not null && !seg.AppCounts.ContainsKey(bloomApp))
                {
                    skippedBlocks += seg.Blocks.Count;
                    continue;
                }

                scannedSegments++;
                Microsoft.Win32.SafeHandles.SafeFileHandle? handle = null;
                try
                {
                    for (int bIdx = 0; bIdx < seg.Blocks.Count; bIdx++)
                    {
                        BlockIndexEntry block = seg.Blocks[bIdx];
                        if (!block.MatchesFilter(minTs, maxTs, afterSeq, levelMaskReq, streamMaskReq, bloomApp, bloomPool, bloomWorker, traceFilter, hasQueryTrigrams, in queryTrigrams))
                        {
                            skippedBlocks++;
                            continue;
                        }

                        handle ??= File.OpenHandle(seg.KlogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        scannedBlocks++;
                        List<EncodedSegmentRecord> recs = ReadAndDecodeBlock(handle, in block);
                        for (int r = 0; r < recs.Count; r++)
                        {
                            EncodedSegmentRecord rec = recs[r];
                            if (LogQueryMatcher.MatchesRecord(in rec, minTs, maxTs, afterSeq, minLevel, req.Stream, appFilter, poolFilter, workerFilter, traceFilter, queryText))
                            {
                                if (matched.Count < limit)
                                {
                                    matched.Add(rec.ToView());
                                    if (rec.Seq > highestMatchedSeq) highestMatchedSeq = rec.Seq;
                                }
                                else
                                {
                                    truncated = true;
                                    break;
                                }
                            }
                        }

                        if (truncated) break;
                    }
                }
                catch (FileNotFoundException)
                {
                }
                finally
                {
                    handle?.Dispose();
                }
            }

            if (!truncated)
            {
                for (int i = 0; i < hotBuffer.Count; i++)
                {
                    EncodedSegmentRecord rec = hotBuffer[i];
                    if (LogQueryMatcher.MatchesRecord(in rec, minTs, maxTs, afterSeq, minLevel, req.Stream, appFilter, poolFilter, workerFilter, traceFilter, queryText))
                    {
                        if (matched.Count < limit)
                        {
                            matched.Add(rec.ToView());
                            if (rec.Seq > highestMatchedSeq) highestMatchedSeq = rec.Seq;
                        }
                        else
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
            }
        }

        double elapsedMs = Stopwatch.GetElapsedTime(swStartTicks).TotalMilliseconds;
        return new LogQueryResponse
        {
            Records = matched,
            TotalMatched = matched.Count,
            ScannedBlocks = scannedBlocks,
            SkippedBlocks = skippedBlocks,
            ScannedSegments = scannedSegments,
            QueryDurationMs = Math.Round(elapsedMs, 3),
            NextAfterSeq = highestMatchedSeq,
            Truncated = truncated
        };
    }

    private static List<EncodedSegmentRecord> ReadAndDecodeBlock(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        in BlockIndexEntry block)
    {
        byte[] compBuf = ArrayPool<byte>.Shared.Rent(block.CompressedLength);
        try
        {
            long payloadOffset = block.FileOffset + LogSegmentCodec.BlockFrameHeaderSize;
            int total = 0;
            while (total < block.CompressedLength)
            {
                int r = RandomAccess.Read(handle, compBuf.AsSpan(total, block.CompressedLength - total), payloadOffset + total);
                if (r == 0) break;
                total += r;
            }
            if (total < block.CompressedLength)
            {
                return [];
            }

            bool isCompressed = (block.Flags & LogSegmentCodec.FlagCompressed) != 0;
            return LogSegmentCodec.DecodeFramePayload(compBuf, 0, block.CompressedLength, block.UncompressedLength, isCompressed);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compBuf);
        }
    }

    internal static LogStoreStats BuildStatsSnapshot(
        IReadOnlyList<SegmentDescriptor> segments,
        int hotCount,
        int queueDepth,
        long latestSeq,
        long droppedRecords,
        string? endpointHttpUrl,
        string? endpointUnixSocket)
    {
        long totalRecs = hotCount;
        long rawBytes = 0;
        long compBytes = 0;
        int sealedCount = 0;
        int blockCount = 0;
        long minTs = long.MaxValue;
        long maxTs = 0;
        var appAgg = new Dictionary<string, (long Total, long Errors)>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < segments.Count; i++)
        {
            SegmentDescriptor s = segments[i];
            totalRecs += s.TotalRecords;
            rawBytes += s.RawBytes;
            compBytes += s.CompressedBytes;
            blockCount += s.Blocks.Count;
            if (s.IsSealed) sealedCount++;
            if (s.MinTsTicks > 0 && s.MinTsTicks < minTs) minTs = s.MinTsTicks;
            if (s.MaxTsTicks > maxTs) maxTs = s.MaxTsTicks;

            foreach (var (app, (t, e)) in s.AppCounts)
            {
                appAgg.TryGetValue(app, out var prev);
                appAgg[app] = (prev.Total + t, prev.Errors + e);
            }
        }

        double ratio = compBytes > 0 ? Math.Round((double)rawBytes / compBytes, 2) : 1.0;

        return new LogStoreStats
        {
            TotalRecords = totalRecs,
            DroppedRecords = droppedRecords,
            RawBytes = rawBytes,
            CompressedBytes = compBytes,
            CompressionRatio = ratio,
            SegmentCount = segments.Count,
            SealedSegmentCount = sealedCount,
            BlockCount = blockCount,
            ActiveHotRecords = hotCount,
            QueueDepth = queueDepth,
            LatestSeq = latestSeq,
            OldestTimestampUtc = minTs > 0 && minTs < long.MaxValue ? new DateTimeOffset(minTs, TimeSpan.Zero) : null,
            NewestTimestampUtc = maxTs > 0 ? new DateTimeOffset(maxTs, TimeSpan.Zero) : null,
            PerAppCounts = appAgg
                .OrderByDescending(kv => kv.Value.Total)
                .Select(kv => new AppLogCount { App = kv.Key, TotalCount = kv.Value.Total, ErrorCount = kv.Value.Errors })
                .ToList(),
            EndpointHttpUrl = endpointHttpUrl,
            EndpointUnixSocket = endpointUnixSocket
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            if (_shutdownCts is not null)
            {
                await _shutdownCts.CancelAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }

        _ingestChannel.Writer.TryComplete();

        if (_writerTask is not null)
        {
            try { await _writerTask.ConfigureAwait(false); } catch { }
        }

        await _flushLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            DrainChannelAndWriteBlocks();
            SealActiveSegmentInternal();
        }
        finally
        {
            _flushLock.Release();
        }

        lock (_stateLock)
        {
            foreach (TailSubscriber sub in _subscribers.Values)
            {
                sub.Channel.Writer.TryComplete();
            }
            _subscribers.Clear();
        }

        _shutdownCts?.Dispose();
        _shutdownCts = null;
        _flushLock.Dispose();
    }

    private sealed record TailSubscriber(long Id, LogQueryRequest Filter, Channel<LogRecordView> Channel);
}

/// <summary>
/// Stateless direct disk reader for querying <c>.klog</c> and <c>.kidx</c> segments when the Log Store HTTP service is offline.
/// </summary>
public static class KiteLogStoreReader
{
    public static LogQueryResponse QueryDisk(string storeDirectory, LogQueryRequest request, CancellationToken ct = default)
    {
        long swStart = Stopwatch.GetTimestamp();
        List<SegmentDescriptor> segments = LoadSegmentsReadOnly(storeDirectory);
        LogQueryResponse response = KiteLogStoreEngine.ExecuteIndexedQuery(request, segments, [], swStart, ct);
        long latestSeq = segments.Count > 0 ? segments.Max(s => s.MaxSeq) : 0;
        response.Stats = KiteLogStoreEngine.BuildStatsSnapshot(segments, 0, 0, latestSeq, 0, null, null);
        return response;
    }

    public static LogStoreStats GetDiskStats(string storeDirectory)
    {
        List<SegmentDescriptor> segments = LoadSegmentsReadOnly(storeDirectory);
        long latestSeq = segments.Count > 0 ? segments.Max(s => s.MaxSeq) : 0;
        return KiteLogStoreEngine.BuildStatsSnapshot(segments, 0, 0, latestSeq, 0, null, null);
    }

    private static List<SegmentDescriptor> LoadSegmentsReadOnly(string storeDirectory)
    {
        string segmentsDir = Path.Combine(Path.GetFullPath(storeDirectory), "segments");
        if (!Directory.Exists(segmentsDir))
        {
            return [];
        }

        var result = new List<SegmentDescriptor>();
        foreach (string klogPath in Directory.EnumerateFiles(segmentsDir, "seg-*.klog").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileNameWithoutExtension(klogPath);
            if (!name.StartsWith("seg-", StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(name.AsSpan(4), out long segId))
            {
                continue;
            }

            string kidxPath = Path.ChangeExtension(klogPath, ".kidx");
            SegmentDescriptor? desc = KiteLogStoreEngine.LoadOrRecoverSingleSegment(segId, klogPath, kidxPath, recoverMissingIndex: false);
            if (desc is not null)
            {
                result.Add(desc);
            }
        }
        return result;
    }
}
