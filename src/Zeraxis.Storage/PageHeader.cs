using System.Buffers.Binary;
using System.IO.Hashing;
using Zeraxis.Core;

namespace Zeraxis.Storage;

/// <summary>
/// Common header for every page/pack in v1 format (STORAGE_FORMAT.md).
/// Magic + version + type + length + checksum. All reads validate this before returning data.
/// </summary>
public readonly record struct PageHeader
{
    public const int Size = 22;
    public const uint Magic = 0x3150475A; // "ZGP1" little-endian
    public const uint CurrentVersion = 1;

    public uint MagicValue { get; init; }
    public uint Version { get; init; }
    public ushort TypeId { get; init; } // 1=GoldPage, 2=ZSegment, 3=WSegment, 4=Index, 5=Manifest, 6=Catalog
    public uint Length { get; init; } // including header
    public ulong Checksum { get; init; } // xxHash64 of the payload (bytes after header)

    public PageHeader(ushort typeId, uint length, ulong checksum)
    {
        MagicValue = Magic;
        Version = CurrentVersion;
        TypeId = typeId;
        Length = length;
        Checksum = checksum;
    }

    /// <summary>
    /// Writes the header to a span (22 bytes).
    /// </summary>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < Size) throw new ArgumentException("Destination too small for header");

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], MagicValue);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..8], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[8..10], TypeId);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[10..14], Length);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[14..22], Checksum);
    }

    /// <summary>
    /// Reads and validates a header from a span. Throws on any malformation.
    /// </summary>
    public static PageHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < Size) throw new InvalidDataException("Truncated header");

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(source[0..4]);
        if (magic != Magic) throw new InvalidDataException($"Bad magic: 0x{magic:X8} (expected ZGP1)");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(source[4..8]);
        if (version != CurrentVersion) throw new InvalidDataException($"Unsupported version {version} (only v1 supported for now)");

        var typeId = BinaryPrimitives.ReadUInt16LittleEndian(source[8..10]);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(source[10..14]);
        var checksum = BinaryPrimitives.ReadUInt64LittleEndian(source[14..22]);

        if (length < Size) throw new InvalidDataException("Invalid length");

        return new PageHeader((ushort)typeId, length, checksum);
    }

    /// <summary>
    /// Computes xxHash64 checksum of the payload (data after the header).
    /// </summary>
    public static ulong ComputeChecksum(ReadOnlySpan<byte> payload)
    {
        var hasher = new XxHash64();
        hasher.Append(payload);
        var hashBytes = hasher.GetCurrentHash();
        return BinaryPrimitives.ReadUInt64LittleEndian(hashBytes);
    }
}

public enum PageType : ushort
{
    GoldPage = 1,
    ZSegment = 2,
    WSegment = 3,
    Index = 4,
    Manifest = 5,
    Catalog = 6,
    CommitRecord = 7
}

