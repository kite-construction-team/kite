using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Kite.Core.Memory;

namespace Kite.Core.Logging;

internal readonly record struct EncodedSegmentRecord(
    long Seq,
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
    KeyValuePair<string, string>[]? Attributes)
{
    public LogRecordView ToView()
    {
        Dictionary<string, string>? dict = null;
        if (Attributes is { Length: > 0 })
        {
            dict = new Dictionary<string, string>(Attributes.Length, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in Attributes)
            {
                dict[kv.Key] = kv.Value;
            }
        }

        return new LogRecordView
        {
            Seq = Seq,
            TimestampUtc = new DateTimeOffset(TimestampUtcTicks, TimeSpan.Zero),
            Level = Level,
            Stream = Stream,
            App = App,
            Pool = Pool,
            Worker = Worker,
            Pid = Pid,
            TraceId = TraceId,
            SpanId = SpanId,
            Message = Message,
            Attributes = dict
        };
    }
}

/// <summary>
/// Binary block codec and <c>.klog</c> / <c>.kidx</c> file format reader/writer.
/// Uses per-block string interning + ZLib Fastest compression + CRC32 framing with pooled <see cref="ArrayPool{T}"/> buffers.
/// </summary>
internal static class LogSegmentCodec
{
    public const uint BlockMagic = 0x4B4C424Bu; // "KBLK" LE
    public const int BlockFrameHeaderSize = 17; // Magic(4) + CompLen(4) + RawLen(4) + Flags(1) + Crc32(4)
    public const ushort FlagCompressed = 1;

    private const uint IndexMagic = 0x5844494Bu; // "KIDX" LE
    private const ushort IndexVersion = 1;

    public static byte[] EncodeFrame(
        IReadOnlyList<EncodedSegmentRecord> records,
        long fileOffset,
        out int frameLength,
        out BlockIndexEntry indexEntry)
    {
        var rawStream = new SegmentedBufferStream(16 * 1024);
        var symbols = new List<string>(32);
        var symbolMap = new Dictionary<string, ushort>(32, StringComparer.Ordinal);

        ushort Intern(string? value)
        {
            string s = value ?? string.Empty;
            if (symbolMap.TryGetValue(s, out ushort id))
            {
                return id;
            }
            if (symbols.Count >= ushort.MaxValue - 1)
            {
                return ushort.MaxValue; // fallback sentinel if unusually high cardinality
            }
            id = (ushort)symbols.Count;
            symbols.Add(s);
            symbolMap[s] = id;
            return id;
        }

        // First pass writes records into a temporary SegmentedBufferStream referencing interned symbols
        var recBody = new SegmentedBufferStream(16 * 1024);
        Span<byte> scratch = stackalloc byte[32];

        long minTs = long.MaxValue;
        long maxTs = long.MinValue;
        long firstSeq = records[0].Seq;
        long lastSeq = records[^1].Seq;
        byte levelMask = 0;
        byte streamMask = 0;
        var entityBloom = new EntityBloom128();
        var trigramBloom = new TrigramBloom512();

        WriteVarUInt32(recBody, (uint)records.Count);

        for (int i = 0; i < records.Count; i++)
        {
            EncodedSegmentRecord rec = records[i];
            if (rec.TimestampUtcTicks < minTs) minTs = rec.TimestampUtcTicks;
            if (rec.TimestampUtcTicks > maxTs) maxTs = rec.TimestampUtcTicks;
            levelMask |= (byte)(1 << (int)rec.Level);
            streamMask |= (byte)(1 << (int)rec.Stream);

            entityBloom.AddTagged(1, rec.App);
            entityBloom.AddTagged(2, rec.Pool);
            entityBloom.AddTagged(3, rec.Worker);
            if (!string.IsNullOrEmpty(rec.TraceId))
            {
                entityBloom.AddTagged(4, rec.TraceId);
                trigramBloom.AddString(rec.TraceId);
            }
            trigramBloom.AddString(rec.Message);

            ushort appSym = Intern(rec.App);
            ushort poolSym = Intern(rec.Pool);
            ushort workerSym = Intern(rec.Worker);

            BinaryPrimitives.WriteInt64LittleEndian(scratch, rec.Seq);
            BinaryPrimitives.WriteInt64LittleEndian(scratch.Slice(8), rec.TimestampUtcTicks);
            BinaryPrimitives.WriteInt32LittleEndian(scratch.Slice(16), rec.Pid);
            scratch[20] = (byte)(((int)rec.Level & 0x0F) | (((int)rec.Stream & 0x0F) << 4));
            BinaryPrimitives.WriteUInt16LittleEndian(scratch.Slice(21), appSym);
            BinaryPrimitives.WriteUInt16LittleEndian(scratch.Slice(23), poolSym);
            BinaryPrimitives.WriteUInt16LittleEndian(scratch.Slice(25), workerSym);
            recBody.Write(scratch.Slice(0, 27));

            WriteLengthPrefixedUtf8(recBody, rec.TraceId);
            WriteLengthPrefixedUtf8(recBody, rec.SpanId);
            WriteLengthPrefixedUtf8(recBody, rec.Message);

            KeyValuePair<string, string>[]? attrs = rec.Attributes;
            int attrCount = attrs is null ? 0 : Math.Min(attrs.Length, 64);
            recBody.WriteByte((byte)attrCount);
            for (int a = 0; a < attrCount; a++)
            {
                ushort keySym = Intern(attrs![a].Key);
                BinaryPrimitives.WriteUInt16LittleEndian(scratch, keySym);
                recBody.Write(scratch.Slice(0, 2));
                if (keySym == ushort.MaxValue)
                {
                    WriteLengthPrefixedUtf8(recBody, attrs[a].Key);
                }
                WriteLengthPrefixedUtf8(recBody, attrs[a].Value);
                trigramBloom.AddString(attrs[a].Key);
                trigramBloom.AddString(attrs[a].Value);
            }
        }

        // Write header symbol table + record body into rawStream
        WriteVarUInt32(rawStream, (uint)symbols.Count);
        for (int i = 0; i < symbols.Count; i++)
        {
            WriteLengthPrefixedUtf8(rawStream, symbols[i]);
        }

        recBody.Position = 0;
        byte[] copyTmp = ArrayPool<byte>.Shared.Rent(16 * 1024);
        int rawLength;
        byte[]? rawContiguous = null;
        try
        {
            int n;
            while ((n = recBody.Read(copyTmp, 0, copyTmp.Length)) > 0)
            {
                rawStream.Write(copyTmp, 0, n);
            }
            rawStream.Position = 0;
            rawLength = (int)rawStream.Length;

            rawContiguous = ArrayPool<byte>.Shared.Rent(rawLength);
            int readTotal = 0;
            while (readTotal < rawLength)
            {
                int chunk = rawStream.Read(rawContiguous, readTotal, rawLength - readTotal);
                if (chunk == 0) break;
                readTotal += chunk;
            }

            // Compress with ZLib Fastest into a pooled SegmentedBufferStream
            var compressedSeg = new SegmentedBufferStream(16 * 1024);
            try
            {
                using (var zlib = new ZLibStream(compressedSeg, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zlib.Write(rawContiguous, 0, rawLength);
                }

                int compressedLen = (int)compressedSeg.Length;
                bool useCompressed = compressedLen > 0 && compressedLen < rawLength;
                int payloadLen = useCompressed ? compressedLen : rawLength;
                ushort flags = useCompressed ? FlagCompressed : (ushort)0;

                frameLength = BlockFrameHeaderSize + payloadLen;
                byte[] frameBuf = ArrayPool<byte>.Shared.Rent(frameLength);

                Span<byte> payloadSpan = frameBuf.AsSpan(BlockFrameHeaderSize, payloadLen);
                if (useCompressed)
                {
                    compressedSeg.Position = 0;
                    int pos = 0;
                    while (pos < payloadLen)
                    {
                        int r = compressedSeg.Read(frameBuf, BlockFrameHeaderSize + pos, payloadLen - pos);
                        if (r == 0) break;
                        pos += r;
                    }
                }
                else
                {
                    rawContiguous.AsSpan(0, rawLength).CopyTo(payloadSpan);
                }

                uint crc = KiteCrc32.Compute(payloadSpan);
                Span<byte> hdr = frameBuf.AsSpan(0, BlockFrameHeaderSize);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr, BlockMagic);
                BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(4), payloadLen);
                BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(8), rawLength);
                hdr[12] = (byte)flags;
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(13), crc);

                indexEntry = new BlockIndexEntry
                {
                    FileOffset = fileOffset,
                    CompressedLength = payloadLen,
                    UncompressedLength = rawLength,
                    FirstSeq = firstSeq,
                    LastSeq = lastSeq,
                    MinTsTicks = minTs,
                    MaxTsTicks = maxTs,
                    LevelMask = levelMask,
                    StreamMask = streamMask,
                    Flags = flags,
                    RecordCount = records.Count,
                    Entities = entityBloom,
                    Trigrams = trigramBloom
                };

                return frameBuf;
            }
            finally
            {
                compressedSeg.Dispose();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyTmp);
            if (rawContiguous is not null) ArrayPool<byte>.Shared.Return(rawContiguous);
            recBody.Dispose();
            rawStream.Dispose();
        }
    }

    public static List<EncodedSegmentRecord> DecodeFramePayload(
        ReadOnlySpan<byte> payload,
        int uncompressedLength,
        bool isCompressed)
    {
        if (!isCompressed)
        {
            return DecodeRawPayload(payload);
        }

        byte[] tmp = ArrayPool<byte>.Shared.Rent(payload.Length);
        try
        {
            payload.CopyTo(tmp);
            return DecodeFramePayload(tmp, 0, payload.Length, uncompressedLength, isCompressed: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    public static List<EncodedSegmentRecord> DecodeFramePayload(
        byte[] payloadBuffer,
        int offset,
        int length,
        int uncompressedLength,
        bool isCompressed)
    {
        if (!isCompressed)
        {
            return DecodeRawPayload(payloadBuffer.AsSpan(offset, length));
        }

        byte[] inflatedBuf = ArrayPool<byte>.Shared.Rent(uncompressedLength);
        try
        {
            using var ms = new MemoryStream(payloadBuffer, offset, length, writable: false);
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
            int total = 0;
            while (total < uncompressedLength)
            {
                int r = zlib.Read(inflatedBuf, total, uncompressedLength - total);
                if (r == 0) break;
                total += r;
            }
            return DecodeRawPayload(inflatedBuf.AsSpan(0, total));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inflatedBuf);
        }
    }

    private static List<EncodedSegmentRecord> DecodeRawPayload(ReadOnlySpan<byte> rawSpan)
    {

            int pos = 0;
            uint symbolCount = ReadVarUInt32(rawSpan, ref pos);
            var symbols = new string[symbolCount];
            for (int i = 0; i < symbols.Length; i++)
            {
                symbols[i] = ReadLengthPrefixedUtf8(rawSpan, ref pos);
            }

            uint recCount = ReadVarUInt32(rawSpan, ref pos);
            var result = new List<EncodedSegmentRecord>((int)Math.Min(recCount, 65536));

            for (uint i = 0; i < recCount; i++)
            {
                long seq = BinaryPrimitives.ReadInt64LittleEndian(rawSpan.Slice(pos));
                long tsTicks = BinaryPrimitives.ReadInt64LittleEndian(rawSpan.Slice(pos + 8));
                int pid = BinaryPrimitives.ReadInt32LittleEndian(rawSpan.Slice(pos + 16));
                byte levelStream = rawSpan[pos + 20];
                ushort appSym = BinaryPrimitives.ReadUInt16LittleEndian(rawSpan.Slice(pos + 21));
                ushort poolSym = BinaryPrimitives.ReadUInt16LittleEndian(rawSpan.Slice(pos + 23));
                ushort workerSym = BinaryPrimitives.ReadUInt16LittleEndian(rawSpan.Slice(pos + 25));
                pos += 27;

                var level = (KiteLogLevel)(levelStream & 0x0F);
                var stream = (KiteLogStreamKind)((levelStream >> 4) & 0x0F);
                string app = appSym < symbols.Length ? symbols[appSym] : "";
                string pool = poolSym < symbols.Length ? symbols[poolSym] : "";
                string worker = workerSym < symbols.Length ? symbols[workerSym] : "";

                string? traceId = ReadNullableLengthPrefixedUtf8(rawSpan, ref pos);
                string? spanId = ReadNullableLengthPrefixedUtf8(rawSpan, ref pos);
                string message = ReadLengthPrefixedUtf8(rawSpan, ref pos);

                byte attrCount = rawSpan[pos++];
                KeyValuePair<string, string>[]? attrs = attrCount > 0 ? new KeyValuePair<string, string>[attrCount] : null;
                for (int a = 0; a < attrCount; a++)
                {
                    ushort keySym = BinaryPrimitives.ReadUInt16LittleEndian(rawSpan.Slice(pos));
                    pos += 2;
                    string key = keySym == ushort.MaxValue
                        ? ReadLengthPrefixedUtf8(rawSpan, ref pos)
                        : (keySym < symbols.Length ? symbols[keySym] : "");
                    string val = ReadLengthPrefixedUtf8(rawSpan, ref pos);
                    attrs![a] = new KeyValuePair<string, string>(key, val);
                }

                result.Add(new EncodedSegmentRecord(
                    seq,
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
                    attrs));
            }

            return result;
    }

    public static byte[] SerializeSegmentIndex(
        IReadOnlyList<BlockIndexEntry> blocks,
        IReadOnlyDictionary<string, (long Total, long Errors)> appCounts,
        long rawBytes,
        long compressedBytes)
    {
        using var ms = new MemoryStream(128 + blocks.Count * BlockIndexEntry.SerializedByteSize);
        Span<byte> hdr = stackalloc byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr, IndexMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(4), IndexVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(6), 0);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(8), blocks.Count);
        BinaryPrimitives.WriteInt64LittleEndian(hdr.Slice(12), rawBytes);
        BinaryPrimitives.WriteInt64LittleEndian(hdr.Slice(20), compressedBytes);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(28), appCounts.Count);
        ms.Write(hdr);

        Span<byte> row = stackalloc byte[20];
        foreach (var (app, (total, errors)) in appCounts)
        {
            byte[] appBytes = Encoding.UTF8.GetBytes(app);
            BinaryPrimitives.WriteInt32LittleEndian(row, appBytes.Length);
            BinaryPrimitives.WriteInt64LittleEndian(row.Slice(4), total);
            BinaryPrimitives.WriteInt64LittleEndian(row.Slice(12), errors);
            ms.Write(row);
            ms.Write(appBytes);
        }

        Span<byte> entryBuf = stackalloc byte[BlockIndexEntry.SerializedByteSize];
        for (int i = 0; i < blocks.Count; i++)
        {
            blocks[i].WriteTo(entryBuf);
            ms.Write(entryBuf);
        }

        return ms.ToArray();
    }

    public static bool TryDeserializeSegmentIndex(
        ReadOnlySpan<byte> data,
        out List<BlockIndexEntry> blocks,
        out Dictionary<string, (long Total, long Errors)> appCounts,
        out long rawBytes,
        out long compressedBytes)
    {
        blocks = [];
        appCounts = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        rawBytes = 0;
        compressedBytes = 0;

        if (data.Length < 32)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4));
        if (magic != IndexMagic || version != IndexVersion)
        {
            return false;
        }

        int blockCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8));
        rawBytes = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(12));
        compressedBytes = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(20));
        int appEntryCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(28));

        int pos = 32;
        for (int i = 0; i < appEntryCount; i++)
        {
            if (pos + 20 > data.Length) return false;
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos));
            long total = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 4));
            long errors = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos + 12));
            pos += 20;
            if (nameLen < 0 || pos + nameLen > data.Length) return false;
            string app = Encoding.UTF8.GetString(data.Slice(pos, nameLen));
            pos += nameLen;
            appCounts[app] = (total, errors);
        }

        if (blockCount < 0 || pos + (long)blockCount * BlockIndexEntry.SerializedByteSize > data.Length)
        {
            return false;
        }

        blocks = new List<BlockIndexEntry>(blockCount);
        for (int i = 0; i < blockCount; i++)
        {
            blocks.Add(BlockIndexEntry.ReadFrom(data.Slice(pos, BlockIndexEntry.SerializedByteSize)));
            pos += BlockIndexEntry.SerializedByteSize;
        }

        return true;
    }

    public static bool TryScanSegmentFrames(
        string klogPath,
        out List<BlockIndexEntry> recoveredBlocks,
        out Dictionary<string, (long Total, long Errors)> recoveredApps,
        out long validFileLength,
        out long totalRawBytes,
        out long totalCompressedBytes)
    {
        recoveredBlocks = [];
        recoveredApps = new Dictionary<string, (long Total, long Errors)>(StringComparer.OrdinalIgnoreCase);
        validFileLength = 0;
        totalRawBytes = 0;
        totalCompressedBytes = 0;

        if (!File.Exists(klogPath))
        {
            return false;
        }

        using var fs = new FileStream(klogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long fileLen = fs.Length;
        long offset = 0;
        byte[] hdrBuf = new byte[BlockFrameHeaderSize];

        while (offset + BlockFrameHeaderSize <= fileLen)
        {
            fs.Position = offset;
            int hr = ReadExact(fs, hdrBuf, 0, BlockFrameHeaderSize);
            if (hr < BlockFrameHeaderSize) break;

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf);
            if (magic != BlockMagic) break;

            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdrBuf.AsSpan(4));
            int rawLen = BinaryPrimitives.ReadInt32LittleEndian(hdrBuf.AsSpan(8));
            byte flags = hdrBuf[12];
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.AsSpan(13));

            if (payloadLen <= 0 || rawLen <= 0 || offset + BlockFrameHeaderSize + payloadLen > fileLen)
            {
                break;
            }

            byte[] payloadBuf = ArrayPool<byte>.Shared.Rent(payloadLen);
            try
            {
                int pr = ReadExact(fs, payloadBuf, 0, payloadLen);
                if (pr < payloadLen) break;

                uint actualCrc = KiteCrc32.Compute(payloadBuf.AsSpan(0, payloadLen));
                if (actualCrc != expectedCrc) break;

                List<EncodedSegmentRecord> recs = DecodeFramePayload(
                    payloadBuf,
                    0,
                    payloadLen,
                    rawLen,
                    (flags & FlagCompressed) != 0);

                if (recs.Count > 0)
                {
                    long minTs = long.MaxValue;
                    long maxTs = long.MinValue;
                    byte lvlMask = 0;
                    byte stmMask = 0;
                    var entityBloom = new EntityBloom128();
                    var trigramBloom = new TrigramBloom512();

                    for (int i = 0; i < recs.Count; i++)
                    {
                        EncodedSegmentRecord r = recs[i];
                        if (r.TimestampUtcTicks < minTs) minTs = r.TimestampUtcTicks;
                        if (r.TimestampUtcTicks > maxTs) maxTs = r.TimestampUtcTicks;
                        lvlMask |= (byte)(1 << (int)r.Level);
                        stmMask |= (byte)(1 << (int)r.Stream);
                        entityBloom.AddTagged(1, r.App);
                        entityBloom.AddTagged(2, r.Pool);
                        entityBloom.AddTagged(3, r.Worker);
                        if (!string.IsNullOrEmpty(r.TraceId))
                        {
                            entityBloom.AddTagged(4, r.TraceId);
                            trigramBloom.AddString(r.TraceId);
                        }
                        trigramBloom.AddString(r.Message);
                        if (r.Attributes is not null)
                        {
                            foreach (var kv in r.Attributes)
                            {
                                trigramBloom.AddString(kv.Key);
                                trigramBloom.AddString(kv.Value);
                            }
                        }

                        recoveredApps.TryGetValue(r.App, out var prev);
                        long errInc = r.Level >= KiteLogLevel.Error ? 1 : 0;
                        recoveredApps[r.App] = (prev.Total + 1, prev.Errors + errInc);
                    }

                    recoveredBlocks.Add(new BlockIndexEntry
                    {
                        FileOffset = offset,
                        CompressedLength = payloadLen,
                        UncompressedLength = rawLen,
                        FirstSeq = recs[0].Seq,
                        LastSeq = recs[^1].Seq,
                        MinTsTicks = minTs,
                        MaxTsTicks = maxTs,
                        LevelMask = lvlMask,
                        StreamMask = stmMask,
                        Flags = flags,
                        RecordCount = recs.Count,
                        Entities = entityBloom,
                        Trigrams = trigramBloom
                    });

                    totalRawBytes += rawLen;
                    totalCompressedBytes += payloadLen;
                }

                offset += BlockFrameHeaderSize + payloadLen;
                validFileLength = offset;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(payloadBuf);
            }
        }

        return recoveredBlocks.Count > 0;
    }

    private static int ReadExact(Stream s, byte[] buffer, int offset, int count)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = s.Read(buffer, offset + readTotal, count - readTotal);
            if (n == 0) break;
            readTotal += n;
        }
        return readTotal;
    }

    private static void WriteVarUInt32(Stream s, uint value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private static uint ReadVarUInt32(ReadOnlySpan<byte> src, ref int pos)
    {
        uint result = 0;
        int shift = 0;
        while (pos < src.Length)
        {
            byte b = src[pos++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }
        return result;
    }

    private static void WriteLengthPrefixedUtf8(Stream s, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteVarUInt32(s, 0);
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[] tmp = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int actual = Encoding.UTF8.GetBytes(value.AsSpan(), tmp);
            WriteVarUInt32(s, (uint)actual);
            s.Write(tmp, 0, actual);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    private static string ReadLengthPrefixedUtf8(ReadOnlySpan<byte> src, ref int pos)
    {
        int len = (int)ReadVarUInt32(src, ref pos);
        if (len <= 0)
        {
            return string.Empty;
        }
        string str = Encoding.UTF8.GetString(src.Slice(pos, len));
        pos += len;
        return str;
    }

    private static string? ReadNullableLengthPrefixedUtf8(ReadOnlySpan<byte> src, ref int pos)
    {
        int len = (int)ReadVarUInt32(src, ref pos);
        if (len <= 0)
        {
            return null;
        }
        string str = Encoding.UTF8.GetString(src.Slice(pos, len));
        pos += len;
        return str;
    }
}
