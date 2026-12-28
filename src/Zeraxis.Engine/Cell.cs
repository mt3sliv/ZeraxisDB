using System.Collections.Immutable;
using Zeraxis.Core;
using Zeraxis.Resolvers;

namespace Zeraxis.Engine;

internal sealed partial record Cell(ImmutableSortedDictionary<(long Z, int Ordinal), Contribution<object>> History,
    IResolverState State, GoldValue Gold)
{
    // The containing immutable snapshot selects the effective history. Every schema
    // rebind starts with no prefixes. Each prefix covers exactly Stride more slots.
    private const int Stride = 8;
    private sealed record Prefix(IResolverState State, bool Present);
    private ImmutableList<Prefix> Prefixes { get; init; } = [];
    private ImmutableList<(long Z, int Ordinal)> Order { get; init; } = [];
    private Column? Definition { get; init; }

    public static Cell Fold(Column column,
        ImmutableSortedDictionary<(long Z, int Ordinal), Contribution<object>> history,
        GoldSnapshotId snapshot, ReplayDiagnostics diagnostics, Cell? previous = null,
        IEnumerable<(long Z, int Ordinal)>? changed = null, long cutoff = long.MaxValue,
        CancellationToken cancellationToken = default, byte[]? checkpoints = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        diagnostics.RecordFold();
        if (previous?.Definition != column) previous = null;
        var order = previous?.Order ?? history.Keys.ToImmutableList();
        int valid = order.Count;
        if (previous != null && changed != null)
        {
            foreach (var address in changed)
            {
                int index = order.BinarySearch(address);
                if (index < 0)
                {
                    index = ~index;
                    order = order.Insert(index, address);
                }
                valid = Math.Min(valid, index);
            }
        }
        int end = order.Count;
        if (cutoff != long.MaxValue)
        {
            int index = order.BinarySearch((cutoff, int.MaxValue));
            end = index < 0 ? ~index : index + 1;
        }
        var prefixes = previous?.Prefixes ?? [];
        int keep = Math.Min(prefixes.Count, Math.Min(valid, end) / Stride);
        prefixes = prefixes.RemoveRange(keep, prefixes.Count - keep);
        if (checkpoints != null)
        {
            prefixes = RestorePrefixes(column, order, prefixes, checkpoints, snapshot, diagnostics);
            keep = prefixes.Count;
        }
        var resolver = column.Implementation;
        var state = keep == 0 ? resolver.Initialize() : prefixes[^1].State;
        bool present = keep != 0 && prefixes[^1].Present;
        if (keep != 0) diagnostics.Hit();
        for (int i = keep * Stride; i < end; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = history[order[i]];
            if (input.IsPresent)
            {
                present = true;
                diagnostics.Applied();
                state = resolver.Apply(state, input) ?? throw new InvalidOperationException("Missing resolver state.");
            }
            if ((i + 1) % Stride == 0 &&
                (column.Resolver != Resolution.Custom || state is IImmutableResolverState))
                prefixes = prefixes.Add(new(state, present));
        }
        object? value = resolver.GetGold(state, snapshot);
        if (column.Resolver == Resolution.Count) value = (long)(int)value!;
        if (value != null && (value.GetType() != column.ResultType || !present && column.Resolver != Resolution.Count))
            throw new InvalidOperationException($"Invalid result for {column.ResolverId} {column.Version}.");
        var gold = present ? new GoldValue(value == null ? CellStatus.Null : CellStatus.Value, value) : column.Empty;
        return new(history, state, gold) { Prefixes = prefixes, Order = order, Definition = column };
    }
}
