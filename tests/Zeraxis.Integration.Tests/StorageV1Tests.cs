using System.IO;
using System.Text;
using Xunit;
using Zeraxis.Storage;

namespace Zeraxis.Integration.Tests;

/// <summary>
/// Tests for the experimental page codec. Validates header, checksum, malformed rejection.
/// These do not establish database persistence.
/// </summary>
public class StorageV1Tests : IDisposable
{
    public void Dispose() => File.Delete(_testFile);

    private readonly string _testFile = Path.Combine(Path.GetTempPath(), $"zeraxis_v1_test_{Guid.NewGuid():N}.pack");

    [Fact]
    public void PageStore_Roundtrip_ValidatesHeaderAndChecksum()
    {
        using var store = new PageStore(_testFile);

        var payload = Encoding.UTF8.GetBytes("Test gold page payload for v1 format");
        var offset = store.WritePage(PageType.GoldPage, payload);

        var readPayload = store.ReadPage(offset, out var type);

        Assert.Equal(PageType.GoldPage, type);
        Assert.Equal(payload, readPayload);
    }

    [Fact]
    public void PageStore_CorruptedChecksum_Throws()
    {
        long offset;
        using (var store = new PageStore(_testFile))
            offset = store.WritePage(PageType.GoldPage, "Original payload"u8);

        // Corrupt the payload on disk (simulate torn write or bit flip)
        using (var fs = new FileStream(_testFile, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Seek(offset + PageHeader.Size, SeekOrigin.Begin); // after header
            fs.WriteByte(0xFF); // corrupt one byte
        }

        using var reader = new PageStore(_testFile, true);
        Assert.Throws<InvalidDataException>(() => reader.ReadPage(offset, out _));
    }

    [Fact]
    public void PageStore_TruncatedHeader_Throws()
    {
        // Write incomplete header
        using (var fs = new FileStream(_testFile, FileMode.Create))
        {
            fs.Write(new byte[10]); // truncated
        }

        using var reader = new PageStore(_testFile, true);
        Assert.Throws<InvalidDataException>(() => reader.ReadPage(0, out _));
    }
}


