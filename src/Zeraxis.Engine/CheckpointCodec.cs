using System.Collections.Immutable;
using Zeraxis.Core;
using Zeraxis.Resolvers;
using Zeraxis.Storage;
using static Zeraxis.Engine.StateReader;

namespace Zeraxis.Engine;

internal sealed partial record Cell
{
    internal Block? SavePrefixes(GoldSnapshotId snapshot, Gtri id, ColumnId columnId, Cell? previous)
    {
        var column = Definition!;
        if (Prefixes.Count == 0 || column.Resolver == Resolution.Custom &&
            column.Implementation is not IResolverCheckpointCodec) return null;
        int retained = 0;
        if (previous?.Definition == column)
        {
            int high = Math.Min(previous.Prefixes.Count, Prefixes.Count);
            while (retained < high)
            {
                int mid = retained + (high - retained) / 2;
                if (ReferenceEquals(previous.Prefixes[mid], Prefixes[mid])) retained = mid + 1;
                else high = mid;
            }
        }
        if (retained == Prefixes.Count) return null;
        return StateWriter.Encode(new(Section.Checkpoint, id.Value, columnId.Value), w =>
        {
            w.Write((byte)1);
            w.Write(snapshot.Value);
            w.Text(column.ResolverId);
            w.Text(column.Version);
            w.Write(Stride);
            w.Write(retained);
            w.Count(Prefixes.Count - retained);
            for (int i = retained; i < Prefixes.Count; i++)
            {
                var key = Order[(i + 1) * Stride - 1];
                var prefix = Prefixes[i];
                w.Write(key.Z);
                w.Write(key.Ordinal);
                w.Write(prefix.Present);
                if (column.Resolver == Resolution.Custom)
                {
                    var bytes = ((IResolverCheckpointCodec)column.Implementation).Encode((IImmutableResolverState)prefix.State);
                    w.Count(bytes.Length);
                    w.Write(bytes);
                    continue;
                }
                switch (prefix.State)
                {
                    case SumState s: w.Write(s.Sum); w.Write(s.Count); break;
                    case AvgState a: w.Write(a.Sum); w.Write(a.Count); break;
                    case CountState n: w.Write(n.Count); break;
                    default: w.Scalar(column.Implementation.GetGold(prefix.State, snapshot)); break;
                }
            }
        });
    }

    private static ImmutableList<Prefix> RestorePrefixes(Column column, ImmutableList<(long Z, int Ordinal)> order,
        ImmutableList<Prefix> prefixes, byte[] bytes, GoldSnapshotId snapshot, ReplayDiagnostics diagnostics)
    {
        using var r = new StateReader(bytes);
        Require(r.ReadByte() == 1 && r.ReadInt64() == snapshot.Value && r.Text() == column.ResolverId &&
            r.Text() == column.Version && r.ReadInt32() == Stride && r.ReadInt32() == prefixes.Count);
        int count = r.Count();
        Require(count > 0 && count == order.Count / Stride - prefixes.Count);
        for (int i = 0; i < count; i++)
        {
            int frontier = checked((prefixes.Count + 1) * Stride);
            Require(order[frontier - 1] == (r.ReadInt64(), r.NonNegative()));
            bool present = r.Flag();
            IResolverState state;
            if (column.Resolver == Resolution.Custom)
            {
                if (column.Implementation is not IResolverCheckpointCodec codec)
                    throw new NotSupportedException($"Missing checkpoint codec for {column.ResolverId} {column.Version}.");
                state = codec.Decode(r.ReadBytes(r.Count())) ?? throw new InvalidDataException("Empty custom state.");
            }
            else if (column.Resolver is Resolution.Sum or Resolution.Avg or Resolution.Count)
            {
                long sum = column.Resolver == Resolution.Count ? 0 : r.ReadInt64();
                int n = r.NonNegative();
                Require(n <= frontier && (present || n == 0) && (n != 0 || sum == 0));
                state = column.Resolver switch
                {
                    Resolution.Sum => new SumState(sum, n),
                    Resolution.Avg => new AvgState(sum, n),
                    _ => new CountState(n)
                };
            }
            else
            {
                var value = r.Scalar();
                Require(value == null || present && value.GetType() == column.ResultType);
                state = column.Resolver switch
                {
                    Resolution.Latest => new LatestState<object>(value, value == null),
                    Resolution.First => new FirstState<object>(value!, value != null),
                    Resolution.Min => new MinState((long?)value ?? long.MaxValue, value != null),
                    Resolution.Max => new MaxState((long?)value ?? long.MinValue, value != null),
                    _ => throw new InvalidDataException("Unexpected checkpoint resolver.")
                };
            }
            prefixes = prefixes.Add(new(state, present));
        }
        r.End();
        diagnostics.Loaded(count);
        return prefixes;
    }
}
