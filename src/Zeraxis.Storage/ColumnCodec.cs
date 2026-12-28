namespace Zeraxis.Storage;

internal enum ValueCodec : byte { Raw, Runs, Dictionary }

/// <summary>Version-one scalar column vectors. Raw wins ties. No heuristic density threshold.</summary>
internal static class ColumnCodec
{
    internal const int MaxRows = 2048;

    internal static void WriteSlots(BinaryWriter writer, ushort[] slots, byte[] statuses)
    {
        if (slots.Length is < 1 or > MaxRows || slots.Length != statuses.Length)
            throw new InvalidDataException("Bad vector size.");
        writer.Write((byte)1);
        writer.Write((ushort)slots.Length);
        int last = -1;
        var bits = new byte[(slots.Length + 3) / 4];
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i] <= last || slots[i] >= MaxRows || statuses[i] is < 1 or > 3)
                throw new InvalidDataException("Invalid slot or presence tag.");
            writer.Write7BitEncodedInt(slots[i] - last);
            last = slots[i];
            bits[i / 4] |= (byte)(statuses[i] << (2 * (i % 4)));
        }
        writer.Write(bits);
    }

    internal static (ushort[] Slots, byte[] Statuses) ReadSlots(BinaryReader reader)
    {
        if (reader.ReadByte() != 1) throw new InvalidDataException("Unknown vector version.");
        int count = reader.ReadUInt16();
        if (count is < 1 or > MaxRows) throw new InvalidDataException("Bad vector size.");
        var slots = new ushort[count];
        var statuses = new byte[count];
        int last = -1;
        for (int i = 0; i < count; i++)
        {
            int first = reader.ReadByte();
            int delta = first;
            if (first >= 128)
            {
                int high = reader.ReadByte();
                if (high is < 1 or > 16) throw new InvalidDataException("Invalid slot delta.");
                delta = (first & 127) | (high << 7);
            }
            if (delta == 0 || last + delta >= MaxRows) throw new InvalidDataException("Slot outside group.");
            slots[i] = (ushort)(last += delta);
        }
        for (int i = 0; i < count; i += 4)
        {
            int packed = reader.ReadByte();
            for (int j = i; j < Math.Min(i + 4, count); j++, packed >>= 2)
            {
                statuses[j] = (byte)(packed & 3);
                if (statuses[j] == 0) throw new InvalidDataException("Invalid cell status.");
            }
            if (packed != 0) throw new InvalidDataException("Invalid bitmap padding.");
        }
        return (slots, statuses);
    }

    internal static ValueCodec Write<T>(BinaryWriter writer, T[] values, Func<T, int> size, Action<T> emit)
        where T : notnull
    {
        if (values.Length is < 1 or > MaxRows) throw new InvalidDataException("Invalid column length.");
        var indices = new Dictionary<T, ushort>();
        var distinct = new List<T>();
        long raw = 0, runs = 0, dictionary = 2 + 2 * values.Length;
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            int bytes = size(value);
            raw += bytes;
            if (i == 0 || !EqualityComparer<T>.Default.Equals(values[i - 1], value)) runs += 2 + bytes;
            if (indices.TryAdd(value, (ushort)distinct.Count))
            {
                distinct.Add(value);
                dictionary += bytes;
            }
        }
        var codec = raw <= Math.Min(runs, dictionary) ? ValueCodec.Raw :
            runs <= dictionary ? ValueCodec.Runs : ValueCodec.Dictionary;
        writer.Write((byte)codec);
        if (codec == ValueCodec.Raw)
            foreach (var value in values) emit(value);
        else if (codec == ValueCodec.Runs)
        {
            for (int i = 0; i < values.Length;)
            {
                int start = i++;
                while (i < values.Length && EqualityComparer<T>.Default.Equals(values[i], values[start])) i++;
                writer.Write((ushort)(i - start));
                emit(values[start]);
            }
        }
        else
        {
            writer.Write((ushort)distinct.Count);
            foreach (var value in distinct) emit(value);
            foreach (var value in values) writer.Write(indices[value]);
        }
        return codec;
    }

    internal static T[] Read<T>(BinaryReader reader, int count, Func<T> read)
    {
        if (count is < 1 or > MaxRows) throw new InvalidDataException("Invalid column length.");
        var values = new T[count];
        switch ((ValueCodec)reader.ReadByte())
        {
            case ValueCodec.Raw:
                for (int i = 0; i < count; i++) values[i] = read();
                break;
            case ValueCodec.Runs:
                for (int i = 0; i < count;)
                {
                    int length = reader.ReadUInt16();
                    if (length == 0 || length > count - i) throw new InvalidDataException("Invalid run.");
                    Array.Fill(values, read(), i, length);
                    i += length;
                }
                break;
            case ValueCodec.Dictionary:
                int size = reader.ReadUInt16();
                if (size == 0 || size > count) throw new InvalidDataException("Invalid dictionary.");
                var dictionary = new T[size];
                for (int i = 0; i < size; i++) dictionary[i] = read();
                for (int i = 0; i < count; i++)
                {
                    int index = reader.ReadUInt16();
                    if (index >= size) throw new InvalidDataException("Unknown dictionary value.");
                    values[i] = dictionary[index];
                }
                break;
            default: throw new InvalidDataException("Unknown column codec.");
        }
        return values;
    }
}
