using System.Collections.Immutable;
using Zeraxis.Core;

namespace Zeraxis.Engine;

/// <summary>Single writer, immutable reader views. Direct writes are single-step approvals.</summary>
public partial class InMemoryEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly List<GoldSnapshot> _snapshots = [new()];
    private readonly Dictionary<(RevisionId, Amendment), Revision> _audit = new();
    private readonly Dictionary<RevisionId, int> _lastW = new();
    private readonly HashSet<Gtri> _reservations = new();
    private ulong _highWater;
    private uint _lastColumn;
    private bool _disposed;

    public GoldSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                CheckOpen();
                return _snapshots[^1];
            }
        }
    }

    public GoldSnapshot GetSnapshot(GoldSnapshotId id)
    {
        lock (_gate)
        {
            if (id.Value < 0 || id.Value > Current.Id.Value)
                throw new ArgumentOutOfRangeException(nameof(id));
            return _snapshots[(int)id.Value];
        }
    }

    public GoldSnapshotId CreateSnapshot()
    {
        lock (_gate)
        {
            CheckWriter();
            var pinned = new GoldSnapshot(Current);
            _snapshots.Add(pinned);
            Persist();
            return pinned.Id;
        }
    }

    public Table CreateTable(string name, (string Name, ValueKind Kind) first,
        params (string Name, ValueKind Kind)[] rest) =>
        CreateTable(name, rest.Prepend(first).Select(c => (c.Name, c.Kind, Resolution.Latest)).ToArray());

    public Table CreateTable(string name, params (string Name, ValueKind Kind, Resolution Resolver)[] columns)
        => DefineTable(name, null, columns);

    internal Table DefineTable(string name, TableRules? rules,
        (string Name, ValueKind Kind, Resolution Resolver)[] columns,
        ImmutableArray<UniqueKey> keys = default, ImmutableArray<ForeignKey> links = default,
        ImmutableArray<Derivation> formulas = default)
    {
        if (columns.Any(c => !Enum.IsDefined(c.Resolver) || c.Resolver == Resolution.Custom))
            throw new ArgumentException("Use CreateResolvedTable for named custom resolvers.");
        return DefineResolved(name, rules, columns.Select(c =>
            new ColumnDefinition(c.Name, c.Kind, c.Resolver.ToString())).ToArray(), keys, links, formulas);
    }

    private Table DefineResolved(string name, TableRules? rules, ColumnDefinition[] columns,
        ImmutableArray<UniqueKey> keys = default, ImmutableArray<ForeignKey> links = default,
        ImmutableArray<Derivation> formulas = default)
    {
        lock (_gate)
        {
            CheckWriter();
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (columns.Length == 0) throw new ArgumentException("At least one column required.");
            var definitions = ImmutableDictionary.CreateBuilder<string, Column>();
            uint last = _lastColumn;
            foreach (var definition in columns)
                definitions.Add(definition.Name, BindColumn(new(checked(++last)), definition));
            var table = new Table(name, definitions.ToImmutable()) { Rules = rules };
            rules?.CheckSchema(table);
            var view = Current;
            var next = new GoldSnapshot(view, tables: view.Tables.Add(name, table));
            if (!keys.IsDefaultOrEmpty || !links.IsDefaultOrEmpty || !formulas.IsDefaultOrEmpty)
            {
                var catalog = ExtendCatalog(next, keys.IsDefault ? [] : keys, links.IsDefault ? [] : links,
                    formulas.IsDefault ? [] : formulas);
                next = new(view, tables: next.Tables, catalog: catalog);
            }
            next.RefreshRelations();
            _snapshots.Add(next);
            _lastColumn = last;
            Persist();
            return table;
        }
    }

    public Gtri AllocateGtri()
    {
        lock (_gate)
        {
            var id = NextGtri();
            _reservations.Add(id);
            Persist();
            return id;
        }
    }

    public Gtri Insert(string table, string key, params (string Column, object? Value)[] initial) =>
        InsertAs("embedded", table, key, initial);

    internal Gtri InsertAs(string actor, string table, string key, (string Column, object? Value)[] initial)
    {
        lock (_gate)
        {
            var id = NextGtri();
            var schema = Current.Tables[table];
            if (schema.Rules != null)
            {
                var defaults = schema.Rules.Columns.Where(p => p.Value.HasDefault && !initial.Any(v => v.Column == p.Key))
                    .OrderBy(p => schema.Columns[p.Key].Id.Value).Select(p => (p.Key, p.Value.Default));
                initial = [.. initial, .. defaults];
            }
            var inputs = initial.Select(pair => new Input(id, pair.Column,
                schema.Columns[pair.Column].Resolver != Resolution.Latest
                    ? ContributionOperation.Contribute : ContributionOperation.Assign, pair.Value));
            CommitOriginal(inputs.ToImmutableArray(), new(id, table, key, RowAction.Insert), actor);
            return id;
        }
    }

    public void ChangeKey(Gtri id, string key)
    {
        lock (_gate) CommitOriginal([], new(id, Current.Rows[id].Table, key, RowAction.ChangeKey));
    }

    public void Delete(Gtri id)
    {
        lock (_gate)
        {
            var row = Current.Rows[id];
            CommitOriginal([], new(id, row.Table, row.Key, RowAction.Delete));
        }
    }

    public RevisionId Append(params Input[] inputs)
    {
        lock (_gate) return CommitOriginal([.. inputs], null).Id;
    }

    private Revision CommitOriginal(ImmutableArray<Input> inputs, RowChange? change, string actor = "embedded")
    {
        if (inputs.IsEmpty && change == null) throw new ArgumentException("Empty revision.");
        return Publish(new(new(Current.NextZ), Amendment.Original, null, inputs,
            Current.Id, Decision.Pending, actor, Lifecycle: change), actor);
    }

    public Revision StageAmendment(RevisionId z, Amendment parent, params Input[] inputs)
    {
        lock (_gate)
        {
            CheckWriter();
            if (inputs.Length == 0) throw new ArgumentException("Empty amendment.");
            if (Current.Accepted(z).ExecutionId != null)
                throw new InvalidOperationException("Batch revisions can only be replaced by their owning scope.");
            if (Current.Accepted(z).Amendment != parent)
                throw new InvalidOperationException("Parent is not the accepted amendment.");
            var w = new Amendment(checked(_lastW.GetValueOrDefault(z) + 1));
            var candidate = new Revision(z, w, parent, [.. inputs], Current.Id, Decision.Pending, "embedded");
            Validate(Current, Current.Rows, candidate);
            _audit.Add((z, w), candidate);
            _lastW[z] = w.Value;
            Persist();
            return candidate;
        }
    }

    public Revision Inspect(RevisionId z, Amendment w)
    {
        lock (_gate) { CheckOpen(); return _audit[(z, w)]; }
    }

    private Revision Pending(Revision candidate)
    {
        if (candidate.Status != Decision.Pending ||
            !ReferenceEquals(Inspect(candidate.Id, candidate.Amendment), candidate))
            throw new InvalidOperationException("Unknown or already decided candidate.");
        return candidate;
    }

    public GoldSnapshotId Approve(Revision candidate, string actor)
    {
        lock (_gate)
        {
            CheckWriter();
            ArgumentException.ThrowIfNullOrWhiteSpace(actor);
            Pending(candidate);
            if (Current.Id != candidate.Base || Current.Accepted(candidate.Id).Amendment != candidate.Parent)
                throw new InvalidOperationException("Stale candidate. Restage against current gold.");
            return Publish(candidate, actor).Published!.Value;
        }
    }

    public void Reject(Revision candidate, string actor)
    {
        lock (_gate)
        {
            CheckWriter();
            ArgumentException.ThrowIfNullOrWhiteSpace(actor);
            Pending(candidate);
            _audit[(candidate.Id, candidate.Amendment)] = candidate with { Status = Decision.Rejected, Actor = actor };
            Persist();
        }
    }

    private static void Validate(GoldSnapshot view, ImmutableDictionary<Gtri, Row> rows, Revision revision)
    {
        HashSet<(Gtri, ColumnId, int)> seen = [];
        foreach (var input in revision.Inputs)
        {
            if (!rows.TryGetValue(input.Record, out var row) || (row.Deleted != null && revision.Amendment.IsOriginal))
                throw new InvalidOperationException("Unknown or deleted row.");
            var column = view.Tables[row.Table].Columns[input.Column];
            if (view.IsDerived(row.Table, input.Column))
                throw new ArgumentException($"Derived column {input.Column} is read-only.");
            if (input.Ordinal < 0 || !seen.Add((input.Record, column.Id, input.Ordinal)))
                throw new ArgumentException("Duplicate or invalid input ordinal.");
            if (!revision.Amendment.IsOriginal &&
                (!row.Cells.TryGetValue(column.Id, out var cell) ||
                 !cell.History.ContainsKey((revision.Id.Value, input.Ordinal))))
                throw new InvalidOperationException("No original input at that coordinate.");
            if (input.Operation == ContributionOperation.Retract)
            {
                if (revision.Amendment.IsOriginal || input.Value != null)
                    throw new ArgumentException("Retraction requires an existing coordinate and no value.");
                continue;
            }
            view.Tables[row.Table].Rules?.Columns[input.Column].Check(input.Value);
            var expected = column.Resolver != Resolution.Latest ? ContributionOperation.Contribute : ContributionOperation.Assign;
            if (input.Operation != expected || (input.Value != null &&
                (column.Kind == ValueKind.Text ? input.Value is not string : input.Value is not long)))
                throw new ArgumentException($"Incorrect operation or type for {column.Name}.");
        }
    }

    private Revision Publish(Revision candidate, string actor)
    {
        var view = Current;
        CheckWriter();
        var prepared = Prepare(view, [candidate]);
        var batches = candidate.Amendment.IsOriginal ? view.Batches : WithCorrection(view, candidate);
        var revision = Install(prepared, [candidate], actor, batches)[0];
        Persist();
        return revision;
    }

    // All validation and checked arithmetic happen before a single publication, even
    // when a replacement changes several revisions contributing to the same cell.
    private static GoldSnapshot Prepare(GoldSnapshot view, ImmutableArray<Revision> revisions)
    {
        var rows = view.Rows;
        var keys = view.Keys;
        foreach (var candidate in revisions)
        {
            long z = candidate.Id.Value;
            if (candidate.Lifecycle is { } change)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(change.Key);
                var id = change.Record;
                if (change.Action == RowAction.Insert)
                    rows = rows.Add(id, new(change.Table, change.Key, z, null, ImmutableDictionary<ColumnId, Cell>.Empty));
                else
                {
                    var old = rows[id];
                    if (old.Deleted != null) throw new InvalidOperationException("Row already deleted.");
                    keys = keys.Remove((old.Table, old.Key));
                    rows = rows.SetItem(id, change.Action == RowAction.Delete
                        ? old with { Deleted = z } : old with { Key = change.Key });
                }
                if (change.Action != RowAction.Delete) keys = keys.Add((change.Table, change.Key), id);
            }
            Validate(view, rows, candidate);
        }

        var next = new GoldSnapshotId(checked(view.Id.Value + 1));
        var changes = revisions.SelectMany(r => r.Inputs.Select(input => (Revision: r, Input: input)));
        foreach (var group in changes.GroupBy(x => (x.Input.Record, x.Input.Column)))
        {
            var row = rows[group.Key.Record];
            var column = view.Tables[row.Table].Columns[group.Key.Column];
            var history = row.Cells.GetValueOrDefault(column.Id)?.History ??
                ImmutableSortedDictionary<(long, int), Contribution<object>>.Empty;
            foreach (var (revision, input) in group)
            {
                bool present = input.Operation != ContributionOperation.Retract;
                history = history.SetItem((revision.Id.Value, input.Ordinal), new(revision.Id, revision.Amendment,
                    input.Ordinal, present, present && input.Value == null, input.Value!));
            }
            var folded = Cell.Fold(column, history, next, view.Diagnostics, row.Cells.GetValueOrDefault(column.Id),
                group.Select(x => (x.Revision.Id.Value, x.Input.Ordinal)));
            rows = rows.SetItem(group.Key.Record, row with { Cells = row.Cells.SetItem(column.Id, folded) });
        }
        var touched = revisions.SelectMany(r => r.Inputs.Select(i => i.Record))
            .Concat(revisions.Where(r => r.Lifecycle != null).Select(r => r.Lifecycle!.Record));
        foreach (var id in touched.Distinct())
        {
            var row = rows[id];
            var table = view.Tables[row.Table];
            table.Rules?.CheckRow(table, row, view);
        }
        foreach (var name in touched.Select(id => rows[id].Table).Distinct())
        {
            var table = view.Tables[name];
            table.Rules?.CheckUnique(table, rows, view);
        }
        var candidateView = new GoldSnapshot(view, rows: rows, keys: keys);
        candidateView.RefreshRelations();
        return candidateView;
    }

    private ImmutableArray<Revision> Install(GoldSnapshot prepared, ImmutableArray<Revision> candidates,
        string actor, ImmutableDictionary<BatchScope, BatchPublication>? batches = null)
    {
        var view = Current;
        if (prepared.Parent != view) throw new InvalidOperationException("Stale publication.");
        var heads = view.Heads;
        var approved = ImmutableArray.CreateBuilder<Revision>(candidates.Length);
        foreach (var candidate in candidates)
        {
            var revision = candidate with
            {
                Actor = actor,
                Status = Decision.Approved,
                Published = prepared.Id,
                Lifecycle = candidate.Amendment.IsOriginal ? candidate.Lifecycle : view.Accepted(candidate.Id).Lifecycle
            };
            approved.Add(revision);
            heads = heads.SetItem(revision.Id.Value, revision);
        }
        var snapshot = new GoldSnapshot(view, rows: prepared.Rows, keys: prepared.Keys, heads: heads, batches: batches, prepared: prepared);
        foreach (var revision in approved) _audit[(revision.Id, revision.Amendment)] = revision;
        _snapshots.Add(snapshot);
        return approved.MoveToImmutable();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _files?.Dispose();
            _files = null;
            _written = null;
            _writtenRuns.Clear();
            _writtenAudit.Clear();
            _snapshots.Clear();
            _audit.Clear();
            _lastW.Clear();
            _reservations.Clear();
            _attempts.Clear();
            ClearBatches();
        }
    }
}
