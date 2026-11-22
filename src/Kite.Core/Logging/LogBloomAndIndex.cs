using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Kite.Core.Logging;

/// <summary>
/// Fast table-driven IEEE 802.3 CRC-32 checksum over <see cref="ReadOnlySpan{T}"/> with zero dependencies.
/// </summary>
internal static class KiteCrc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        uint[] table = Table;
        for (int i = 0; i < data.Length; i++)
        {
            crc = (crc >> 8) ^ table[(crc ^ data[i]) & 0xFF];
        }
        return ~crc;
    }
}

/// <summary>
/// 128-bit stack-only Bloom filter used per log block for O(1) App / Pool / Worker / Stream pruning.
/// </summary>
public struct EntityBloom128
{
    public ulong Lo;
    public ulong Hi;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddTagged(byte tag, ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return;
        }

        ulong h1 = 14695981039346656037UL;
        ulong h2 = 0x9E3779B97F4A7C15UL;
        h1 = (h1 ^ tag) * 1099511628211UL;
        h2 = (h2 ^ tag) * 0xBF58476D1CE4E5B9UL;

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if ((uint)(c - 'A') <= ('Z' - 'A'))
            {
                c = (char)(c | 0x20);
            }
            h1 = (h1 ^ c) * 1099511628211UL;
            h2 = BitOperationsRotateLeft(h2 ^ c, 13) * 0x94D049BB133111EBUL;
        }

        SetBit((int)(h1 & 127));
        SetBit((int)(h2 & 127));
        SetBit((int)((h1 + h2) & 127));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool MightContainTagged(byte tag, ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return true;
        }

        ulong h1 = 14695981039346656037UL;
        ulong h2 = 0x9E3779B97F4A7C15UL;
        h1 = (h1 ^ tag) * 1099511628211UL;
        h2 = (h2 ^ tag) * 0xBF58476D1CE4E5B9UL;

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if ((uint)(c - 'A') <= ('Z' - 'A'))
            {
                c = (char)(c | 0x20);
            }
            h1 = (h1 ^ c) * 1099511628211UL;
            h2 = BitOperationsRotateLeft(h2 ^ c, 13) * 0x94D049BB133111EBUL;
        }

        return HasBit((int)(h1 & 127)) && HasBit((int)(h2 & 127)) && HasBit((int)((h1 + h2) & 127));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetBit(int bit)
    {
        if (bit < 64) Lo |= 1UL << bit;
        else Hi |= 1UL << (bit - 64);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool HasBit(int bit) =>
        bit < 64 ? (Lo & (1UL << bit)) != 0 : (Hi & (1UL << (bit - 64))) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BitOperationsRotateLeft(ulong value, int offset) =>
        (value << offset) | (value >> (64 - offset));

    public readonly void WriteTo(Span<byte> dest)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dest, Lo);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(8), Hi);
    }

    public static EntityBloom128 ReadFrom(ReadOnlySpan<byte> src) => new()
    {
        Lo = BinaryPrimitives.ReadUInt64LittleEndian(src),
        Hi = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(8))
    };
}

/// <summary>
/// 512-bit (64-byte) inline Bloom filter over lowercased 3-grams for branchless substring pruning across log blocks.
/// </summary>
[InlineArray(8)]
public struct TrigramBloom512
{
    private ulong _word0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddString(ReadOnlySpan<char> text)
    {
        if (text.Length < 3)
        {
            return;
        }

        char c0 = ToLowerAscii(text[0]);
        char c1 = ToLowerAscii(text[1]);
        for (int i = 2; i < text.Length; i++)
        {
            char c2 = ToLowerAscii(text[i]);
            AddTrigram(c0, c1, c2);
            c0 = c1;
            c1 = c2;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddTrigram(char c0, char c1, char c2)
    {
        uint mixed = ((uint)c0 * 73856093u) ^ ((uint)c1 * 19349663u) ^ ((uint)c2 * 83492791u);
        uint h1 = mixed * 2654435761u;
        uint h2 = (mixed ^ (mixed >> 16)) * 2246822519u;

        int b1 = (int)(h1 & 511);
        int b2 = (int)(h2 & 511);
        this[b1 >> 6] |= 1UL << (b1 & 63);
        this[b2 >> 6] |= 1UL << (b2 & 63);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsSubsetOf(in TrigramBloom512 blockFilter)
    {
        for (int i = 0; i < 8; i++)
        {
            if ((blockFilter[i] & this[i]) != this[i])
            {
                return false;
            }
        }
        return true;
    }

    public static TrigramBloom512 FromQuery(ReadOnlySpan<char> query)
    {
        var filter = new TrigramBloom512();
        filter.AddString(query);
        return filter;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char ToLowerAscii(char c) =>
        (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c | 0x20) : c;

    public readonly void WriteTo(Span<byte> dest)
    {
        for (int i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(i * 8), this[i]);
        }
    }

    public static TrigramBloom512 ReadFrom(ReadOnlySpan<byte> src)
    {
        var filter = new TrigramBloom512();
        for (int i = 0; i < 8; i++)
        {
            filter[i] = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i * 8));
        }
        return filter;
    }
}

/// <summary>
/// Fixed-width 136-byte sparse block directory entry stored in <c>*.kidx</c> files.
/// Allows scanning 100k+ records per millisecond by skipping non-matching blocks before any decompression.
/// </summary>
public struct BlockIndexEntry
{
    public const int SerializedByteSize = 136;

    public long FileOffset;
    public int CompressedLength;
    public int UncompressedLength;
    public long FirstSeq;
    public long LastSeq;
    public long MinTsTicks;
    public long MaxTsTicks;
    public byte LevelMask;
    public byte StreamMask;
    public ushort Flags;
    public int RecordCount;
    public EntityBloom128 Entities;
    public TrigramBloom512 Trigrams;

    public readonly void WriteTo(Span<byte> dest)
    {
        BinaryPrimitives.WriteInt64LittleEndian(dest, FileOffset);
        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(8), CompressedLength);
        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(12), UncompressedLength);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(16), FirstSeq);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(24), LastSeq);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(32), MinTsTicks);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(40), MaxTsTicks);
        dest[48] = LevelMask;
        dest[49] = StreamMask;
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(50), Flags);
        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(52), RecordCount);
        Entities.WriteTo(dest.Slice(56));
        Trigrams.WriteTo(dest.Slice(72));
    }

    public static BlockIndexEntry ReadFrom(ReadOnlySpan<byte> src) => new()
    {
        FileOffset = BinaryPrimitives.ReadInt64LittleEndian(src),
        CompressedLength = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(8)),
        UncompressedLength = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(12)),
        FirstSeq = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(16)),
        LastSeq = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(24)),
        MinTsTicks = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(32)),
        MaxTsTicks = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(40)),
        LevelMask = src[48],
        StreamMask = src[49],
        Flags = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(50)),
        RecordCount = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(52)),
        Entities = EntityBloom128.ReadFrom(src.Slice(56)),
        Trigrams = TrigramBloom512.ReadFrom(src.Slice(72))
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool MatchesFilter(
        long minTsTicks,
        long maxTsTicks,
        long afterSeq,
        byte levelMaskRequired,
        byte streamMaskRequired,
        string? appFilter,
        string? poolFilter,
        string? workerFilter,
        string? traceIdFilter,
        bool hasQueryTrigrams,
        in TrigramBloom512 queryTrigrams)
    {
        if (LastSeq <= afterSeq || MaxTsTicks < minTsTicks || MinTsTicks > maxTsTicks)
        {
            return false;
        }
        if ((LevelMask & levelMaskRequired) == 0 || (StreamMask & streamMaskRequired) == 0)
        {
            return false;
        }
        if (!string.IsNullOrEmpty(appFilter) && !Entities.MightContainTagged(1, appFilter))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(poolFilter) && !Entities.MightContainTagged(2, poolFilter))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(workerFilter) && !Entities.MightContainTagged(3, workerFilter))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(traceIdFilter) && !Entities.MightContainTagged(4, traceIdFilter))
        {
            return false;
        }
        if (hasQueryTrigrams && !queryTrigrams.IsSubsetOf(in Trigrams))
        {
            return false;
        }
        return true;
    }
}
