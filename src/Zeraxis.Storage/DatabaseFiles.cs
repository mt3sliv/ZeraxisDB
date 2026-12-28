using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Zeraxis.Engine")]
[assembly: InternalsVisibleTo("Zeraxis.Integration.Tests")]

namespace Zeraxis.Storage;

public sealed record StorageOptions(int PageSize = 16384, int RowGroupSize = 65536)
{
    internal void Check()
    {
        if (PageSize is < 512 or > 65536 || (PageSize & (PageSize - 1)) != 0 ||
            RowGroupSize is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(StorageOptions));
    }
}

internal enum Section : ushort
{
    Gold = 1, Original, Amendment, Directory, Catalog, HistoryIndex, Batch, Attempt, Grants, Manifest, TableRules, SchemaChange, Checkpoint, RelationCatalog, RelationData
}

internal readonly record struct BlockKey(Section Type, ulong A = 0, ulong B = 0);
internal readonly record struct Block(BlockKey Key, byte[] Data);
internal readonly record struct Locator(long Offset, int Length, ulong Hash);
internal sealed record Frame(long Snapshot, uint LastColumn, ulong HighWater, IEnumerable<Block> Blocks);

/// <summary>Exclusive, two-file, append-only commit store. Log records are the only decisions.</summary>
internal sealed class DatabaseFiles : IDisposable
{
    private const int RecordSize = 64, HeaderSize = 32;
    private const long MaxPack = 1L << 40;
    internal const int MaxBlock = 64 * 1024 * 1024;
    private readonly FileStream _log;
    private readonly FileStream _pack;
    private readonly Dictionary<BlockKey, Locator> _locations = new();
    private long _end = RecordSize, _sequence;
    private ulong _previous;
    private bool _recovered, _export, _sealed;
    private readonly bool _creatingExport;
    internal Action<string>? Boundary { get; set; }
    internal StorageOptions Options { get; }
    internal Guid Id { get; }
    internal ulong Reserved { get; private set; }
    internal long Sequence => _sequence;
    internal long? Offset(BlockKey key) => _locations.TryGetValue(key, out var loc) ? loc.Offset : null;
    internal string? Warning { get; private set; }

    internal DatabaseFiles(string directory, StorageOptions? options, bool existingOnly = false, bool createOnly = false, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options?.Check();
        _creatingExport = createOnly;
        string root = Path.GetFullPath(directory);
        string log = Path.Combine(root, "database.zrx"), pack = Path.Combine(root, "pages.zpk");
        bool create = !File.Exists(log);
        if (!create && createOnly) throw new IOException("Destination already contains a database.");
        if (create && existingOnly) throw new FileNotFoundException("No database header.", log);
        if (create && Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidDataException("Refusing to initialize a non-empty directory.");
        Directory.CreateDirectory(root);
        FileStream Open(string path) => new(path, create ? FileMode.CreateNew : FileMode.Open,
            readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.None, 1,
            readOnly ? FileOptions.None : FileOptions.WriteThrough);
        _log = Open(log);
        try
        {
            _pack = Open(pack);
            if (create)
            {
                _export = createOnly;
                Id = Guid.NewGuid();
                Options = options ?? new();
                byte[] header = Header(Id, Options);
                _pack.Write(header);
                _pack.Flush(true);
                _log.Write(header);
                _log.Flush(true);
            }
            else
            {
                byte[] header = Read(_log, 0, RecordSize);
                _export = header[32] == 1;
                Id = new Guid(header.AsSpan(8, 16));
                Options = new(BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24)),
                    BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28)));
                if (Id == Guid.Empty || !header.AsSpan().SequenceEqual(Header(Id, Options)) ||
                    !header.AsSpan().SequenceEqual(Read(_pack, 0, RecordSize)))
                    throw new InvalidDataException("Invalid version, database ID or header checksum.");
                try { Options.Check(); }
                catch (ArgumentException e) { throw new InvalidDataException("Invalid physical layout.", e); }
                if (options != null && options != Options) throw new InvalidOperationException("Layout differs from database.");
            }
            _previous = Hash(Header(Id, Options));
        }
        catch
        {
            _pack?.Dispose();
            _log.Dispose();
            throw;
        }
    }

    private static ulong Hash(ReadOnlySpan<byte> bytes) => XxHash64.HashToUInt64(bytes);

    private byte[] Header(Guid id, StorageOptions options)
    {
        byte[] bytes = new byte[RecordSize];
        "ZRX1"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 1);
        id.TryWriteBytes(bytes.AsSpan(8));
        bytes[32] = _export ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), options.PageSize);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), options.RowGroupSize);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(56), Hash(bytes.AsSpan(0, 56)));
        return bytes;
    }

    private static byte[] Read(FileStream file, long offset, int size)
    {
        if (offset < 0 || size < 0 || offset > file.Length - size)
            throw new InvalidDataException("Truncated storage record.");
        // Positional reads never disturb an in-progress append.
        var result = new byte[size];
        for (int done = 0; done < size;)
        {
            int n = RandomAccess.Read(file.SafeFileHandle, result.AsSpan(done), offset + done);
            if (n == 0) throw new InvalidDataException("Incomplete storage record.");
            done += n;
        }
        return result;
    }

    private long PhysicalSize(int length)
    {
        int capacity = Options.PageSize - HeaderSize;
        return length + (long)HeaderSize * ((length + capacity - 1) / capacity);
    }

    private Locator WriteBlock(Section type, byte[] data)
    {
        if (data.Length is < 1 or > MaxBlock || _pack.Position > MaxPack - PhysicalSize(data.Length))
            throw new IOException("Pack or logical block exceeds the v1 limit.");
        var locator = new Locator(_pack.Position, data.Length, Hash(data));
        for (int start = 0; start < data.Length;)
        {
            int size = Math.Min(data.Length - start, Options.PageSize - HeaderSize);
            var page = new byte[size + HeaderSize];
            "ZPG1"u8.CopyTo(page);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(6), (ushort)type);
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(8), _pack.Position);
            BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(16), start);
            BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(20), size);
            data.AsSpan(start, size).CopyTo(page.AsSpan(HeaderSize));
            BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(24), Hash(page));
            _pack.Write(page);
            Boundary?.Invoke(type == Section.Manifest ? "manifest.write" : "page.write");
            start += size;
        }
        return locator;
    }

    private byte[] ReadBlock(Section type, Locator location, long limit)
    {
        var (offset, length, checksum) = location;
        if (length is < 1 or > MaxBlock || offset < RecordSize || offset > limit - PhysicalSize(length))
            throw new InvalidDataException("Block outside committed extent.");
        var data = new byte[length];
        for (int start = 0; start < length;)
        {
            int size = Math.Min(length - start, Options.PageSize - HeaderSize);
            byte[] page = Read(_pack, offset, HeaderSize + size);
            ulong expected = BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(24));
            page.AsSpan(24, 8).Clear();
            if (!page.AsSpan(0, 4).SequenceEqual("ZPG1"u8) ||
                BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(4)) != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(6)) != (ushort)type ||
                BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(8)) != offset ||
                BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(16)) != start ||
                BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(20)) != size || Hash(page) != expected)
                throw new InvalidDataException($"Invalid page or checksum at {offset}.");
            page.AsSpan(HeaderSize).CopyTo(data.AsSpan(start));
            offset += page.Length;
            start += size;
        }
        if (Hash(data) != checksum) throw new InvalidDataException("Logical block checksum mismatch.");
        return data;
    }

    internal void Recover(Action<Frame> load, bool allowFallback)
    {
        if (_recovered) throw new InvalidOperationException("Already recovered.");
        long length = _log.Length;
        long record = RecordSize;
        // A short final record is an incomplete decision. Only overwrite it on the next commit.
        for (; record <= length - RecordSize; record += RecordSize)
        {
            Frame? frame = null;
            try
            {
                byte[] bytes = Read(_log, record, RecordSize);
                using var reader = new BinaryReader(new MemoryStream(bytes));
                if (reader.ReadUInt32() != 0x314d435a || reader.ReadInt64() != _sequence + 1 ||
                    reader.ReadUInt64() != _previous) throw new InvalidDataException("Broken commit chain.");
                long end = reader.ReadInt64();
                var manifest = new Locator(reader.ReadInt64(), reader.ReadInt32(), reader.ReadUInt64());
                ulong reserved = reader.ReadUInt64();
                ulong hash = reader.ReadUInt64();
                if (hash != Hash(bytes.AsSpan(0, 56)) || end < _end || end > MaxPack ||
                    end > _pack.Length || reserved < Reserved)
                    throw new InvalidDataException("Bad commit checksum, reservation or extent.");
                if (manifest == new Locator(-1, 0, 0))
                {
                    if (!_export || _sealed || end != _end || reserved != Reserved)
                        throw new InvalidDataException("Invalid export seal.");
                    _sealed = true;
                }
                else if (manifest == default)
                {
                    if (end != _end || reserved == Reserved) throw new InvalidDataException("Invalid allocation record.");
                }
                else
                {
                    if (manifest.Offset < _end || manifest.Offset != end - PhysicalSize(manifest.Length))
                        throw new InvalidDataException("Invalid manifest range.");
                    frame = ReadManifest(manifest, end, reserved);
                }
                _end = end;
                _previous = hash;
                Reserved = reserved;
                _sequence++;
            }
            catch (InvalidDataException ex) when (allowFallback && _sequence > 0)
            {
                Warning = $"Read-only recovery stopped at record {_sequence + 1}: {ex.Message}";
                break;
            }
            // A logical decoder failure must abort the entire open. The engine may
            // already have consumed part of the frame, so never expose it as a fallback.
            if (frame != null) load(frame);
        }
        if (_export && !_creatingExport && !_sealed) throw new InvalidDataException("Incomplete database export.");
        _recovered = true;
    }

    private Frame ReadManifest(Locator root, long end, ulong reserved)
    {
        var data = ReadBlock(Section.Manifest, root, end);
        if (data.Length < 24) throw new InvalidDataException("Truncated manifest.");
        using var reader = new BinaryReader(new MemoryStream(data));
        long snapshot = reader.ReadInt64();
        uint column = reader.ReadUInt32();
        ulong high = reader.ReadUInt64();
        int count = reader.ReadInt32();
        if (root.Offset - _end > 256L * 1024 * 1024 || high != reserved || count < 0 || count > 1_000_000 || data.Length != 24 + count * 38)
            throw new InvalidDataException("Invalid manifest bounds.");
        var blocks = new List<Block>();
        var entries = new Dictionary<BlockKey, Locator>();
        long offset = _end;
        for (int i = 0; i < count; i++)
        {
            var key = new BlockKey((Section)reader.ReadUInt16(), reader.ReadUInt64(), reader.ReadUInt64());
            var loc = new Locator(reader.ReadInt64(), reader.ReadInt32(), reader.ReadUInt64());
            if (!Enum.IsDefined(key.Type) || key.Type == Section.Manifest || !entries.TryAdd(key, loc) ||
                loc.Offset != offset || offset - _end > 256L * 1024 * 1024)
                throw new InvalidDataException("Invalid manifest entry.");
            blocks.Add(new(key, ReadBlock(key.Type, loc, root.Offset)));
            offset += PhysicalSize(loc.Length);
        }
        if (offset != root.Offset) throw new InvalidDataException("Unreferenced committed bytes.");
        foreach (var (key, loc) in entries) _locations[key] = loc;
        return new(snapshot, column, high, blocks);
    }

    internal void CompleteExport() => Decide(new(-1, 0, 0), _end, Reserved);

    internal void Reserve(ulong high)
    {
        if (high > Reserved) Decide(default, _end, high);
    }

    internal void Commit(Frame frame, bool relocate)
    {
        CheckWritable();
        _pack.Position = _end;
        var entries = new Dictionary<BlockKey, Locator>();
        foreach (var (key, data) in frame.Blocks)
        {
            if (!relocate && _locations.TryGetValue(key, out var old) && old.Length == data.Length &&
                old.Hash == Hash(data) && ReadBlock(key.Type, old, _end).AsSpan().SequenceEqual(data)) continue;
            entries.Add(key, WriteBlock(key.Type, data));
            if (entries.Count > 1_000_000 || _pack.Position - _end > 256L * 1024 * 1024)
                throw new IOException("Commit exceeds the v1 limit.");
        }
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(frame.Snapshot);
        writer.Write(frame.LastColumn);
        writer.Write(frame.HighWater);
        writer.Write(entries.Count);
        foreach (var (key, loc) in entries)
        {
            writer.Write((ushort)key.Type);
            writer.Write(key.A);
            writer.Write(key.B);
            writer.Write(loc.Offset);
            writer.Write(loc.Length);
            writer.Write(loc.Hash);
        }
        var root = WriteBlock(Section.Manifest, stream.ToArray());
        long end = _pack.Position;
        _pack.Flush(true);
        Boundary?.Invoke("pages.flush");
        foreach (var (key, loc) in entries) ReadBlock(key.Type, loc, root.Offset);
        ReadBlock(Section.Manifest, root, end);
        Boundary?.Invoke("roots.verified");
        Decide(root, end, frame.HighWater);
        foreach (var (key, loc) in entries) _locations[key] = loc;
    }

    private void CheckWritable()
    {
        if (!_recovered || Warning != null) throw new InvalidOperationException("Store is not writable.");
    }

    private void Decide(Locator root, long end, ulong high)
    {
        CheckWritable();
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write(0x314d435au);
        writer.Write(checked(_sequence + 1));
        writer.Write(_previous);
        writer.Write(end);
        writer.Write(root.Offset);
        writer.Write(root.Length);
        writer.Write(root.Hash);
        writer.Write(high);
        ulong hash = Hash(ms.ToArray());
        writer.Write(hash);
        _log.Position = (_sequence + 1) * RecordSize;
        _log.Write(ms.ToArray());
        Boundary?.Invoke(root == default ? "reserve.write" : "decision.write");
        _log.Flush(true);
        Boundary?.Invoke(root == default ? "reserve.flush" : "decision.flush");
        _previous = hash;
        _end = end;
        Reserved = high;
        _sequence++;
    }

    public void Dispose()
    {
        try { _pack.Dispose(); }
        finally { _log.Dispose(); }
    }
}
