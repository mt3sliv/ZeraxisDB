using Zeraxis.Engine;
using Zeraxis.Storage;

namespace Zeraxis.Integration.Tests;

public class ColumnCodecTests
{
    [Fact]
    public void ExactSizeSelectionAndScalarDecodeMatchSeededVectors()
    {
        var random = new Random(7219);
        var selected = new HashSet<ValueCodec>();
        for (int i = 0; i < 90; i++)
        {
            int length = random.Next(20, 2000);
            var numbers = Enumerable.Range(0, length).Select(j => (i % 3) switch
            {
                0 => random.NextInt64(), 1 => j / 20L, _ => j % 3L
            }).ToArray();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            selected.Add(ColumnCodec.Write(writer, numbers, _ => sizeof(long), writer.Write));
            Assert.True(stream.Length <= 1 + numbers.Length * sizeof(long));
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            Assert.Equal(numbers, ColumnCodec.Read(reader, length, reader.ReadInt64));
            Assert.Equal(stream.Length, stream.Position);
        }
        Assert.Equal(Enum.GetValues<ValueCodec>(), selected.Order());
    }

    [Fact]
    public void SparseOffsetsAndPresenceSurviveBoundaryDeltas()
    {
        ushort[] offsets = [0, 1, 128, 256, 2047];
        byte[] states = [1, 2, 3, 3, 1];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        ColumnCodec.WriteSlots(writer, offsets, states);
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        var (actual, tags) = ColumnCodec.ReadSlots(reader);
        Assert.Equal(offsets, actual);
        Assert.Equal(states, tags);
    }

    [Fact]
    public void RejectUnknownCodecsInvalidRunsAndMalformedVectors()
    {
        foreach (byte[] bytes in new byte[][] { [99], [1, 0, 0], [1, 2, 0], [2, 0, 0], [2, 1, 0, 10, 1, 0] })
        {
            using var reader = new BinaryReader(new MemoryStream(bytes));
            Assert.Throws<InvalidDataException>(() => ColumnCodec.Read(reader, 1, reader.ReadByte));
        }
        foreach (byte[] bytes in new byte[][] { [2], [1, 255, 255], [1, 1, 0, 0],
                     [1, 1, 0, 129, 0], [1, 1, 0, 1, 0], [1, 1, 0, 1, 255] })
        {
            using var reader = new BinaryReader(new MemoryStream(bytes));
            Assert.Throws<InvalidDataException>(() => ColumnCodec.ReadSlots(reader));
        }
        foreach (int limit in new[] { -1, int.MaxValue, 5 })
        {
            using var reader = new StateReader(BitConverter.GetBytes(limit));
            Assert.Throws<InvalidDataException>(() => reader.Text());
        }
    }
}
