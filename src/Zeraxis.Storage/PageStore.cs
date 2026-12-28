using System.Buffers;
using Zeraxis.Core;

namespace Zeraxis.Storage;

/// <summary>
/// v1 binary page store. Writes pages with validated header + checksum. Reads with strict validation.
/// This is the foundation for gold packs, Z/W segments, manifests, etc.
/// Real packs will group many pages; this prototype uses one file per pack type for simplicity.
/// </summary>
public class PageStore : IDisposable
{
    private readonly string _path;
    private readonly FileStream _stream;
    private readonly bool _isReadOnly;

    public PageStore(string path, bool isReadOnly = false)
    {
        _path = path;
        _isReadOnly = isReadOnly;
        var mode = isReadOnly ? FileMode.Open : FileMode.OpenOrCreate;
        _stream = new FileStream(path, mode, isReadOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read);
    }

    /// <summary>
    /// Writes a page with header. Computes checksum automatically.
    /// </summary>
    public long WritePage(PageType type, ReadOnlySpan<byte> payload)
    {
        if (_isReadOnly) throw new InvalidOperationException("Read-only store");

        var headerSize = PageHeader.Size;
        if (!Enum.IsDefined(type) || payload.Length > 10 * 1024 * 1024 - headerSize)
            throw new ArgumentException("Invalid page type or payload length");
        var totalLength = headerSize + payload.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            var checksum = PageHeader.ComputeChecksum(payload);
            var header = new PageHeader((ushort)type, (uint)totalLength, checksum);
            header.WriteTo(buffer);

            payload.CopyTo(buffer.AsSpan(headerSize));

            var offset = _stream.Length;
            _stream.Seek(0, SeekOrigin.End);
            _stream.Write(buffer, 0, totalLength);
            _stream.Flush(true); // durable for prototype

            return offset;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads a page at the given offset. Validates magic, version, length, and checksum.
    /// Returns the payload only (header is validated but not returned).
    /// </summary>
    public byte[] ReadPage(long offset, out PageType type)
    {
        _stream.Seek(offset, SeekOrigin.Begin);

        var headerBuffer = new byte[PageHeader.Size];
        int read = _stream.Read(headerBuffer, 0, headerBuffer.Length);
        if (read < headerBuffer.Length) throw new InvalidDataException("Truncated page header");

        var header = PageHeader.ReadFrom(headerBuffer);

        type = (PageType)header.TypeId;
        if (!Enum.IsDefined(type)) throw new InvalidDataException("Unknown page type");

        if (header.Length > 10 * 1024 * 1024) throw new InvalidDataException("Page too large (safety limit)");

        var payload = new byte[header.Length - PageHeader.Size];
        read = _stream.Read(payload, 0, payload.Length);
        if (read < payload.Length) throw new InvalidDataException("Truncated page payload");

        var computedChecksum = PageHeader.ComputeChecksum(payload);
        if (computedChecksum != header.Checksum)
            throw new InvalidDataException($"Checksum mismatch at offset {offset} (expected {header.Checksum:X16}, got {computedChecksum:X16})");

        return payload;
    }

    public void Dispose()
    {
        _stream.Dispose();
    }
}

