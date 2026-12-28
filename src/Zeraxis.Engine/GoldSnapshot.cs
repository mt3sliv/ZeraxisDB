using System.Collections.Immutable;
using Zeraxis.Core;
using Zeraxis.Resolvers;

namespace Zeraxis.Engine;

public enum ValueKind { Int64, Text }
public enum Resolution { Latest, Sum, Avg, Count, Min, Max, First, Custom }
public sealed record Column(ColumnId Id, string Name, ValueKind Kind, Resolution Resolver = Resolution.Latest)
{
    public string Version { get; internal init; } = "1.0";
    public string ResolverId { get; internal init; } = Resolver.ToString().ToUpperInvariant();
    public Type ResultType => Resolver == Resolution.Avg ? typeof(decimal) :
        Kind == ValueKind.Text ? typeof(string) : typeof(long);
    public string Options { get; internal init; } = "";
    public int StateEncodingVersion => 1;
    public string NullPolicy => Resolver switch
    {
        Resolution.Latest => "preserve", Resolution.Custom => "resolver-defined", _ => "ignore"
    };
    public bool Materialized => true;
    internal ITemporalResolver Implementation { get; init; } = null!;
    internal GoldValue Empty => Resolver == Resolution.Count ? new(CellStatus.Value, 0L) : new(CellStatus.Absent);
}

public sealed record Table(string Name, ImmutableDictionary<string, Column> Columns)
{
    public TableRules? Rules { get; init; }
}
public sealed record Input(Gtri Record, string Column, ContributionOperation Operation, object? Value, int Ordinal = 0)
{
    public static Input Assign(Gtri record, string column, object? value, int ordinal = 0) =>
        new(record, column, ContributionOperation.Assign, value, ordinal);
    public static Input Add(Gtri record, string column, long? value, int ordinal = 0) =>
        new(record, column, ContributionOperation.Contribute, value, ordinal);
    public static Input Retract(Gtri record, string column, int ordinal = 0) =>
        new(record, column, ContributionOperation.Retract, null, ordinal);
}

public enum Decision { Pending, Approved, Rejected }
public sealed record Revision(RevisionId Id, Amendment Amendment, Amendment? Parent,
    ImmutableArray<Input> Inputs, GoldSnapshotId Base, Decision Status, string Actor,
    GoldSnapshotId? Published = null, RowChange? Lifecycle = null, Guid? ExecutionId = null);
public sealed record RowChange(Gtri Record, string Table, string Key, RowAction Action);
public enum RowAction { Insert, ChangeKey, Delete }
public enum CellStatus { MissingRow, Absent, Null, Value }
public readonly record struct GoldValue(CellStatus Status, object? Value = null);

public sealed class ReplayDiagnostics
{
    private long _folds, _hits, _applied, _loaded;
    public long PersistedPrefixesLoaded => Interlocked.Read(ref _loaded);
    internal void Loaded(int count) => Interlocked.Add(ref _loaded, count);
    public long CheckpointHits => Interlocked.Read(ref _hits);
    public long InputsApplied => Interlocked.Read(ref _applied);
    internal void Hit() => Interlocked.Increment(ref _hits);
    internal void Applied() => Interlocked.Increment(ref _applied);
    public long FoldCount => Interlocked.Read(ref _folds);
    internal void RecordFold() => Interlocked.Increment(ref _folds);
}

internal sealed record Row(string Table, string Key, long Created, long? Deleted,
    ImmutableDictionary<ColumnId, Cell> Cells);

/// <summary>A pinned view. Only explicit historical reads fold inputs.</summary>
public sealed partial class GoldSnapshot
{
    public GoldSnapshotId Id { get; }
    public ReplayDiagnostics Diagnostics { get; }
    public GoldSnapshotId SchemaVersion { get; }
    public CommitId Commit => new(Id.Value);
    public GoldSnapshot? Parent { get; }
    public ImmutableDictionary<string, Table> Tables { get; }
    internal ImmutableDictionary<Gtri, Row> Rows { get; }
    internal ImmutableDictionary<(string Table, string Key), Gtri> Keys { get; }
    internal ImmutableSortedDictionary<long, Revision> Heads { get; }
    public ImmutableDictionary<BatchScope, BatchPublication> Batches { get; }
    internal long NextZ => Heads.Count;

    internal GoldSnapshot(GoldSnapshot? parent = null, ImmutableDictionary<string, Table>? tables = null,
        ImmutableDictionary<Gtri, Row>? rows = null,
        ImmutableDictionary<(string, string), Gtri>? keys = null, ImmutableSortedDictionary<long, Revision>? heads = null,
        ImmutableDictionary<BatchScope, BatchPublication>? batches = null,
        RelationCatalog? catalog = null, GoldSnapshot? prepared = null)
    {
        Parent = parent;
        Diagnostics = parent?.Diagnostics ?? new ReplayDiagnostics();
        Id = new(checked((parent?.Id.Value ?? -1) + 1));
        Tables = tables ?? parent?.Tables ?? ImmutableDictionary<string, Table>.Empty;
        Catalog = catalog ?? parent?.Catalog ?? RelationCatalog.Empty;
        Root = prepared?.Root ?? parent?.Root ?? RelationRoot.Empty;
        RefreshedValues = prepared?.RefreshedValues ?? 0;
        SchemaVersion = Tables == parent?.Tables && ReferenceEquals(Catalog, parent.Catalog) ? parent.SchemaVersion : Id;
        Rows = rows ?? parent?.Rows ?? ImmutableDictionary<Gtri, Row>.Empty;
        Keys = keys ?? parent?.Keys ?? ImmutableDictionary<(string, string), Gtri>.Empty;
        Heads = heads ?? parent?.Heads ?? ImmutableSortedDictionary<long, Revision>.Empty;
        Batches = batches ?? parent?.Batches ?? ImmutableDictionary<BatchScope, BatchPublication>.Empty;
    }

    public Gtri? Find(string table, string key) => Keys.TryGetValue((table, key), out var id) ? id : null;
    public string? TableOf(Gtri id) => Rows.GetValueOrDefault(id)?.Table;
    public string? KeyOf(Gtri id) => Rows.TryGetValue(id, out var row) && row.Deleted == null ? row.Key : null;
    public Revision Accepted(RevisionId z) => Heads[z.Value];

    public string? KeyAt(Gtri id, RevisionId cutoff)
    {
        if (!Heads.ContainsKey(cutoff.Value)) throw new ArgumentOutOfRangeException(nameof(cutoff));
        foreach (var entry in Heads.Reverse())
        {
            if (entry.Key > cutoff.Value || entry.Value.Lifecycle is not { } change || change.Record != id)
                continue;
            return change.Action == RowAction.Delete ? null : change.Key;
        }
        return null;
    }

    public GoldValue Read(Gtri id, string name) => ReadCore(id, name, null);
    public GoldValue ReadAt(Gtri id, string name, RevisionId cutoff)
    {
        if (!Heads.ContainsKey(cutoff.Value)) throw new ArgumentOutOfRangeException(nameof(cutoff));
        return ReadCore(id, name, cutoff.Value);
    }

    private GoldValue ReadCore(Gtri id, string name, long? cutoff)
    {
        var z = cutoff ?? long.MaxValue;
        if (!Rows.TryGetValue(id, out var row) || row.Created > z || row.Deleted <= z)
            return new(CellStatus.MissingRow);
        var column = Tables[row.Table].Columns[name];
        if (IsDerived(row.Table, name))
            return cutoff.HasValue ? Recompute(id, name, new RevisionId(z)) : Root.Values[(id, name)].Gold;
        if (!row.Cells.TryGetValue(column.Id, out var cell)) return column.Empty;
        return cutoff.HasValue ? Cell.Fold(column, cell.History, Id, Diagnostics, cell, cutoff: z).Gold : cell.Gold;
    }

    /// <summary>Independent of all cached prefixes, including the materialized state.</summary>
    public GoldValue Replay(Gtri id, string name, RevisionId cutoff, CancellationToken cancellationToken = default)
    {
        if (!Heads.ContainsKey(cutoff.Value)) throw new ArgumentOutOfRangeException(nameof(cutoff));
        if (!Rows.TryGetValue(id, out var row) || row.Created > cutoff.Value || row.Deleted <= cutoff.Value)
            return new(CellStatus.MissingRow);
        var column = Tables[row.Table].Columns[name];
        if (IsDerived(row.Table, name)) return Recompute(id, name, cutoff);
        return row.Cells.TryGetValue(column.Id, out var cell)
            ? Cell.Fold(column, cell.History, Id, Diagnostics, cutoff: cutoff.Value, cancellationToken: cancellationToken).Gold : column.Empty;
    }

    public IEnumerable<Contribution<object>> EffectiveHistory(Gtri id, string name)
    {
        var row = Rows[id];
        var column = Tables[row.Table].Columns[name];
        return row.Cells.TryGetValue(column.Id, out var cell)
            ? cell.History.Values.Where(c => c.IsPresent) : [];
    }
}
