using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Kite.Core.Models;

namespace Kite.Server.HttpModules;

public sealed record GeoIpLookupResult(string? CountryCode, string? Asn);

/// <summary>
/// Zero-dependency pure-.NET MaxMind MMDB binary tree reader (<c>\xAB\xCD\xEFMaxMind.com</c>)
/// combined with fast declarative CIDR overrides for <c>X-Kite-Country</c>/<c>X-Kite-ASN</c>
/// header injection and country allow/block enforcement.
/// </summary>
public sealed class GeoIpDatabaseReader
{
    private static readonly byte[] MetadataMarker = [0xAB, 0xCD, 0xEF, (byte)'M', (byte)'a', (byte)'x', (byte)'M', (byte)'i', (byte)'n', (byte)'d', (byte)'.', (byte)'c', (byte)'o', (byte)'m'];

    private readonly byte[] _data;
    private readonly int _nodeCount;
    private readonly int _recordSizeBits;
    private readonly int _nodeByteSize;
    private readonly int _searchTreeSize;
    private readonly int _dataSectionStart;
    private readonly int _ipVersion;

    private static readonly ConcurrentDictionary<string, (DateTime WriteUtc, GeoIpDatabaseReader Reader)> FileCache = new(StringComparer.OrdinalIgnoreCase);

    public GeoIpDatabaseReader(byte[] mmdbBytes)
    {
        _data = mmdbBytes ?? throw new ArgumentNullException(nameof(mmdbBytes));
        int markerIdx = FindLastMarker(mmdbBytes);
        if (markerIdx < 0)
        {
            throw new InvalidDataException("Invalid MaxMind MMDB file: missing metadata marker.");
        }

        int metaStart = markerIdx + MetadataMarker.Length;
        (object? metaObj, _) = DecodeValue(mmdbBytes, metaStart, metaStart);
        if (metaObj is not Dictionary<string, object?> meta)
        {
            throw new InvalidDataException("Invalid MaxMind MMDB metadata block.");
        }

        _nodeCount = Convert.ToInt32(meta.GetValueOrDefault("node_count") ?? 0);
        _recordSizeBits = Convert.ToInt32(meta.GetValueOrDefault("record_size") ?? 24);
        _ipVersion = Convert.ToInt32(meta.GetValueOrDefault("ip_version") ?? 4);
        _nodeByteSize = (_recordSizeBits * 2) / 8;
        _searchTreeSize = _nodeCount * _nodeByteSize;
        _dataSectionStart = _searchTreeSize + 16;
    }

    public static GeoIpLookupResult Lookup(IPAddress? address, GeoIpConfig config)
    {
        if (address is null)
        {
            return new GeoIpLookupResult(null, null);
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        // 1. Check declarative CIDR overrides first
        if (config.CidrCountryOverrides is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> kv in config.CidrCountryOverrides)
            {
                if (TryParseNetwork(kv.Key, out IPNetwork net) && net.Contains(address))
                {
                    string[] parts = kv.Value.Split('|', 2, StringSplitOptions.TrimEntries);
                    return new GeoIpLookupResult(parts[0].ToUpperInvariant(), parts.Length > 1 ? parts[1] : null);
                }
            }
        }

        // 2. Check configured MaxMind MMDB file (cached by last-write time)
        if (!string.IsNullOrWhiteSpace(config.MmdbDatabasePath) && File.Exists(config.MmdbDatabasePath))
        {
            try
            {
                string fullPath = Path.GetFullPath(config.MmdbDatabasePath);
                DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
                if (!FileCache.TryGetValue(fullPath, out var cached) || cached.WriteUtc != writeUtc)
                {
                    cached = (writeUtc, new GeoIpDatabaseReader(File.ReadAllBytes(fullPath)));
                    FileCache[fullPath] = cached;
                }
                return cached.Reader.Find(address);
            }
            catch
            {
            }
        }

        return new GeoIpLookupResult(null, null);
    }

    public static bool IsAllowedByPolicy(GeoIpLookupResult lookup, GeoIpConfig config, out string? reason)
    {
        reason = null;
        string? cc = lookup.CountryCode;
        if (config.BlockedCountries is { Count: > 0 } && !string.IsNullOrWhiteSpace(cc) &&
            config.BlockedCountries.Any(c => string.Equals(c.Trim(), cc, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"Traffic from country '{cc}' is blocked by GeoIP policy.";
            return false;
        }

        if (config.AllowedCountries is { Count: > 0 })
        {
            if (string.IsNullOrWhiteSpace(cc) ||
                !config.AllowedCountries.Any(c => string.Equals(c.Trim(), cc, StringComparison.OrdinalIgnoreCase)))
            {
                reason = $"Traffic from country '{cc ?? "UNKNOWN"}' is not in the GeoIP allowlist.";
                return false;
            }
        }

        return true;
    }

    public GeoIpLookupResult Find(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        byte[] ipBytes = address.GetAddressBytes();
        int bitCount = ipBytes.Length * 8;

        int node = 0;
        if (_ipVersion == 6 && address.AddressFamily == AddressFamily.InterNetwork)
        {
            // Walk 96 zero bits for IPv4-in-IPv6 prefix
            for (int i = 0; i < 96 && node < _nodeCount; i++)
            {
                node = ReadNodeRecord(node, bit: 0);
            }
        }

        for (int i = 0; i < bitCount && node < _nodeCount; i++)
        {
            int bit = (ipBytes[i >> 3] >> (7 - (i & 7))) & 1;
            node = ReadNodeRecord(node, bit);
        }

        if (node == _nodeCount || node < _nodeCount)
        {
            return new GeoIpLookupResult(null, null);
        }

        int dataOffset = (node - _nodeCount) - 16 + _dataSectionStart;
        if (dataOffset < _dataSectionStart || dataOffset >= _data.Length)
        {
            return new GeoIpLookupResult(null, null);
        }

        (object? val, _) = DecodeValue(_data, dataOffset, _dataSectionStart);
        if (val is Dictionary<string, object?> map)
        {
            string? country = null;
            if (map.TryGetValue("country", out object? cObj) && cObj is Dictionary<string, object?> cMap &&
                cMap.TryGetValue("iso_code", out object? isoObj))
            {
                country = isoObj?.ToString()?.ToUpperInvariant();
            }
            else if (map.TryGetValue("iso_code", out object? directIso))
            {
                country = directIso?.ToString()?.ToUpperInvariant();
            }

            string? asn = null;
            if (map.TryGetValue("autonomous_system_number", out object? asnObj))
            {
                asn = $"AS{asnObj}";
            }
            return new GeoIpLookupResult(country, asn);
        }

        return new GeoIpLookupResult(null, null);
    }

    private int ReadNodeRecord(int nodeNumber, int bit)
    {
        int offset = nodeNumber * _nodeByteSize;
        return _recordSizeBits switch
        {
            24 => bit == 0
                ? (_data[offset] << 16) | (_data[offset + 1] << 8) | _data[offset + 2]
                : (_data[offset + 3] << 16) | (_data[offset + 4] << 8) | _data[offset + 5],
            28 => bit == 0
                ? ((_data[offset + 3] & 0xF0) << 20) | (_data[offset] << 16) | (_data[offset + 1] << 8) | _data[offset + 2]
                : ((_data[offset + 3] & 0x0F) << 24) | (_data[offset + 4] << 16) | (_data[offset + 5] << 8) | _data[offset + 6],
            32 => bit == 0
                ? (int)BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(offset, 4))
                : (int)BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(offset + 4, 4)),
            _ => _nodeCount
        };
    }

    private static (object? Value, int NextOffset) DecodeValue(byte[] buf, int offset, int baseOffset)
    {
        byte ctrl = buf[offset++];
        int type = ctrl >> 5;
        if (type == 1) // Pointer
        {
            int ptrSize = (ctrl >> 3) & 0x03;
            int val3 = ctrl & 0x07;
            int ptr = ptrSize switch
            {
                0 => (val3 << 8) | buf[offset++],
                1 => ((val3 << 16) | (buf[offset++] << 8) | buf[offset++]) + 2048,
                2 => ((val3 << 24) | (buf[offset++] << 16) | (buf[offset++] << 8) | buf[offset++]) + 526336,
                _ => (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(offset, 4))
            };
            if (ptrSize == 3) offset += 4;
            (object? pointed, _) = DecodeValue(buf, baseOffset + ptr, baseOffset);
            return (pointed, offset);
        }

        if (type == 0) // Extended type
        {
            type = buf[offset++] + 7;
        }

        int size = ctrl & 0x1F;
        if (size == 29) size = 29 + buf[offset++];
        else if (size == 30) { size = 285 + ((buf[offset] << 8) | buf[offset + 1]); offset += 2; }
        else if (size == 31) { size = 65821 + ((buf[offset] << 16) | (buf[offset + 1] << 8) | buf[offset + 2]); offset += 3; }

        switch (type)
        {
            case 2: // UTF-8 String
            {
                string s = Encoding.UTF8.GetString(buf, offset, size);
                return (s, offset + size);
            }
            case 5 or 6 or 9 or 10: // uint16, uint32, uint64, uint128
            {
                ulong v = 0;
                for (int i = 0; i < size; i++) v = (v << 8) | buf[offset + i];
                return (v, offset + size);
            }
            case 7: // Map
            {
                var map = new Dictionary<string, object?>(size, StringComparer.Ordinal);
                for (int i = 0; i < size; i++)
                {
                    (object? kObj, offset) = DecodeValue(buf, offset, baseOffset);
                    (object? vObj, offset) = DecodeValue(buf, offset, baseOffset);
                    if (kObj is string ks) map[ks] = vObj;
                }
                return (map, offset);
            }
            case 11: // Array
            {
                var list = new List<object?>(size);
                for (int i = 0; i < size; i++)
                {
                    (object? item, offset) = DecodeValue(buf, offset, baseOffset);
                    list.Add(item);
                }
                return (list, offset);
            }
            case 14: // Boolean
                return (size != 0, offset);
            default:
                return (null, offset + size);
        }
    }

    private static int FindLastMarker(byte[] data)
    {
        for (int i = data.Length - MetadataMarker.Length; i >= 0; i--)
        {
            if (data.AsSpan(i, MetadataMarker.Length).SequenceEqual(MetadataMarker))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool TryParseNetwork(string cidr, out IPNetwork network)
    {
        string trimmed = cidr.Trim();
        if (IPNetwork.TryParse(trimmed, out network)) return true;
        if (IPAddress.TryParse(trimmed, out IPAddress? ip))
        {
            network = new IPNetwork(ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Builds a minimal valid MaxMind MMDB v2 binary database mapping a single IPv4 subnet to a country code and ASN
    /// (handy for offline unit tests and custom GeoIP database generation).
    /// </summary>
    public static byte[] BuildMinimalTestMmdb(string countryIsoCode, uint asn)
    {
        // 1 node (24-bit records): both left & right point to data record at offset 0 (nodeCount + 16 = 17)
        var ms = new MemoryStream();
        // Node 0: left = 17 (0x000011), right = 17 (0x000011)
        ms.Write([0x00, 0x00, 0x11, 0x00, 0x00, 0x11]);
        // 16-byte zero separator
        ms.Write(new byte[16]);
        // Data section: Map(2) { "country": Map(1) { "iso_code": countryIsoCode }, "autonomous_system_number": uint32(asn) }
        WriteMapHeader(ms, 2);
        WriteUtf8(ms, "country");
        WriteMapHeader(ms, 1);
        WriteUtf8(ms, "iso_code");
        WriteUtf8(ms, countryIsoCode);
        WriteUtf8(ms, "autonomous_system_number");
        WriteUInt32(ms, asn);

        // Metadata marker + Map(3) { "node_count": 1, "record_size": 24, "ip_version": 4 }
        ms.Write(MetadataMarker);
        WriteMapHeader(ms, 3);
        WriteUtf8(ms, "node_count");
        WriteUInt32(ms, 1);
        WriteUtf8(ms, "record_size");
        WriteUInt32(ms, 24);
        WriteUtf8(ms, "ip_version");
        WriteUInt32(ms, 4);
        return ms.ToArray();
    }

    private static void WriteMapHeader(Stream s, int count) => s.WriteByte((byte)((7 << 5) | count));
    private static void WriteUtf8(Stream s, string str)
    {
        byte[] b = Encoding.UTF8.GetBytes(str);
        s.WriteByte((byte)((2 << 5) | b.Length));
        s.Write(b);
    }
    private static void WriteUInt32(Stream s, uint val)
    {
        s.WriteByte((byte)((6 << 5) | 4));
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, val);
        s.Write(buf);
    }
}
